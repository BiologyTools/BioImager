using System.Globalization;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;
using RectangleD = AForge.RectangleD;

namespace BioImager
{
    internal static class CameraReviewLabelOverlay
    {
        internal sealed record Layer(string Key, string Name);

        internal readonly record struct MaskTarget(string? Layer, decimal? Id, int Multiscale, string? RoiId, string? ShapeId)
        {
            internal static MaskTarget Tiff(string roiId, string shapeId) => new(null, null, 0, roiId, shapeId);
            internal static MaskTarget Zarr(string layer, decimal id, int multiscale) => new(layer, id, multiscale, null, null);
        }

        internal sealed record LabelHit(string Layer, decimal? Id, MaskTarget Target, int? Channel = null)
        {
            internal string Describe() => Id is decimal id ? $"{Layer} #{id.ToString(CultureInfo.InvariantCulture)}"
                : string.IsNullOrEmpty(Target.ShapeId) ? Layer : $"{Layer} ({Target.ShapeId})";
        }

        internal sealed class PixelLabels(Size size)
        {
            private readonly record struct Run(int Left, int Right, LabelHit Label);
            private readonly List<Run>?[] rows = new List<Run>?[size.Height];

            internal void Add(int x, int y, LabelHit label)
            {
                var runs = rows[y] ??= [];
                if (runs.Count > 0 && runs[^1].Right == x && ReferenceEquals(runs[^1].Label, label))
                    runs[^1] = runs[^1] with { Right = x + 1 };
                else
                    runs.Add(new Run(x, x + 1, label));
            }

            internal LabelHit[] At(Point pixel)
            {
                if ((uint)pixel.Y >= (uint)rows.Length || (uint)pixel.X >= (uint)size.Width || rows[pixel.Y] is not { } runs)
                    return [];
                // Later paints are above earlier ones. A layer/ID may have more than one overlapping mask.
                var seen = new HashSet<LabelHit>();
                var hits = new List<LabelHit>();
                for (int i = runs.Count - 1; i >= 0; i--)
                {
                    var run = runs[i];
                    if (pixel.X >= run.Left && pixel.X < run.Right && seen.Add(run.Label))
                        hits.Add(run.Label);
                }
                return hits.ToArray();
            }

            internal string? Describe(Point pixel)
            {
                var hits = At(pixel);
                return hits.Length == 0 ? null : string.Join(", ", hits.Select(hit => hit.Describe()).Distinct(StringComparer.Ordinal));
            }
        }

        private readonly record struct AxisGrid(double Scale, double Origin);
        private readonly record struct SampleRun(int Start, int End, long First, long Last);
        private const int DefaultLabelColor = unchecked((int)0xff00ffa0);

        internal static bool IsAvailable(CameraSeriesPreview source) => source switch
        {
            CameraZarrPreview => CameraZarrLabelReplay.HasLabels(source.SourcePath),
            CameraTiffPreview { EditableRois.Native: { } native } => native.Regions.Any(region =>
                region.Element(native.Ome + "Union")?.Element(native.Ome + "Mask") != null),
            _ => false
        };

        internal static async Task<Layer[]> ReadLayersAsync(CameraSeriesPreview source, CancellationToken cancellationToken)
        {
            if (source is CameraZarrPreview)
            {
                using var store = new LocalFileSystemStore(source.SourcePath);
                var root = await ZarrGroup.OpenRootAsync(store, cancellationToken).ConfigureAwait(false);
                var (_, names) = await CameraZarrLabelReplay.OpenCatalogueAsync(root, source.SourcePath, cancellationToken)
                    .ConfigureAwait(false);
                return names.Select(name => new Layer(LabelKey(name), name)).ToArray();
            }
            if (source is CameraTiffPreview { EditableRois.Native: { } native })
                return CameraTiffMask.EnumerateShapes(native, cancellationToken)
                    .Select(mask => new Layer(MaskKey(mask.Roi, mask.Label), CameraTiffMask.LayerName(mask.Roi, mask.Shape, mask.Label)))
                    .DistinctBy(layer => layer.Key, StringComparer.Ordinal).ToArray();
            return [];
        }

        private static string LabelKey(string name) => $"layer:{name}";

        private static string MaskKey(XElement roi, CameraZarrMaskLabel? label) =>
            label == null ? $"roi:{(string?)roi.Attribute("ID")}" : LabelKey(label.Layer);

        internal static bool IsLabelReadError(Exception error) => CameraPixelChecksum.IsReadError(error) ||
            error is JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException or IndexOutOfRangeException;

        internal static async Task<PixelLabels?> CompositeAsync(CameraSeriesPreview source, Bitmap frame, RectangleD region,
            int z, int c, int t, CancellationToken cancellationToken, IReadOnlySet<string>? hiddenLayers = null)
        {
            var pixels = new int[checked(frame.Width * frame.Height)];
            var labels = new PixelLabels(frame.Size);
            try
            {
                if (source is CameraZarrPreview zarr)
                    await ReadZarrAsync(zarr, region, frame.Size, pixels, labels, z, c, t, hiddenLayers, cancellationToken).ConfigureAwait(false);
                else if (source is CameraTiffPreview { EditableRois.Native: { } native })
                {
                    var masks = await CameraTiffMask.ReadAsync(native, cancellationToken, source.SizeZ, source.SizeT,
                        plane: (z, c, t), includeMask: (roi, label) => hiddenLayers?.Contains(MaskKey(roi, label)) != true)
                        .ConfigureAwait(false);
                    PaintMasks(masks, region, frame.Size, pixels, labels, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (pixels.AsSpan().ContainsAnyExcept(0))
                    Composite(frame, pixels, cancellationToken);
                return labels;
            }
            catch (Exception ex) when (IsLabelReadError(ex))
            {
                System.Diagnostics.Trace.WriteLine($"Could not display camera labels: {ex.Message}");
                return null;
            }
        }

        private static async Task ReadZarrAsync(CameraZarrPreview source, RectangleD region, Size size, int[] pixels,
            PixelLabels labels, int z, int c, int t, IReadOnlySet<string>? hiddenLayers, CancellationToken cancellationToken)
        {
            string path = source.SourcePath;
            using var store = new LocalFileSystemStore(path);
            var root = await ZarrGroup.OpenRootAsync(store, cancellationToken).ConfigureAwait(false);
            var (_, names) = await CameraZarrLabelReplay.OpenCatalogueAsync(root, path, cancellationToken).ConfigureAwait(false);
            double stepX = region.W / size.Width, stepY = region.H / size.Height;
            foreach (string name in names)
            {
                if (hiddenLayers?.Contains(LabelKey(name)) == true)
                    continue;
                string key = $"labels/{name}";
                CameraZarrLabelReplay.CheckLocalPath(path, key);
                var group = await root.OpenGroupAsync(key, cancellationToken).ConfigureAwait(false);
                var metadata = CameraZarrLabelReplay.NormalizeOme(CameraZarrLabelReplay.ReadAttributes(group.Metadata.RawAttributes),
                    "multiscales", "image-label");
                if (metadata["multiscales"] is not JsonArray { Count: > 0 } scales)
                    throw new InvalidDataException($"OME-Zarr label layer '{name}' has no image arrays.");
                var palette = CameraZarrLabelMasks.ValuesById(metadata["image-label"]?["colors"])
                    .Select(entry => (entry.Key, Color: CameraZarrLabelMasks.ReadColor(entry.Value)))
                    .Where(entry => entry.Color.HasValue).ToDictionary(entry => entry.Key, entry => entry.Color!.Value);
                for (int scale = 0; scale < scales.Count; scale++)
                {
                    var multiscale = scales[scale]?.AsObject() ?? throw new InvalidDataException("A label multiscale is missing.");
                    if (multiscale["datasets"] is not JsonArray { Count: > 0 } datasets)
                        throw new InvalidDataException($"OME-Zarr label layer '{name}' has no full-resolution array.");
                    var first = datasets[0]!.AsObject();
                    var basis = await OpenAsync(first).ConfigureAwait(false);
                    string[] axes = CameraZarrLabelReplay.ReadAxes(multiscale, basis.Metadata.Rank);
                    int x = Array.IndexOf(axes, "x"), y = Array.IndexOf(axes, "y");
                    if (x < 0 || y < 0 || axes.Distinct(StringComparer.Ordinal).Count() != axes.Length)
                        throw new InvalidDataException($"OME-Zarr label layer '{name}' has invalid axes.");

                    var selected = first;
                    var (px, py) = Grid(first);
                    foreach (var rawDataset in datasets.Skip(1))
                    {
                        var candidate = rawDataset!.AsObject();
                        var (nextX, nextY) = Grid(candidate);
                        if (nextX.Scale <= stepX * 1.01 && nextY.Scale <= stepY * 1.01 &&
                            nextX.Scale * nextY.Scale > px.Scale * py.Scale)
                        {
                            selected = candidate;
                            (px, py) = (nextX, nextY);
                        }
                    }
                    var array = selected == first ? basis : await OpenAsync(selected).ConfigureAwait(false);
                    if (!CameraZarrLabelReplay.IsLabelType(array) || array.Metadata.Rank != axes.Length)
                        throw new InvalidDataException($"OME-Zarr label layer '{name}' must use an integer array with the declared axes.");
                    await PaintArrayAsync(array, store, axes, source,
                        region, size, pixels, labels, name, scale, px, py, palette, (z, c, t),
                        CameraZarrLabelReplay.LocalPath(path, $"{key}/{CameraZarrLabelReplay.RelativeKey((string?)selected["path"])}"),
                        cancellationToken).ConfigureAwait(false);

                    (AxisGrid X, AxisGrid Y) Grid(JsonObject dataset)
                    {
                        var (scaleX, originX) = CameraZarrLabelMasks.ReadGrid(multiscale, dataset, x,
                            source.PixelSizeMicrometers.X, source.LabelOriginMicrometers.X);
                        var (scaleY, originY) = CameraZarrLabelMasks.ReadGrid(multiscale, dataset, y,
                            source.PixelSizeMicrometers.Y, source.LabelOriginMicrometers.Y);
                        return (new(scaleX, originX), new(scaleY, originY));
                    }
                }

                async Task<ZarrArray> OpenAsync(JsonObject dataset)
                {
                    string arrayKey = CameraZarrLabelReplay.RelativeKey((string?)dataset["path"]);
                    CameraZarrLabelReplay.CheckLocalPath(path, $"{key}/{arrayKey}");
                    return await group.OpenArrayAsync(arrayKey, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static async Task PaintArrayAsync(ZarrArray array, LocalFileSystemStore store, string[] axes,
            CameraZarrPreview source, RectangleD region, Size size, int[] output, PixelLabels labels, string layer, int multiscale,
            AxisGrid px, AxisGrid py, Dictionary<decimal, int> palette, (int Z, int C, int T) plane,
            string arrayPath, CancellationToken cancellationToken)
        {
            var metadata = array.Metadata;
            var shape = metadata.Shape;
            var chunks = metadata.Sharding?.InnerChunkShape ?? metadata.ChunkShape;
            int x = Array.IndexOf(axes, "x"), y = Array.IndexOf(axes, "y"), c = Array.IndexOf(axes, "c");
            int samples = source.SamplesPerChannel, channels = source.Channels.Count;
            var start = new long[axes.Length];
            for (int axis = 0; axis < axes.Length; axis++)
            {
                if (axis == x || axis == y || axis == c || shape[axis] == 1)
                    continue;
                start[axis] = axes[axis] switch
                {
                    "z" when shape[axis] == source.SizeZ => plane.Z,
                    "t" when shape[axis] == source.SizeT => plane.T,
                    _ => throw new InvalidDataException("The label dimensions do not match the camera series.")
                };
            }
            int bandCount = 1, firstBand = 0;
            if (c >= 0 && shape[c] != 1)
            {
                if (shape[c] == (long)channels * samples)
                    (firstBand, bandCount) = (plane.C * samples, samples);
                else if (shape[c] == channels)
                    firstBand = plane.C;
                else
                    throw new InvalidDataException("The label channels do not match the camera series.");
            }
            var end = start.Select(value => value + 1).ToArray();
            var (xs, columns) = Sampling(px, region.X, region.W, size.Width, shape[x], chunks[x]);
            var (ys, rows) = Sampling(py, region.Y, region.H, size.Height, shape[y], chunks[y]);
            int itemSize = metadata.DataType.ElementSize;
            bool signed = metadata.DataType.IsSigned;
            decimal fill = CameraZarrLabelReplay.ReadFillValue(arrayPath) is { ValueKind: JsonValueKind.Number } value
                ? value.GetDecimal() : 0;
            bool invisibleFill = (Color(fill) & 255) == 0;
            var bands = new byte[]?[bandCount];
            var hits = new Dictionary<(decimal Id, int? Channel), LabelHit>();
            foreach (var row in rows)
            foreach (var column in columns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                start[x] = column.First;
                end[x] = column.Last + 1;
                start[y] = row.First;
                end[y] = row.Last + 1;
                int width = checked((int)(end[x] - start[x])), height = checked((int)(end[y] - start[y]));
                for (int band = 0; band < bandCount; band++)
                {
                    if (c >= 0)
                    {
                        start[c] = firstBand + band;
                        end[c] = start[c] + 1;
                    }
                    bands[band] = invisibleFill && metadata.ZarrVersion == 3 && !await HasChunkAsync().ConfigureAwait(false)
                        ? null : await array.ReadRegionAsync(start, end, ct: cancellationToken).ConfigureAwait(false);
                }
                if (bands.All(data => data == null))
                    continue;
                for (int b = row.Start; b < row.End; b++)
                {
                    int v = (int)(ys[b] - row.First);
                    for (int a = column.Start; a < column.End; a++)
                    {
                        int u = (int)(xs[a] - column.First);
                        int offset = (x > y ? v * width + u : u * height + v) * itemSize;
                        for (int band = 0; band < bands.Length; band++)
                        {
                            if (bands[band] is not { } data)
                                continue;
                            ulong bits = CameraZarrLabelMasks.ReadBits(data.AsSpan(offset, itemSize), signed);
                            decimal id = signed ? unchecked((long)bits) : bits;
                            int rgba = Color(id);
                            if ((rgba & 255) == 0)
                                continue;
                            // Packed RGB samples can carry the same mask. Paint this layer once per displayed pixel.
                            int index = b * size.Width + a;
                            output[index] = Blend(output[index], rgba);
                            int? channel = c >= 0 && shape[c] > 1 ? firstBand + band : null;
                            if (!hits.TryGetValue((id, channel), out var hit))
                                hits.Add((id, channel), hit = new LabelHit(layer, id, MaskTarget.Zarr(layer, id, multiscale), channel));
                            labels.Add(a, b, hit);
                            break;
                        }
                    }
                }
            }

            int Color(decimal id) => palette.GetValueOrDefault(id, id == 0 ? 0 : DefaultLabelColor);

            async Task<bool> HasChunkAsync()
            {
                // This window intersects one logical chunk. Its key also identifies the containing shard, if any.
                await foreach (var chunk in array.EnumerateChunksAsync(start, end, cancellationToken).ConfigureAwait(false))
                    return await store.ExistsAsync(chunk.Key, cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        private static (long[] Samples, List<SampleRun> Runs) Sampling(AxisGrid grid, double origin, double extent, int count,
            long length, int chunk)
        {
            var samples = new long[count];
            var runs = new List<SampleRun>();
            double step = extent / count;
            for (int i = 0; i < count; i++)
            {
                double index = (origin + (i + 0.5) * step - grid.Origin) / grid.Scale;
                samples[i] = index >= 0 && index < length ? (long)index : -1;
                if (samples[i] < 0)
                    continue;
                if (runs.Count > 0 && runs[^1].End == i && runs[^1].Last / chunk == samples[i] / chunk)
                    runs[^1] = runs[^1] with { End = i + 1, Last = samples[i] };
                else
                    runs.Add(new SampleRun(i, i + 1, samples[i], samples[i]));
            }
            return (samples, runs);
        }

        private static void PaintMasks(IEnumerable<CameraTiffMask> masks, RectangleD region, Size size, int[] pixels,
            PixelLabels labels, CancellationToken cancellationToken)
        {
            double dx = region.W / size.Width, dy = region.H / size.Height;
            foreach (var mask in masks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (mask.Color[3] == 0)
                    continue;
                var bounds = mask.Bounds;
                int left = (int)Math.Clamp(Math.Floor((bounds.Left - region.X) / dx), 0, size.Width);
                int right = (int)Math.Clamp(Math.Ceiling((bounds.Right - region.X) / dx), 0, size.Width);
                int top = (int)Math.Clamp(Math.Floor((bounds.Top - region.Y) / dy), 0, size.Height);
                int bottom = (int)Math.Clamp(Math.Ceiling((bounds.Bottom - region.Y) / dy), 0, size.Height);
                int rgba = (mask.Color[0] << 24) | (mask.Color[1] << 16) | (mask.Color[2] << 8) | mask.Color[3];
                var hit = new LabelHit(mask.Layer, mask.Label?.Value, MaskTarget.Tiff(mask.RoiId, mask.ShapeId));
                for (int y = top; y < bottom; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int x = left; x < right; x++)
                        if (mask.Contains(region.X + (x + 0.5) * dx, region.Y + (y + 0.5) * dy))
                        {
                            int index = y * size.Width + x;
                            pixels[index] = Blend(pixels[index], rgba);
                            labels.Add(x, y, hit);
                        }
                }
            }
        }

        private static int Blend(int previous, int rgba)
        {
            int alpha = rgba & 255, inverse = 255 - alpha;
            int a = alpha + ((previous >>> 24) * inverse + 127) / 255;
            int r = Component(16), g = Component(8), b = Component(0);
            return (a << 24) | (r << 16) | (g << 8) | b;

            int Component(int shift) => (((rgba >>> (shift + 8)) & 255) * alpha + ((previous >>> shift) & 255) * inverse + 127) / 255;
        }

        private static void Composite(Bitmap frame, int[] pixels, CancellationToken cancellationToken)
        {
            using var overlay = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppPArgb);
            var data = overlay.LockBits(new Rectangle(Point.Empty, frame.Size), ImageLockMode.WriteOnly, overlay.PixelFormat);
            try
            {
                for (int row = 0; row < overlay.Height; row++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Marshal.Copy(pixels, row * data.Width, IntPtr.Add(data.Scan0, row * data.Stride), data.Width);
                }
            }
            finally
            {
                overlay.UnlockBits(data);
            }
            using var canvas = System.Drawing.Graphics.FromImage(frame);
            canvas.DrawImageUnscaled(overlay, 0, 0);
        }
    }
}
