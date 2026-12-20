using System.Runtime.CompilerServices;
using System.Xml;
using System.Xml.Linq;
using AForge;
using BioLib;
using BitMiracle.LibTiff.Classic;
using Size = System.Drawing.Size;

namespace BioImager
{
    internal readonly record struct ImageCursorGrid(int Level, int Width, int Height, PointD Origin,
        double GridX, double GridY, double WorldWidth, double WorldHeight, double SpacingX, double SpacingY)
    {
        private sealed record TiffPixelSizes((double X, double Y) Base, Size Raster, XElement? Pyramid = null);
        private static readonly TiffPixelSizes UnknownTiffSize = new((double.NaN, double.NaN), Size.Empty);
        private static readonly ConditionalWeakTable<BioImage, TiffPixelSizes> TiffCalibration = new();

        internal static ImageCursorGrid? ForDisplay(BioImage image, double viewResolution)
        {
            if (image.Resolutions.Count == 0 || image.Type == BioImage.ImageType.well)
                return null;

            var origin = new PointD(image.Volume.Location.X, image.Volume.Location.Y);
            double worldWidth = image.Volume.Width, worldHeight = image.Volume.Height;
            int level = 0;
            double tileGrid = 0;
            if (image.isPyramidal)
            {
                var schema = image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema;
                if (schema == null || schema.Resolutions.Count == 0 || !Positive(viewResolution))
                    return null;
                level = OpenSlideGTK.TileUtil.GetLevel(schema.Resolutions, viewResolution);
                tileGrid = schema.Resolutions[level].UnitsPerPixel;
                if (!Positive(tileGrid))
                    return null;
                origin = new PointD(schema.Extent.MinX, -schema.Extent.MaxY);
                worldWidth = schema.Extent.Width;
                worldHeight = schema.Extent.Height;
            }

            if ((uint)level >= image.Resolutions.Count)
                return null;
            var size = image.Resolutions[level];
            if (size.SizeX <= 0 || size.SizeY <= 0 || !Positive(worldWidth) || !Positive(worldHeight))
                return null;

            double gridX = image.isPyramidal ? tileGrid : worldWidth / size.SizeX;
            double gridY = image.isPyramidal ? tileGrid : worldHeight / size.SizeY;
            var spacing = ReadPixelSpacing(image, level, size);
            return new ImageCursorGrid(level, size.SizeX, size.SizeY, origin, gridX, gridY, worldWidth, worldHeight,
                spacing.X, spacing.Y);
        }

        internal PointD? CursorPixel(PointD world)
        {
            double x = world.X - Origin.X, y = world.Y - Origin.Y;
            if (!(x >= 0 && x < WorldWidth && y >= 0 && y < WorldHeight))
                return null;
            var pixel = new PointD(x / GridX, y / GridY);
            return pixel.X < Width && pixel.Y < Height ? pixel : null;
        }

        internal string DescribePosition(PointD pixel) =>
            $"Image X {FormatAxis(pixel.X, SpacingX)}, Y {FormatAxis(pixel.Y, SpacingY)}";

        private static string FormatAxis(double pixel, double spacing)
        {
            double microns = pixel * spacing;
            return Positive(spacing) && double.IsFinite(microns) ? $"{microns:G6} µm" : $"{pixel:G6} px";
        }

        private static (double X, double Y) ReadPixelSpacing(BioImage image, int level, BioLib.Resolution size)
        {
            if (image.IsZarrSource && image.levels?.Count > 0)
            {
                int nativeLevel = Math.Min(level, image.levels.Count - 1);
                var native = image.levels[nativeLevel];
                var nativeSize = image.Resolutions[nativeLevel];
                return (Spacing("x") * nativeSize.SizeX / size.SizeX, Spacing("y") * nativeSize.SizeY / size.SizeY);

                double Spacing(string name)
                {
                    int axis = Array.FindIndex(native.EffectiveAxes, axis => string.Equals(axis.Name, name, StringComparison.OrdinalIgnoreCase));
                    return axis < 0 ? double.NaN : CameraSeriesPreview.MicrometersPerUnit(native.EffectiveAxes[axis].Unit) *
                        CameraZarrPreview.ScaleOnAxis(native.Dataset.CoordinateTransformations, axis) *
                        CameraZarrPreview.ScaleOnAxis(native.Multiscale.CoordinateTransformations, axis);
                }
            }

            if (Path.GetExtension(image.SourceFile)?.ToLowerInvariant() is not (".tif" or ".tiff" or ".btf" or ".tf8" or ".bigtiff"))
                return (size.PhysicalSizeX, size.PhysicalSizeY);

            var calibration = TiffCalibration.GetValue(image, ReadTiffCalibration);
            if (level == 0 || calibration.Raster.IsEmpty)
                return calibration.Base;

            double nominal = Math.ScaleB(1, level);
            var (x, y) = CameraTiffPyramidCalibration.ReadLevel(calibration.Pyramid, level, new Size(size.SizeX, size.SizeY));
            return (x ?? calibration.Base.X * CameraTiffPreview.Downsample(calibration.Raster.Width, size.SizeX, nominal),
                y ?? calibration.Base.Y * CameraTiffPreview.Downsample(calibration.Raster.Height, size.SizeY, nominal));
        }

        private static TiffPixelSizes ReadTiffCalibration(BioImage image)
        {
            string path = image.SourceFile;
            if (!File.Exists(path))
                return UnknownTiffSize;
            try
            {
                bool bigEndianBigTiff = CameraTiffPreview.IsBigEndianBigTiff(path);
                using var tiff = bigEndianBigTiff ? null : Tiff.Open(path, "r");
                if (tiff == null && !bigEndianBigTiff)
                    return UnknownTiffSize;
                string? description = CameraTiffPreview.ReadTiffDescription(path, tiff);
                if (description?.TrimStart().StartsWith('<') == true)
                {
                    var root = XDocument.Parse(description).Root;
                    if (root?.Name.LocalName == "OME")
                    {
                        XNamespace ome = root.Name.Namespace;
                        var series = root.Elements(ome + "Image").ElementAtOrDefault(image.series);
                        if (series?.Element(ome + "Pixels") is not { } pixels)
                            return UnknownTiffSize;

                        var annotations = root.Element(ome + "StructuredAnnotations");
                        var pyramid = CameraTiffPyramidCalibration.Find(series, annotations);
                        var raster = new Size(image.Resolutions[0].SizeX, image.Resolutions[0].SizeY);
                        return new TiffPixelSizes((CameraTiffPreview.ReadPixelSize(pixels, "PhysicalSizeX"),
                            CameraTiffPreview.ReadPixelSize(pixels, "PhysicalSizeY")), raster, pyramid);
                    }
                }

                if (tiff == null)
                    return UnknownTiffSize;
                bool imageJMicrons = description?.StartsWith("ImageJ=", StringComparison.Ordinal) == true &&
                    description.Split('\n').Any(line => line.Trim() is "unit=micron" or "unit=micrometer" or "unit=µm" or "unit=μm" or "unit=um");
                var unit = (ResUnit)(tiff.GetField(TiffTag.RESOLUTIONUNIT)?[0].ToInt() ?? (int)(imageJMicrons ? ResUnit.NONE : ResUnit.INCH));
                double unitInMicrons = unit switch
                {
                    ResUnit.INCH => 25_400,
                    ResUnit.CENTIMETER => 10_000,
                    ResUnit.NONE when imageJMicrons => 1,
                    _ => double.NaN
                };
                var baseRaster = new Size(image.Resolutions[0].SizeX, image.Resolutions[0].SizeY);
                return new TiffPixelSizes((Spacing(TiffTag.XRESOLUTION), Spacing(TiffTag.YRESOLUTION)), baseRaster);

                double Spacing(TiffTag tag)
                {
                    double density = tiff.GetField(tag)?[0].ToDouble() ?? 0;
                    return Positive(density) ? unitInMicrons / density : double.NaN;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or NetVips.VipsException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not read pixel calibration for {path}: {ex.Message}");
                return UnknownTiffSize;
            }
        }

        private static bool Positive(double value) => value is > 0 and < double.PositiveInfinity;
    }
}
