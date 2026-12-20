using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AForge;
using ZarrNET.Core;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;

namespace BioImager
{
    internal sealed record CameraZarrLabelLayer(string Layer, int Multiscale, long[] Shape, string DataType, JsonElement? FillValue,
        JsonObject Metadata, JsonObject? Display, JsonObject? Attributes = null, bool UnmaskedPixelsUseFill = false,
        bool SourceZDescending = false);

    internal sealed record CameraZarrMaskLabel(string Layer, int Multiscale, decimal Value, int? Channel, JsonObject? Properties);

    internal static class CameraTiffLabelReplay
    {
        private const int ChunkSize = CameraZarr.ChunkSize;
        internal sealed record RestoredLayer(CameraZarrLabelLayer Definition, IReadOnlyList<CameraTiffMask> Masks);
        private sealed record LabelMask(CameraTiffMask Mask, byte[] Value);
        private readonly record struct MaskCoverage(LabelMask Label, int Left, int Top, int Right, int Bottom);

        internal static IReadOnlyList<CameraZarrLabelLayer> ReadLayers(CameraNativeMosaicRois native) =>
            native.Annotations.Where(annotation => (string?)annotation.Attribute("Namespace") == CameraZarrLabelMasks.LayerNamespace)
                .Select(annotation => JsonSerializer.Deserialize<CameraZarrLabelLayer>(ReadMap(annotation)["metadata"])
                    ?? throw new InvalidDataException("A TIFF label layer has no metadata.")).ToArray();

        internal static IReadOnlyList<XElement> CropLayerAnnotations(IReadOnlyList<XElement> annotations, XNamespace ome,
            CameraExportTimeRange range, CancellationToken token)
        {
            var result = new List<XElement>(annotations.Count);
            foreach (var original in annotations)
            {
                token.ThrowIfCancellationRequested();
                var annotation = new XElement(original);
                if ((string?)annotation.Attribute("Namespace") == CameraZarrLabelMasks.LayerNamespace)
                {
                    var item = annotation.Descendants(ome + "M").Single(node => (string?)node.Attribute("K") == "metadata");
                    var layer = JsonSerializer.Deserialize<CameraZarrLabelLayer>(item.Value)
                        ?? throw new InvalidDataException("A TIFF label layer has no metadata.");
                    var metadata = (JsonObject)layer.Metadata.DeepClone();
                    int axis = range.LabelAxis(CameraZarrLabelReplay.ReadAxes(metadata, layer.Shape.Length), layer.Shape);
                    if (axis >= 0)
                    {
                        var shape = (long[])layer.Shape.Clone();
                        shape[axis] = range.Count;
                        foreach (var dataset in metadata["datasets"]?.AsArray() ?? [])
                            CameraZarrLabelReplay.ShiftAxis(dataset!.AsObject(), shape.Length, axis, range.Start);
                        item.Value = JsonSerializer.Serialize(layer with { Shape = shape, Metadata = metadata });
                    }
                }
                result.Add(annotation);
            }
            return result;
        }

        internal static CameraZarrMaskLabel ReadLabel(XElement annotation)
        {
            var map = ReadMap(annotation);
            return new(CameraZarrLabelReplay.RelativeKey(map.GetValueOrDefault("layer")),
                int.Parse(map["multiscale"], CultureInfo.InvariantCulture), ParseInteger(map["label-value"]),
                map.TryGetValue("zarr-channel", out string? channel) ? int.Parse(channel, CultureInfo.InvariantCulture) : null,
                map.TryGetValue("properties", out string? properties) ? JsonNode.Parse(properties)?.AsObject() : null);
        }

        internal static IReadOnlyList<IGrouping<string, RestoredLayer>> Prepare(IReadOnlyList<CameraTiffMask> masks,
            IReadOnlyList<CameraZarrLabelLayer> descriptions, BioImageDescriptor image, object imageAxes, object imageDatasets)
        {
            var definitions = descriptions.ToDictionary(layer => (CameraZarrLabelReplay.RelativeKey(layer.Layer), layer.Multiscale));
            var groups = masks.Where(mask => mask.Label != null).ToLookup(mask => (mask.Label!.Layer, mask.Label.Multiscale));
            foreach (var group in groups)
            {
                if (definitions.ContainsKey(group.Key))
                    continue;
                // Earlier TIFF exports included a mask's label and layer, with the grid implicit in the image.
                decimal minimum = group.Min(mask => mask.Label!.Value), maximum = group.Max(mask => mask.Label!.Value);
                string dataType = minimum < 0 ? "int64" : maximum <= byte.MaxValue ? "uint8" :
                    maximum <= ushort.MaxValue ? "uint16" : maximum <= uint.MaxValue ? "uint32" : "uint64";
                var metadata = new JsonObject
                {
                    ["name"] = group.Key.Layer,
                    ["axes"] = JsonSerializer.SerializeToNode(imageAxes),
                    ["datasets"] = new JsonArray(JsonSerializer.SerializeToNode(imageDatasets)![0]!.DeepClone())
                };
                definitions.Add(group.Key, new CameraZarrLabelLayer(group.Key.Layer, group.Key.Multiscale,
                    [image.SizeT, image.SizeC, image.SizeZ, image.SizeY, image.SizeX], dataType, null, metadata, null));
            }

            var layers = definitions.Select(pair => new RestoredLayer(pair.Value, groups[pair.Key].ToArray()))
                .GroupBy(layer => layer.Definition.Layer, StringComparer.Ordinal).ToArray();
            var paths = layers.Select(layer => layer.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (paths.Count != layers.Length || paths.Any(path => Parents(path).Any(paths.Contains)))
                throw new InvalidDataException("TIFF label layers have conflicting Zarr paths.");
            return layers;
        }

        internal static async Task<decimal> WriteOrMeasureAsync(LocalFileSystemStore? store, ZarrGroup? root,
            IReadOnlyList<IGrouping<string, RestoredLayer>> layers, BioImageDescriptor image, Point3D origin, int samples,
            IReadOnlyList<ResolutionLevelDescriptor> levels, object imageAxes, object imageDatasets, CameraWriteProgress? progress,
            CancellationToken cancellationToken, CameraReviewLabels? reviewLabels)
        {
            decimal estimatedBytes = 0;
            var intermediates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var layer in layers)
            {
                string key = $"labels/{layer.Key}";
                foreach (string parent in Parents(layer.Key).Reverse())
                    if (intermediates.Add(parent))
                        await WriteGroupAsync($"labels/{parent}").ConfigureAwait(false);
                var scales = new JsonArray();
                var images = layer.OrderBy(entry => entry.Definition.Multiscale).ToArray();
                var display = RestoreDisplay(images);
                display["version"] = "0.5";
                var source = display["source"] as JsonObject ?? new JsonObject();
                source["image"] = string.Concat(Enumerable.Repeat("../", key.Count(character => character == '/') + 1));
                if (source.Parent == null)
                    display["source"] = source;

                foreach (var entry in images)
                {
                    string? prefix = images.Length > 1 ? $"scale-{entry.Definition.Multiscale}" : null;
                    string path = prefix == null ? key : $"{key}/{prefix}";
                    if (prefix != null)
                        await WriteGroupAsync(path).ConfigureAwait(false);
                    scales.Add(await WriteMultiscaleAsync(entry, path, prefix).ConfigureAwait(false));
                }
                var attributes = (JsonObject?)images.Select(image => image.Definition.Attributes).FirstOrDefault(value => value != null)?.DeepClone()
                    ?? new JsonObject();
                if (attributes["ome"] is not JsonObject ome)
                    attributes["ome"] = ome = new JsonObject();
                ome["version"] = "0.5";
                ome["multiscales"] = scales;
                ome["image-label"] = display;
                await WriteJsonAsync($"{key}/zarr.json", new { zarr_format = 3, node_type = "group", attributes }).ConfigureAwait(false);
                progress?.Advance(1);
            }
            return estimatedBytes;

            async Task<JsonObject> WriteMultiscaleAsync(RestoredLayer entry, string path, string? prefix)
            {
                var definition = entry.Definition;
                var metadata = (JsonObject)definition.Metadata.DeepClone();
                metadata.Remove("version");
                var shape = (long[])definition.Shape.Clone();
                string[] axes = CameraZarrLabelReplay.ReadAxes(metadata, shape.Length);
                EnsurePlaneAxis("t", image.SizeT, entry.Masks.Any(mask => mask.T.HasValue), 0);
                EnsurePlaneAxis("z", image.SizeZ, entry.Masks.Any(mask => mask.Z.HasValue), 2);
                int c = Array.IndexOf(axes, "c");
                if ((c < 0 || shape[c] == 1) && image.SizeC > 1 && entry.Masks.Any(mask => mask.Channel.HasValue))
                {
                    if (c < 0)
                    {
                        c = axes[0] == "t" ? 1 : 0;
                        metadata["axes"]!.AsArray().Insert(c, new JsonObject { ["name"] = "c", ["type"] = "channel" });
                        AddChannelTransform(metadata, c);
                        AddChannelTransform(metadata["datasets"]![0]!.AsObject(), c);
                        shape = [.. shape[..c], 1, .. shape[c..]];
                        axes = CameraZarrLabelReplay.ReadAxes(metadata, shape.Length);
                    }
                    shape[c] = image.SizeC;
                }
                int x = Array.IndexOf(axes, "x"), y = Array.IndexOf(axes, "y");
                int z = Array.IndexOf(axes, "z"), t = Array.IndexOf(axes, "t");
                if (x < 0 || y < 0 || shape.Length > 5 || axes.Distinct(StringComparer.Ordinal).Count() != axes.Length ||
                    shape.Any(length => length is < 1 or > int.MaxValue) ||
                    (z >= 0 && shape[z] != 1 && shape[z] != image.SizeZ) || (t >= 0 && shape[t] != 1 && shape[t] != image.SizeT) ||
                    Enumerable.Range(0, axes.Length).Any(axis => axis != x && axis != y && axis != c &&
                        axis != z && axis != t && shape[axis] != 1))
                    throw new InvalidDataException("An OME-TIFF label layer has invalid axes for the image.");
                var dataType = ZarrNET.ZarrDataType.Parse(definition.DataType);
                if (!dataType.IsInteger || dataType.TypeString == "bool")
                    throw new InvalidDataException("An OME-TIFF label layer must have an integer data type.");
                var basis = metadata["datasets"]![0]!.AsObject();
                var px = CameraZarrLabelMasks.ReadGrid(metadata, basis, x, image.PhysicalSizeX, reviewLabels?.TiffOrigin?.X ?? origin.X);
                var py = CameraZarrLabelMasks.ReadGrid(metadata, basis, y, image.PhysicalSizeY, reviewLabels?.TiffOrigin?.Y ?? origin.Y);
                double[] baseScale = CameraZarrLabelReplay.ReadScale(basis, axes.Length);
                var datasets = new JsonArray();
                var fill = definition.FillValue ?? JsonSerializer.SerializeToElement(0);
                var fillBytes = Encode(fill.GetDecimal(), dataType.TypeString);
                int channelCount = c < 0 ? 1 : (int)shape[c];
                int sliceCount = z < 0 ? 1 : (int)shape[z], timeCount = t < 0 ? 1 : (int)shape[t];
                var masks = new List<LabelPlacement>();
                foreach (var mask in entry.Masks)
                {
                    var channels = Channels(mask, channelCount, image.SizeC, samples);
                    var slices = PlaneRange(mask.Z, sliceCount, reviewLabels?.ReverseZ == true);
                    var times = PlaneRange(mask.T, timeCount, reverse: false);
                    masks.Add(new(new LabelMask(mask, Encode(mask.Label!.Value, dataType.TypeString)), channels, slices, times));
                }

                for (int i = 0; i < levels.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int factor = checked((int)levels[i].Downsample);
                    int width = checked((int)DivideUp(shape[x], factor)), height = checked((int)DivideUp(shape[y], factor));
                    string level = i.ToString(CultureInfo.InvariantCulture);
                    string arrayKey = $"{path}/{level}";
                    long[] levelShape = shape.Select((length, axis) => axis == x ? width : axis == y ? height : length).ToArray();
                    int[] chunks = levelShape.Select((length, axis) => axis == x || axis == y ? (int)Math.Min(ChunkSize, length) : 1).ToArray();
                    await WriteJsonAsync($"{arrayKey}/zarr.json", new
                    {
                        zarr_format = 3, node_type = "array", shape = levelShape, data_type = dataType.TypeString,
                        chunk_grid = new { name = "regular", configuration = new { chunk_shape = chunks } },
                        chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
                        fill_value = fill, dimension_names = axes,
                        codecs = new[] { new { name = "bytes", configuration = new { endian = "little" } } }
                    }).ConfigureAwait(false);
                    var array = root == null ? null : await root.OpenArrayAsync(arrayKey, cancellationToken).ConfigureAwait(false);
                    estimatedBytes += await WriteLevelAsync(array, axes.Length, masks, (x, y, c, z, t),
                        (width, height, channelCount, sliceCount, timeCount), px, py, factor,
                        fillBytes, definition.UnmaskedPixelsUseFill, cancellationToken).ConfigureAwait(false);
                    var dataset = (JsonObject)basis.DeepClone();
                    dataset["path"] = prefix == null ? level : $"{prefix}/{level}";
                    var scale = (double[])baseScale.Clone();
                    scale[x] *= factor;
                    scale[y] *= factor;
                    CameraZarrLabelReplay.SetScale(dataset, scale);
                    if (definition.SourceZDescending && z >= 0 && shape[z] > 1)
                        CameraZarrLabelReplay.ReverseAxis(dataset, shape.Length, z, shape[z]);
                    datasets.Add(dataset);
                }
                metadata["datasets"] = datasets;
                if (levels.Count > 1)
                    metadata["type"] = "nearest";
                return metadata;

                void EnsurePlaneAxis(string name, int extent, bool addressed, int imageAxis)
                {
                    if (!addressed || extent == 1)
                        return;
                    int axis = Array.IndexOf(axes, name);
                    if (axis >= 0)
                    {
                        if (shape[axis] == 1)
                            shape[axis] = extent;
                        return;
                    }

                    axis = name == "t" ? 0 : Array.FindLastIndex(axes, axisName => axisName is "t" or "c") + 1;
                    var reference = JsonSerializer.SerializeToNode(imageAxes)![imageAxis]!;
                    metadata["axes"]!.AsArray().Insert(axis, reference.DeepClone());
                    AddChannelTransform(metadata, axis);
                    var baseDataset = metadata["datasets"]![0]!.AsObject();
                    AddChannelTransform(baseDataset, axis);
                    var imageDataset = JsonSerializer.SerializeToNode(imageDatasets)![0]!;
                    var scale = CameraZarrLabelReplay.ReadScale(baseDataset, axes.Length + 1);
                    scale[axis] = CameraZarrLabelReplay.ReadScale(imageDataset, 5)[imageAxis];
                    CameraZarrLabelReplay.SetScale(baseDataset, scale);
                    if (imageDataset["coordinateTransformations"]?.AsArray().FirstOrDefault(transform =>
                        (string?)transform?["type"] == "translation")?["translation"]?[imageAxis] is JsonNode offset)
                        CameraZarrLabelReplay.SetTranslationAxis(baseDataset, axes.Length + 1, axis, (double)offset);
                    shape = [.. shape[..axis], extent, .. shape[axis..]];
                    axes = CameraZarrLabelReplay.ReadAxes(metadata, shape.Length);
                }
            }

            Task WriteGroupAsync(string key) =>
                WriteJsonAsync($"{key}/zarr.json", new { zarr_format = 3, node_type = "group", attributes = new JsonObject() });

            Task WriteJsonAsync(string key, object value)
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(value);
                if (store != null)
                    return store.WriteAsync(key, json, cancellationToken);
                estimatedBytes += json.LongLength;
                return Task.CompletedTask;
            }
        }

        private readonly record struct LabelPlacement(LabelMask Mask, (int Start, int Count) Channels,
            (int Start, int Count) Slices, (int Start, int Count) Times);

        private static async Task<decimal> WriteLevelAsync(ZarrArray? array, int rank, List<LabelPlacement> masks,
            (int X, int Y, int C, int Z, int T) axes, (int Width, int Height, int Channels, int Slices, int Times) size,
            (double Scale, double Origin) px, (double Scale, double Origin) py, int factor, byte[] fill,
            bool unmaskedPixelsUseFill, CancellationToken cancellationToken)
        {
            var tiles = new Dictionary<(int T, int Z, int C, int Y, int X), List<MaskCoverage>>();
            foreach (var (mask, channels, slices, times) in masks)
            {
                var bounds = mask.Mask.Bounds;
                int left = Lower(bounds.Left, px, size.Width), right = Upper(bounds.Right, px, size.Width);
                int top = Lower(bounds.Top, py, size.Height), bottom = Upper(bounds.Bottom, py, size.Height);
                if (left >= right || top >= bottom)
                    continue;
                var coverage = new MaskCoverage(mask, left, top, right, bottom);
                for (int t = times.Start; t < times.Start + times.Count; t++)
                for (int z = slices.Start; z < slices.Start + slices.Count; z++)
                for (int c = channels.Start; c < channels.Start + channels.Count; c++)
                for (int y = top / ChunkSize; y <= (bottom - 1) / ChunkSize; y++)
                for (int x = left / ChunkSize; x <= (right - 1) / ChunkSize; x++)
                {
                    if (!tiles.TryGetValue((t, z, c, y, x), out var active))
                        tiles.Add((t, z, c, y, x), active = []);
                    active.Add(coverage);
                }
            }
            bool zero = fill.AsSpan().IndexOfAnyExcept((byte)0) < 0;
            // Older TIFF exports represented nonzero fill with explicit masks and left zero pixels uncovered.
            // ZarrNET currently reads an absent chunk as zero even when its declared fill is nonzero.
            // Materialize every chunk for those layers so the restored pixels match their fill metadata.
            var work = zero ? (IEnumerable<(int T, int Z, int C, int Y, int X)>)tiles.Keys : AllTiles();
            var buffer = new byte[ChunkSize * ChunkSize * fill.Length];
            decimal estimatedBytes = 0;
            int chunkBytes = Math.Min(ChunkSize, size.Width) * Math.Min(ChunkSize, size.Height) * fill.Length;
            foreach (var key in work)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int left = key.X * ChunkSize, top = key.Y * ChunkSize;
                int width = Math.Min(ChunkSize, size.Width - left), height = Math.Min(ChunkSize, size.Height - top);
                int length = width * height * fill.Length;
                if (unmaskedPixelsUseFill && !zero)
                    for (int offset = 0; offset < length; offset += fill.Length)
                        fill.CopyTo(buffer, offset);
                else
                    buffer.AsSpan(0, length).Clear();
                if (tiles.TryGetValue(key, out var active))
                    foreach (var area in active)
                    for (int y = Math.Max(0, area.Top - top); y < Math.Min(height, area.Bottom - top); y++)
                    for (int x = Math.Max(0, area.Left - left); x < Math.Min(width, area.Right - left); x++)
                        if (area.Label.Mask.Contains(px.Origin + ((left + x) * factor + 0.5) * px.Scale,
                            py.Origin + ((top + y) * factor + 0.5) * py.Scale))
                        {
                            int pixel = axes.X > axes.Y ? y * width + x : x * height + y;
                            area.Label.Value.CopyTo(buffer, pixel * fill.Length);
                        }
                if (zero && MatchesFill(buffer.AsSpan(0, length), fill))
                    continue;
                if (array == null)
                {
                    estimatedBytes += chunkBytes;
                    continue;
                }
                var start = new long[rank];
                var end = Enumerable.Repeat(1L, start.Length).ToArray();
                start[axes.X] = left;
                end[axes.X] = left + width;
                start[axes.Y] = top;
                end[axes.Y] = top + height;
                SetIndex(axes.C, key.C);
                SetIndex(axes.Z, key.Z);
                SetIndex(axes.T, key.T);
                await array.WriteRegionAsync(start, end, buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);

                void SetIndex(int axis, int index)
                {
                    if (axis < 0)
                        return;
                    start[axis] = index;
                    end[axis] = index + 1;
                }
            }
            return estimatedBytes;

            int Lower(double position, (double Scale, double Origin) axis, int length) =>
                (int)Math.Clamp(Math.Floor(((position - axis.Origin) / axis.Scale - 0.5) / factor), 0, length);
            int Upper(double position, (double Scale, double Origin) axis, int length) =>
                (int)Math.Clamp(Math.Ceiling(((position - axis.Origin) / axis.Scale - 0.5) / factor) + 1, 0, length);

            IEnumerable<(int T, int Z, int C, int Y, int X)> AllTiles()
            {
                for (int t = 0; t < size.Times; t++)
                for (int z = 0; z < size.Slices; z++)
                for (int c = 0; c < size.Channels; c++)
                for (int y = 0; y < DivideUp(size.Height, ChunkSize); y++)
                for (int x = 0; x < DivideUp(size.Width, ChunkSize); x++)
                    yield return (t, z, c, y, x);
            }
        }

        internal static (int Start, int Count) PlaneRange(int? index, int size, bool reverse) => index is int plane && size > 1
            ? (reverse ? size - 1 - plane : plane, 1) : (0, size);

        private static (int Start, int Count) Channels(CameraTiffMask mask, int channels, int sizeC, int samples)
        {
            if (channels != 1 && channels != sizeC && channels != sizeC / samples)
                throw new InvalidDataException("A restored Zarr layer has incompatible channel dimensions.");
            if (mask.Channel >= sizeC / samples)
                throw new InvalidDataException($"Mask '{mask.Name}' refers to a channel outside the image.");
            if (mask.Channel is not int logical || channels == 1)
                return (0, channels);
            int samplesInLayer = channels == sizeC ? samples : 1;
            if (mask.Label!.Channel is int sourceChannel && sourceChannel >= 0 && sourceChannel < channels)
                return (logical * samplesInLayer + sourceChannel % samplesInLayer, 1);
            return (logical * samplesInLayer, samplesInLayer);
        }

        private static JsonObject RestoreDisplay(IEnumerable<RestoredLayer> images)
        {
            var display = (JsonObject?)images.Select(image => image.Definition.Display).FirstOrDefault(value => value != null)?.DeepClone()
                ?? new JsonObject();
            var colors = display["colors"] as JsonArray ?? new JsonArray();
            var properties = display["properties"] as JsonArray ?? new JsonArray();
            foreach (var image in images)
            foreach (var group in image.Masks.GroupBy(mask => mask.Label!.Value))
            {
                decimal value = group.Key;
                var color = FindEntry(colors, value);
                var masks = group.ToArray();
                var originalColor = color?["rgba"]?.AsArray().Select(value => (int)value!).ToArray();
                int[] newColor = originalColor == null ? masks[0].Color
                    : masks.Select(mask => mask.Color).FirstOrDefault(color => !color.SequenceEqual(originalColor)) ?? originalColor;
                if (color == null)
                    colors.Add(color = new JsonObject { ["label-value"] = value });
                color["rgba"] = JsonSerializer.SerializeToNode(newColor);

                var entry = FindEntry(properties, value);
                if (entry == null && masks[0].Label!.Properties is { } sourceProperties)
                    properties.Add(entry = (JsonObject)sourceProperties.DeepClone());
                string originalName = (string?)entry?["name"] ?? (string?)image.Definition.Metadata["name"] ?? image.Definition.Layer;
                if (masks.FirstOrDefault(mask => mask.Name != originalName) is { } renamed)
                {
                    if (entry == null)
                        properties.Add(entry = new JsonObject { ["label-value"] = value });
                    entry["name"] = renamed.Name;
                }
            }
            if (colors.Parent == null && colors.Count > 0)
                display["colors"] = colors;
            if (properties.Parent == null && properties.Count > 0)
                display["properties"] = properties;
            return display;

            static JsonObject? FindEntry(JsonArray entries, decimal value) => entries.OfType<JsonObject>().FirstOrDefault(entry =>
                entry["label-value"] is { } id && ParseInteger(id.ToJsonString()) == value);
        }

        private static void AddChannelTransform(JsonObject metadata, int axis)
        {
            if (metadata["coordinateTransformations"] is JsonArray transforms)
                foreach (var transform in transforms)
                {
                    if (transform?["scale"] is JsonArray scale)
                        scale.Insert(axis, 1d);
                    if (transform?["translation"] is JsonArray translation)
                        translation.Insert(axis, 0d);
                }
        }

        private static bool MatchesFill(ReadOnlySpan<byte> tile, ReadOnlySpan<byte> fill)
        {
            if (fill.IndexOfAnyExcept((byte)0) < 0)
                return tile.IndexOfAnyExcept((byte)0) < 0;
            for (int offset = 0; offset < tile.Length; offset += fill.Length)
                if (!tile.Slice(offset, fill.Length).SequenceEqual(fill))
                    return false;
            return true;
        }

        private static Dictionary<string, string> ReadMap(XElement annotation)
        {
            var ome = annotation.Name.Namespace;
            return annotation.Element(ome + "Value")!.Elements(ome + "M")
                .ToDictionary(item => (string)item.Attribute("K")!, item => item.Value, StringComparer.Ordinal);
        }

        private static decimal ParseInteger(string value) => decimal.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

        private static byte[] Encode(decimal value, string dataType) => dataType switch
        {
            "uint8" => [(byte)value], "int8" => [unchecked((byte)(sbyte)value)],
            "uint16" => BitConverter.GetBytes((ushort)value), "int16" => BitConverter.GetBytes((short)value),
            "uint32" => BitConverter.GetBytes((uint)value), "int32" => BitConverter.GetBytes((int)value),
            "uint64" => BitConverter.GetBytes((ulong)value), "int64" => BitConverter.GetBytes((long)value),
            _ => throw new InvalidDataException($"Unsupported label data type '{dataType}'.")
        };

        private static long DivideUp(long value, int factor) => value / factor + (value % factor == 0 ? 0 : 1);

        private static IEnumerable<string> Parents(string path)
        {
            while (path.LastIndexOf('/') is int separator && separator >= 0)
            {
                path = path[..separator];
                yield return path;
            }
        }
    }
}
