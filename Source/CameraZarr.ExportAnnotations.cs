using System.Globalization;
using AForge;
using BioLib;
using ZarrNET.Core;

namespace BioImager
{
    internal static partial class CameraZarr
    {
        internal static async Task<CameraMosaicRoiData?> ReadEditableRoisAsync(string source, CancellationToken token)
        {
            string path = Path.Combine(source, BioLib.Zarr.RoiFileName);
            byte[]? sidecar = File.Exists(path) ? await File.ReadAllBytesAsync(path, token).ConfigureAwait(false) : null;
            string? labels = CameraZarrLabelReplay.HasLabels(source) ? source : null;
            string notesPath = CameraZarrRoiNotes.PathInStore(source);
            CameraZarrRoiNotes? notes = null;
            if (File.Exists(notesPath))
            {
                CameraZarrLabelReplay.CheckLocalPath(source, CameraZarrRoiNotes.RelativePath);
                notes = await CameraZarrRoiNotes.ReadAsync(notesPath, token).ConfigureAwait(false);
            }
            return sidecar == null && labels == null && notes == null ? null : new(sidecar, LabelSourcePath: labels, LinkedNotes: notes);
        }

        private static async Task WriteEditableRoisAsync(string destination, CameraMosaicRoiData? data,
            CancellationToken token, int? reverseSizeZ = null)
        {
            var prepared = CameraZarrRoiNotes.PrepareForZarr(data, token);
            if (reverseSizeZ is int sizeZ)
                prepared = CameraMosaicRois.ReverseEditableSlices(prepared, sizeZ, token);
            if (prepared?.Sidecar is byte[] sidecar)
                await File.WriteAllBytesAsync(Path.Combine(destination, BioLib.Zarr.RoiFileName), sidecar, token).ConfigureAwait(false);
            if (prepared?.LinkedNotes is { } notes)
                await notes.WriteAsync(CameraZarrRoiNotes.PathInStore(destination), token).ConfigureAwait(false);
        }

        private static object[] ExportAxes(bool hasTimeInterval, bool calibratedX, bool calibratedY, bool calibratedZ) =>
        [
            hasTimeInterval ? new { name = "t", type = "time", unit = "second" } : (object)new { name = "t", type = "time" },
            new { name = "c", type = "channel" },
            SpatialAxis("z", calibratedZ), SpatialAxis("y", calibratedY), SpatialAxis("x", calibratedX)
        ];

        private static object SpatialAxis(string name, bool calibrated) => calibrated
            ? new { name, type = "space", unit = "micrometer" }
            : new { name, type = "space" };

        private static double[] ExportTranslation(Point3D first, Point3D lowest, bool calibratedX, bool calibratedY, bool calibratedZ) =>
            [0d, 0d, AxisPosition(lowest.Z, calibratedZ), AxisPosition(first.Y, calibratedY), AxisPosition(first.X, calibratedX)];

        private static double AxisPosition(double position, bool calibrated) => calibrated && double.IsFinite(position) ? position : 0;

        private static object ExportDatasets(IReadOnlyList<ResolutionLevelDescriptor> levels, BioImageDescriptor descriptor,
            NativePyramidCopy? native, double[] translation, double timeScale, bool hasTimeInterval, bool calibratedX, bool calibratedY) =>
            levels.Select((size, level) =>
            {
                var scale = new[] { timeScale, 1d, descriptor.PhysicalSizeZ,
                    descriptor.PhysicalSizeY * size.Downsample, descriptor.PhysicalSizeX * size.Downsample };
                var (datasetScale, offset) = native?.DatasetGrid(level, scale, translation, calibratedX, calibratedY, hasTimeInterval)
                    ?? (scale, translation);
                return new
                {
                    path = level.ToString(CultureInfo.InvariantCulture),
                    coordinateTransformations = new object[]
                    {
                        new { type = "scale", scale = datasetScale },
                        new { type = "translation", translation = offset }
                    }
                };
            });

        internal static async Task<decimal> EstimateTiffLabelOutputBytesAsync(System.Drawing.Size raster, CameraNativeMosaicRois native,
            CameraZarrLabelMasks.ImageGrid grid, double pixelZ, bool pyramidal, Point3D lowestPosition, CameraReviewLabels? reviewLabels,
            double? nominal, CancellationToken token)
        {
            var masks = await CameraTiffMask.ReadAsync(native, token, grid.SizeZ, grid.SizeT)
                .ConfigureAwait(false);
            var layers = CameraTiffLabelReplay.ReadLayers(native);
            if (masks.Count == 0 && layers.Count == 0)
                return 0;

            bool calibratedX = IsCalibrated(grid.PixelX), calibratedY = IsCalibrated(grid.PixelY), calibratedZ = IsCalibrated(pixelZ);
            var image = new BioImageDescriptor(raster.Width, raster.Height,
                new ZarrNET.Core.ZCT(grid.SizeZ, checked(grid.LogicalChannels * grid.Samples), grid.SizeT))
            {
                PhysicalSizeX = calibratedX ? grid.PixelX : 1,
                PhysicalSizeY = calibratedY ? grid.PixelY : 1,
                PhysicalSizeZ = calibratedZ ? pixelZ : 1
            };
            var levels = GetLevels(raster.Width, raster.Height, pyramidal).ToArray();
            var translation = ExportTranslation(grid.Origin, lowestPosition, calibratedX, calibratedY, calibratedZ);
            bool hasTimeInterval = nominal is > 0 and < double.PositiveInfinity;
            var axes = ExportAxes(hasTimeInterval, calibratedX, calibratedY, calibratedZ);
            var datasets = ExportDatasets(levels, image, null, translation, hasTimeInterval ? nominal!.Value : 1,
                hasTimeInterval, calibratedX, calibratedY);
            return await CameraZarrLabels.EstimateOutputBytesAsync(masks, layers, image, grid.Origin, grid.Samples, levels, axes, datasets,
                token, reviewLabels).ConfigureAwait(false);
        }
    }
}
