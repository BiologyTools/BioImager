using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ICSharpCode.SharpZipLib.BZip2;
using ZarrNET.Core;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;

namespace BioImager
{
    internal static class CameraZarrLabels
    {
        private static readonly string[] AxisNames = ["t", "c", "z", "y", "x"];
        private const int ChunkSize = CameraZarr.ChunkSize;

        internal static Task WriteAsync(string path, IReadOnlyList<CameraTiffMask> masks, IReadOnlyList<CameraZarrLabelLayer> descriptions,
            BioImageDescriptor image, AForge.Point3D origin, int samples,
            IReadOnlyList<ResolutionLevelDescriptor> levels, object axes, object datasets, CameraWriteProgress progress,
            CancellationToken cancellationToken, CameraReviewLabels? reviewLabels) =>
            WriteOrMeasureAsync(path, masks, descriptions, image, origin, samples, levels, axes, datasets, progress, cancellationToken, reviewLabels);

        internal static Task<decimal> EstimateOutputBytesAsync(IReadOnlyList<CameraTiffMask> masks,
            IReadOnlyList<CameraZarrLabelLayer> descriptions, BioImageDescriptor image, AForge.Point3D origin, int samples,
            IReadOnlyList<ResolutionLevelDescriptor> levels, object axes, object datasets, CancellationToken cancellationToken,
            CameraReviewLabels? reviewLabels) =>
            WriteOrMeasureAsync(null, masks, descriptions, image, origin, samples, levels, axes, datasets, null, cancellationToken, reviewLabels);

        private static async Task<decimal> WriteOrMeasureAsync(string? path, IReadOnlyList<CameraTiffMask> masks,
            IReadOnlyList<CameraZarrLabelLayer> descriptions, BioImageDescriptor image, AForge.Point3D origin, int samples,
            IReadOnlyList<ResolutionLevelDescriptor> levels, object axes, object datasets, CameraWriteProgress? progress,
            CancellationToken cancellationToken, CameraReviewLabels? reviewLabels)
        {
            using var store = path == null ? null : new LocalFileSystemStore(path);
            decimal estimatedBytes = 0;
            int sizeC = image.SizeC;
            var restored = CameraTiffLabelReplay.Prepare(masks, descriptions, image, axes, datasets);
            var standalone = masks.Where(mask => mask.Label == null).ToArray();
            var names = new List<string>();
            int nextMask = 1;
            foreach (var mask in standalone)
            {
                string name;
                do { name = "mask-" + (nextMask++).ToString(CultureInfo.InvariantCulture); }
                while (restored.Any(group => group.Key.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    group.Key.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)));
                names.Add(name);
            }
            await WriteGroupAsync("labels", new { version = "0.5", labels = restored.Select(group => group.Key).Concat(names) })
                .ConfigureAwait(false);
            var root = store == null ? null : await ZarrGroup.OpenRootAsync(store, cancellationToken).ConfigureAwait(false);
            progress?.Begin("Writing mask label layers", restored.Count + standalone.Length);
            estimatedBytes += await CameraTiffLabelReplay.WriteOrMeasureAsync(store, root, restored, image, origin, samples, levels, axes, datasets,
                progress, cancellationToken, reviewLabels)
                .ConfigureAwait(false);
            var tile = new byte[ChunkSize * ChunkSize];
            for (int i = 0; i < standalone.Length; i++)
            {
                var mask = standalone[i];
                int sizeZ = mask.Z.HasValue ? image.SizeZ : 1;
                int sizeT = mask.T.HasValue ? image.SizeT : 1;
                string pathInStore = $"labels/{names[i]}";
                var display = new Dictionary<string, object>
                {
                    ["version"] = "0.5",
                    ["multiscales"] = new[] { new { name = mask.Name, axes, datasets, type = "nearest" } },
                    ["image-label"] = new
                    {
                        version = "0.5",
                        source = new { image = "../../" },
                        colors = new[] { new Dictionary<string, object> { ["label-value"] = 1, ["rgba"] = mask.Color } },
                        properties = new[] { new Dictionary<string, object>
                        {
                            ["label-value"] = 1, ["name"] = mask.Name, ["roi-id"] = mask.RoiId, ["shape-id"] = mask.ShapeId
                        } }
                    }
                };
                await WriteGroupAsync(pathInStore, display).ConfigureAwait(false);
                var group = root == null ? null : await root.OpenGroupAsync(pathInStore, cancellationToken).ConfigureAwait(false);
                for (int iLevel = 0; iLevel < levels.Count; iLevel++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var level = levels[iLevel];
                    string name = iLevel.ToString(CultureInfo.InvariantCulture);
                    await WriteJsonAsync($"{pathInStore}/{name}/zarr.json", new
                    {
                        zarr_format = 3,
                        node_type = "array",
                        shape = new[] { sizeT, sizeC, sizeZ, level.SizeY, level.SizeX },
                        data_type = "uint8",
                        chunk_grid = new { name = "regular", configuration = new
                        {
                            chunk_shape = new[] { 1, 1, 1, Math.Min(ChunkSize, level.SizeY), Math.Min(ChunkSize, level.SizeX) }
                        } },
                        chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
                        fill_value = 0,
                        dimension_names = AxisNames,
                        codecs = new[] { new { name = "bytes", configuration = new { endian = "little" } } }
                    }).ConfigureAwait(false);
                    var array = group == null ? null : await group.OpenArrayAsync(name, cancellationToken).ConfigureAwait(false);
                    estimatedBytes += await WriteLevelAsync(array, mask, tile, (sizeT, sizeC, sizeZ), samples, level, reviewLabels?.ReverseZ == true,
                        cancellationToken).ConfigureAwait(false);
                }
                progress?.Advance(1);
            }
            return estimatedBytes;

            Task WriteGroupAsync(string key, object ome) =>
                WriteJsonAsync($"{key}/zarr.json", new { zarr_format = 3, node_type = "group", attributes = new { ome } });

            Task WriteJsonAsync(string key, object value)
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(value);
                if (store != null)
                    return store.WriteAsync(key, json, cancellationToken);
                estimatedBytes += json.LongLength;
                return Task.CompletedTask;
            }
        }

        private static async Task<decimal> WriteLevelAsync(ZarrArray? array, CameraTiffMask mask, byte[] tile, (int T, int C, int Z) shape,
            int samples, ResolutionLevelDescriptor level, bool reverseZ, CancellationToken cancellationToken)
        {
            var bounds = mask.Bounds;
            double factor = level.Downsample;
            int left = Lower(bounds.Left, level.SizeX), right = Upper(bounds.Right, level.SizeX);
            int top = Lower(bounds.Top, level.SizeY), bottom = Upper(bounds.Bottom, level.SizeY);
            int firstC = mask.Channel.GetValueOrDefault() * samples;
            int endC = mask.Channel.HasValue ? firstC + samples : shape.C;
            if (endC > shape.C)
                throw new InvalidDataException($"Mask '{mask.Name}' refers to a channel outside the image.");
            var (firstZ, slices) = CameraTiffLabelReplay.PlaneRange(mask.Z, shape.Z, reverseZ);
            var (firstT, timepoints) = CameraTiffLabelReplay.PlaneRange(mask.T, shape.T, reverse: false);
            decimal estimatedBytes = 0;
            int chunkPixels = Math.Min(ChunkSize, level.SizeX) * Math.Min(ChunkSize, level.SizeY);
            for (int y = top; y < bottom;)
            {
                int height = Math.Min(ChunkSize - y % ChunkSize, bottom - y);
                for (int x = left; x < right;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int width = Math.Min(ChunkSize - x % ChunkSize, right - x);
                    if (mask.Render(tile, x, y, width, height, factor))
                    {
                        if (array == null)
                            estimatedBytes += (decimal)chunkPixels * (endC - firstC) * slices * timepoints;
                        else
                            for (int t = firstT; t < firstT + timepoints; t++)
                            for (int z = firstZ; z < firstZ + slices; z++)
                            for (int c = firstC; c < endC; c++)
                                await array.WriteRegionAsync([t, c, z, y, x], [t + 1, c + 1, z + 1, y + height, x + width],
                                    tile.AsMemory(0, width * height), cancellationToken).ConfigureAwait(false);
                    }
                    x += width;
                }
                y += height;
            }
            return estimatedBytes;

            int Lower(double position, int size) =>
                (int)Math.Clamp(Math.Floor((position - 0.5) / factor), 0, size);

            int Upper(double position, int size) =>
                (int)Math.Clamp(Math.Ceiling((position - 0.5) / factor) + 1, 0, size);
        }
    }

    internal sealed class CameraTiffMask
    {
        private readonly byte[] data;
        private readonly bool packed;
        private readonly int width, height;
        private readonly double x, y, a, b, c, d, tx, ty, determinant;

        internal string RoiId { get; }
        internal string ShapeId { get; }
        internal string Name { get; }
        internal string Layer { get; }
        internal int? Channel { get; }
        internal int? Z { get; }
        internal int? T { get; }
        internal CameraZarrMaskLabel? Label { get; }
        internal int[] Color { get; }
        internal (double Left, double Top, double Right, double Bottom) Bounds { get; }

        private CameraTiffMask(XElement roi, XElement shape, byte[] data, int width, int height, CameraZarrMaskLabel? label,
            int sizeZ, int sizeT)
        {
            RoiId = (string?)roi.Attribute("ID") ?? "";
            ShapeId = (string?)shape.Attribute("ID") ?? "";
            Name = (string?)shape.Attribute("Text") ?? (string?)roi.Attribute("Name") ?? ShapeId;
            Layer = LayerName(roi, shape, label);
            Channel = (int?)shape.Attribute("TheC");
            Z = (int?)shape.Attribute("TheZ");
            T = (int?)shape.Attribute("TheT");
            Label = label;
            if (Channel < 0 || Z < 0 || Z >= sizeZ || T < 0 || T >= sizeT)
                throw new InvalidDataException($"Mask '{Name}' refers to a plane outside this image.");
            int? color = (int?)shape.Attribute("FillColor"), stroke = (int?)shape.Attribute("StrokeColor");
            const int fallback = unchecked((int)0xff00ffa0);
            int rgba = label != null ? color ?? stroke ?? fallback
                : (color.GetValueOrDefault() & 255) != 0 ? color!.Value
                : (stroke.GetValueOrDefault() & 255) != 0 ? stroke!.Value : fallback;
            Color = [(rgba >> 24) & 255, (rgba >> 16) & 255, (rgba >> 8) & 255, rgba & 255];
            this.width = width;
            this.height = height;
            this.data = data;
            // Legacy BioLib masks could contain one byte per pixel instead of one bit.
            packed = (long)width * height != data.LongLength;
            x = (double?)shape.Attribute("X") ?? double.NaN;
            y = (double?)shape.Attribute("Y") ?? double.NaN;
            var transform = shape.Element(shape.Name.Namespace + "Transform");
            a = (double?)transform?.Attribute("A00") ?? 1;
            b = (double?)transform?.Attribute("A01") ?? 0;
            c = (double?)transform?.Attribute("A10") ?? 0;
            d = (double?)transform?.Attribute("A11") ?? 1;
            tx = (double?)transform?.Attribute("A02") ?? 0;
            ty = (double?)transform?.Attribute("A12") ?? 0;
            determinant = a * d - b * c;
            var corners = new[] { Map(x, y), Map(x + width, y), Map(x, y + height), Map(x + width, y + height) };
            if (!double.IsFinite(determinant) || determinant == 0 ||
                corners.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                throw new InvalidDataException($"Mask '{Name}' has an invalid pixel transform.");
            Bounds = (corners.Min(point => point.X), corners.Min(point => point.Y),
                corners.Max(point => point.X), corners.Max(point => point.Y));

            (double X, double Y) Map(double px, double py) => (a * px + b * py + tx, c * px + d * py + ty);
        }

        internal static string LayerName(XElement roi, XElement shape, CameraZarrMaskLabel? label) => label?.Layer ??
            (string?)roi.Attribute("Name") ?? (string?)shape.Attribute("Text") ?? (string?)roi.Attribute("ID") ?? "Masks";

        internal static IEnumerable<(XElement Roi, XElement Shape, CameraZarrMaskLabel? Label)> EnumerateShapes(
            CameraNativeMosaicRois native, CancellationToken cancellationToken, (int Z, int C, int T)? plane = null)
        {
            var notes = native.Annotations.Where(annotation => (string?)annotation.Attribute("Namespace") == CameraZarrLabelMasks.AnnotationNamespace)
                .ToDictionary(annotation => CameraNativeMosaicRois.Id(annotation)!, CameraTiffLabelReplay.ReadLabel, StringComparer.Ordinal);
            foreach (var roi in native.Regions)
            foreach (var shape in roi.Element(native.Ome + "Union")?.Elements(native.Ome + "Mask") ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (plane is { } selected && (!Matches("TheZ", selected.Z) || !Matches("TheC", selected.C) || !Matches("TheT", selected.T)))
                    continue;
                var label = shape.Elements(native.Ome + "AnnotationRef").Select(CameraNativeMosaicRois.Id)
                    .Where(id => id != null && notes.ContainsKey(id)).Select(id => notes[id!]).FirstOrDefault();
                yield return (roi, shape, label);

                bool Matches(string attribute, int index) => (int?)shape.Attribute(attribute) is not int position || position == index;
            }
        }

        internal static async Task<List<CameraTiffMask>> ReadAsync(CameraNativeMosaicRois native, CancellationToken cancellationToken,
            int sizeZ = 1, int sizeT = 1, (int Z, int C, int T)? plane = null,
            Func<XElement, CameraZarrMaskLabel?, bool>? includeMask = null)
        {
            var masks = new List<CameraTiffMask>();
            foreach (var (roi, shape, label) in EnumerateShapes(native, cancellationToken, plane))
            {
                if (includeMask?.Invoke(roi, label) == false)
                    continue;
                double w = (double?)shape.Attribute("Width") ?? double.NaN;
                double h = (double?)shape.Attribute("Height") ?? double.NaN;
                if (w is < 1 or > int.MaxValue || h is < 1 or > int.MaxValue || w != Math.Truncate(w) || h != Math.Truncate(h))
                    throw new InvalidDataException("A TIFF mask has invalid raster dimensions.");

                int width = (int)w, height = (int)h;
                long pixels = (long)width * height;
                long packedBytes = (pixels + 7) / 8;
                if (packedBytes > Array.MaxLength)
                    throw new InvalidDataException("A TIFF mask is too large to load.");
                var binary = shape.Element(native.Ome + "BinData")
                    ?? throw new InvalidDataException("A TIFF mask has no bitmap.");
                byte[] bitmap = Convert.FromBase64String(binary.Value);
                string compression = (string?)binary.Attribute("Compression") ?? "none";
                if (compression != "none")
                {
                    using var input = new MemoryStream(bitmap, writable: false);
                    using Stream decoder = compression switch
                    {
                        "zlib" => new ZLibStream(input, CompressionMode.Decompress),
                        "bzip2" => new BZip2InputStream(input),
                        _ => throw new InvalidDataException($"Unsupported TIFF mask compression '{compression}'.")
                    };
                    bitmap = new byte[(int)packedBytes];
                    await decoder.ReadExactlyAsync(bitmap, cancellationToken).ConfigureAwait(false);
                    if (decoder.ReadByte() != -1)
                        throw new InvalidDataException("A compressed TIFF mask exceeds its declared raster dimensions.");
                }
                if (bitmap.LongLength != packedBytes && bitmap.LongLength != pixels)
                    throw new InvalidDataException("A TIFF mask bitmap does not match its raster dimensions.");
                masks.Add(new CameraTiffMask(roi, shape, bitmap, width, height, label, sizeZ, sizeT));
            }
            return masks;
        }

        internal bool Render(byte[] tile, int left, int top, int columns, int rows, double factor)
        {
            bool foreground = false;
            int offset = 0;
            for (int row = 0; row < rows; row++)
            {
                double py = (top + row) * factor + 0.5;
                for (int column = 0; column < columns; column++)
                {
                    // Each reduced pixel samples the same full-resolution pixel as the camera pyramid.
                    double px = (left + column) * factor + 0.5;
                    bool set = Contains(px, py);
                    tile[offset++] = set ? (byte)1 : (byte)0;
                    foreground |= set;
                }
            }
            return foreground;
        }

        internal bool Contains(double px, double py)
        {
            double dx = px - tx, dy = py - ty;
            double sx = (d * dx - b * dy) / determinant - x;
            double sy = (a * dy - c * dx) / determinant - y;
            return sx >= 0 && sx < width && sy >= 0 && sy < height && IsForeground((long)(int)sy * width + (int)sx);
        }

        private bool IsForeground(long index) => packed
            ? (data[index >> 3] & (0x80 >> (int)(index & 7))) != 0 : data[index] != 0;
    }
}
