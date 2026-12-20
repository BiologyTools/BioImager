using AForge;
using BioLib;
using Bitmap = AForge.Bitmap;

namespace BioImager
{
    internal sealed class CameraMosaicReplay
    {
        private readonly CameraSeriesPreview source;
        private readonly CameraMosaicLayout mosaic;
        private readonly CameraPixelLayout layout;

        internal CameraMosaicPlan Plan { get; }
        internal string SourcePath => source.SourcePath;
        internal int CapturedFields => mosaic.CapturedFields;
        internal bool HasPixelChecksums { get; }
        internal (int Column, int Row) FirstMissingField => Plan.Grid.GetTile(CapturedFields);
        internal Point3D FirstFieldPosition
        {
            get
            {
                var firstField = mosaic.FieldAt(0, 0);
                return new(firstField?.StageXMicrometers ?? Plan.OriginX, firstField?.StageYMicrometers ?? Plan.OriginY,
                    firstField?.StageZMicrometers ?? Plan.Focus ?? double.NaN);
            }
        }

        internal async Task<CameraMosaicRoiData?> ReadEditableRoisAsync(CancellationToken cancellationToken, bool preserveImageOrigin = false)
        {
            if (source is CameraTiffPreview tiff)
            {
                if (tiff.EditableRois is not { } rois)
                    return null;
                var (column, row) = Plan.Grid.GetTile(0);
                var first = mosaic.FieldAt(row, column);
                var origin = (preserveImageOrigin ? tiff.LabelOrigin : null)
                    ?? new PointD(first?.StageXMicrometers ?? Plan.OriginX, first?.StageYMicrometers ?? Plan.OriginY);
                return CameraMosaicRois.SynchronizeTiffRois(rois, source.PixelSizeMicrometers, origin, cancellationToken);
            }
            return await CameraZarr.ReadEditableRoisAsync(source.SourcePath, cancellationToken).ConfigureAwait(false);
        }

        internal IReadOnlyList<double?> LastFieldExposureSeconds
        {
            get
            {
                if (CapturedFields == 0)
                    return [];
                var (column, row) = Plan.Grid.GetTile(CapturedFields - 1);
                return mosaic.FieldAt(row, column)?.ExposureSeconds ?? [];
            }
        }

        internal double? LastFieldUniformExposureMilliseconds
        {
            get
            {
                var exposures = LastFieldExposureSeconds;
                if (exposures.Count == 0 || exposures.Count != source.Channels.Count || exposures[0] is not double seconds)
                    return null;

                double milliseconds = seconds * 1000;
                return double.IsFinite(milliseconds) && milliseconds > 0 && exposures.All(exposure => exposure == seconds)
                    ? milliseconds : null;
            }
        }

        internal (decimal OutputBytes, decimal PeakBytes) EstimateStorage(bool zarr, decimal recoveryAnnotationBytes = 0,
            decimal outputAnnotationBytes = 0)
        {
            int bytesPerPixel = checked(layout.OutputBytesPerPixel * source.Channels.Count);
            var (output, peak) = CameraStorageEstimate.ForSlideScans(new CameraFrameSize(Plan.FrameWidth, Plan.FrameHeight, bytesPerPixel),
                [(Plan.Grid, Plan.FieldSize)], zarr, Plan.Pyramidal);
            // Resume keeps the recovery copy until the completed image and its annotations have been written.
            return (output + outputAnnotationBytes, peak + recoveryAnnotationBytes + outputAnnotationBytes);
        }

        internal async Task<decimal> EstimateRecoveryAnnotationBytesAsync(CancellationToken token)
        {
            var data = await ReadEditableRoisAsync(token).ConfigureAwait(false);
            return await CameraMosaicRecovery.EstimateAnnotationSnapshotBytesAsync(data, token).ConfigureAwait(false);
        }

        internal Task<decimal> EstimateOutputAnnotationBytesAsync(bool zarr, CancellationToken token) =>
            source.EstimateResumeAnnotationBytesAsync(this, zarr, token);

        internal CameraExportStorageEstimates EstimateExportStorage(CameraPyramidResolution[]? nativeLevels)
        {
            int bytesPerPixel = checked(layout.OutputBytesPerPixel * source.Channels.Count);
            var estimates = CameraStorageEstimate.ForMosaicExport(new CameraFrameSize(Plan.FrameWidth, Plan.FrameHeight, bytesPerPixel),
                Plan.Grid, mosaic.RasterSize, CapturedFields);
            if (nativeLevels == null)
                return estimates;

            decimal tiffBytes = CameraStorageEstimate.ForStoredTiffLevels(nativeLevels, bytesPerPixel, 1);
            // Copied reduced levels can extend outside the captured field footprints.
            decimal zarrBytes = estimates.Flat.Zarr.OutputBytes + CameraStorageEstimate.ForStoredZarrLevels(nativeLevels.Skip(1), bytesPerPixel, 1);
            var preservedZarr = new CameraExportStorage(zarrBytes, zarrBytes);
            return estimates with
            {
                PreservedTiff = new(tiffBytes, Math.Max(tiffBytes, estimates.Flat.Tiff.PeakBytes)),
                PreservedZarr = preservedZarr,
                Pyramid = source is CameraTiffPreview ? (estimates.Pyramid.Tiff, preservedZarr) : estimates.Pyramid
            };
        }

        internal CameraMosaicReplay(CameraSeriesPreview source)
            : this(source, allowComplete: false, CancellationToken.None)
        {
        }

        private CameraMosaicReplay(CameraSeriesPreview source, bool allowComplete, CancellationToken cancellationToken)
        {
            this.source = source;
            mosaic = source.Mosaic ?? throw new InvalidDataException("The selected image does not have mosaic field metadata.");
            bool complete = mosaic.CapturedFields == mosaic.PlannedFields;
            if (complete && !allowComplete)
                throw new InvalidOperationException("All fields in this scan have been captured.");
            Plan = source.MosaicPlan ?? throw new InvalidDataException("The selected scan has no saved acquisition plan.");
            HasPixelChecksums = CameraMosaicChecksum.ValidateMetadata(source, mosaic);
            if (Plan.Version != 1 || Plan.FrameWidth <= 0 || Plan.FrameHeight <= 0 || source.SizeZ != 1 || source.SizeT != 1
                || Plan.Columns != mosaic.Columns || Plan.Rows != mosaic.Rows || (!complete && mosaic.UncapturedAreas.Count == 0)
                || !double.IsFinite(Plan.OriginX) || !double.IsFinite(Plan.OriginY)
                || Plan.Focus is not double focus || !double.IsFinite(focus)
                || !ValidSize(Plan.FieldWidth) || !ValidSize(Plan.FieldHeight)
                || Plan.AreaWidth.HasValue != Plan.AreaHeight.HasValue
                || (Plan.AreaWidth is double width && !ValidSize(width)) || (Plan.AreaHeight is double height && !ValidSize(height)))
                throw new InvalidDataException("The saved acquisition plan does not match the scan.");

            var (pixelX, pixelY) = source.PixelSizeMicrometers;
            if (!Matches(pixelX, Plan.FieldWidth / Plan.FrameWidth) || !Matches(pixelY, Plan.FieldHeight / Plan.FrameHeight)
                || Plan.Grid.GetRasterSize(Plan.FrameWidth, Plan.FrameHeight, pixelX, pixelY) != (mosaic.RasterSize.Width, mosaic.RasterSize.Height))
                throw new InvalidDataException("The scan's pixel calibration does not match its saved acquisition plan.");
            var grid = Plan.Grid;
            for (int i = 0; i < CapturedFields; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (column, row) = grid.GetTile(i);
                if (mosaic.FieldAt(row, column) is not { StageXMicrometers: double x, StageYMicrometers: double y } field
                    || !(Math.Abs(x - (Plan.OriginX + column * Plan.FieldWidth)) < Plan.FieldWidth / 2
                        && Math.Abs(y - (Plan.OriginY + row * Plan.FieldHeight)) < Plan.FieldHeight / 2))
                    throw new InvalidDataException("The saved stage positions do not match the scan's acquisition plan.");
                CameraMosaicChecksum.ValidateFieldChecksum(field, HasPixelChecksums);
            }
            layout = CameraPixelLayout.For(Plan.FrameFormat);

            static bool ValidSize(double value) => double.IsFinite(value) && value > 0;
            static bool Matches(double stored, double planned) => ValidSize(stored) && ValidSize(planned)
                && Math.Abs(stored - planned) <= Math.Max(stored, planned) * 1e-8;
        }

        internal static CameraMosaicReplay ForExport(CameraSeriesPreview source, CancellationToken cancellationToken)
        {
            var replay = new CameraMosaicReplay(source, allowComplete: true, cancellationToken);
            if (replay.CapturedFields == 0 || !replay.mosaic.HasExpectedFieldRecords)
                throw new InvalidDataException("The saved field records do not match the scan's recorded coverage.");
            return replay;
        }

        internal static async Task ExportAsync(CameraSeriesPreview source, string path, bool zarr, bool pyramidal,
            CameraPyramidResolution[]? nativeTiffLevels, CameraZarr.NativePyramidCopy? nativeZarr,
            IProgress<(string Message, long Completed, long? Total)>? progress,
            CancellationToken cancellationToken, CameraMosaicRoiData? checkpointAnnotations = null)
        {
            var replay = ForExport(source, cancellationToken);
            var plan = replay.Plan with { Pyramidal = pyramidal || nativeTiffLevels != null || nativeZarr != null };
            var editableRois = checkpointAnnotations ?? await replay.ReadEditableRoisAsync(cancellationToken,
                preserveImageOrigin: nativeTiffLevels != null || nativeZarr != null)
                .ConfigureAwait(false);

            var copying = new CameraWriteProgress(progress);
            copying.Begin("Copying acquired fields", replay.CapturedFields);
            var fields = new CameraWriteProgress.Reporter<int>(_ => copying.Advance(1));
            if (zarr)
            {
                await CameraZarr.SaveMosaicAsync(path, plan, plan.Pyramidal, ReadField, fields, cancellationToken,
                    finalizationProgress: progress, editableRois: editableRois, nativePyramid: nativeZarr).ConfigureAwait(false);
            }
            else
            {
                var writing = new CameraWriteProgress.Reporter<CameraTiffMosaicProgress>(status =>
                    progress?.Report((status.StatusText, status.Percent ?? 0, status.Percent.HasValue ? 100 : null)));
                await CameraTiff.SaveMosaicAsync(path, plan, ReadField, fields, cancellationToken, writing,
                    editableRois: editableRois, nativePyramid: nativeTiffLevels == null ? null : (source, nativeTiffLevels))
                    .ConfigureAwait(false);
            }

            async ValueTask<BioImage?> ReadField(int index) => index < replay.CapturedFields
                ? await replay.ReadFieldAsync(index, cancellationToken).ConfigureAwait(false) : null;
        }

        internal void ValidateCameraFrame(BioImage frame, CameraFrameLayout current)
        {
            if (current.Channels != source.Channels.Count)
                throw new InvalidDataException("The camera channel count does not match the original scan.");
            if (current.Width != Plan.FrameWidth || current.Height != Plan.FrameHeight || current.Format != Plan.FrameFormat)
                throw new InvalidDataException("The camera dimensions or pixel format do not match the original scan.");
            for (int c = 0; c < current.Channels; c++)
            {
                if (CameraZarr.GetChannelName(frame, c) != source.Channels[c])
                    throw new InvalidDataException($"Camera channel {c + 1} does not match the name in the original scan.");
            }
        }

        internal async Task<BioImage> ReadFieldAsync(int index, CancellationToken cancellationToken)
        {
            var (column, row) = Plan.Grid.GetTile(index);
            var field = mosaic.FieldAt(row, column) ?? throw new InvalidDataException("A previously acquired field is missing.");
            var position = new Point3D(field.StageXMicrometers ?? double.NaN, field.StageYMicrometers ?? double.NaN,
                field.StageZMicrometers ?? double.NaN);
            var frame = new BioImage("saved-camera-field");
            try
            {
                int rawPixelBytes = layout.SourceSamples * layout.SampleBytes;
                int stride = checked(Plan.FrameWidth * rawPixelBytes);
                int length = checked(stride * Plan.FrameHeight);
                var buffers = new byte[source.Channels.Count][];
                await CameraMosaicChecksum.ReadFieldAsync(source, field, layout, cancellationToken, (channel, y, pixels) =>
                {
                    var bytes = buffers[channel] ??= new byte[length];
                    Span<byte> destinationRow = bytes.AsSpan(y * stride, stride);
                    if (rawPixelBytes == layout.OutputBytesPerPixel)
                        pixels.CopyTo(destinationRow);
                    else
                        for (int x = 0; x < field.PixelWidth; x++)
                            pixels.Slice(x * layout.OutputBytesPerPixel, layout.OutputBytesPerPixel).CopyTo(destinationRow[(x * rawPixelBytes)..]);
                }).ConfigureAwait(false);

                for (int c = 0; c < source.Channels.Count; c++)
                {
                    var coordinate = new ZCT(0, c, 0);
                    var plane = new Bitmap(frame.ID, Plan.FrameWidth, Plan.FrameHeight, Plan.FrameFormat, buffers[c], coordinate, 0)
                    {
                        Plane = new CameraPlane(field.AcquisitionStartUtc)
                        {
                            Coordinate = coordinate, Location = position, Exposure = field.ExposureSeconds.ElementAtOrDefault(c) ?? 0,
                            RequestedExposureMilliseconds = field.RequestedExposureMilliseconds
                        }
                    };
                    frame.Buffers.Add(plane);
                    frame.Channels.Add(new Channel(c, plane.BitsPerPixel, plane.RGBChannelsCount) { Name = source.Channels[c] });
                }
                frame.UpdateCoords(1, source.Channels.Count, 1, BioImage.Order.CZT);
                var (pixelX, pixelY) = source.PixelSizeMicrometers;
                frame.Resolutions.Add(new Resolution(Plan.FrameWidth, Plan.FrameHeight, Plan.FrameFormat,
                    pixelX, pixelY, Plan.PixelSizeZ ?? 0, position.X, position.Y, position.Z));
                frame.Volume.Location = position;
                frame.littleEndian = true;
                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

    }
}
