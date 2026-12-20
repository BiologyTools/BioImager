using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZarrNET.Core;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;

namespace BioImager
{
    internal static class CameraZarrLabelReplay
    {
        internal static bool HasLabels(string path) => Directory.Exists(Path.Combine(path, "labels"));

        internal static Task CopyAsync(string source, string destination, IReadOnlyList<ResolutionLevelDescriptor> levels,
            CameraWriteProgress progress, CancellationToken cancellationToken, bool reverseZ = false, bool preserveLevels = false,
            CameraExportTimeRange? timeRange = null) =>
            ReplayAsync(source, destination, levels, progress, cancellationToken, reverseZ, preserveLevels, fromSnapshot: false,
                timeRange: timeRange);

        internal static Task<decimal> EstimateSnapshotBytesAsync(string source, CancellationToken cancellationToken) =>
            EstimateOutputBytesAsync(source, [], cancellationToken, reverseZ: false, preserveLevels: true);

        internal static Task<decimal> EstimateOutputBytesAsync(string source, IReadOnlyList<ResolutionLevelDescriptor> levels,
            CancellationToken cancellationToken, bool reverseZ, bool preserveLevels, bool fromSnapshot = false,
            CameraExportTimeRange? timeRange = null) =>
            ReplayAsync(source, null, levels, null, cancellationToken, reverseZ, preserveLevels, fromSnapshot, timeRange);

        private static async Task<decimal> ReplayAsync(string source, string? destination, IReadOnlyList<ResolutionLevelDescriptor> levels,
            CameraWriteProgress? progress, CancellationToken cancellationToken, bool reverseZ, bool preserveLevels, bool fromSnapshot,
            CameraExportTimeRange? timeRange)
        {
            if (!HasLabels(source))
                return 0;
            decimal estimatedBytes = 0;
            using var input = new LocalFileSystemStore(source);
            using var output = destination == null ? null : new LocalFileSystemStore(destination);
            var sourceRoot = await ZarrGroup.OpenRootAsync(input, cancellationToken).ConfigureAwait(false);
            var (attrs, labelPaths) = await OpenCatalogueAsync(sourceRoot, source, cancellationToken).ConfigureAwait(false);
            await WriteGroupAsync("labels", attrs).ConfigureAwait(false);
            var destinationRoot = output == null ? null : await ZarrGroup.OpenRootAsync(output, cancellationToken).ConfigureAwait(false);
            var labelGroups = labelPaths.Select(name => $"labels/{name}").ToHashSet(StringComparer.OrdinalIgnoreCase);
            progress?.Begin("Preserving Zarr label layers", labelPaths.Length);

            var intermediateGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in labelGroups)
            {
                string parent = key[..key.LastIndexOf('/')];
                while (parent != "labels")
                {
                    if (labelGroups.Contains(parent))
                        throw new InvalidDataException("An OME-Zarr label path is nested within another label image.");
                    if (intermediateGroups.Add(parent))
                        await WriteGroupAsync(parent, new JsonObject()).ConfigureAwait(false);
                    parent = parent[..parent.LastIndexOf('/')];
                }
            }

            foreach (string name in labelPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = $"labels/{name}";
                CheckLocalPath(source, key);
                var group = await sourceRoot.OpenGroupAsync(key, cancellationToken).ConfigureAwait(false);
                var attributes = ReadAttributes(group.Metadata.RawAttributes);
                var labelOme = NormalizeOme(attributes, "multiscales", "image-label");
                if (labelOme["image-label"] is not JsonObject display || labelOme["multiscales"] is not JsonArray { Count: > 0 } scales)
                    throw new InvalidDataException($"OME-Zarr label '{name}' is missing display or multiscale metadata.");
                NormalizeDisplayLink(display, key);

                for (int scale = 0; scale < scales.Count; scale++)
                {
                    var multiscale = scales[scale]!.AsObject();
                    multiscale.Remove("version");
                    string targetKey = scales.Count == 1 ? key : $"{key}/scale-{scale}";
                    if (scales.Count > 1)
                        await WriteGroupAsync(targetKey, new JsonObject()).ConfigureAwait(false);
                    await PreserveMultiscaleAsync(group, key, targetKey, multiscale).ConfigureAwait(false);
                    if (scales.Count > 1)
                        foreach (var dataset in multiscale["datasets"]!.AsArray())
                            dataset!["path"] = $"scale-{scale}/{(string?)dataset["path"]}";
                }
                await WriteGroupAsync(key, attributes).ConfigureAwait(false);
                progress?.Advance(1);
            }
            return estimatedBytes;

            async Task PreserveMultiscaleAsync(ZarrGroup group, string key, string targetKey, JsonObject multiscale)
            {
                if (multiscale["datasets"] is not JsonArray { Count: > 0 } datasets)
                    throw new InvalidDataException("An OME-Zarr label has no pixel arrays.");
                string baseKey = RelativeKey((string?)datasets[0]?["path"]);
                CheckLocalPath(source, $"{key}/{baseKey}");
                var first = await group.OpenArrayAsync(baseKey, cancellationToken).ConfigureAwait(false);
                string[] axes = ReadAxes(multiscale, first.Metadata.Rank);
                int x = Array.IndexOf(axes, "x"), y = Array.IndexOf(axes, "y");
                int z = Array.IndexOf(axes, "z");
                int timeAxis = timeRange is { IsSubset: true } selected ? selected.LabelAxis(axes, first.Metadata.Shape) : -1;
                int reversedAxis = reverseZ && z >= 0 && first.Metadata.Shape[z] > 1 ? z : -1;
                if (x < 0 || y < 0 || x == y || !IsLabelType(first))
                    throw new InvalidDataException("The label array must have X and Y axes and an integer data type.");
                var baseScale = ReadScale(datasets[0]!, axes.Length);
                var outputDatasets = new JsonArray();
                bool resized = false;
                int count = preserveLevels ? datasets.Count : levels.Count;
                for (int i = 0; i < count; i++)
                {
                    int factor = preserveLevels ? 1 : checked((int)levels[i].Downsample);
                    string target = $"{targetKey}/{i.ToString(CultureInfo.InvariantCulture)}";
                    var shape = first.Metadata.Shape.Select((value, axis) => axis == x || axis == y
                        ? RoundUp(value, factor) : value).ToArray();

                    var dataset = preserveLevels || i == 0 ? datasets[i]! : datasets.Skip(1).FirstOrDefault(candidate =>
                    {
                        var scale = ReadScale(candidate!, axes.Length);
                        return (shape[x] == 1 || SameScale(scale[x], baseScale[x] * factor))
                            && (shape[y] == 1 || SameScale(scale[y], baseScale[y] * factor));
                    });
                    var array = first;
                    string arrayKey = baseKey;
                    if (i > 0 && dataset != null)
                    {
                        arrayKey = RelativeKey((string?)dataset["path"]);
                        CheckLocalPath(source, $"{key}/{arrayKey}");
                        array = await group.OpenArrayAsync(arrayKey, cancellationToken).ConfigureAwait(false);
                        var nativeShape = array.Metadata.Shape;
                        if (nativeShape.Length != shape.Length || nativeShape.Any(length => length <= 0) ||
                            Enumerable.Range(0, shape.Length).Any(axis => axis != x && axis != y && nativeShape[axis] != shape[axis]) ||
                            !IsLabelType(array))
                        {
                            if (preserveLevels)
                                throw new InvalidDataException("A saved label pyramid level has an invalid shape or pixel type.");
                            dataset = null;
                        }
                        else
                            shape = nativeShape;
                    }

                    var outputDataset = (JsonObject)(dataset ?? datasets[0]!).DeepClone();
                    outputDataset["path"] = i.ToString(CultureInfo.InvariantCulture);
                    if (dataset == null)
                    {
                        array = first;
                        arrayKey = baseKey;
                        resized = true;
                        var scale = (double[])baseScale.Clone();
                        scale[x] *= factor;
                        scale[y] *= factor;
                        SetScale(outputDataset, scale);
                    }
                    else if (!HasScale(outputDataset))
                        SetScale(outputDataset, ReadScale(outputDataset, axes.Length));
                    if (timeAxis >= 0)
                    {
                        if (array.Metadata.Shape[timeAxis] != timeRange!.Value.SourceCount)
                            throw new InvalidDataException("A saved label pyramid level has an invalid time axis.");
                        shape[timeAxis] = timeRange.Value.Count;
                        ShiftAxis(outputDataset, axes.Length, timeAxis, timeRange.Value.Start);
                    }
                    if (reversedAxis >= 0)
                        ReverseAxis(outputDataset, axes.Length, reversedAxis, shape[reversedAxis]);

                    if (dataset != null && array.Metadata.ZarrVersion == 3 && reversedAxis < 0 && timeAxis < 0)
                    {
                        string sourceArray = LocalPath(source, $"{key}/{arrayKey}");
                        if (destination == null)
                            estimatedBytes += CameraZarr.ReadStoredArrayBytes(sourceArray, cancellationToken);
                        else
                            await CameraZarr.CopyArrayAsync(sourceArray, LocalPath(destination, target), null, cancellationToken).ConfigureAwait(false);
                    }
                    else
                        await WriteArrayAsync(array, LocalPath(source, $"{key}/{arrayKey}"), target, shape,
                            axes, x, y, dataset == null ? factor : 1, reversedAxis, timeAxis).ConfigureAwait(false);
                    outputDatasets.Add(outputDataset);
                }
                multiscale["datasets"] = outputDatasets;
                if (resized)
                    multiscale["type"] = "nearest";
            }

            async Task WriteArrayAsync(ZarrArray array, string sourceArray, string target, long[] shape, string[] axes, int x, int y,
                int factor, int reversedAxis, int timeAxis)
            {
                var metadata = array.Metadata;
                int[] chunks = RepackedChunkShape(shape, x, y);
                await WriteJsonAsync($"{target}/zarr.json", new
                {
                    zarr_format = 3,
                    node_type = "array",
                    shape,
                    data_type = metadata.DataType.TypeString,
                    chunk_grid = new { name = "regular", configuration = new { chunk_shape = chunks } },
                    chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
                    fill_value = ReadFillValue(sourceArray) ?? JsonSerializer.SerializeToElement(0),
                    codecs = new[] { new { name = "bytes", configuration = new { endian = "little" } } },
                    dimension_names = axes,
                    attributes = metadata.RawAttributes
                }).ConfigureAwait(false);
                if (destinationRoot == null)
                {
                    estimatedBytes += await EstimateRepackedBytesAsync(array, sourceArray, shape, chunks, x, y, factor,
                        reversedAxis, timeAxis, fromSnapshot, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var dest = await destinationRoot.OpenArrayAsync(target, cancellationToken).ConfigureAwait(false);
                await CopyPixelsAsync(array, dest, sourceArray, x, y, factor, reversedAxis, timeAxis, timeRange,
                    cancellationToken).ConfigureAwait(false);
            }

            Task WriteGroupAsync(string key, JsonObject attributes) =>
                WriteJsonAsync($"{key}/zarr.json", new { zarr_format = 3, node_type = "group", attributes });

            Task WriteJsonAsync(string key, object data)
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(data);
                if (output != null)
                    return output.WriteAsync(key, json, cancellationToken);
                estimatedBytes += json.LongLength;
                return Task.CompletedTask;
            }
        }

        private static async Task<decimal> EstimateRepackedBytesAsync(ZarrArray array, string path, long[] shape, int[] chunks,
            int x, int y, int factor, int reversedAxis, int timeAxis, bool fromSnapshot, CancellationToken cancellationToken)
        {
            decimal fullChunks = 1;
            decimal chunkBytes = array.Metadata.DataType.ElementSize;
            var steps = Steps(chunks.Length, x, y, factor);
            for (int axis = 0; axis < chunks.Length; axis++)
            {
                fullChunks *= RoundUp(shape[axis], chunks[axis]);
                chunkBytes *= chunks[axis];
            }
            if (timeAxis >= 0)
                return fullChunks * chunkBytes;

            decimal covered = 0;
            var stored = fromSnapshot ? SnapshotChunksAsync(array, path, x, y, cancellationToken) : StoredChunksAsync(array, path, cancellationToken);
            await foreach (var part in stored.ConfigureAwait(false))
            {
                var (start, end) = OutputRegion(part, steps, reversedAxis, array.Metadata.Shape);
                decimal touched = 1;
                for (int axis = 0; axis < chunks.Length; axis++)
                    touched *= start[axis] < end[axis] ? RoundUp(end[axis], chunks[axis]) - start[axis] / chunks[axis] : 0;
                covered += touched;
                if (covered >= fullChunks)
                    return fullChunks * chunkBytes;
            }

            // Legacy chunks can share a destination chunk. Count their intersections as an upper estimate.
            return covered * chunkBytes;
        }

        private static int[] RepackedChunkShape(long[] shape, int x, int y) =>
            shape.Select((length, axis) => axis == x || axis == y ? (int)Math.Min(CameraZarr.ChunkSize, length) : 1).ToArray();

        internal static async IAsyncEnumerable<ZarrChunkRef> SnapshotChunksAsync(ZarrArray array, string path, int x, int y,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            var stored = StoredChunksAsync(array, path, token);
            if (array.Metadata.ZarrVersion == 3)
            {
                await foreach (var part in stored.ConfigureAwait(false))
                    yield return part;
                yield break;
            }

            var shape = array.Metadata.Shape;
            int[] chunks = RepackedChunkShape(shape, x, y);
            long[] grid = shape.Select((extent, axis) => RoundUp(extent, chunks[axis])).ToArray();
            var visited = new HashSet<decimal>();
            await foreach (var part in stored.ConfigureAwait(false))
            {
                var first = part.Origin.Select((origin, axis) => origin / chunks[axis]).ToArray();
                var end = part.Origin.Select((origin, axis) => RoundUp(origin + part.Shape[axis], chunks[axis])).ToArray();
                var tile = (long[])first.Clone();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    decimal key = 0;
                    for (int axis = 0; axis < tile.Length; axis++)
                        key = key * grid[axis] + tile[axis];
                    if (visited.Add(key))
                    {
                        var origin = tile.Select((index, axis) => index * chunks[axis]).ToArray();
                        var extent = origin.Select((offset, axis) => Math.Min(chunks[axis], shape[axis] - offset)).ToArray();
                        yield return new ZarrChunkRef((long[])tile.Clone(), origin, extent, "");
                    }

                    int next = tile.Length - 1;
                    while (next >= 0 && ++tile[next] == end[next])
                    {
                        tile[next] = first[next];
                        next--;
                    }
                    if (next < 0)
                        break;
                }
            }
        }

        internal static void NormalizeDisplayLink(JsonObject display, string key)
        {
            display["version"] = "0.5";
            if (display["source"] is not JsonObject link)
                display["source"] = link = new JsonObject();
            link["image"] = string.Concat(Enumerable.Repeat("../", key.Count(character => character == '/') + 1));
        }

        private static async Task CopyPixelsAsync(ZarrArray source, ZarrArray destination, string sourcePath, int x, int y,
            int factor, int reversedAxis, int timeAxis, CameraExportTimeRange? timeRange, CancellationToken cancellationToken)
        {
            var metadata = source.Metadata;
            int rank = metadata.Rank;
            var stride = new int[rank];
            var steps = Steps(rank, x, y, factor);
            await foreach (var part in StoredChunksAsync(source, sourcePath, cancellationToken).ConfigureAwait(false))
            {
                var start = part.Origin;
                var end = start.Select((origin, axis) => origin + part.Shape[axis]).ToArray();
                var (outputStart, outputEnd) = OutputRegion(part, steps, reversedAxis, metadata.Shape);
                if (timeAxis >= 0)
                {
                    outputStart[timeAxis] = Math.Max(outputStart[timeAxis], timeRange!.Value.Start);
                    outputEnd[timeAxis] = Math.Min(outputEnd[timeAxis], timeRange.Value.End);
                }
                var length = outputEnd.Select((limit, axis) => (int)(limit - outputStart[axis])).ToArray();
                if (length.Any(value => value <= 0))
                    continue;

                var destinationStart = (long[])outputStart.Clone();
                var destinationEnd = (long[])outputEnd.Clone();
                if (timeAxis >= 0)
                {
                    destinationStart[timeAxis] -= timeRange!.Value.Start;
                    destinationEnd[timeAxis] -= timeRange.Value.Start;
                }

                var bytes = await source.ReadRegionAsync(start, end, ct: cancellationToken).ConfigureAwait(false);
                if (factor == 1 && reversedAxis < 0 && timeAxis < 0)
                {
                    await destination.WriteRegionAsync(start, end, bytes, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                int itemSize = metadata.DataType.ElementSize;
                int outputCount = 1, byteStride = itemSize;
                for (int axis = rank - 1; axis >= 0; axis--)
                {
                    stride[axis] = byteStride;
                    byteStride = checked(byteStride * (int)part.Shape[axis]);
                    outputCount = checked(outputCount * length[axis]);
                }
                var sampled = new byte[checked(outputCount * itemSize)];
                for (int i = 0; i < outputCount; i++)
                {
                    int remainder = i, offset = 0;
                    for (int axis = rank - 1; axis >= 0; axis--)
                    {
                        long position = (outputStart[axis] + remainder % length[axis]) * steps[axis];
                        if (axis == reversedAxis)
                            position = metadata.Shape[axis] - 1 - position;
                        offset += (int)(position - start[axis]) * stride[axis];
                        remainder /= length[axis];
                    }
                    bytes.AsSpan(offset, itemSize).CopyTo(sampled.AsSpan(i * itemSize, itemSize));
                }
                await destination.WriteRegionAsync(destinationStart, destinationEnd, sampled, cancellationToken).ConfigureAwait(false);
            }
        }

        private static int[] Steps(int rank, int x, int y, int factor) =>
            Enumerable.Range(0, rank).Select(axis => axis == x || axis == y ? factor : 1).ToArray();

        private static (long[] Start, long[] End) OutputRegion(ZarrChunkRef part, int[] steps, int reversedAxis, long[] shape)
        {
            var start = part.Origin.Select((origin, axis) => RoundUp(origin, steps[axis])).ToArray();
            var end = part.Origin.Select((origin, axis) => RoundUp(origin + part.Shape[axis], steps[axis])).ToArray();
            if (reversedAxis >= 0)
            {
                end[reversedAxis] = shape[reversedAxis] - part.Origin[reversedAxis];
                start[reversedAxis] = end[reversedAxis] - part.Shape[reversedAxis];
            }
            return (start, end);
        }

        internal static async Task<(JsonObject Attributes, string[] Names)> OpenCatalogueAsync(ZarrGroup root, string source,
            CancellationToken cancellationToken)
        {
            CheckLocalPath(source, "labels");
            var catalogue = await root.OpenGroupAsync("labels", cancellationToken).ConfigureAwait(false);
            var attrs = ReadAttributes(catalogue.Metadata.RawAttributes);
            var ome = NormalizeOme(attrs, "labels");
            if (ome["labels"] is not JsonArray names)
                throw new InvalidDataException("The OME-Zarr labels catalogue has no label paths.");
            var labelPaths = names.Select(name => RelativeKey((string?)name)).ToArray();
            if (labelPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != labelPaths.Length)
                throw new InvalidDataException("The OME-Zarr labels catalogue contains duplicate paths.");
            return (attrs, labelPaths);
        }

        internal static async IAsyncEnumerable<ZarrChunkRef> StoredChunksAsync(ZarrArray source, string sourcePath,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var metadata = source.Metadata;
            int rank = metadata.Rank;
            foreach (var entry in CameraZarr.EnumerateArrayEntries(new DirectoryInfo(sourcePath), cancellationToken).OfType<FileInfo>())
            {
                string key = Path.GetRelativePath(sourcePath, entry.FullName).Replace('\\', '/');
                if (metadata.ZarrVersion == 3)
                {
                    if (key.Length < 3 || key[0] != 'c' || key[1] is not ('/' or '.'))
                        continue;
                    key = key[2..];
                }
                var parts = key.Split(['/', '.']);
                if (parts.Length != rank)
                    continue;
                var outerStart = new long[rank];
                var outerEnd = new long[rank];
                bool valid = true;
                for (int axis = 0; axis < rank; axis++)
                {
                    if (!long.TryParse(parts[axis], NumberStyles.None, CultureInfo.InvariantCulture, out long index)
                        || index >= RoundUp(metadata.Shape[axis], metadata.ChunkShape[axis]))
                    {
                        valid = false;
                        break;
                    }
                    outerStart[axis] = index * metadata.ChunkShape[axis];
                    outerEnd[axis] = Math.Min(outerStart[axis] + metadata.ChunkShape[axis], metadata.Shape[axis]);
                }
                if (!valid)
                    continue;

                // With sharded inputs, read one inner chunk at a time instead of buffering a whole shard.
                await foreach (var part in source.EnumerateChunksAsync(outerStart, outerEnd, cancellationToken).ConfigureAwait(false))
                    yield return part;
            }
        }

        internal static JsonObject ReadAttributes(JsonElement? attributes) =>
            attributes is { ValueKind: JsonValueKind.Object } value ? JsonNode.Parse(value.GetRawText())!.AsObject() : new();

        internal static JsonObject NormalizeOme(JsonObject attributes, params string[] keys)
        {
            if (attributes["ome"] is not JsonObject ome)
                attributes["ome"] = ome = new JsonObject();
            foreach (string key in keys)
                if (attributes.Remove(key, out var value) && !ome.ContainsKey(key))
                    ome[key] = value;
            ome["version"] = "0.5";
            return ome;
        }

        internal static string[] ReadAxes(JsonObject multiscale, int rank)
        {
            var axes = multiscale["axes"] as JsonArray ?? throw new InvalidDataException("The OME-Zarr label axes are missing.");
            if (axes.Count != rank)
                throw new InvalidDataException("The OME-Zarr label axes do not match its array rank.");
            var names = new string[rank];
            for (int i = 0; i < names.Length; i++)
            {
                string? name = axes[i] is JsonValue ? (string?)axes[i] : (string?)axes[i]?["name"];
                names[i] = name ?? throw new InvalidDataException("An OME-Zarr label axis has no name.");
                if (axes[i] is JsonValue)
                    axes[i] = new JsonObject { ["name"] = name, ["type"] = name == "c" ? "channel" : name == "t" ? "time" : "space" };
            }
            return names;
        }

        internal static bool HasScale(JsonNode dataset) => FindScale(dataset) != null;

        internal static double[] ReadScale(JsonNode dataset, int rank) =>
            FindScale(dataset) is { Count: var count } scale && count == rank
                ? scale.Select(value => (double)value!).ToArray() : Enumerable.Repeat(1d, rank).ToArray();

        private static JsonArray? FindScale(JsonNode dataset) => dataset["coordinateTransformations"]?.AsArray()
            .FirstOrDefault(transform => (string?)transform?["type"] == "scale")?["scale"] as JsonArray;

        internal static void SetScale(JsonObject dataset, double[] scale)
        {
            if (dataset["coordinateTransformations"] is not JsonArray transforms)
                dataset["coordinateTransformations"] = transforms = new JsonArray();
            var existing = transforms.FirstOrDefault(transform => (string?)transform?["type"] == "scale");
            if (existing == null)
            {
                existing = new JsonObject { ["type"] = "scale" };
                transforms.Insert(0, existing);
            }
            existing["scale"] = JsonSerializer.SerializeToNode(scale);
        }

        internal static void SetTranslationAxis(JsonObject dataset, int rank, int axis, double value)
        {
            if (dataset["coordinateTransformations"] is not JsonArray transforms)
                dataset["coordinateTransformations"] = transforms = new JsonArray();
            var translation = transforms.LastOrDefault(transform => (string?)transform?["type"] == "translation");
            if (translation == null)
            {
                translation = new JsonObject { ["type"] = "translation", ["translation"] = JsonSerializer.SerializeToNode(new double[rank]) };
                transforms.Add(translation);
            }
            translation["translation"]![axis] = value;
        }

        internal static void ShiftAxis(JsonObject dataset, int rank, int axis, int start)
        {
            if (start == 0)
                return;
            double offset = 0;
            if (dataset["coordinateTransformations"] is JsonArray transforms)
                foreach (var transform in transforms)
                {
                    if ((string?)transform?["type"] == "scale")
                        offset *= (double)transform!["scale"]![axis]!;
                    else if ((string?)transform?["type"] == "translation")
                        offset += (double)transform!["translation"]![axis]!;
                }
            SetTranslationAxis(dataset, rank, axis, offset + start * ReadScale(dataset, rank)[axis]);
        }

        internal static void ReverseAxis(JsonObject dataset, int rank, int axis, long length)
        {
            double scale = 1, origin = length - 1;
            if (dataset["coordinateTransformations"] is JsonArray transforms)
                foreach (var transform in transforms)
                {
                    if ((string?)transform?["type"] == "scale")
                    {
                        var components = transform!["scale"]!.AsArray();
                        double factor = (double)components[axis]!;
                        scale *= factor;
                        origin *= factor;
                        components[axis] = 1d;
                    }
                    else if ((string?)transform?["type"] == "translation")
                    {
                        var components = transform!["translation"]!.AsArray();
                        origin += (double)components[axis]!;
                        components[axis] = 0d;
                    }
                }

            var factors = ReadScale(dataset, rank);
            factors[axis] = -scale;
            SetScale(dataset, factors);
            SetTranslationAxis(dataset, rank, axis, origin);
        }

        private static bool SameScale(double value, double expected) =>
            double.IsFinite(value) && expected > 0 && Math.Abs(value - expected) <= expected * 1e-8;

        private static long RoundUp(long value, int factor) => value / factor + (value % factor == 0 ? 0 : 1);

        internal static bool IsLabelType(ZarrArray array) => array.Metadata.DataType.IsInteger && array.Metadata.DataType.TypeString != "bool";

        internal static string RelativeKey(string? key)
        {
            if (string.IsNullOrEmpty(key) || key.Split('/').Any(part => part is "" or "." or ".." ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains('\\') || part.TrimEnd(' ', '.') != part))
                throw new InvalidDataException("The OME-Zarr label catalogue contains an invalid relative path.");
            return key;
        }

        internal static string LocalPath(string root, string key) => Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar));

        internal static JsonElement? ReadFillValue(string arrayPath)
        {
            string v3 = Path.Combine(arrayPath, "zarr.json");
            string metadata = File.Exists(v3) ? v3 : Path.Combine(arrayPath, ".zarray");
            if (!File.Exists(metadata))
                return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(metadata));
            return document.RootElement.TryGetProperty("fill_value", out var fill) ? fill.Clone() : null;
        }

        internal static void CheckLocalPath(string root, string key)
        {
            foreach (string part in key.Split('/'))
            {
                root = Path.Combine(root, part);
                if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("The Zarr label layer contains a linked directory.");
            }
        }
    }
}
