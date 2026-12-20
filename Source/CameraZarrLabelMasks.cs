using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;

namespace BioImager
{
    internal static class CameraZarrLabelMasks
    {
        internal const string AnnotationNamespace = "https://biologytools.org/metadata/camera/zarr-label/1";
        internal const string LayerNamespace = "https://biologytools.org/metadata/camera/zarr-label-layer/1";

        internal readonly record struct ImageGrid(double PixelX, double PixelY, AForge.Point3D Origin,
            int LogicalChannels, int Samples, int SizeZ = 1, int SizeT = 1);

        internal static async Task<(IReadOnlyList<XElement> Regions, IReadOnlyList<XElement> Annotations)> ReadAsync(
            string source, XNamespace ome, ImageGrid image, bool reverseZ, CancellationToken cancellationToken,
            bool fromSnapshot = false, CameraExportTimeRange? timeRange = null)
        {
            using var store = new LocalFileSystemStore(source);
            var root = await ZarrGroup.OpenRootAsync(store, cancellationToken).ConfigureAwait(false);
            var (_, names) = await CameraZarrLabelReplay.OpenCatalogueAsync(root, source, cancellationToken).ConfigureAwait(false);
            var regions = new List<XElement>();
            var annotations = new List<XElement>();
            int nextShape = 0;
            foreach (string layer in names)
            {
                string key = $"labels/{layer}";
                CameraZarrLabelReplay.CheckLocalPath(source, key);
                var group = await root.OpenGroupAsync(key, cancellationToken).ConfigureAwait(false);
                var attributes = CameraZarrLabelReplay.ReadAttributes(group.Metadata.RawAttributes);
                var metadata = CameraZarrLabelReplay.NormalizeOme(attributes, "multiscales", "image-label");
                if (metadata["multiscales"] is not JsonArray { Count: > 0 } scales)
                    throw new InvalidDataException($"OME-Zarr label layer '{layer}' has no image arrays.");
                var display = metadata["image-label"] as JsonObject;
                if (fromSnapshot && display != null)
                    CameraZarrLabelReplay.NormalizeDisplayLink(display, key);
                var colors = ValuesById(display?["colors"]);
                var properties = ValuesById(display?["properties"]);
                var layerAttributes = (JsonObject)attributes.DeepClone();
                var otherOme = layerAttributes["ome"]!.AsObject();
                otherOme.Remove("multiscales");
                otherOme.Remove("image-label");
                otherOme.Remove("version");

                for (int i = 0; i < scales.Count; i++)
                {
                    if (scales[i] is not JsonObject scale || scale["datasets"] is not JsonArray { Count: > 0 } datasets)
                        throw new InvalidDataException($"OME-Zarr label layer '{layer}' has no full-resolution array.");
                    var dataset = datasets[0]!.AsObject();
                    string arrayKey = CameraZarrLabelReplay.RelativeKey((string?)dataset["path"]);
                    string stored = $"{key}/{arrayKey}";
                    CameraZarrLabelReplay.CheckLocalPath(source, stored);
                    var array = await group.OpenArrayAsync(arrayKey, cancellationToken).ConfigureAwait(false);
                    var axes = CameraZarrLabelReplay.ReadAxes(scale, array.Metadata.Rank);
                    int x = Array.IndexOf(axes, "x"), y = Array.IndexOf(axes, "y"), c = Array.IndexOf(axes, "c");
                    int z = Array.IndexOf(axes, "z"), t = Array.IndexOf(axes, "t");
                    long[] shape = array.Metadata.Shape;
                    if (!CameraZarrLabelReplay.IsLabelType(array) || x < 0 || y < 0 ||
                        axes.Distinct(StringComparer.Ordinal).Count() != axes.Length ||
                        (z >= 0 && shape[z] != 1 && shape[z] != image.SizeZ) ||
                        (t >= 0 && shape[t] != 1 && shape[t] != (timeRange?.SourceCount ?? image.SizeT)) ||
                        Enumerable.Range(0, axes.Length).Any(axis => axis != x && axis != y && axis != c &&
                            axis != z && axis != t && shape[axis] != 1))
                        throw new InvalidDataException($"OME-Zarr label layer '{layer}' does not match the image axes.");

                    long channels = c < 0 ? 1 : shape[c];
                    int packedChannels = checked(image.LogicalChannels * image.Samples);
                    if (channels != 1 && channels != image.LogicalChannels && channels != packedChannels)
                        throw new InvalidDataException($"OME-Zarr label layer '{layer}' does not match the image channels.");
                    int samples = channels == packedChannels ? image.Samples : 1;
                    var px = ReadGrid(scale, dataset, x, image.PixelX, image.Origin.X);
                    var py = ReadGrid(scale, dataset, y, image.PixelY, image.Origin.Y);
                    var baseMetadata = (JsonObject)scale.DeepClone();
                    var baseDataset = (JsonObject)dataset.DeepClone();
                    if (fromSnapshot)
                    {
                        baseMetadata.Remove("version");
                        baseDataset["path"] = scales.Count == 1 ? "0" : $"scale-{i}/0";
                        if (!CameraZarrLabelReplay.HasScale(baseDataset))
                            CameraZarrLabelReplay.SetScale(baseDataset, CameraZarrLabelReplay.ReadScale(baseDataset, axes.Length));
                    }
                    int croppedTimeAxis = timeRange is { IsSubset: true } range && t >= 0 && shape[t] > 1 ? t : -1;
                    if (croppedTimeAxis >= 0)
                        CameraZarrLabelReplay.ShiftAxis(baseDataset, axes.Length, croppedTimeAxis, timeRange!.Value.Start);
                    baseMetadata["datasets"] = new JsonArray(baseDataset);
                    var descriptionShape = (long[])shape.Clone();
                    if (croppedTimeAxis >= 0)
                        descriptionShape[croppedTimeAxis] = timeRange!.Value.Count;
                    var description = new CameraZarrLabelLayer(layer, i, descriptionShape, array.Metadata.DataType.TypeString,
                        CameraZarrLabelReplay.ReadFillValue(CameraZarrLabelReplay.LocalPath(source, stored)),
                        baseMetadata, display, i == 0 ? layerAttributes : null, UnmaskedPixelsUseFill: true,
                        SourceZDescending: z >= 0 && shape[z] > 1 && !reverseZ);
                    annotations.Add(new XElement(ome + "MapAnnotation", new XAttribute("ID", $"Annotation:ZarrLabelLayer:{annotations.Count}"),
                        new XAttribute("Namespace", LayerNamespace), new XElement(ome + "Value", Map("metadata", JsonSerializer.Serialize(description)))));
                    var byId = new Dictionary<ulong, Label>();
                    int bytesPerSample = array.Metadata.DataType.ElementSize;
                    bool signed = array.Metadata.DataType.IsSigned;
                    decimal fill = CameraZarrLabelReplay.ReadFillValue(CameraZarrLabelReplay.LocalPath(source, stored))
                        is { ValueKind: JsonValueKind.Number } fillValue ? fillValue.GetDecimal() : 0;
                    ulong fillBits = signed ? unchecked((ulong)(long)fill) : (ulong)fill;
                    int? fillColor = ReadColor(colors.GetValueOrDefault(fill));
                    bool hideFill = fillColor is int rgbaFill ? (rgbaFill & 255) == 0 : fill == 0;
                    string layerName = StringValue(scale["name"]) ?? layer;
                    await foreach (var (start, end) in ReadBlocksAsync(array, CameraZarrLabelReplay.LocalPath(source, stored),
                        x, y, !hideFill, fromSnapshot, cancellationToken).ConfigureAwait(false))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int width = (int)(end[x] - start[x]), height = (int)(end[y] - start[y]);
                        int? channel = channels > 1 ? checked((int)start[c]) : null;
                        int? slice = z >= 0 && shape[z] > 1 ? checked((int)start[z]) : null;
                        if (slice.HasValue && reverseZ)
                            slice = image.SizeZ - 1 - slice.Value;
                        int? time = t >= 0 && shape[t] > 1 ? checked((int)start[t]) : null;
                        if (time is int sourceTime && timeRange is { IsSubset: true } selected)
                        {
                            if (!selected.Contains(sourceTime))
                                continue;
                            time = sourceTime - selected.Start;
                        }
                        var data = await array.ReadRegionAsync(start, end, ct: cancellationToken).ConfigureAwait(false);
                        var masks = new Dictionary<ulong, List<int>>();
                        for (int v = 0; v < height; v++)
                        for (int u = 0; u < width; u++)
                        {
                            int pixel = x > y ? v * width + u : u * height + v;
                            ulong value = ReadBits(data.AsSpan(pixel * bytesPerSample, bytesPerSample), signed);
                            if (value == fillBits && hideFill)
                                continue;
                            if (!masks.TryGetValue(value, out var positions))
                                masks.Add(value, positions = []);
                            positions.Add(v * width + u);
                        }
                        foreach (var (value, positions) in masks)
                        {
                            if (!byId.TryGetValue(value, out var label))
                            {
                                decimal labelId = signed ? unchecked((long)value) : value;
                                string id = labelId.ToString(CultureInfo.InvariantCulture);
                                var props = properties.GetValueOrDefault(labelId);
                                string title = CameraMosaicRois.SafeOmeText(StringValue(props?["name"]) ?? layerName) ?? id;
                                int rgba = ReadColor(colors.GetValueOrDefault(labelId)) ?? (value == 0 ? 0 : unchecked((int)0xff00ffa0));
                                var union = new XElement(ome + "Union");
                                var roi = new XElement(ome + "ROI", new XAttribute("ID", $"ROI:ZarrLabel:{regions.Count}"),
                                    new XAttribute("Name", $"{title} [{id}]"), union);
                                regions.Add(roi);
                                byId.Add(value, label = new Label(id, title, rgba, props, union));
                            }
                            // TIFF has logical channels, while the Zarr C axis can address individual packed RGB samples.
                            int annotationChannel = channel ?? -1;
                            if (!label.Notes.TryGetValue(annotationChannel, out string? annotationId))
                            {
                                annotationId = $"Annotation:ZarrLabel:{annotations.Count}";
                                label.Notes.Add(annotationChannel, annotationId);
                                annotations.Add(new XElement(ome + "MapAnnotation", new XAttribute("ID", annotationId),
                                    new XAttribute("Namespace", AnnotationNamespace), new XElement(ome + "Value",
                                        Map("layer", layer), Map("multiscale", i), Map("label-value", label.Id),
                                        channel.HasValue ? Map("zarr-channel", channel.Value) : null,
                                        label.Properties != null ? Map("properties", label.Properties.ToJsonString()) : null)));
                            }
                            AddMask(ome, label, positions, width, (start[x], start[y]), px, py, (channel / samples, slice, time),
                                $"Shape:ZarrLabel:{nextShape++}", annotationId);
                        }
                    }
                }
            }
            return (regions, annotations);

            XElement Map(string key, object value) => new(ome + "M", new XAttribute("K", key), value);
        }

        private sealed record Label(string Id, string Name, int Color, JsonObject? Properties, XElement Union)
        {
            internal Dictionary<int, string> Notes { get; } = [];
        }

        private static void AddMask(XNamespace ome, Label label, List<int> positions, int stride, (long X, long Y) start,
            (double Scale, double Origin) px, (double Scale, double Origin) py, (int? C, int? Z, int? T) plane,
            string shapeId, string annotationId)
        {
            int left = positions.Min(pixel => pixel % stride), top = positions.Min(pixel => pixel / stride);
            int width = positions.Max(pixel => pixel % stride) - left + 1;
            int height = positions.Max(pixel => pixel / stride) - top + 1;
            var packed = new byte[(width * height + 7) / 8];
            foreach (int pixel in positions)
            {
                int index = (pixel / stride - top) * width + pixel % stride - left;
                packed[index >> 3] |= (byte)(0x80 >> (index & 7));
            }
            string bits = Convert.ToBase64String(packed);
            double x = px.Origin + (start.X + left) * px.Scale, y = py.Origin + (start.Y + top) * py.Scale;
            var mask = new XElement(ome + "Mask", new XAttribute("ID", shapeId), new XAttribute("Text", label.Name),
                new XAttribute("X", x), new XAttribute("Y", y), new XAttribute("Width", width), new XAttribute("Height", height),
                new XAttribute("FillColor", label.Color), new XAttribute("StrokeColor", label.Color));
            mask.SetAttributeValue("TheC", plane.C);
            mask.SetAttributeValue("TheZ", plane.Z);
            mask.SetAttributeValue("TheT", plane.T);
            if (px.Scale != 1 || py.Scale != 1)
                mask.Add(new XElement(ome + "Transform",
                    new XAttribute("A00", px.Scale), new XAttribute("A01", 0), new XAttribute("A02", x * (1 - px.Scale)),
                    new XAttribute("A10", 0), new XAttribute("A11", py.Scale), new XAttribute("A12", y * (1 - py.Scale))));
            mask.Add(new XElement(ome + "AnnotationRef", new XAttribute("ID", annotationId)),
                new XElement(ome + "BinData", new XAttribute("BigEndian", false), new XAttribute("Length", bits.Length), bits));
            label.Union.Add(mask);
        }

        private static async IAsyncEnumerable<(long[] Start, long[] End)> ReadBlocksAsync(ZarrArray array, string path,
            int x, int y, bool includeFill, bool fromSnapshot,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (includeFill)
            {
                foreach (var block in PlaneBlocks(new long[array.Metadata.Rank], array.Metadata.Shape, x, y))
                    yield return block;
                yield break;
            }

            var stored = fromSnapshot ? CameraZarrLabelReplay.SnapshotChunksAsync(array, path, x, y, cancellationToken)
                : CameraZarrLabelReplay.StoredChunksAsync(array, path, cancellationToken);
            await foreach (var chunk in stored.ConfigureAwait(false))
                foreach (var block in PlaneBlocks(chunk.Origin, chunk.Shape, x, y))
                    yield return block;
        }

        private static IEnumerable<(long[] Start, long[] End)> PlaneBlocks(long[] origin, long[] shape, int x, int y)
        {
            var position = (long[])origin.Clone();
            var limit = position.Select((start, axis) => start + shape[axis]).ToArray();
            var step = position.Select((_, axis) => axis == x || axis == y ? CameraZarr.ChunkSize : 1).ToArray();
            while (true)
            {
                var end = position.Select((start, axis) => Math.Min(start + step[axis], limit[axis])).ToArray();
                yield return ((long[])position.Clone(), end);
                int axis = position.Length - 1;
                while (axis >= 0 && end[axis] == limit[axis])
                {
                position[axis] = origin[axis];
                    axis--;
                }
                if (axis < 0)
                    yield break;
                position[axis] = end[axis];
            }
        }

        internal static (double Scale, double Origin) ReadGrid(JsonObject multiscale, JsonObject dataset, int axis,
            double pixelSize, double stageOrigin)
        {
            double scale = 1, offset = 0;
            bool calibrated = false;
            foreach (var transformList in new[] { dataset["coordinateTransformations"], multiscale["coordinateTransformations"] })
            {
                if (transformList is not JsonArray transforms)
                    continue;
                foreach (var transform in transforms)
                {
                    switch ((string?)transform?["type"])
                    {
                        case "scale":
                            double factor = (double)transform!["scale"]![axis]!;
                            scale *= factor;
                            offset *= factor;
                            calibrated = true;
                            break;
                        case "translation":
                            offset += (double)transform!["translation"]![axis]!;
                            calibrated = true;
                            break;
                        case "identity":
                            break;
                        default:
                            throw new NotSupportedException("Exporting a Zarr label mask requires scale and translation coordinates.");
                    }
                }
            }
            string? unit = (string?)multiscale["axes"]?[axis]?["unit"];
            if (unit is { Length: > 0 } and not "pixel" && calibrated)
            {
                double microns = CameraSeriesPreview.MicrometersPerUnit(unit);
                scale = scale * microns / pixelSize;
                offset = (offset * microns - stageOrigin) / pixelSize;
            }
            if (scale is not (> 0 and < double.PositiveInfinity) || !double.IsFinite(offset))
                throw new InvalidDataException("A Zarr label layer has invalid spatial calibration.");
            // Unitless coordinates use the destination image pixel grid.
            static double Snap(double value) => Math.Abs(value - Math.Round(value)) < 1e-10 ? Math.Round(value) : value;
            double roundedScale = Snap(scale);
            return (roundedScale > 0 ? roundedScale : scale, Snap(offset));
        }

        internal static Dictionary<decimal, JsonObject> ValuesById(JsonNode? metadata)
        {
            var values = new Dictionary<decimal, JsonObject>();
            if (metadata is JsonArray entries)
                foreach (var entry in entries.OfType<JsonObject>())
                    if (entry["label-value"] is JsonValue id && id.GetValueKind() == JsonValueKind.Number &&
                        id.TryGetValue(out decimal value))
                        values.TryAdd(value, entry);
            return values;
        }

        private static string? StringValue(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrEmpty(text) ? text : null;

        internal static int? ReadColor(JsonObject? entry)
        {
            if (entry?["rgba"] is not JsonArray { Count: 4 } rgba)
                return null;
            int color = 0;
            foreach (var component in rgba)
            {
                if (component is not JsonValue value || !value.TryGetValue(out int number) || number is < 0 or > 255)
                    return null;
                color = (color << 8) | number;
            }
            return color;
        }

        internal static ulong ReadBits(ReadOnlySpan<byte> pixels, bool signed) => pixels.Length switch
        {
            1 => signed ? unchecked((ulong)(sbyte)pixels[0]) : pixels[0],
            2 => signed ? unchecked((ulong)BitConverter.ToInt16(pixels)) : BitConverter.ToUInt16(pixels),
            4 => signed ? unchecked((ulong)BitConverter.ToInt32(pixels)) : BitConverter.ToUInt32(pixels),
            8 => BitConverter.ToUInt64(pixels),
            _ => throw new InvalidDataException("The Zarr label array has an unsupported integer width.")
        };
    }
}
