using Point3D = AForge.Point3D;
using PointD = AForge.PointD;

namespace BioImager
{
    internal sealed record CameraReviewLabels(bool ReverseZ, PointD? TiffOrigin);

    internal readonly record struct CameraExportTimeRange(int Start, int Count, int SourceCount)
    {
        internal int End => Start + Count;
        internal bool IsSubset => Count != SourceCount;
        internal bool Contains(int time) => time >= Start && time < End;

        internal static CameraExportTimeRange Resolve(CameraExportTimeRange? requested, int sourceCount)
        {
            var range = requested ?? new(0, sourceCount, sourceCount);
            if (range.SourceCount != sourceCount || range.Start < 0 || range.Count <= 0 || range.Start > sourceCount - range.Count)
                throw new ArgumentOutOfRangeException(nameof(requested), "Choose a time range within the saved acquisition.");
            return range;
        }

        internal int LabelAxis(string[] axes, long[] shape)
        {
            int axis = Array.IndexOf(axes, "t");
            if (!IsSubset || axis < 0 || shape[axis] == 1)
                return -1;
            if (shape[axis] != SourceCount)
                throw new InvalidDataException("The label time axis does not match the saved acquisition.");
            return axis;
        }
    }

    internal abstract partial class CameraSeriesPreview
    {
        internal bool CanExportImage => CanExportMosaic || (!IsMosaicScan && MosaicPlan == null);
        internal bool CanPreserveExportPyramid => CanExportImage && ReducedLevels > 0;

        internal Task ExportAsync(string path, IProgress<(string Message, long Completed, long? Total)>? progress,
            CancellationToken cancellationToken, bool? pyramidal = null, bool preservePyramid = false) =>
            ExportTimeRangeAsync(path, progress, cancellationToken, pyramidal, preservePyramid, null);

        internal async Task ExportTimeRangeAsync(string path, IProgress<(string Message, long Completed, long? Total)>? progress,
            CancellationToken cancellationToken, bool? pyramidal, bool preservePyramid, CameraExportTimeRange? timeRange)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var range = ResolveExportTimeRange(timeRange);
            var (destination, zarr) = GetExportDestination(path);
            if (preservePyramid && !CanPreserveExportPyramid)
                throw new InvalidOperationException("Preserving reduced levels requires a saved image with a pyramid.");
            bool buildPyramid = (pyramidal ?? MosaicPlan?.Pyramidal ?? (ReducedLevels > 0)) && CanBuildExportPyramid(zarr);
            bool reverseZ = ExportReversesZ(destination, preservePyramid);
            var nativeTiff = !zarr && preservePyramid ? await ReadStoredPyramidAsync(cancellationToken).ConfigureAwait(false) : null;
            CameraZarr.NativePyramidCopy? nativeZarr = null;
            if (zarr && preservePyramid && this is CameraZarrPreview zarrSource)
                nativeZarr = await zarrSource.ReadNativePyramidCopyAsync(cancellationToken).ConfigureAwait(false);
            else if (zarr && (buildPyramid || preservePyramid) && this is CameraTiffPreview && ReducedLevels > 0)
                nativeZarr = new(this, await ReadStoredPyramidAsync(cancellationToken).ConfigureAwait(false), reverseZ);
            if (nativeZarr != null)
                nativeZarr.TimeRange = range;
            if (IsMosaicScan)
                await CameraMosaicReplay.ExportAsync(this, destination, zarr, buildPyramid, nativeTiff, nativeZarr, progress, cancellationToken)
                    .ConfigureAwait(false);
            else
                await ExportSeriesAsync(destination, zarr, buildPyramid, reverseZ, nativeTiff, nativeZarr, range, progress, cancellationToken)
                    .ConfigureAwait(false);
        }

        private CameraExportTimeRange ResolveExportTimeRange(CameraExportTimeRange? timeRange)
        {
            var range = CameraExportTimeRange.Resolve(timeRange, SizeT);
            if (range.IsSubset && IsMosaicScan)
                throw new NotSupportedException("A time range can only be exported from a camera series.");
            return range;
        }

        internal bool CanBuildExportPyramid(bool zarr)
        {
            if (zarr && this is CameraTiffPreview && ReducedLevels > 0)
                return true;
            var size = ImageSize;
            return zarr ? CameraZarr.GetLevels(size.Width, size.Height, pyramidal: true).Skip(1).Any()
                : CameraTiff.GetReducedSizes(size.Width, size.Height).Any();
        }

        internal (string Path, bool Zarr) GetExportDestination(string path)
        {
            if (!CanExportImage)
                throw new InvalidOperationException("The saved mosaic does not contain a complete acquisition plan and field records.");

            bool zarr = IsZarrExport(path);
            if (!zarr && !path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose an OME-TIFF or OME-Zarr filename.", nameof(path));

            path = Path.GetFullPath(path);
            CheckCopyOutsideZarrSource(path);
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("The output already exists. Choose a new path.");
            return (path, zarr);
        }

        internal bool ExportReversesZ(string path, bool preservePyramid = false)
        {
            return ShouldReverseExportZ(IsZarrExport(path), preservePyramid);
        }

        private bool ShouldReverseExportZ(bool zarr, bool preservePyramid) =>
            SizeZ > 1 && !(zarr && preservePyramid && this is CameraZarrPreview) && HasAscendingZ() != zarr;

        private static bool IsZarrExport(string path) => path.EndsWith(".ome.zarr", StringComparison.OrdinalIgnoreCase);

        private bool HasAscendingZ()
        {
            double? firstFocus = GetPlaneDetails(0, 0, 0).Focus;
            double? lastFocus = GetPlaneDetails(SizeZ - 1, 0, 0).Focus;
            return firstFocus is double first && lastFocus is double last && first != last
                ? first < last : this is CameraZarrPreview;
        }

        internal Task<CameraExportStorageEstimates> EstimateExportStorageAsync(CancellationToken cancellationToken) =>
            EstimateTimeRangeExportStorageAsync(null, cancellationToken);

        internal async Task<CameraExportStorageEstimates> EstimateTimeRangeExportStorageAsync(CameraExportTimeRange? timeRange,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var range = ResolveExportTimeRange(timeRange);
            var nativeLevels = CanPreserveExportPyramid || (this is CameraTiffPreview && ReducedLevels > 0)
                ? await ReadStoredPyramidAsync(cancellationToken).ConfigureAwait(false) : null;
            if (IsMosaicScan)
            {
                var mosaic = CameraMosaicReplay.ForExport(this, cancellationToken);
                return mosaic.EstimateExportStorage(nativeLevels);
            }

            var pixel = new System.Drawing.Rectangle(0, 0, 1, 1);
            var layout = await ReadExportPixelLayoutAsync(0, range.Start, pixel, cancellationToken).ConfigureAwait(false);
            var dimensions = ImageSize;
            var frame = new CameraFrameSize(dimensions.Width, dimensions.Height, checked(layout.OutputBytesPerPixel * Channels.Count));
            long frames = (long)SizeZ * range.Count;
            CameraExportStorage? preservedZarr = nativeLevels == null ? null
                : EstimateStored(CameraStorageEstimate.ForStoredZarrLevels(nativeLevels, frame.BytesPerPixel, frames));
            return new(
                (Estimate(omeZarr: false, pyramidal: false), Estimate(omeZarr: true, pyramidal: false)),
                (Estimate(omeZarr: false, pyramidal: true), Estimate(omeZarr: true, pyramidal: true)))
            {
                PreservedTiff = nativeLevels == null ? null
                    : EstimateStored(CameraStorageEstimate.ForStoredTiffLevels(nativeLevels, frame.BytesPerPixel, frames)),
                PreservedZarr = preservedZarr
            };

            CameraExportStorage Estimate(bool omeZarr, bool pyramidal)
            {
                return omeZarr && pyramidal && this is CameraTiffPreview && preservedZarr is { } stored
                    ? stored : EstimateStored(CameraStorageEstimate.ForSeries(frame, frames, omeZarr, pyramidal));
            }

            static CameraExportStorage EstimateStored(decimal bytes) => new(bytes, bytes);
        }

        private async Task<CameraPixelLayout> ReadExportPixelLayoutAsync(int z, int t, System.Drawing.Rectangle pixel,
            CancellationToken cancellationToken)
        {
            await using var reader = CreateReader();
            await using var blocks = reader.ReadRegionRowsAsync(z, 0, t, pixel, 1, cancellationToken).GetAsyncEnumerator();
            if (!await blocks.MoveNextAsync().ConfigureAwait(false))
                throw new InvalidDataException("The saved image has no readable pixels for the storage estimate.");
            return blocks.Current.Layout;
        }

        private async Task ExportSeriesAsync(string path, bool zarr, bool pyramidal, bool reverseZ, CameraPyramidResolution[]? nativeTiffLevels,
            CameraZarr.NativePyramidCopy? nativeZarr, CameraExportTimeRange range,
            IProgress<(string Message, long Completed, long? Total)>? progress, CancellationToken cancellationToken)
        {
            var checksums = ReadPlaneChecksums();
            var series = new CameraSeries(SizeZ, range.Count, ZSpacingMicrometers,
                TimeSpan.FromSeconds(RequestedIntervalSeconds ?? 0), RequestedExposureMilliseconds)
            {
                NominalTimeIntervalSeconds = NominalIntervalSeconds != RequestedIntervalSeconds ? NominalIntervalSeconds : null,
                RecoveryMetadata = range.IsSubset ? null : RecoveryMetadata,
                StackRecoveryMetadata = StackRecoveryMetadata
            };

            var rois = CameraMosaicRois.CropTimepoints(await ReadSeriesExportRoisAsync(cancellationToken).ConfigureAwait(false),
                range, cancellationToken);
            var layout = this is CameraTiffPreview tiffSource ? tiffSource.ReadPixelLayout()
                : await ReadExportPixelLayoutAsync(0, range.Start, new System.Drawing.Rectangle(0, 0, 1, 1), cancellationToken)
                    .ConfigureAwait(false);
            if (zarr)
            {
                await CameraZarr.ExportReviewedSeriesAsync(path, this, series, layout, pyramidal, reverseZ, checksums,
                    rois, nativeZarr, range, progress, cancellationToken).ConfigureAwait(false);
                return;
            }
            await CameraTiff.ExportReviewedSeriesAsync(path, this, series, layout, pyramidal, reverseZ, checksums,
                rois, nativeTiffLevels, range, progress, cancellationToken).ConfigureAwait(false);
        }

        internal Point3D ExportImageOrigin(Point3D fallback)
        {
            if (this is CameraZarrPreview zarr)
            {
                var (x, y) = zarr.LabelOriginMicrometers;
                return new(double.IsFinite(x) ? x : fallback.X, double.IsFinite(y) ? y : fallback.Y, fallback.Z);
            }
            return this is CameraTiffPreview { LabelOrigin: PointD xy } ? new(xy.X, xy.Y, fallback.Z) : fallback;
        }

        internal CameraCapturePlane GetExportPlane(int z, int c, int t)
        {
            var plane = GetPlaneDetails(z, c, t);
            return new(plane.Elapsed, plane.Exposure is > 0 and < double.PositiveInfinity ? plane.Exposure : null,
                plane.Focus, plane.StageX, plane.StageY);
        }

        private Task<CameraMosaicRoiData?> ReadSeriesExportRoisAsync(CancellationToken token)
        {
            if (this is CameraZarrPreview)
                return CameraZarr.ReadEditableRoisAsync(SourcePath, token);
            if (this is not CameraTiffPreview { EditableRois: { } rois })
                return Task.FromResult<CameraMosaicRoiData?>(null);

            var plane = GetExportPlane(0, 0, 0);
            var origin = ExportImageOrigin(new(plane.StageX ?? 0, plane.StageY ?? 0, plane.Focus ?? 0));
            var (pixelX, pixelY) = PixelSizeMicrometers;
            // An uncalibrated source can still project shapes on its pixel grid.
            var spacing = (pixelX is > 0 and < double.PositiveInfinity ? pixelX : 1,
                pixelY is > 0 and < double.PositiveInfinity ? pixelY : 1);
            return Task.FromResult<CameraMosaicRoiData?>(CameraMosaicRois.SynchronizeTiffRois(rois, spacing,
                new(double.IsFinite(origin.X) ? origin.X : 0, double.IsFinite(origin.Y) ? origin.Y : 0), token));
        }

        internal Task<decimal> EstimateExportAnnotationBytesAsync(bool zarr, bool pyramidal, bool preservePyramid, CancellationToken token) =>
            EstimateAnnotationBytesAsync(zarr, pyramidal, preservePyramid, IsMosaicScan ? CameraMosaicReplay.ForExport(this, token) : null,
                resuming: false, token);

        internal Task<decimal> EstimateTimeRangeExportAnnotationBytesAsync(bool zarr, bool pyramidal, bool preservePyramid,
            CameraExportTimeRange? timeRange, CancellationToken token) =>
            EstimateAnnotationBytesAsync(zarr, pyramidal, preservePyramid, IsMosaicScan ? CameraMosaicReplay.ForExport(this, token) : null,
                resuming: false, token, timeRange);

        internal Task<decimal> EstimateResumeAnnotationBytesAsync(CameraMosaicReplay replay, bool zarr, CancellationToken token) =>
            EstimateAnnotationBytesAsync(zarr, replay.Plan.Pyramidal, preservePyramid: false, replay, resuming: true, token);

        private async Task<decimal> EstimateAnnotationBytesAsync(bool zarr, bool pyramidal, bool preservePyramid,
            CameraMosaicReplay? mosaic, bool resuming, CancellationToken token, CameraExportTimeRange? timeRange = null)
        {
            token.ThrowIfCancellationRequested();
            var range = ResolveExportTimeRange(timeRange);
            bool reverseZ = ShouldReverseExportZ(zarr, preservePyramid);
            bool nativeTiffToZarr = !resuming && zarr && this is CameraTiffPreview && ReducedLevels > 0 && (pyramidal || preservePyramid);
            var editable = mosaic == null ? await ReadSeriesExportRoisAsync(token).ConfigureAwait(false) : await mosaic.ReadEditableRoisAsync(token,
                preserveImageOrigin: preservePyramid || nativeTiffToZarr).ConfigureAwait(false);
            if (mosaic == null)
                editable = CameraMosaicRois.CropTimepoints(editable, range, token);
            var seriesLabels = mosaic == null ? new CameraReviewLabels(reverseZ, (this as CameraTiffPreview)?.LabelOrigin) : null;
            string? labelPath = editable?.LabelSourcePath;
            bool includePyramid = preservePyramid || (pyramidal && CanBuildExportPyramid(zarr));

            if (zarr && labelPath != null)
            {
                var levels = CameraZarr.GetLevels(ImageSize.Width, ImageSize.Height, includePyramid).ToArray();
                return await CameraZarrRoiNotes.MeasureZarrRoisAsync(editable, token, reverseZ ? SizeZ : null).ConfigureAwait(false)
                    + await CameraZarrLabelReplay.EstimateOutputBytesAsync(labelPath, levels, token, reverseZ, preservePyramid,
                        fromSnapshot: resuming, timeRange: range)
                        .ConfigureAwait(false);
            }
            if (editable == null)
                return 0;

            int samples = this switch
            {
                CameraTiffPreview tiff => tiff.ReadPixelLayout().OutputSamples,
                CameraZarrPreview zarrSource => zarrSource.SamplesPerChannel,
                _ => throw new NotSupportedException("The saved image has no supported sample layout.")
            };
            var first = mosaic?.FirstFieldPosition ?? Position(GetExportPlane(reverseZ ? 0 : SizeZ - 1, 0, range.Start));
            if (zarr)
            {
                decimal bytes = await CameraZarrRoiNotes.MeasureZarrRoisAsync(editable, token, reverseZ ? SizeZ : null).ConfigureAwait(false);
                var native = editable.Native;
                if (native == null)
                    return bytes;
                var origin = mosaic == null || nativeTiffToZarr ? ExportImageOrigin(first) : first;
                var lowest = mosaic?.FirstFieldPosition ?? Position(GetExportPlane(reverseZ ? SizeZ - 1 : 0, 0, range.Start));
                var (x, y) = PixelSizeMicrometers;
                var labelGrid = new CameraZarrLabelMasks.ImageGrid(x, y, origin, Channels.Count, samples, SizeZ, range.Count);
                return bytes + await CameraZarr.EstimateTiffLabelOutputBytesAsync(ImageSize, native, labelGrid, ZSpacingMicrometers,
                    includePyramid, lowest,
                    seriesLabels, mosaic == null ? NominalIntervalSeconds ?? RequestedIntervalSeconds : null, token).ConfigureAwait(false);
            }

            var tiffOrigin = mosaic == null ? ExportImageOrigin(Position(GetExportPlane(reverseZ ? SizeZ - 1 : 0, 0, range.Start)))
                : preservePyramid ? ExportImageOrigin(first) : first;
            var (pixelX, pixelY) = PixelSizeMicrometers;
            if (mosaic != null)
                (pixelX, pixelY) = (mosaic.Plan.FieldWidth / mosaic.Plan.FrameWidth, mosaic.Plan.FieldHeight / mosaic.Plan.FrameHeight);
            var grid = new CameraZarrLabelMasks.ImageGrid(pixelX, pixelY, tiffOrigin, Channels.Count, samples, SizeZ, range.Count);
            return await CameraTiff.EstimateAnnotationBytesAsync(editable, grid, reverseZ, token, fromSnapshot: resuming,
                timeRange: range).ConfigureAwait(false);

            static Point3D Position(CameraCapturePlane plane) => new(plane.StageX ?? double.NaN, plane.StageY ?? double.NaN, plane.Focus ?? double.NaN);
        }

        internal CameraExportStorage WithExportAnnotationBytes(CameraExportStorage image, decimal annotationBytes, bool zarr, bool pyramidal) =>
            CameraStorageEstimate.WithOutputAnnotations(image, annotationBytes, IsMosaicScan && !zarr && !pyramidal);

        private async Task<CameraPyramidResolution[]> ReadStoredPyramidAsync(CancellationToken cancellationToken)
        {
            var levels = new CameraPyramidResolution[ReducedLevels + 1];
            levels[0] = new(ImageSize, 1, 1);
            for (int level = 1; level < levels.Length; level++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                levels[level] = await ReadPyramidResolutionAsync(level, 0, 0, 0).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return levels;
        }
    }
}
