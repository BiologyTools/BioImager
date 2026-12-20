using System.Globalization;
using System.Xml.Linq;

namespace BioImager
{
    internal static class CameraTiffPyramidCalibration
    {
        internal const string Namespace = "urn:bioimager:pyramid-calibration:1";
        private const string EntryPrefix = "pyramid:";

        internal static XElement? Find(XElement image, XElement? annotations) =>
            CameraTiffPreview.FindImageAnnotation(image, annotations, Namespace, "MapAnnotation")
            ?? FindFieldAnnotation(image, annotations);

        internal static (double? X, double? Y) ReadLevel(XElement? annotation, int level, Size size)
        {
            string key = LevelPrefix(level);
            if (!MatchesLevel(annotation, level, size))
                return (null, null);
            return (CameraTiffPreview.ReadMeasurement(annotation, key + "physicalSizeXMicrometers"),
                CameraTiffPreview.ReadMeasurement(annotation, key + "physicalSizeYMicrometers"));
        }

        internal static CameraPyramidResolution ReadGeometry(XElement? annotation, int level, CameraPyramidResolution fallback)
        {
            if (!MatchesLevel(annotation, level, fallback.RasterSize))
                return fallback;
            string key = LevelPrefix(level);
            return fallback with
            {
                DownsampleX = CameraTiffPreview.ReadMeasurement(annotation, key + "downsampleX") ?? fallback.DownsampleX,
                DownsampleY = CameraTiffPreview.ReadMeasurement(annotation, key + "downsampleY") ?? fallback.DownsampleY,
                SourceOrigin = (ReadOrigin("X"), ReadOrigin("Y"))
            };

            double ReadOrigin(string axis) => double.TryParse(CameraTiffPreview.ReadMapValue(annotation, key + $"origin{axis}InBasePixels"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) ? value : 0;
        }

        private static bool MatchesLevel(XElement? annotation, int level, Size size) => level > 0 && annotation != null
            && CameraTiffPreview.ReadMeasurement(annotation, LevelPrefix(level) + "width") == size.Width
            && CameraTiffPreview.ReadMeasurement(annotation, LevelPrefix(level) + "height") == size.Height;

        internal static XElement? Create(XElement image, XElement? annotations, CameraPyramidChecksums pyramid,
            CameraPyramidResolution[]? nativeLevels = null)
        {
            XNamespace ome = image.Name.Namespace;
            var pixels = image.Element(ome + "Pixels")!;
            double x = CameraTiffPreview.ReadPixelSize(pixels, "PhysicalSizeX");
            double y = CameraTiffPreview.ReadPixelSize(pixels, "PhysicalSizeY");
            double z = CameraTiffPreview.ReadPixelSize(pixels, "PhysicalSizeZ");
            if (pyramid.Levels is not { Count: > 0 } levels || (nativeLevels == null && !(IsSpacing(x) || IsSpacing(y) || IsSpacing(z))))
                return null;

            var values = new XElement(ome + "Value");
            for (int i = 0; i < levels.Count; i++)
            {
                var level = levels[i];
                string key = LevelPrefix(i + 1);
                Add("width", level.Width);
                Add("height", level.Height);
                if (nativeLevels is { } geometry)
                {
                    var resolution = geometry[i + 1];
                    var spacing = resolution.PixelSizeMicrometers(x, y);
                    AddSpacing("X", spacing.X);
                    AddSpacing("Y", spacing.Y);
                    Add("downsampleX", resolution.DownsampleX);
                    Add("downsampleY", resolution.DownsampleY);
                    Add("originXInBasePixels", resolution.SourceOrigin.X);
                    Add("originYInBasePixels", resolution.SourceOrigin.Y);
                }
                else
                {
                    // Each generated TIFF reduction averages adjacent 2×2 pixels and drops odd edge pixels.
                    double factor = Math.ScaleB(1, i + 1);
                    AddSpacing("X", x * factor);
                    AddSpacing("Y", y * factor);
                }
                AddSpacing("Z", z);

                void AddSpacing(string axis, double spacing)
                {
                    if (IsSpacing(spacing))
                        Add($"physicalSize{axis}Micrometers", spacing);
                }

                void Add(string name, object value) => values.Add(new XElement(ome + "M", new XAttribute("K", key + name), value));
            }

            const string baseId = "Annotation:PyramidCalibration";
            string id = baseId;
            var ids = annotations?.Elements().Select(annotation => (string?)annotation.Attribute("ID")).ToHashSet();
            for (int suffix = 1; ids?.Contains(id) == true; suffix++)
                id = FormattableString.Invariant($"{baseId}:{suffix}");
            image.Add(new XElement(ome + "AnnotationRef", new XAttribute("ID", id)));
            return new XElement(ome + "MapAnnotation", new XAttribute("ID", id), new XAttribute("Namespace", Namespace), values);
        }

        internal static void RemoveStale(XElement image, XElement annotations)
        {
            XNamespace ome = image.Name.Namespace;
            var old = annotations.Elements(ome + "MapAnnotation")
                .Where(annotation => (string?)annotation.Attribute("Namespace") == Namespace).ToArray();
            var ids = old.Select(annotation => (string?)annotation.Attribute("ID")).ToHashSet();
            image.Elements(ome + "AnnotationRef").Where(reference => ids.Contains((string?)reference.Attribute("ID"))).Remove();
            old.Remove();
            // Older field exports placed level calibration in the provenance map.
            FindFieldAnnotation(image, annotations)?.Element(ome + "Value")?.Elements(ome + "M")
                .Where(entry => ((string?)entry.Attribute("K"))?.StartsWith(EntryPrefix, StringComparison.Ordinal) == true).Remove();
        }

        private static XElement? FindFieldAnnotation(XElement image, XElement? annotations) =>
            CameraTiffPreview.FindImageAnnotation(image, annotations, CameraFieldSource.AnnotationNamespace, "MapAnnotation");

        private static bool IsSpacing(double size) => size is > 0 and < double.PositiveInfinity;

        private static string LevelPrefix(int level) => FormattableString.Invariant($"{EntryPrefix}{level}:");
    }
}
