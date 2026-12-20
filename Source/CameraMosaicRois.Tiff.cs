using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AForge;

namespace BioImager
{
    internal sealed record CameraNativeMosaicRois(XNamespace Ome, IReadOnlyList<XElement> Regions,
        IReadOnlyList<XElement> Annotations, string? SynchronizedHash, bool UsesNativeShapeIds)
    {
        internal static CameraNativeMosaicRois Read(XElement root, XElement image, XElement? metadata)
        {
            XNamespace ome = image.Name.Namespace;
            var regionIds = image.Elements(ome + "ROIRef").Select(Id).ToHashSet(StringComparer.Ordinal);
            var regions = root.Elements(ome + "ROI").Where(roi => regionIds.Contains(Id(roi))).ToArray();
            var byId = root.Element(ome + "StructuredAnnotations")?.Elements()
                .Where(annotation => Id(annotation) != null).ToLookup(Id, StringComparer.Ordinal);
            var annotations = new List<XElement>();
            var references = new Queue<XElement>(regions.SelectMany(roi => roi.Descendants(ome + "AnnotationRef")));
            foreach (var reference in image.Elements(ome + "AnnotationRef"))
                if (Id(reference) is { } id && byId?[id].FirstOrDefault() is { } annotation &&
                    (string?)annotation.Attribute("Namespace") == CameraZarrLabelMasks.LayerNamespace)
                    references.Enqueue(reference);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (references.TryDequeue(out var reference))
            {
                if (Id(reference) is not { } id || !seen.Add(id) || byId?[id].FirstOrDefault() is not { } annotation)
                    continue;
                annotations.Add(annotation);
                foreach (var linked in annotation.Elements(ome + "AnnotationRef"))
                    references.Enqueue(linked);
            }
            return new(ome, regions, annotations, (string?)metadata?.Attribute("nativeRoiSha256"),
                (bool?)metadata?.Attribute("nativeShapeIds") == true);
        }

        internal static string Hash(IEnumerable<XElement> regions)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var region in regions)
                hash.AppendData(Encoding.UTF8.GetBytes(region.ToString(SaveOptions.DisableFormatting)));
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        internal (XElement[] Regions, XElement[] Annotations) CopyForWrite(XNamespace target)
        {
            var regions = Regions.Select(region => new XElement(region)).ToArray();
            var annotations = Annotations.Select(annotation => new XElement(annotation)).ToArray();
            var annotationIds = annotations.ToDictionary(annotation => Id(annotation)!, annotation => Id(annotation)!,
                StringComparer.Ordinal);
            int nextId = 0;
            foreach (var annotation in annotations)
            {
                string original = Id(annotation)!;
                if (original is not ("Annotation:MosaicFields" or "Annotation:PyramidChecksums" or "Annotation:EditableRois" or
                    "Annotation:PlaneChecksums" or "Annotation:CaptureTiming" or "Annotation:CaptureExposure" or "Annotation:SourceField" or
                    "Annotation:TimeLapseRecovery" or "Annotation:ZStackRecovery" or "Annotation:PyramidCalibration"))
                    continue;
                string id;
                do
                {
                    id = $"Annotation:CameraROI:{nextId++}";
                } while (annotationIds.ContainsKey(id));
                annotationIds[original] = id;
                annotation.SetAttributeValue("ID", id);
            }
            foreach (var root in regions.Concat(annotations))
            {
                foreach (var reference in root.Descendants(Ome + "AnnotationRef").ToArray())
                {
                    if (Id(reference) is { } id && annotationIds.TryGetValue(id, out string? targetId))
                        reference.SetAttributeValue("ID", targetId);
                    else
                        reference.Remove();
                }
                if (Ome != target)
                    foreach (var element in root.DescendantsAndSelf().Where(element => element.Name.Namespace == Ome))
                        element.Name = target + element.Name.LocalName;
            }
            return (regions, annotations);
        }

        internal static string? Id(XElement element) => (string?)element.Attribute("ID");
    }

    internal static partial class CameraMosaicRois
    {
        internal static CameraMosaicRoiData SynchronizeTiffRois(CameraMosaicRoiData data, (double X, double Y) spacing,
            PointD origin, CancellationToken cancellationToken)
        {
            if (data.Native is not { } native || native.SynchronizedHash == CameraNativeMosaicRois.Hash(native.Regions))
                return data;

            var projected = data.Sidecar == null ? [] : CreateOmeRois(native.Ome, spacing, origin, data.Sidecar, cancellationToken);
            if (native.SynchronizedHash == null && projected.Count == native.Regions.Count &&
                projected.Zip(native.Regions).All(pair => XNode.DeepEquals(pair.First, pair.Second)))
                return data;

            var original = ReadSidecar(data.Sidecar);
            var known = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            if (original != null)
            {
                // Earlier TIFF writers assigned Shape:<sidecar index> when projecting the JSON.
                var legacyIds = projected.SelectMany(roi => roi.Element(native.Ome + "Union")!.Elements())
                    .Select(CameraNativeMosaicRois.Id).ToHashSet(StringComparer.Ordinal);
                for (int i = 0; i < original.Count; i++)
                {
                    if (original[i] is not JsonObject roi || !legacyIds.Contains($"Shape:{i}"))
                        continue;
                    string? id = native.UsesNativeShapeIds ? (string?)roi["Id"] : $"Shape:{i}";
                    if (id != null)
                        known.TryAdd(id, roi);
                }
            }

            var result = new JsonArray();
            foreach (var region in native.Regions)
            {
                string? regionId = CameraNativeMosaicRois.Id(region);
                var shapes = region.Element(native.Ome + "Union")?.Elements().ToArray() ?? [];
                var originals = shapes.Select(shape => CameraNativeMosaicRois.Id(shape) is { } id
                    ? known.GetValueOrDefault(id) : null).ToArray();
                string? group = originals.Select(roi => (string?)roi?["RoiId"]).FirstOrDefault(id => !string.IsNullOrEmpty(id))
                    ?? regionId;
                for (int i = 0; i < shapes.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var roi = ProjectShape(shapes[i], region, group, i, spacing, origin, originals[i]);
                    if (roi != null)
                        result.Add(roi);
                }
            }
            if (original != null)
            {
                // Keep sidecar entries that never had an editable counterpart in the OME image.
                var represented = known.Values.ToHashSet(ReferenceEqualityComparer.Instance);
                foreach (var entry in original)
                    if (entry != null && !represented.Contains(entry))
                        result.Add(entry.DeepClone());
            }
            if (result.Count == 0 && data.Sidecar == null)
                return data;
            return data with
            {
                Sidecar = JsonSerializer.SerializeToUtf8Bytes(result),
                Native = native with { UsesNativeShapeIds = true }
            };
        }

        internal static JsonArray? ReadSidecar(byte[]? sidecar)
        {
            if (sidecar == null)
                return null;
            try { return JsonNode.Parse(WithoutBom(sidecar)) as JsonArray; }
            catch (JsonException) { return null; }
        }

        private static JsonObject? ProjectShape(XElement shape, XElement region, string? group, int index,
            (double X, double Y) spacing, PointD origin, JsonObject? original)
        {
            if (ReadGeometry(shape) is not { } geometry)
                return null;

            var (type, points) = geometry;
            bool bounds = type is "Rectangle" or "Ellipse";
            var world = points.Select(point => new PointD(origin.X + point.X * spacing.X, origin.Y + point.Y * spacing.Y)).ToArray();
            if (world.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                return null;

            var roi = (JsonObject?)original?.DeepClone() ?? new JsonObject();
            string[] geometryFields = ["PointPixels", "LabelPixels", "LinePixels", "RectanglePixels", "EllipsePixels", "PathPixels"];
            foreach (string field in geometryFields)
                roi.Remove(field);
            double x = world.Min(point => point.X), y = world.Min(point => point.Y);
            roi["RoiId"] = group ?? "";
            roi["RoiName"] = (string?)region.Attribute("Name") ?? "";
            roi["Id"] = CameraNativeMosaicRois.Id(shape) ?? "";
            roi["ShapeIndex"] = index;
            roi["Type"] = type;
            roi["Text"] = (string?)shape.Attribute("Text") ?? "";
            roi["Serie"] = 0;
            roi["Z"] = (int?)shape.Attribute("TheZ") ?? -1;
            roi["C"] = (int?)shape.Attribute("TheC") ?? -1;
            roi["T"] = (int?)shape.Attribute("TheT") ?? -1;
            roi["X"] = x;
            roi["Y"] = y;
            roi["W"] = world.Max(point => point.X) - x;
            roi["H"] = world.Max(point => point.Y) - y;
            roi["Points"] = bounds ? "" : string.Join(" ", world.Select(point => FormattableString.Invariant($"{point.X:R},{point.Y:R}")));
            roi["StrokeColor"] = Argb((int?)shape.Attribute("StrokeColor"));
            roi["FillColor"] = Argb((int?)shape.Attribute("FillColor"));
            roi["StrokeWidth"] = Positive((double?)shape.Attribute("StrokeWidth") ?? 0) ?? 0;
            roi["FontSize"] = Positive((double?)shape.Attribute("FontSize") ?? 0) ?? 0;
            string pixelField = type is "Polygon" or "Polyline" ? "PathPixels" : type + "Pixels";
            roi[pixelField] = JsonSerializer.SerializeToNode(bounds
                ? new[] { points[0].X, points[0].Y, points[1].X - points[0].X, points[1].Y - points[0].Y }
                : points.SelectMany(point => new[] { point.X, point.Y }).ToArray());
            return roi;
        }

        private static (string Type, PointD[] Points)? ReadGeometry(XElement shape)
        {
            string type = shape.Name.LocalName;
            double Number(string name) => (double?)shape.Attribute(name) ?? double.NaN;
            double x = Number("X"), y = Number("Y");
            PointD[] points = type switch
            {
                "Point" or "Label" => [new(x, y)],
                "Line" => [new(Number("X1"), Number("Y1")), new(Number("X2"), Number("Y2"))],
                "Rectangle" => [new(x, y), new(x + Number("Width"), y + Number("Height"))],
                "Ellipse" => [new(x - Number("RadiusX"), y - Number("RadiusY")), new(x + Number("RadiusX"), y + Number("RadiusY"))],
                "Polygon" or "Polyline" => ReadPoints((string?)shape.Attribute("Points")),
                _ => []
            };
            if (points.Length == 0 || points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                return null;

            if (shape.Element(shape.Name.Namespace + "Transform") is { } transform)
            {
                double Value(string name) => (double?)transform.Attribute(name) ?? double.NaN;
                double a = Value("A00"), b = Value("A01"), c = Value("A10"), d = Value("A11");
                double tx = Value("A02"), ty = Value("A12");
                bool preservesAxes = (b == 0 && c == 0) || (a == 0 && d == 0);
                if (type == "Ellipse" && !preservesAxes)
                    return null;
                if (type == "Rectangle" && !preservesAxes)
                {
                    var left = points[0];
                    var right = points[1];
                    points = [left, new(right.X, left.Y), right, new(left.X, right.Y)];
                    type = "Polygon";
                }
                for (int i = 0; i < points.Length; i++)
                {
                    var point = points[i];
                    points[i] = new(a * point.X + b * point.Y + tx, c * point.X + d * point.Y + ty);
                }
                if (type is "Ellipse" or "Rectangle")
                {
                    var first = points[0];
                    var second = points[1];
                    points[0] = new(Math.Min(first.X, second.X), Math.Min(first.Y, second.Y));
                    points[1] = new(Math.Max(first.X, second.X), Math.Max(first.Y, second.Y));
                }
            }
            return (type, points);
        }

        private static PointD[] ReadPoints(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return [];
            var pairs = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var points = new PointD[pairs.Length];
            for (int i = 0; i < pairs.Length; i++)
            {
                if (pairs[i].Split(',') is not [var x, var y] ||
                    !double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out double px) ||
                    !double.TryParse(y, NumberStyles.Float, CultureInfo.InvariantCulture, out double py))
                    return [];
                points[i] = new(px, py);
            }
            return points;
        }

        private static string Argb(int? color) => color is int rgba
            ? $"{rgba & 255},{(rgba >> 24) & 255},{(rgba >> 16) & 255},{(rgba >> 8) & 255}" : "";
    }
}
