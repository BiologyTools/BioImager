using System.Drawing;
using System.Globalization;
using System.Xml.Linq;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private const string TiffPyramidCalibrationNamespace = "urn:bioimager:pyramid-calibration:1";

    private static void CheckTiffPyramidCalibration(string path, (double? X, double? Y, double? Z) baseSize, params Size[] reduced)
    {
        using var tiff = OpenTiff(path);
        var metadata = ReadOme(tiff);
        var image = metadata.Descendants(Ome + "Image").Single();
        var annotations = metadata.Descendants(Ome + "MapAnnotation")
            .Where(annotation => (string?)annotation.Attribute("Namespace") == TiffPyramidCalibrationNamespace).ToArray();
        if (reduced.Length == 0)
        {
            Require(annotations.Length == 0, "A flat TIFF declared calibration for nonexistent pyramid levels.");
            return;
        }

        Require(annotations.Length == 1, "A saved TIFF pyramid must contain one calibration annotation.");
        var map = annotations[0];
        Require(image.Elements(Ome + "AnnotationRef").Count(reference =>
            (string?)reference.Attribute("ID") == (string?)map.Attribute("ID")) == 1,
            "The calibration map is not linked from the OME image exactly once.");
        var entries = map.Element(Ome + "Value")!.Elements(Ome + "M").ToDictionary(
            entry => (string)entry.Attribute("K")!, entry => XmlNumber(entry.Value));
        int fieldsPerLevel = 2 + new[] { baseSize.X, baseSize.Y, baseSize.Z }.Count(spacing => spacing.HasValue);
        Require(entries.Count == reduced.Length * fieldsPerLevel, "The TIFF pyramid reported extra levels or fabricated a missing axis.");
        for (int i = 0; i < reduced.Length; i++)
        {
            string key = FormattableString.Invariant($"pyramid:{i + 1}:");
            Require(entries[key + "width"] == reduced[i].Width && entries[key + "height"] == reduced[i].Height,
                "The TIFF calibration dimensions do not match the stored reduction.");
            double factor = Math.ScaleB(1, i + 1);
            CheckSpacing("X", baseSize.X * factor);
            CheckSpacing("Y", baseSize.Y * factor);
            CheckSpacing("Z", baseSize.Z);

            void CheckSpacing(string axis, double? expected)
            {
                string entry = key + $"physicalSize{axis}Micrometers";
                Require(expected is double spacing ? Math.Abs(entries[entry] - spacing) < 1e-10 : !entries.ContainsKey(entry),
                    $"TIFF pyramid level {i + 1} has incorrect {axis} spacing in microns.");
            }
        }

        static double XmlNumber(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
