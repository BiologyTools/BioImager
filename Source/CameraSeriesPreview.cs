using System.Buffers.Binary;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using RectangleD = AForge.RectangleD;

namespace BioImager
{
    internal readonly record struct CameraVerificationLocation(int Z, int Channel, int T, int Level, (int Row, int Column)? Field = null);
    internal readonly record struct CameraPyramidResolution(Size RasterSize, double DownsampleX, double DownsampleY)
    {
        internal (double? X, double? Y) StoredPixelSizeMicrometers { get; init; }
        internal (double X, double Y) SourceOrigin { get; init; }

        internal (double X, double Y) PixelSizeMicrometers(double baseX, double baseY) =>
            (StoredPixelSizeMicrometers.X ?? baseX * DownsampleX, StoredPixelSizeMicrometers.Y ?? baseY * DownsampleY);
    }

    internal sealed record CameraVerificationFailure(string Message, CameraVerificationLocation Location);

    internal sealed record CameraFieldSource(string Dataset, int Row, int Column, int PixelX, int PixelY,
        double? OriginXMicrometers, double? OriginYMicrometers)
    {
        internal const string AnnotationNamespace = "urn:bioimager:source-field:1";

        internal string Describe() => FormattableString.Invariant(
            $"Field row {Row + 1}, column {Column + 1} from {Dataset}. Source pixel origin ({PixelX}, {PixelY}).");
    }

    internal class CameraSeriesReader(CameraSeriesPreview source) : IAsyncDisposable
    {
        internal virtual IAsyncEnumerable<(byte[] Samples, CameraPixelLayout Layout, int Rows)> ReadRegionRowsAsync(int z, int c, int t,
            Rectangle region, int rowsPerBlock, CancellationToken cancellationToken, bool alignChunkRows = true, int level = 0) =>
            source.ReadRegionRowsAsync(z, c, t, region, rowsPerBlock, cancellationToken, level);

        internal virtual IAsyncEnumerable<CameraPyramidChecksums.RowBlock> ReadPyramidRowsAsync(int level, int z, int c, int t,
            CancellationToken cancellationToken) => source.ReadPyramidRowsAsync(level, z, c, t, cancellationToken);

        public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed class CameraMosaicLayout
    {
        private readonly Dictionary<(int Row, int Column), CameraMosaicField> fields;
        private readonly Size size;
        private readonly Size pitch;

        private CameraMosaicLayout(Dictionary<(int Row, int Column), CameraMosaicField> fields, Size size, Size pitch,
            long records, int? declaredCaptured, int? declaredPlanned)
        {
            this.fields = fields;
            this.size = size;
            this.pitch = pitch;
            HasExpectedFieldRecords = records == CapturedFields && declaredCaptured == CapturedFields && declaredPlanned == PlannedFields;
            UncapturedAreas = FindUncapturedAreas();
        }

        internal int Rows => 1 + (size.Height - 1) / pitch.Height;
        internal int Columns => 1 + (size.Width - 1) / pitch.Width;
        internal int CapturedFields => fields.Count;
        internal IReadOnlyCollection<CameraMosaicField> FieldRecords => fields.Values;
        internal bool HasExpectedFieldRecords { get; }
        internal long PlannedFields => (long)Rows * Columns;
        internal Size RasterSize => size;
        internal IReadOnlyList<Rectangle> UncapturedAreas { get; }

        internal static CameraMosaicLayout? Create(IEnumerable<CameraMosaicField> source, Size size, int? declaredCaptured, int? declaredPlanned)
        {
            var fields = new Dictionary<(int Row, int Column), CameraMosaicField>();
            long records = 0;
            foreach (var field in source)
            {
                records++;
                if (field.Row >= 0 && field.Column >= 0 && field.PixelX >= 0 && field.PixelY >= 0
                    && field.PixelWidth > 0 && field.PixelHeight > 0
                    && field.PixelWidth <= size.Width - field.PixelX && field.PixelHeight <= size.Height - field.PixelY)
                    fields.TryAdd((field.Row, field.Column), field);
            }
            if (!fields.TryGetValue((0, 0), out var first) || first.PixelX != 0 || first.PixelY != 0)
                return null;

            var pitch = new Size(first.PixelWidth, first.PixelHeight);
            foreach (var field in fields.Values)
            {
                if (field.PixelX != (long)field.Column * pitch.Width || field.PixelY != (long)field.Row * pitch.Height
                    || field.PixelWidth != Math.Min(pitch.Width, size.Width - field.PixelX)
                    || field.PixelHeight != Math.Min(pitch.Height, size.Height - field.PixelY))
                    return null;
            }
            return new CameraMosaicLayout(fields, size, pitch, records, declaredCaptured, declaredPlanned);
        }

        internal CameraMosaicField? FieldAt(int row, int column) =>
            fields.TryGetValue((row, column), out var field) ? field : null;

        internal CameraMosaicField? FieldAt(Point pixel) =>
            CellAt(pixel) is { } cell ? FieldAt(cell.Row, cell.Column) : null;

        internal (int Row, int Column)? CellAt(Point pixel) =>
            (uint)pixel.X < size.Width && (uint)pixel.Y < size.Height
                ? (pixel.Y / pitch.Height, pixel.X / pitch.Width) : null;

        internal Rectangle CellBounds(int row, int column)
        {
            int x = column * pitch.Width;
            int y = row * pitch.Height;
            return new Rectangle(x, y, Math.Min(pitch.Width, size.Width - x), Math.Min(pitch.Height, size.Height - y));
        }

        private IReadOnlyList<Rectangle> FindUncapturedAreas()
        {
            if (CapturedFields == PlannedFields)
                return [];

            // An interrupted serpentine scan has one partially covered row followed by wholly absent rows.
            int columns = Columns;
            if (fields.Keys.Any(cell => (long)cell.Row * columns
                + (cell.Row % 2 == 0 ? cell.Column : columns - 1 - cell.Column) >= CapturedFields))
                return [];

            int row = CapturedFields / columns;
            int inRow = CapturedFields % columns;
            var areas = new List<Rectangle>(2);
            if (inRow > 0)
            {
                int y = row * pitch.Height;
                int height = Math.Min(pitch.Height, size.Height - y);
                if (row % 2 == 0)
                    areas.Add(new Rectangle(inRow * pitch.Width, y, size.Width - inRow * pitch.Width, height));
                else
                    areas.Add(new Rectangle(0, y, (columns - inRow) * pitch.Width, height));
                row++;
            }
            if (row < Rows)
                areas.Add(new Rectangle(0, row * pitch.Height, size.Width, size.Height - row * pitch.Height));
            return areas;
        }
    }

    internal sealed class CameraRegionPreview(Bitmap image, Rectangle bounds, CameraPixelLayout layout, byte[] samples)
    {
        internal Bitmap Image { get; } = image;
        internal Rectangle Bounds { get; } = bounds;

        internal (int First, int? Green, int? Blue) ReadPixel(Point position)
        {
            if (!Bounds.Contains(position))
                throw new ArgumentOutOfRangeException(nameof(position), "The pixel is outside the visible region.");
            int offset = ((position.Y - Bounds.Y) * Bounds.Width + (position.X - Bounds.X)) * layout.OutputBytesPerPixel;
            int first = ReadSample(offset);
            return layout.OutputSamples == 1
                ? (first, null, null)
                : (first, ReadSample(offset + layout.SampleBytes), ReadSample(offset + 2 * layout.SampleBytes));

            int ReadSample(int index) => layout.SampleBytes == 1 ? samples[index]
                : BinaryPrimitives.ReadUInt16LittleEndian(samples.AsSpan(index, 2));
        }
    }

    internal abstract partial class CameraSeriesPreview
    {
        private const string BatchIndexHeader = "output_relative_path,source_dataset,field_row_1based,field_column_1based,"
            + "source_x_0based_px,source_y_0based_px,width_px,height_px,pixel_size_x_um,pixel_size_y_um,"
            + "stage_x_um,stage_y_um,stage_z_um,z_slice_1based,time_point_1based";
        private const string PyramidIndexColumn = "pyramidal";
        private const string AcquisitionMetadataHeader = "source_dataset,time_point_1based,z_slice_1based,channel_1based,channel_name,"
            + "field_row_1based,field_column_1based,acquisition_start_utc,field_start_utc,elapsed_s,exposure_ms,focus_um,"
            + "stage_x_um,stage_y_um,requested_exposure_ms,requested_interval_s";

        protected readonly record struct PlaneDetails(double? Elapsed, double? Exposure, double? Focus, double? StageX, double? StageY);

        protected CameraSeriesPreview(string path) => SourcePath = path;

        internal string SourcePath { get; }
        internal string? Description { get; private protected set; }
        internal DateTimeOffset? AcquisitionStartUtc { get; private protected set; }
        internal double? RequestedIntervalSeconds { get; private protected set; }
        internal double? RequestedExposureMilliseconds { get; private protected set; }
        internal CameraTimeLapseRecoveryMetadata? RecoveryMetadata { get; private protected set; }
        internal CameraStackRecoveryMetadata? StackRecoveryMetadata { get; private protected set; }
        internal (double X, double Y) PixelSizeMicrometers { get; private protected set; } = (double.NaN, double.NaN);
        internal double ZSpacingMicrometers { get; private protected set; } = double.NaN;
        internal abstract int SizeZ { get; }
        internal abstract int SizeT { get; }
        internal abstract Size ImageSize { get; }
        internal abstract int ReducedLevels { get; }
        internal virtual int InitialZ => 0;
        internal abstract IReadOnlyList<string> Channels { get; }
        internal CameraMosaicLayout? Mosaic { get; private protected set; }
        internal CameraMosaicPlan? MosaicPlan { get; private protected set; }
        internal CameraPlaneChecksums? PlaneChecksums { get; private protected set; }
        internal CameraPyramidChecksums? PyramidChecksums { get; private protected set; }
        internal bool IsMosaicScan => Mosaic != null || MosaicPlan?.PixelChecksumAlgorithm != null;
        internal bool HasPartialSlideScan => MosaicPlan != null && Mosaic is { } mosaic && mosaic.CapturedFields < mosaic.PlannedFields;
        internal bool CanExportMosaic => MosaicPlan is { Version: 1 } && Mosaic is { CapturedFields: > 0, HasExpectedFieldRecords: true }
            && SizeZ == 1 && SizeT == 1;
        internal bool CanRebuildPyramid => (ReducedLevels > 0 || PyramidChecksums != null)
            && (PlaneChecksums != null || MosaicPlan?.PixelChecksumAlgorithm != null
                || Mosaic?.FieldRecords.Any(record => record.PixelSha256 != null) == true);
        internal bool HasTiming => SizeT > 1 && (NominalIntervalSeconds != null || HasMeasuredTimes);
        protected abstract bool HasMeasuredTimes { get; }
        protected abstract double? NominalIntervalSeconds { get; }

        internal abstract ValueTask<(Bitmap Image, RectangleD SourceBounds)> RenderAsync(int z, int c, int t, int maxEdge,
            CancellationToken cancellationToken, int? level = null);
        internal abstract IAsyncEnumerable<(byte[] Samples, CameraPixelLayout Layout, int Rows)> ReadRegionRowsAsync(
            int z, int c, int t, Rectangle region, int rowsPerBlock, CancellationToken cancellationToken, int level = 0);
        internal abstract IAsyncEnumerable<CameraPyramidChecksums.RowBlock> ReadPyramidRowsAsync(int level, int z, int c, int t,
            CancellationToken cancellationToken);
        protected abstract ValueTask<CameraPyramidResolution> ReadPyramidResolutionAsync(int level, int z, int c, int t);
        internal virtual CameraSeriesReader CreateReader() => new(this);
        protected abstract PlaneDetails GetPlaneDetails(int z, int c, int t);

        internal static async Task<CameraSeriesPreview> OpenAsync(string path) => Directory.Exists(path)
            ? await CameraZarrPreview.OpenAsync(path).ConfigureAwait(false)
            : await Task.Run(() => new CameraTiffPreview(path)).ConfigureAwait(false);

        internal async Task<int?> MatchCopyResolutionAsync(CameraSeriesPreview copy, int level, int sourceZ, int copyZ, int c, int t)
        {
            if ((uint)level > ReducedLevels || ImageSize != copy.ImageSize || (uint)sourceZ >= SizeZ || (uint)copyZ >= copy.SizeZ
                || (uint)c >= Channels.Count || (uint)c >= copy.Channels.Count || (uint)t >= SizeT || (uint)t >= copy.SizeT
                || !SameCalibration(PixelSizeMicrometers.X, copy.PixelSizeMicrometers.X)
                || !SameCalibration(PixelSizeMicrometers.Y, copy.PixelSizeMicrometers.Y))
                return null;
            if (level == 0)
                return 0;
            if (copy.ReducedLevels == 0
                || await TryReadPyramidResolutionAsync(level, sourceZ, c, t).ConfigureAwait(false) is not { } selected)
                return null;

            if (level <= copy.ReducedLevels && await MatchesAsync(level).ConfigureAwait(false))
                return level;
            for (int candidate = 1; candidate <= copy.ReducedLevels; candidate++)
                if (candidate != level && await MatchesAsync(candidate).ConfigureAwait(false))
                    return candidate;
            return null;

            async Task<bool> MatchesAsync(int candidate) =>
                await copy.TryReadPyramidResolutionAsync(candidate, copyZ, c, t).ConfigureAwait(false) is { } resolution
                && SameScale(selected.DownsampleX, resolution.DownsampleX) && SameScale(selected.DownsampleY, resolution.DownsampleY)
                && Math.Abs(selected.SourceOrigin.X - resolution.SourceOrigin.X) <= 1e-8
                && Math.Abs(selected.SourceOrigin.Y - resolution.SourceOrigin.Y) <= 1e-8
                && SameSpacing(selected, resolution)
                // Equal sample spacing can still leave one extra pixel at the right or bottom edge.
                && Math.Abs(selected.RasterSize.Width - resolution.RasterSize.Width) <= 1
                && Math.Abs(selected.RasterSize.Height - resolution.RasterSize.Height) <= 1;

            bool SameSpacing(CameraPyramidResolution first, CameraPyramidResolution second)
            {
                var (x, y) = first.PixelSizeMicrometers(PixelSizeMicrometers.X, PixelSizeMicrometers.Y);
                var (otherX, otherY) = second.PixelSizeMicrometers(copy.PixelSizeMicrometers.X, copy.PixelSizeMicrometers.Y);
                return SameCalibration(x, otherX) && SameCalibration(y, otherY);
            }

            static bool SameCalibration(double left, double right) => (double.IsNaN(left) && double.IsNaN(right)) || SameScale(left, right);
            static bool SameScale(double left, double right) =>
                double.IsFinite(left) && double.IsFinite(right) && left > 0 && right > 0
                && Math.Abs(left - right) <= Math.Max(left, right) * 1e-8;
        }

        internal async ValueTask<CameraPyramidResolution?> TryReadPyramidResolutionAsync(int level, int z, int c, int t)
        {
            if ((uint)level > ReducedLevels || (uint)z >= SizeZ || (uint)c >= Channels.Count || (uint)t >= SizeT)
                return null;
            if (level == 0)
                return new(ImageSize, 1, 1);
            try
            {
                return await ReadPyramidResolutionAsync(level, z, c, t).ConfigureAwait(false);
            }
            catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) || ex is System.Text.Json.JsonException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not read the saved pyramid resolution. {ex.Message}");
                return null;
            }
        }

        internal Task RebuildPyramidAsync(string path, IProgress<(string Message, long Completed, long? Total)>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            path = GetPyramidRebuildDestination(path);
            return this is CameraZarrPreview zarr ? CameraZarr.RebuildPyramidAsync(zarr, path, progress, cancellationToken)
                : CameraTiff.RebuildPyramidAsync((CameraTiffPreview)this, path, progress, cancellationToken);
        }

        internal decimal EstimatePyramidRebuildBytes(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return this is CameraZarrPreview zarr ? CameraZarr.EstimatePyramidRebuildBytes(zarr, cancellationToken)
                : CameraTiff.EstimatePyramidRebuildBytes((CameraTiffPreview)this);
        }

        internal string GetPyramidRebuildDestination(string path)
        {
            if (!CanRebuildPyramid)
                throw new InvalidOperationException("Rebuilding a saved pyramid requires full-resolution pixel checksums.");
            path = Path.GetFullPath(path);
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("An item already exists at the copy path. Choose a new name.");
            if (this is CameraZarrPreview)
            {
                if (!path.EndsWith(".ome.zarr", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose a copy path ending in .ome.zarr.", nameof(path));
                CheckCopyOutsideZarrSource(path);
            }
            else if (!path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a copy path ending in .ome.tif or .ome.tiff.", nameof(path));
            return path;
        }

        internal void CheckCopyOutsideZarrSource(string path)
        {
            if (this is not CameraZarrPreview)
                return;
            string sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(SourcePath)) + Path.DirectorySeparatorChar;
            if (path.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a copy path outside the source Zarr dataset.", nameof(path));
        }

        internal async Task VerifyRebuildBaseAsync(CameraWriteProgress progress, CancellationToken cancellationToken)
        {
            await using var reader = CreateReader();
            var size = ImageSize;
            progress.Begin("Checking full-resolution pixels", checked((long)size.Width * size.Height * SizeZ * SizeT * Channels.Count));
            var result = await (IsMosaicScan ? VerifyMosaicAsync(null, cancellationToken, progress.Advance, reader: reader)
                : VerifySeriesAsync(null, cancellationToken, progress.Advance, reader: reader)).ConfigureAwait(false);
            if (result.Checked == 0)
                throw new InvalidDataException("Full-resolution pixel checksums are unavailable.");
            if (result.Failed > 0)
                throw new InvalidDataException($"Full-resolution verification failed. {result.FirstFailure?.Message}");
            if (Mosaic is { } mosaic && mosaic.CapturedFields < mosaic.PlannedFields)
            {
                if (mosaic.UncapturedAreas.Count == 0)
                    throw new InvalidDataException("Full-resolution verification failed. The scan has unexpected field coverage.");
                foreach (var area in mosaic.UncapturedAreas)
                for (int c = 0; c < Channels.Count; c++)
                for (int x = area.X; x < area.Right;)
                {
                    int width = Math.Min(4096, area.Right - x);
                    var stripe = new Rectangle(x, area.Y, width, area.Height);
                    int read = 0;
                    await foreach (var (pixels, layout, rows) in reader.ReadRegionRowsAsync(0, c, 0, stripe,
                        CameraPyramidChecksums.RowsPerBlock(width), cancellationToken).ConfigureAwait(false))
                    {
                        if (rows <= 0 || rows > stripe.Height - read || pixels.LongLength != (long)width * rows * layout.OutputBytesPerPixel
                            || pixels.AsSpan().ContainsAnyExcept((byte)0))
                            throw new InvalidDataException($"Full-resolution verification failed. Unexpected pixels in uncaptured area for channel {c + 1}.");
                        read += rows;
                        progress.Advance((long)width * rows);
                    }
                    if (read != stripe.Height)
                        throw new InvalidDataException("Full-resolution verification failed. Missing rows in uncaptured area.");
                    x += width;
                }
            }
        }

        internal async Task<(int Checked, int Failed, CameraVerificationFailure? FirstFailure)> VerifyMosaicAsync(IProgress<int>? progress,
            CancellationToken cancellationToken, Action<long>? pixelsRead = null, Action<CameraVerificationFailure>? reportFailure = null,
            CameraSeriesReader? reader = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Mosaic is not { } mosaic)
            {
                if (MosaicPlan?.PixelChecksumAlgorithm != null)
                    throw new InvalidDataException("The saved field records are missing or unreadable.");
                return default;
            }
            if (!CameraMosaicChecksum.ValidateMetadata(this, mosaic))
                return default;

            await using var ownedReader = reader == null ? CreateReader() : null;
            reader ??= ownedReader!;
            CameraPixelLayout? layout = MosaicPlan is { } plan ? CameraPixelLayout.For(plan.FrameFormat) : null;
            int inspected = 0;
            int failed = 0;
            CameraVerificationFailure? firstFailure = null;
            foreach (var field in mosaic.FieldRecords.OrderBy(field => field.Row).ThenBy(field => field.Column))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    CameraMosaicChecksum.ValidateFieldChecksum(field, required: true);
                    await CameraMosaicChecksum.ReadFieldAsync(this, field, layout, cancellationToken, pixelsRead: pixelsRead, reader: reader)
                        .ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    failed++;
                    var failure = new CameraVerificationFailure(ex.Message, new(0, 0, 0, 0, (field.Row, field.Column)));
                    firstFailure ??= failure;
                    reportFailure?.Invoke(failure);
                }
                inspected++;
                progress?.Report(inspected);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (inspected, failed, firstFailure);
        }

        internal async Task<(int Checked, int Failed, CameraVerificationFailure? FirstFailure)> VerifySeriesAsync(IProgress<int>? progress,
            CancellationToken cancellationToken, Action<long>? pixelsRead = null, Action<CameraVerificationFailure>? reportFailure = null,
            CameraSeriesReader? reader = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadPlaneChecksums() is not { } timepoints)
                return default;

            await using var ownedReader = reader == null ? CreateReader() : null;
            reader ??= ownedReader!;
            int inspected = 0;
            int failed = 0;
            CameraVerificationFailure? firstFailure = null;
            var bounds = new Rectangle(Point.Empty, ImageSize);
            for (int t = 0; t < SizeT; t++)
            for (int z = 0; z < SizeZ; z++)
            for (int c = 0; c < Channels.Count; c++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? expected = timepoints[t][z * Channels.Count + c];
                try
                {
                    if (!CameraPixelChecksum.IsValid(expected))
                        throw new InvalidDataException("The saved pixel checksum is missing or invalid.");
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await CameraPixelChecksum.ReadPlaneAsync(reader, z, c, t, bounds, null, hash, cancellationToken,
                        pixelsRead: pixelsRead).ConfigureAwait(false);
                    if (!CameraPixelChecksum.Matches(hash, expected))
                        throw new InvalidDataException("The saved pixels failed their checksum.");
                }
                catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex))
                {
                    failed++;
                    var failure = new CameraVerificationFailure(
                        $"Time point {t + 1}, Z slice {z + 1}, channel {c + 1} ({Channels[c]}). {ex.Message}", new(z, c, t, 0));
                    firstFailure ??= failure;
                    reportFailure?.Invoke(failure);
                }
                inspected++;
                progress?.Report(inspected);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (inspected, failed, firstFailure);
        }

        private List<string?[]>? ReadPlaneChecksums()
        {
            if (PlaneChecksums is not { } checksums)
                return null;
            if (checksums.Algorithm != CameraPixelChecksum.Algorithm)
                throw new InvalidDataException("The series uses an invalid or unsupported plane checksum format.");
            int planesPerTimepoint = checked(SizeZ * Channels.Count);
            if (checksums.Timepoints is not { } timepoints || timepoints.Count != SizeT
                || timepoints.Any(timepoint => timepoint?.Length != planesPerTimepoint))
                throw new InvalidDataException("The saved plane checksums do not match the series dimensions.");
            return timepoints;
        }

        internal async Task<(int Checked, int Failed, CameraVerificationFailure? FirstFailure)> VerifyPyramidAsync(IProgress<int>? progress,
            CancellationToken cancellationToken, Action<CameraVerificationFailure>? reportFailure = null, CameraSeriesReader? reader = null,
            Action<long>? pixelsRead = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadPyramidChecksumLevels() is not { } levels)
                return default;

            await using var ownedReader = reader == null ? CreateReader() : null;
            reader ??= ownedReader!;
            int inspected = 0;
            int failed = 0;
            CameraVerificationFailure? firstFailure = null;
            foreach (var (level, index) in levels.Select((level, index) => (level, index + 1)))
            {
                var size = new Size(level.Width, level.Height);
                for (int t = 0; t < SizeT; t++)
                for (int z = 0; z < SizeZ; z++)
                for (int c = 0; c < Channels.Count; c++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        string expected = level.Timepoints![t][z * Channels.Count + c];
                        if (!CameraPixelChecksum.IsValid(expected))
                            throw new InvalidDataException("The pyramid checksum is missing or invalid.");
                        var (digest, _) = await CameraPyramidChecksums.DigestAsync(reader.ReadPyramidRowsAsync(index, z, c, t, cancellationToken),
                            size, cancellationToken, pixelsRead).ConfigureAwait(false);
                        if (!string.Equals(digest, expected, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The saved pixels failed their checksum.");
                    }
                    catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex))
                    {
                        failed++;
                        var failure = new CameraVerificationFailure(
                            $"Pyramid level {index}, time point {t + 1}, Z slice {z + 1}, channel {c + 1} ({Channels[c]}). {ex.Message}", new(z, c, t, index));
                        firstFailure ??= failure;
                        reportFailure?.Invoke(failure);
                    }
                    inspected++;
                    progress?.Report(inspected);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (inspected, failed, firstFailure);
        }

        internal IReadOnlyList<CameraPyramidChecksums.Level>? ReadPyramidChecksumLevels()
        {
            if (PyramidChecksums is not { } checksums)
                return null;
            if (checksums.Algorithm != CameraPixelChecksum.Algorithm)
                throw new InvalidDataException("The image uses an invalid or unsupported pyramid checksum format.");
            int planes = checked(SizeZ * Channels.Count);
            if (checksums.Levels is not { Count: > 0 } levels || levels.Count != ReducedLevels
                || levels.Any(level => level == null || level.Width <= 0 || level.Height <= 0
                    || level.Timepoints?.Count != SizeT || level.Timepoints.Any(point => point?.Length != planes)))
                throw new InvalidDataException("The saved pyramid checksums do not match the image dimensions or number of levels.");
            return levels;
        }

        internal async ValueTask<CameraRegionPreview> RenderRegionAsync(int z, int c, int t, Rectangle region,
            CancellationToken cancellationToken)
        {
            await foreach (var (samples, layout, _) in ReadRegionRowsAsync(z, c, t, region, region.Height, cancellationToken)
                .ConfigureAwait(false))
            {
                var image = CreateBitmap(samples, region.Size, layout, cancellationToken);
                return new CameraRegionPreview(image, region, layout, samples);
            }
            throw new InvalidDataException("The selected area contains no image rows.");
        }

        internal async Task ExportAcquisitionMetadataAsync(string path, CancellationToken cancellationToken,
            Action<(long Rows, long Total, bool Publishing)>? reportProgress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsMosaicScan && Mosaic == null)
                throw new InvalidDataException("The saved mosaic does not contain readable field metadata.");
            path = Path.GetFullPath(path);
            if (!string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a filename ending in .csv.", nameof(path));
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("An item already exists at the metadata export path. Choose a new name.");

            long total = checked((Mosaic is { } mosaic ? mosaic.FieldRecords.Count : (long)SizeZ * SizeT) * Channels.Count);
            long written = 0;
            reportProgress?.Invoke((0, total, false));

            string staging = Path.Combine(Path.GetDirectoryName(path)!, $".bioimager-metadata-{Guid.NewGuid():N}.tmp");
            bool staged = false;
            try
            {
                await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.Asynchronous))
                {
                    staged = true;
                    await using var csv = new StreamWriter(file, new UTF8Encoding(true), 4096, leaveOpen: true) { NewLine = "\r\n" };
                    await csv.WriteLineAsync(AcquisitionMetadataHeader.AsMemory(), cancellationToken).ConfigureAwait(false);
                    foreach (string row in AcquisitionMetadataRows())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await csv.WriteLineAsync(row.AsMemory(), cancellationToken).ConfigureAwait(false);
                        written++;
                        reportProgress?.Invoke((written, total, false));
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                reportProgress?.Invoke((written, total, true));
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staging, path);
            }
            finally
            {
                if (staged)
                    File.Delete(staging);
            }
        }

        private IEnumerable<string> AcquisitionMetadataRows()
        {
            string source = EscapeCsvText(Path.GetFileName(Path.TrimEndingDirectorySeparator(SourcePath)));
            string acquired = Timestamp(AcquisitionStartUtc);
            string[] channelNames = Channels.Select(EscapeCsvText).ToArray();
            if (Mosaic is { } mosaic)
            {
                foreach (var field in mosaic.FieldRecords.OrderBy(field => field.Row).ThenBy(field => field.Column))
                for (int c = 0; c < channelNames.Length; c++)
                {
                    double? exposure = field.ExposureSeconds.ElementAtOrDefault(c);
                    yield return string.Join(',', source, "", "", Index(c), channelNames[c], Index(field.Row), Index(field.Column),
                        acquired, Timestamp(field.AcquisitionStartUtc), "", Number(exposure * 1000), Number(field.StageZMicrometers),
                        Number(field.StageXMicrometers), Number(field.StageYMicrometers), Number(field.RequestedExposureMilliseconds), "");
                }
                yield break;
            }

            string requestedExposure = Number(RequestedExposureMilliseconds);
            string requestedInterval = Number(RequestedIntervalSeconds);
            for (int t = 0; t < SizeT; t++)
            for (int z = 0; z < SizeZ; z++)
            for (int c = 0; c < channelNames.Length; c++)
            {
                PlaneDetails plane = GetPlaneDetails(z, c, t);
                yield return string.Join(',', source, Index(t), Index(z), Index(c), channelNames[c], "", "",
                    acquired, "", Number(plane.Elapsed), Number(plane.Exposure * 1000), Number(plane.Focus),
                    Number(plane.StageX), Number(plane.StageY), requestedExposure, requestedInterval);
            }

            static string Index(int zeroBased) => (zeroBased + 1).ToString(CultureInfo.InvariantCulture);
            static string Timestamp(DateTimeOffset? value) => value?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? "";
            static string Number(double? value) => value is double number && double.IsFinite(number)
                ? number.ToString("R", CultureInfo.InvariantCulture) : "";
        }

        internal static string EscapeCsvText(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            var trimmed = value.AsSpan().TrimStart();
            // Keep dataset names, channel names and diagnostics literal in spreadsheet viewers.
            if (!trimmed.IsEmpty && trimmed[0] is '=' or '+' or '-' or '@')
                value = "'" + value;
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }

        internal async Task ExportFieldAsync(string path, int row, int column, int z, int t, CancellationToken cancellationToken,
            bool pyramidal = false, IProgress<(string Message, long Completed, long? Total)>? phaseProgress = null)
        {
            if (Mosaic?.FieldAt(row, column) is not { } field)
                throw new InvalidOperationException("The selected field has no recorded bounds.");
            await using var reader = CreateReader();
            await WriteFieldAsync(path, reader, field, z, t, pyramidal, FieldProgress(field, phaseProgress), cancellationToken)
                .ConfigureAwait(false);
        }

        private Task WriteFieldAsync(string path, CameraSeriesReader reader, CameraMosaicField field, int z, int t, bool pyramidal,
            CameraWriteProgress work, CancellationToken cancellationToken) => path.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase)
            ? CameraZarr.ExportMosaicFieldAsync(path, this, reader, field, z, t, pyramidal, work, cancellationToken)
            : CameraTiff.ExportMosaicFieldAsync(path, this, reader, field, z, t, pyramidal, work, cancellationToken);

        private static CameraWriteProgress FieldProgress(CameraMosaicField field, IProgress<(string Message, long Completed, long? Total)>? progress) =>
            new(progress, $"Field {field.Row + 1}, {field.Column + 1} · ");

        internal IncrementalHash? CreateFieldChecksum(CameraMosaicField field)
        {
            if (SizeZ != 1 || SizeT != 1 || Mosaic is not { } mosaic || !CameraMosaicChecksum.ValidateMetadata(this, mosaic))
                return null;
            CameraMosaicChecksum.ValidateFieldChecksum(field, required: true);
            return IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }

        internal (double? X, double? Y) MosaicOffsetMicrometers(int pixelX, int pixelY) =>
            (Offset(pixelX, PixelSizeMicrometers.X), Offset(pixelY, PixelSizeMicrometers.Y));

        private static double? Offset(int pixel, double micrometersPerPixel)
        {
            double offset = pixel * micrometersPerPixel;
            return micrometersPerPixel > 0 && double.IsFinite(offset) ? offset : null;
        }

        internal CameraFieldSource GetFieldSource(CameraMosaicField field)
        {
            var (x, y) = MosaicOffsetMicrometers(field.PixelX, field.PixelY);
            return new(Path.GetFileName(Path.TrimEndingDirectorySeparator(SourcePath)),
                field.Row, field.Column, field.PixelX, field.PixelY, x, y);
        }

        private string FieldExportStem
        {
            get
            {
                string name = Path.GetFileNameWithoutExtension(Path.TrimEndingDirectorySeparator(SourcePath));
                return name.EndsWith(".ome", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
            }
        }

        internal string FieldExportFileName(int row, int column, bool omeZarr = false) =>
            $"{FieldExportStem}-field-{row + 1}-{column + 1}{(omeZarr ? ".ome.zarr" : ".ome.tif")}";

        internal string BatchIndexFileName => $"{FieldExportStem}-field-index.csv";

        internal string BatchSelectionFileName => $"{FieldExportStem}-field-selection.csv";

        internal Task<(int Fields, decimal? PixelBytes, ulong? AvailableBytes)> EstimateFieldExportAsync(string path,
            int row, int column, int z, int t, bool pyramidal, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Mosaic?.FieldAt(row, column) is not { } field)
                throw new InvalidOperationException("The selected field has no recorded bounds.");
            string destination = Path.GetFullPath(path);
            if (Path.Exists(destination))
                throw new IOException("An item already exists at the export path. Choose a new filename.");
            string folder = Path.GetDirectoryName(destination)!;
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException("Choose an existing folder for the field export.");
            return EstimateFieldsAsync(folder, [(field, destination)], z, t,
                destination.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase), pyramidal, cancellationToken);
        }

        internal async Task<(int Fields, decimal? PixelBytes, ulong? AvailableBytes)> EstimateFieldBatchAsync(string directory,
            IReadOnlyCollection<(int Row, int Column)>? selection, int z, int t,
            bool includeIndex, bool resume, bool omeZarr, bool pyramidal, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destination = GetBatchDestination(directory, selection, resume);
            var (indexPath, selectionPath) = GetBatchPaths(destination, includeIndex || resume);
            var batch = await PlanFieldBatchAsync(destination, selection, z, t, resume, omeZarr, pyramidal,
                indexPath, selectionPath, cancellationToken).ConfigureAwait(false);
            return await EstimateFieldsAsync(destination, batch.Pending, batch.Z, batch.T, batch.OmeZarr, batch.Pyramidal, cancellationToken)
                .ConfigureAwait(false);
        }

        private async Task<(int Fields, decimal? PixelBytes, ulong? AvailableBytes)> EstimateFieldsAsync(string destination,
            IReadOnlyList<(CameraMosaicField Field, string Path)> fields, int z, int t, bool omeZarr, bool pyramidal,
            CancellationToken cancellationToken)
        {
            decimal? bytes = fields.Count == 0 ? 0 : null;
            if (fields.Count > 0)
            {
                try
                {
                    // Probe the selected plane through the export reader to get its decoded sample layout.
                    var first = fields[0].Field;
                    var pixel = new Rectangle(first.PixelX, first.PixelY, 1, 1);
                    var layout = await ReadExportPixelLayoutAsync(z, t, pixel, cancellationToken).ConfigureAwait(false);
                    bytes = fields.Sum(output => CameraStorageEstimate.ForSeries(
                        new CameraFrameSize(output.Field.PixelWidth, output.Field.PixelHeight, layout.OutputBytesPerPixel),
                        Channels.Count, omeZarr, pyramidal));
                }
                catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) ||
                    ex is ArgumentException or NotSupportedException or OverflowException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not estimate field pixel storage. {ex.Message}");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (fields.Count, bytes, CameraStorageEstimate.AvailableBytes(destination));
        }

        private static string GetBatchDestination(string directory, IReadOnlyCollection<(int Row, int Column)>? selection, bool resume)
        {
            if (selection?.Count == 0 || (selection == null && !resume))
                throw new ArgumentException("Select at least one field to export.", nameof(selection));
            string destination = Path.GetFullPath(directory);
            if (!Directory.Exists(destination))
                throw new DirectoryNotFoundException("Choose an existing folder for the batch export.");
            return destination;
        }

        private (string? Index, string? Selection) GetBatchPaths(string destination, bool hasIndex) => hasIndex
            ? (Path.Combine(destination, BatchIndexFileName), Path.Combine(destination, BatchSelectionFileName))
            : (null, null);

        internal Task<(int Written, int AlreadySaved)> ResumeSavedBatchAsync(string directory,
            IProgress<(int Completed, int Total, bool Verifying)>? progress, CancellationToken cancellationToken,
            IProgress<(string Message, long Completed, long? Total)>? phaseProgress = null) =>
            ExportFieldsAsync(directory, null, 0, 0, progress, cancellationToken, resume: true, phaseProgress: phaseProgress);

        internal async Task<(int Written, int AlreadySaved)> ExportFieldsAsync(string directory,
            IReadOnlyCollection<(int Row, int Column)>? selection, int z, int t,
            IProgress<(int Completed, int Total, bool Verifying)>? progress,
            CancellationToken cancellationToken, bool includeIndex = false, bool resume = false, bool omeZarr = false,
            bool pyramidal = false, IProgress<(string Message, long Completed, long? Total)>? phaseProgress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destination = GetBatchDestination(directory, selection, resume);
            var (indexPath, selectionPath) = GetBatchPaths(destination, includeIndex || resume);

            // Hold the same lock from initial selection publication through index publication and subsequent resumes.
            using var indexLock = indexPath == null ? null : new FileStream(indexPath + ".lock", FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var batch = await PlanFieldBatchAsync(destination, selection, z, t, resume, omeZarr, pyramidal,
                indexPath, selectionPath, cancellationToken).ConfigureAwait(false);
            (z, t, pyramidal) = (batch.Z, batch.T, batch.Pyramidal);
            var outputs = batch.Pending;
            var existing = batch.Existing;

            await using var reader = CreateReader();
            if (existing.Count > 0)
            {
                int verified = 0;
                progress?.Report((verified, existing.Count, Verifying: true));
                foreach (var (field, path) in existing)
                {
                    await VerifySavedFieldAsync(reader, field, path, z, t, pyramidal, FieldProgress(field, phaseProgress), cancellationToken)
                        .ConfigureAwait(false);
                    verified++;
                    progress?.Report((verified, existing.Count, Verifying: true));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!resume && selectionPath != null)
                await WriteBatchFieldsAsync(selectionPath, outputs, z, t, pyramidal, originalIndex: null).ConfigureAwait(false);

            int completed = 0;
            Exception? exportFailure = null;
            try
            {
                if (outputs.Count > 0)
                    progress?.Report((0, outputs.Count, Verifying: false));
                foreach (var (field, path) in outputs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await WriteFieldAsync(path, reader, field, z, t, pyramidal, FieldProgress(field, phaseProgress), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new IOException($"Could not export field {field.Row + 1}, {field.Column + 1}. {ex.Message}", ex);
                    }
                    completed++;
                    progress?.Report((completed, outputs.Count, Verifying: false));
                }
            }
            catch (Exception ex) when (indexPath != null)
            {
                exportFailure = ex;
                throw;
            }
            finally
            {
                if (indexPath != null && (completed > 0 || batch.Recovered > 0))
                {
                    try
                    {
                        // Keep the index for files that were published before cancellation or a failed field.
                        var published = existing.Concat(outputs.Take(completed))
                            .OrderBy(output => output.Field.Row).ThenBy(output => output.Field.Column);
                        if (!cancellationToken.IsCancellationRequested)
                            new CameraWriteProgress(phaseProgress).Begin("Saving batch CSV index");
                        await WriteBatchFieldsAsync(indexPath, published, z, t, pyramidal, batch.OriginalIndex).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        string message = $"Could not save the CSV index. {ex.Message}";
                        if (exportFailure != null)
                            throw new IOException($"{exportFailure.Message} {message}", new AggregateException(exportFailure, ex));
                        throw new IOException(message, ex);
                    }
                }
            }
            return (completed, batch.AlreadySaved);
        }

        private sealed record FieldBatchPlan(int Z, int T, bool OmeZarr, bool Pyramidal, byte[]? OriginalIndex,
            List<(CameraMosaicField Field, string Path)> Pending, List<(CameraMosaicField Field, string Path)> Existing,
            int AlreadySaved, int Recovered);

        private async Task<FieldBatchPlan> PlanFieldBatchAsync(string destination,
            IReadOnlyCollection<(int Row, int Column)>? selection, int z, int t, bool resume, bool omeZarr, bool pyramidal,
            string? indexPath, string? selectionPath, CancellationToken cancellationToken)
        {
            if (!resume && indexPath != null && (File.Exists(indexPath) || Directory.Exists(indexPath)
                || File.Exists(selectionPath) || Directory.Exists(selectionPath)))
                throw new IOException("A batch index or selection already exists. Choose Resume or select another folder.");

            var planned = new HashSet<(int Row, int Column)>();
            byte[]? originalIndex = null;
            var existing = new Dictionary<(int Row, int Column), (CameraMosaicField Field, string Path)>();
            if (resume)
            {
                bool? savedFormat = null;
                bool? savedPyramid = null;
                if (Directory.Exists(selectionPath) || Directory.Exists(indexPath))
                    throw new IOException("A folder occupies the expected CSV index or selection path.");
                if (File.Exists(selectionPath))
                {
                    var plan = ReadBatchFields(await File.ReadAllBytesAsync(selectionPath, cancellationToken).ConfigureAwait(false),
                        destination, "saved batch selection", selection == null ? null : (z, t), null, null, cancellationToken);
                    if (plan.Fields.Count == 0)
                        throw new InvalidDataException("The saved batch selection contains no fields.");
                    foreach (var (field, _) in plan.Fields)
                        planned.Add((field.Row, field.Column));
                    savedFormat = plan.OmeZarr;
                    savedPyramid = plan.Pyramidal;
                    if (selection == null)
                    {
                        selection = planned;
                        (z, t) = plan.Plane;
                    }
                }
                if (selection == null)
                    throw new IOException($"Choose a folder containing {BatchSelectionFileName} to resume the saved batch.");
                if (File.Exists(indexPath))
                {
                    originalIndex = await File.ReadAllBytesAsync(indexPath, cancellationToken).ConfigureAwait(false);
                    var entries = ReadBatchFields(originalIndex, destination, "CSV index", (z, t), savedFormat, savedPyramid, cancellationToken);
                    savedFormat = entries.OmeZarr;
                    savedPyramid = entries.Pyramidal;
                    foreach (var (field, path) in entries.Fields)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (FieldOutputExists(path, savedFormat ?? omeZarr))
                            existing.Add((field.Row, field.Column), (field, path));
                    }
                }
                else if (planned.Count == 0)
                    throw new IOException($"Choose a folder containing {BatchIndexFileName} to resume the batch.");
                omeZarr = savedFormat ?? omeZarr;
                pyramidal = savedPyramid ?? pyramidal;
            }

            var outputs = new List<(CameraMosaicField Field, string Path)>(selection!.Count);
            int alreadySaved = 0;
            int recovered = 0;
            foreach (var (row, column) in selection.Distinct().OrderBy(field => field.Row).ThenBy(field => field.Column))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Mosaic?.FieldAt(row, column) is not { } field)
                    throw new InvalidOperationException($"Field {row + 1}, {column + 1} has no recorded bounds.");
                if (existing.ContainsKey((row, column)))
                {
                    alreadySaved++;
                    continue;
                }
                string path = Path.Combine(destination, FieldExportFileName(row, column, omeZarr));
                if (planned.Contains((row, column)) && FieldOutputExists(path, omeZarr))
                {
                    // A field may have been published before an interrupted process could update the index.
                    existing.Add((row, column), (field, path));
                    alreadySaved++;
                    recovered++;
                    continue;
                }
                if (File.Exists(path) || Directory.Exists(path))
                    throw new IOException($"{Path.GetFileName(path)} already exists. Choose another folder or remove that field from the batch.");
                outputs.Add((field, path));
            }

            return new FieldBatchPlan(z, t, omeZarr, pyramidal, originalIndex, outputs, existing.Values.ToList(), alreadySaved, recovered);
        }

        private static bool FieldOutputExists(string path, bool omeZarr)
        {
            if (omeZarr ? File.Exists(path) : Directory.Exists(path))
                throw new IOException($"An item of the wrong type occupies the field export path {Path.GetFileName(path)}.");
            return omeZarr ? Directory.Exists(path) : File.Exists(path);
        }

        private ((int Z, int T) Plane, bool? OmeZarr, bool Pyramidal, List<(CameraMosaicField Field, string Path)> Fields)
            ReadBatchFields(byte[] contents, string directory, string name, (int Z, int T)? plane, bool? omeZarr,
                bool? savedPyramid, CancellationToken cancellationToken)
        {
            using var data = new MemoryStream(contents, writable: false);
            using var csv = new TextFieldParser(data) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
            csv.SetDelimiters(",");
            var fields = new List<(CameraMosaicField Field, string Path)>();
            var positions = new HashSet<(int Row, int Column)>();
            bool pyramidal;
            try
            {
                var header = csv.ReadFields();
                pyramidal = header?.LastOrDefault() == PyramidIndexColumn;
                if (header == null || !header.SequenceEqual(BatchHeader(pyramidal).Split(',')))
                    throw new InvalidDataException($"The {name} has an unexpected header.");
                if (savedPyramid.HasValue && savedPyramid.Value != pyramidal)
                    throw new InvalidDataException($"The {name} does not match the saved pyramid setting.");
                while (!csv.EndOfData)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long line = csv.LineNumber;
                    var values = csv.ReadFields()!;
                    if (values.Length != header.Length || !ReadCoordinate(values[2], out int row)
                        || !ReadCoordinate(values[3], out int column) || Mosaic?.FieldAt(row, column) is not { } field
                        || !positions.Add((field.Row, field.Column)))
                        throw new InvalidDataException($"The {name} has an invalid or repeated field on line {line}.");
                    if (plane == null)
                    {
                        if (!ReadCoordinate(values[13], out int z) || z >= SizeZ || !ReadCoordinate(values[14], out int t) || t >= SizeT)
                            throw new InvalidDataException($"The {name} has an invalid Z slice or time point on line {line}.");
                        plane = (z, t);
                    }
                    // The relative path stores the format in existing TIFF indexes and in new Zarr indexes.
                    omeZarr ??= values[0] == $"./{FieldExportFileName(field.Row, field.Column, omeZarr: true)}";
                    string path = Path.Combine(directory, FieldExportFileName(field.Row, field.Column, omeZarr.Value));
                    if (!values.SequenceEqual(BatchIndexColumns(field, path, plane.Value.Z, plane.Value.T, pyramidal)))
                        throw new InvalidDataException($"Line {line} of the {name} does not match this mosaic and selected plane.");
                    fields.Add((field, path));
                }
            }
            catch (MalformedLineException ex)
            {
                throw new InvalidDataException($"The {name} has an invalid record on line {ex.LineNumber}.", ex);
            }
            return (plane.GetValueOrDefault(), omeZarr, pyramidal, fields);

            static bool ReadCoordinate(string value, out int coordinate)
            {
                bool valid = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out coordinate) && coordinate > 0;
                coordinate--;
                return valid;
            }
        }

        private async Task VerifySavedFieldAsync(CameraSeriesReader reader, CameraMosaicField field, string path, int z, int t,
            bool pyramidal, CameraWriteProgress work, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool omeZarr = path.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase);
            string savedField = $"saved {(omeZarr ? "Zarr" : "TIFF")} {Path.GetFileName(path)}";
            string message = $"The {savedField} does not match its source field.";
            try
            {
                var saved = await OpenAsync(path).ConfigureAwait(false);
                var bounds = new Rectangle(field.PixelX, field.PixelY, field.PixelWidth, field.PixelHeight);
                var local = new Rectangle(Point.Empty, bounds.Size);
                if (saved.ImageSize != bounds.Size || saved.SizeZ != 1 || saved.SizeT != 1 || !saved.Channels.SequenceEqual(Channels)
                    || !saved.PixelSizeMicrometers.Equals(PixelSizeMicrometers)
                    || saved.Description != GetFieldSource(field).Describe())
                    throw new InvalidDataException(message);

                // Use the same row boundaries for TIFF and Zarr and keep only two blocks in memory.
                const int rowsPerBlock = 128;
                var planeChecksums = saved.ReadPlaneChecksums()?[0];
                using var hash = planeChecksums == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[]? packedRow = null;
                await using var savedReader = saved.CreateReader();
                work.Begin("Comparing full-resolution pixels", checked((long)bounds.Width * bounds.Height * Channels.Count));
                for (int c = 0; c < Channels.Count; c++)
                {
                    await using var source = reader.ReadRegionRowsAsync(z, c, t, bounds, rowsPerBlock, cancellationToken).GetAsyncEnumerator();
                    await using var output = savedReader.ReadRegionRowsAsync(0, c, 0, local, rowsPerBlock, cancellationToken).GetAsyncEnumerator();
                    while (await source.MoveNextAsync().ConfigureAwait(false))
                    {
                        if (!await output.MoveNextAsync().ConfigureAwait(false))
                            throw new InvalidDataException(message);
                        var (samples, layout, rows) = source.Current;
                        var (savedSamples, savedLayout, savedRows) = output.Current;
                        if (rows != savedRows || layout.SampleBytes != savedLayout.SampleBytes
                            || layout.OutputSamples != savedLayout.OutputSamples || !samples.AsSpan().SequenceEqual(savedSamples))
                            throw new InvalidDataException(message);
                        if (hash != null)
                            CameraPixelChecksum.AppendDecodedRows(hash, null, savedSamples, savedLayout,
                                checked(local.Width * savedLayout.OutputBytesPerPixel), ref packedRow, cancellationToken);
                        work.Advance((long)local.Width * rows);
                    }
                    if (await output.MoveNextAsync().ConfigureAwait(false))
                        throw new InvalidDataException(message);
                    if (hash != null && !CameraPixelChecksum.Matches(hash, planeChecksums![c]))
                        throw new InvalidDataException($"{message} The checksum for channel {c + 1} is invalid.");
                }
                if (pyramidal)
                {
                    var reduced = (omeZarr ? CameraZarr.GetLevels(bounds.Width, bounds.Height, true).Skip(1)
                        .Select(level => (Width: level.SizeX, Height: level.SizeY))
                        : CameraTiff.GetReducedSizes(bounds.Width, bounds.Height)).ToArray();
                    if (saved.ReducedLevels != reduced.Length)
                        throw new InvalidDataException($"{message} The saved pyramid is incomplete or invalid.");
                    if (reduced.Length > 0)
                        work.Begin("Checking saved pyramid pixels", checked(reduced.Sum(level => (long)level.Width * level.Height) * Channels.Count));
                    var verified = await saved.VerifyPyramidAsync(null, cancellationToken, reader: savedReader, pixelsRead: work.Advance)
                        .ConfigureAwait(false);
                    if (verified.Checked != (long)reduced.Length * Channels.Count || verified.Failed != 0)
                        throw new InvalidDataException($"{message} The saved pyramid is incomplete or invalid.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not InvalidDataException)
            {
                throw new IOException($"Could not verify the {savedField}. {ex.Message}", ex);
            }
        }

        private async Task WriteBatchFieldsAsync(string path, IEnumerable<(CameraMosaicField Field, string Path)> outputs,
            int z, int t, bool pyramidal, byte[]? originalIndex)
        {
            string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".bioimager-index-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await using (var csv = new StreamWriter(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { NewLine = "\r\n" })
                {
                    await csv.WriteLineAsync(BatchHeader(pyramidal)).ConfigureAwait(false);
                    foreach (var (field, output) in outputs)
                    {
                        var columns = BatchIndexColumns(field, output, z, t, pyramidal);
                        columns[0] = Quote(columns[0]);
                        columns[1] = Quote(columns[1]);
                        await csv.WriteLineAsync(string.Join(',', columns)).ConfigureAwait(false);
                    }
                }
                if (originalIndex != null && !(await File.ReadAllBytesAsync(path).ConfigureAwait(false)).AsSpan().SequenceEqual(originalIndex))
                    throw new IOException("The existing CSV index changed during export.");
                File.Move(temporary, path, overwrite: originalIndex != null);
            }
            finally
            {
                File.Delete(temporary);
            }

            static string Quote(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
        }

        private static string BatchHeader(bool pyramidal) => pyramidal ? $"{BatchIndexHeader},{PyramidIndexColumn}" : BatchIndexHeader;

        private string[] BatchIndexColumns(CameraMosaicField field, string output, int z, int t, bool pyramidal)
        {
            // The ./ prefix keeps names beginning with a spreadsheet formula character as relative paths.
            string[] columns = [$"./{Path.GetFileName(output)}", $"./{Path.GetFileName(Path.TrimEndingDirectorySeparator(SourcePath))}",
                Integer(field.Row + 1), Integer(field.Column + 1), Integer(field.PixelX), Integer(field.PixelY),
                Integer(field.PixelWidth), Integer(field.PixelHeight), Number(PixelSizeMicrometers.X), Number(PixelSizeMicrometers.Y),
                Number(field.StageXMicrometers), Number(field.StageYMicrometers), Number(field.StageZMicrometers),
                Integer(z + 1), Integer(t + 1)];
            return pyramidal ? [.. columns, "true"] : columns;

            static string Integer(int value) => value.ToString(CultureInfo.InvariantCulture);
            static string Number(double? value) => value is double number && double.IsFinite(number)
                ? number.ToString("R", CultureInfo.InvariantCulture) : string.Empty;
        }

        protected static double ToMicrometers(double? value, string? unit)
        {
            double scale = value.GetValueOrDefault() * MicrometersPerUnit(unit);
            return double.IsFinite(scale) && scale > 0 ? scale : double.NaN;
        }

        // OME-XML uses symbols and OME-Zarr uses names. SI symbols are case-sensitive.
        internal static double MicrometersPerUnit(string? unit) => unit?.Trim() switch
        {
            "yoctometer" or "ym" => 1e-18,
            "zeptometer" or "zm" => 1e-15,
            "attometer" or "am" => 1e-12,
            "femtometer" or "fm" => 1e-9,
            "picometer" or "pm" => 1e-6,
            "angstrom" or "Å" => 1e-4,
            "nanometer" or "nm" => 1e-3,
            "micrometer" or "µm" or "μm" or "um" => 1,
            "millimeter" or "mm" => 1e3,
            "centimeter" or "cm" => 1e4,
            "decimeter" or "dm" => 1e5,
            "meter" or "m" => 1e6,
            "decameter" or "dam" => 1e7,
            "hectometer" or "hm" => 1e8,
            "kilometer" or "km" => 1e9,
            "megameter" or "Mm" => 1e12,
            "gigameter" or "Gm" => 1e15,
            "terameter" or "Tm" => 1e18,
            "petameter" or "Pm" => 1e21,
            "exameter" or "Em" => 1e24,
            "zettameter" or "Zm" => 1e27,
            "yottameter" or "Ym" => 1e30,
            "inch" or "in" => 25_400,
            "line" or "li" => 25_400d / 12,
            "thou" => 25.4,
            "foot" or "ft" => 304_800,
            "yard" or "yd" => 914_400,
            "mile" or "mi" => 1_609_344_000,
            "point" or "pt" => 25_400d / 72,
            "astronomical unit" or "ua" => 1.495978707e17,
            "light year" or "ly" => 9.4607304725808e21,
            "parsec" or "pc" => 3.0856775814913673e22,
            _ => double.NaN
        };

        internal double GetPlaybackDelay(int z, int c, int t, double speed, double fallbackSeconds)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(t);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(t, SizeT - 1);
            if (speed == 0)
                return 1; // The fixed one-frame-per-second mode does not use capture times.
            double? start = GetPlaneDetails(z, c, t).Elapsed;
            double? next = GetPlaneDetails(z, c, t + 1).Elapsed;
            double? delta = start >= 0 && next > start ? next - start : null;
            double interval = delta ?? NominalIntervalSeconds ?? fallbackSeconds;
            return interval / speed;
        }

        internal string DescribePlane(int z, int c, int t)
        {
            var plane = GetPlaneDetails(z, c, t);
            var values = new List<string>(6);
            if (AcquisitionStartUtc is { } started)
                values.Add(CameraPlane.DescribeAcquisitionStart(started));
            if (RecoveryMetadata is { } recovery)
                values.Add(recovery.Describe());
            if (StackRecoveryMetadata is { } stack)
                values.Add(stack.Describe());
            if (plane.Elapsed is double elapsed)
                values.Add($"Elapsed {elapsed:G6} s");
            if (RequestedIntervalSeconds is double requested)
                values.Add($"Requested interval {requested:G6} s");
            if (plane.Exposure is double exposure)
                values.Add($"Exposure {exposure * 1000:G6} ms");
            if (RequestedExposureMilliseconds is double requestedExposure)
                values.Add($"Requested exposure {requestedExposure:G6} ms");
            if (plane.Focus is double focus)
                values.Add($"Focus {focus:G6} µm");
            if (plane.StageX.HasValue || plane.StageY.HasValue)
            {
                var xy = new List<string>(2);
                if (plane.StageX is double x)
                    xy.Add($"X {x:G6}");
                if (plane.StageY is double y)
                    xy.Add($"Y {y:G6}");
                values.Add($"Stage {string.Join(", ", xy)} µm");
            }
            return string.Join("   ·   ", values);
        }

        protected static void ValidateRegion(Rectangle region, Size image)
        {
            if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0
                || region.Width > image.Width - region.X || region.Height > image.Height - region.Y)
                throw new ArgumentOutOfRangeException(nameof(region), "The requested area is outside the image.");
        }

        protected static Bitmap CreateBitmap(byte[] pixels, Size size, CameraPixelLayout layout, CancellationToken cancellationToken)
        {
            int width = size.Width, height = size.Height;
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                var target = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
                try
                {
                    var row = new byte[width * 4];
                    int bands = layout.OutputSamples;
                    int sampleBytes = layout.SampleBytes;
                    for (int y = 0, source = sampleBytes - 1; y < height; y++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // The display bitmap uses the most significant byte. The region retains the complete samples.
                        for (int x = 0; x < row.Length; x += 4, source += layout.OutputBytesPerPixel)
                        {
                            row[x] = pixels[source + (bands - 1) * sampleBytes];
                            row[x + 1] = pixels[source + bands / 2 * sampleBytes];
                            row[x + 2] = pixels[source];
                            row[x + 3] = 255;
                        }
                        Marshal.Copy(row, 0, IntPtr.Add(target.Scan0, y * target.Stride), row.Length);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(target);
                }
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
    }
}
