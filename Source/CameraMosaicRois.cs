using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using AForge;

namespace BioImager
{
    internal sealed record CameraMosaicRoiData(byte[]? Sidecar, CameraNativeMosaicRois? Native = null, string? LabelSourcePath = null,
        CameraZarrRoiNotes? LinkedNotes = null);

    internal static partial class CameraMosaicRois
    {
        internal static readonly XNamespace AnnotationNamespace = "https://biologytools.org/metadata/camera/editable-rois/1";
        internal const string AnnotationName = "EditableRois";

        internal static CameraMosaicRoiData? CropTimepoints(CameraMosaicRoiData? data, CameraExportTimeRange range,
            CancellationToken token)
        {
            if (data == null || !range.IsSubset)
                return data;

            byte[]? sidecar = data.Sidecar;
            if (sidecar != null)
            {
                var rows = ReadSidecar(sidecar) ?? throw new InvalidDataException("The saved camera ROIs are invalid.");
                var cropped = new JsonArray();
                foreach (var node in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var row = node?.DeepClone();
                    if (row is JsonObject roi && roi["T"] is JsonValue value && value.TryGetValue<int>(out int t) && t >= 0)
                    {
                        if (!range.Contains(t))
                            continue;
                        roi["T"] = t - range.Start;
                    }
                    cropped.Add(row);
                }
                sidecar = JsonSerializer.SerializeToUtf8Bytes(cropped);
            }

            CameraNativeMosaicRois? native = null;
            if (data.Native is { } source)
            {
                var regions = new List<XElement>();
                foreach (var region in source.Regions)
                {
                    token.ThrowIfCancellationRequested();
                    var copy = new XElement(region);
                    foreach (var shape in copy.Element(source.Ome + "Union")?.Elements().ToArray() ?? [])
                    {
                        if ((int?)shape.Attribute("TheT") is not int t)
                            continue;
                        if (!range.Contains(t))
                            shape.Remove();
                        else
                            shape.SetAttributeValue("TheT", t - range.Start);
                    }
                    if (copy.Element(source.Ome + "Union")?.HasElements == true)
                        regions.Add(copy);
                }
                native = source with
                {
                    Regions = regions,
                    Annotations = CameraTiffLabelReplay.CropLayerAnnotations(source.Annotations, source.Ome, range, token),
                    SynchronizedHash = CameraNativeMosaicRois.Hash(regions)
                };
            }
            return data with
            {
                Sidecar = sidecar,
                Native = native,
                LinkedNotes = data.LinkedNotes?.CropTimepoints(range, token)
            };
        }

        internal static CameraMosaicRoiData? ReverseEditableSlices(CameraMosaicRoiData? data, int sizeZ, CancellationToken token)
        {
            if (data == null || sizeZ <= 1)
                return data;
            var rows = ReadSidecar(data.Sidecar);
            bool changed = false;
            foreach (var row in rows?.OfType<JsonObject>() ?? [])
            {
                token.ThrowIfCancellationRequested();
                if (row["Serie"] is { } sourceSeries &&
                    (sourceSeries is not JsonValue seriesValue || !seriesValue.TryGetValue<int>(out int series) || series != 0))
                    continue;
                int z = 0;
                if (row["Z"] is { } sourceSlice && (sourceSlice is not JsonValue zValue || !zValue.TryGetValue(out z)))
                    continue;
                if (z < 0)
                    continue; // Negative indices denote shapes attached to the whole axis.
                int mapped = ReverseSlice(z, sizeZ);
                if (mapped != z)
                {
                    row["Z"] = mapped;
                    changed = true;
                }
            }
            return data with
            {
                Sidecar = changed ? JsonSerializer.SerializeToUtf8Bytes(rows) : data.Sidecar,
                LinkedNotes = data.LinkedNotes?.ReverseSlices(sizeZ, token)
            };
        }

        internal static int ReverseSlice(int z, int sizeZ) => (uint)z < sizeZ ? sizeZ - 1 - z
            : throw new InvalidDataException("A camera ROI refers to a Z slice outside the image.");

        internal static IReadOnlyList<XElement> CreateOmeRois(XNamespace ome, (double X, double Y) spacing, PointD origin,
            ReadOnlySpan<byte> json, CancellationToken cancellationToken, CameraZarrRoiNotes? notes = null)
        {
            Roi[]? rois;
            try
            {
                rois = JsonSerializer.Deserialize<Roi[]>(WithoutBom(json));
            }
            catch (JsonException)
            {
                // The original sidecar is also embedded in the TIFF for future readers.
                return [];
            }
            if (rois == null)
                return [];

            var bySourceId = new Dictionary<string, XElement>(StringComparer.Ordinal);
            var result = new List<XElement>();
            for (int i = 0; i < rois.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rois[i] is not { Serie: 0 } roi)
                    continue;

                var shape = CreateShape(roi);
                if (shape == null)
                    continue;

                XElement? union = null;
                if (!string.IsNullOrEmpty(roi.RoiId))
                    bySourceId.TryGetValue(roi.RoiId, out union);
                if (union == null)
                {
                    string id = $"ROI:{result.Count}";
                    union = new XElement(ome + "Union");
                    result.Add(new XElement(ome + "ROI", new XAttribute("ID", id), Attr("Name", SafeOmeText(roi.RoiName)), union));
                    if (!string.IsNullOrEmpty(roi.RoiId))
                        bySourceId.Add(roi.RoiId, union);
                }

                double fontSize = Math.Round(roi.FontSize, MidpointRounding.AwayFromZero);
                bool hasFontSize = fontSize is > 0 and <= int.MaxValue;
                shape.Add(new XAttribute("ID", $"Shape:{i}"), Attr("Text", SafeOmeText(roi.Text)),
                    Attr("TheZ", roi.Z >= 0 ? roi.Z : null), Attr("TheC", roi.C >= 0 ? roi.C : null),
                    Attr("TheT", roi.T >= 0 ? roi.T : null), Attr("StrokeColor", OmeColor(roi.StrokeColor)),
                    Attr("FillColor", OmeColor(roi.FillColor)), Attr("StrokeWidth", Positive(roi.StrokeWidth)),
                    Attr("FontSize", hasFontSize ? (int)fontSize : null), Attr("FontSizeUnit", hasFontSize ? "pixel" : null));
                union.Add(shape);
                notes?.AttachVector(union.Parent!, shape, roi.RoiId, roi.Id);
            }
            return result;

            XElement? CreateShape(Roi roi)
            {
                string? type = roi.Type;
                var coordinates = type switch
                {
                    "Point" => roi.PointPixels,
                    "Label" => roi.LabelPixels,
                    "Line" => roi.LinePixels,
                    "Rectangle" => roi.RectanglePixels,
                    "Ellipse" => roi.EllipsePixels,
                    "Polygon" or "Polyline" or "Freeform" => roi.PathPixels,
                    _ => null
                };
                coordinates ??= WorldToPixels(roi);
                if (!coordinates.All(double.IsFinite))
                    return null;

                return (type, coordinates) switch
                {
                    ("Point" or "Label", [var x, var y]) => Shape(type, ("X", x), ("Y", y)),
                    ("Line", [var x1, var y1, var x2, var y2]) => Shape(type, ("X1", x1), ("Y1", y1), ("X2", x2), ("Y2", y2)),
                    ("Rectangle", [var x, var y, > 0 and var w, > 0 and var h]) => Shape(type, ("X", x), ("Y", y), ("Width", w), ("Height", h)),
                    ("Ellipse", [var x, var y, > 0 and var w, > 0 and var h]) => Shape(type,
                        ("X", x + w / 2), ("Y", y + h / 2), ("RadiusX", w / 2), ("RadiusY", h / 2)),
                    ("Polygon" or "Freeform", { Length: >= 6 }) when coordinates.Length % 2 == 0 => PathShape("Polygon", coordinates),
                    ("Polyline", { Length: >= 4 }) when coordinates.Length % 2 == 0 => PathShape(type, coordinates),
                    _ => null
                };
            }

            double[] WorldToPixels(Roi roi)
            {
                double X(double position) => (position - origin.X) / spacing.X;
                double Y(double position) => (position - origin.Y) / spacing.Y;
                if (roi.Type is "Rectangle" or "Ellipse")
                    return [X(roi.X), Y(roi.Y), roi.W / spacing.X, roi.H / spacing.Y];
                if (string.IsNullOrWhiteSpace(roi.Points))
                    return roi.Type is "Point" or "Label" ? [X(roi.X), Y(roi.Y)] : [];
                var values = roi.Points.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
                var positions = new double[values.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    if (!double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                        return [];
                    positions[i] = i % 2 == 0 ? X(value) : Y(value);
                }
                return positions;
            }

            XElement Shape(string type, params (string Name, double Value)[] attributes) =>
                new(ome + type, attributes.Select(pair => new XAttribute(pair.Name, pair.Value)));

            XElement PathShape(string type, double[] coordinates) => new(ome + type, new XAttribute("Points",
                string.Join(" ", coordinates.Chunk(2).Select(pair => FormattableString.Invariant($"{pair[0]:R},{pair[1]:R}")))));
        }

        private static ReadOnlySpan<byte> WithoutBom(ReadOnlySpan<byte> json) =>
            json.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? json[3..] : json;

        private static XAttribute? Attr(string name, object? value) => value == null ? null : new XAttribute(name, value);

        private static double? Positive(double value) => double.IsFinite(value) && value > 0 ? value : null;

        internal static string? SafeOmeText(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return null;
            try { return XmlConvert.VerifyXmlChars(value); }
            catch (XmlException) { return null; }
        }

        private static int? OmeColor(string? color)
        {
            if (color?.Split(',') is not [var alpha, var red, var green, var blue] ||
                !byte.TryParse(alpha, out byte a) || !byte.TryParse(red, out byte r) ||
                !byte.TryParse(green, out byte g) || !byte.TryParse(blue, out byte b))
                return null;
            return (r << 24) | (g << 16) | (b << 8) | a;
        }

        private sealed record Roi
        {
            public string? RoiId { get; init; }
            public string? RoiName { get; init; }
            public string? Id { get; init; }
            public string? Type { get; init; }
            public string? Text { get; init; }
            public int Serie { get; init; }
            public int Z { get; init; }
            public int C { get; init; }
            public int T { get; init; }
            public double X { get; init; }
            public double Y { get; init; }
            public double W { get; init; }
            public double H { get; init; }
            public string? Points { get; init; }
            public double[]? LinePixels { get; init; }
            public double[]? PointPixels { get; init; }
            public double[]? LabelPixels { get; init; }
            public double[]? RectanglePixels { get; init; }
            public double[]? EllipsePixels { get; init; }
            public double[]? PathPixels { get; init; }
            public string? StrokeColor { get; init; }
            public string? FillColor { get; init; }
            public double StrokeWidth { get; init; }
            public double FontSize { get; init; }
        }
    }
}
