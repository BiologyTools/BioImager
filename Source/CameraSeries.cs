using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace BioImager
{
    internal sealed class CameraPlane : AForge.Plane
    {
        private readonly bool hasElapsedTime;
        internal DateTimeOffset? AcquisitionStartUtc { get; }
        internal double? ElapsedSeconds => hasElapsedTime ? Delta : null;
        internal double? RequestedExposureMilliseconds { get; set; }

        internal CameraPlane(DateTimeOffset? acquisitionStartUtc, double? elapsedSeconds = null)
        {
            AcquisitionStartUtc = acquisitionStartUtc;
            hasElapsedTime = elapsedSeconds.HasValue;
            Delta = elapsedSeconds.GetValueOrDefault();
        }

        internal static string DescribeAcquisitionStart(DateTimeOffset started) =>
            $"Started {started.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)}";

        internal static DateTimeOffset? ReadAcquisitionStart(string? value)
        {
            string? timestamp = value?.Trim();
            if (string.IsNullOrEmpty(timestamp) || !timestamp.Contains('T'))
                return null;
            bool hasTimezone = timestamp.EndsWith('Z')
                || (timestamp.Length > 6 && timestamp[^6] is '+' or '-' && timestamp[^3] == ':');
            return hasTimezone && DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal, out var acquired) ? acquired : null;
        }
    }

    /// <summary>A Z-stack was interrupted and its captured slices were saved.</summary>
    public sealed class CameraStackInterruptedException : IOException
    {
        public string FilePath { get; }
        public long UncompressedBytes { get; }
        public int CapturedSlices { get; }
        public int PlannedSlices { get; }
        public int FailedZSlice { get; }
        public double? RequestedFocusMicrometers { get; }

        internal CameraStackInterruptedException(string filePath, long uncompressedBytes, int capturedSlices,
            int plannedSlices, Exception cause, double? requestedFocusMicrometers)
            : base($"{(requestedFocusMicrometers is double focus ? $"The focus move to {focus:G} µm failed" : "The camera read failed")}"
                + $" at Z slice {capturedSlices + 1}. Saved {capturedSlices} of {plannedSlices} slices. {cause.Message}", cause)
        {
            FilePath = filePath;
            UncompressedBytes = uncompressedBytes;
            CapturedSlices = capturedSlices;
            PlannedSlices = plannedSlices;
            FailedZSlice = capturedSlices + 1;
            RequestedFocusMicrometers = requestedFocusMicrometers;
        }
    }

    /// <summary>A time-lapse was interrupted with saved time points or recoverable slices.</summary>
    public sealed class CameraTimeLapseInterruptedException : IOException
    {
        /// <summary>The requested time-lapse path. Use SavedTimeLapsePath to check whether it was published.</summary>
        public string FilePath { get; }
        public string? SavedTimeLapsePath => CompletedTimePoints > 0 ? FilePath : null;
        public long UncompressedBytes { get; }
        public int CompletedTimePoints { get; }
        public int FailedTimePoint { get; }
        public int FailedZSlice { get; }
        public double? RequestedFocusMicrometers { get; }
        public string? PendingStackStagingPath { get; }
        public int PendingSlices { get; }

        internal CameraTimeLapseInterruptedException(string filePath, long uncompressedBytes, int completedTimePoints,
            int failedTimePoint, int failedZSlice, Exception cause, double? requestedFocusMicrometers,
            CameraSeriesCheckpoint.PendingCapture? pendingStack)
            : base($"{(requestedFocusMicrometers is double focus ? $"The focus move to {focus:G} µm failed" : "The camera read failed")}"
                + $" at time point {failedTimePoint}, Z slice {failedZSlice}. "
                + (completedTimePoints > 0 ? $"Saved {completedTimePoints:N0} complete {(completedTimePoints == 1 ? "time point" : "time points")}. " : "")
                + (pendingStack is { } pending
                    ? $"Kept {pending.Slices:N0} completed {(pending.Slices == 1 ? "slice" : "slices")} from time point {failedTimePoint:N0} for recovery. " : "")
                + cause.Message, cause)
        {
            FilePath = filePath;
            UncompressedBytes = uncompressedBytes;
            CompletedTimePoints = completedTimePoints;
            FailedTimePoint = failedTimePoint;
            FailedZSlice = failedZSlice;
            RequestedFocusMicrometers = requestedFocusMicrometers;
            PendingStackStagingPath = pendingStack?.StagingPath;
            PendingSlices = pendingStack?.Slices ?? 0;
        }
    }

    /// <summary>A time-lapse could not be published, and its completed time points or slices remain in staging.</summary>
    public sealed class CameraTimeLapseSaveException : IOException
    {
        public string RequestedPath { get; }
        public string StagingPath { get; }
        public int CompletedTimePoints { get; }
        public int PlannedTimePoints { get; }
        public int PendingSlices { get; }

        internal CameraTimeLapseSaveException(string requestedPath, string stagingPath, int completedTimePoints,
            int plannedTimePoints, Exception cause, int pendingSlices = 0)
            : base($"Could not save {Path.GetFileName(requestedPath)}. Kept {completedTimePoints:N0} of {plannedTimePoints:N0} time points" +
                (pendingSlices > 0 ? $" and {pendingSlices:N0} slices from time point {completedTimePoints + 1:N0}" : "") +
                $" for recovery. {cause.Message}", cause)
        {
            RequestedPath = requestedPath;
            StagingPath = stagingPath;
            CompletedTimePoints = completedTimePoints;
            PlannedTimePoints = plannedTimePoints;
            PendingSlices = pendingSlices;
        }
    }

    /// <summary>A Z-stack could not be published, and its committed slices remain in staging.</summary>
    public sealed class CameraStackSaveException : IOException
    {
        public string RequestedPath { get; }
        public string StagingPath { get; }
        public int CompletedSlices { get; }
        public int PlannedSlices { get; }

        internal CameraStackSaveException(string requestedPath, string stagingPath, int completed, int planned, Exception cause)
            : base($"Could not save {Path.GetFileName(requestedPath)}. Kept {completed:N0} of {planned:N0} slices for recovery. {cause.Message}", cause)
        {
            RequestedPath = requestedPath;
            StagingPath = stagingPath;
            CompletedSlices = completed;
            PlannedSlices = planned;
        }
    }

    internal readonly record struct CameraSeries(int SizeZ, int SizeT, double ZSpacing, TimeSpan TimeInterval,
        double? RequestedExposureMilliseconds = null)
    {
        internal double? NominalTimeIntervalSeconds { get; init; }
        internal CameraTimeLapseRecoveryMetadata? RecoveryMetadata { get; init; }
        internal CameraStackRecoveryMetadata? StackRecoveryMetadata { get; init; }
        internal int CaptureCount => checked(SizeZ * SizeT);
        internal bool IsTimeLapse => SizeT > 1;
        internal bool IsZStack => SizeT == 1 && SizeZ > 1;
        internal int RecoveryUnits => IsTimeLapse ? SizeT : SizeZ;

        internal (int Z, int T) GetCoordinates(int index) => (index % SizeZ, index / SizeZ);

        internal int CompletedTimepoints(int frames)
        {
            if (frames % SizeZ != 0)
                throw new InvalidDataException("A camera series must contain complete time points.");
            return frames / SizeZ;
        }
    }

    internal readonly record struct CameraStackRecoveryMetadata(int PlannedSlices, int RecoveredSlices, int? SourceTimepoint = null)
    {
        internal const string XmlNamespace = "urn:bioimager:z-stack-recovery:1";
        internal const string PlannedKey = "plannedSlices";
        internal const string RecoveredKey = "recoveredSlices";
        internal const string TimepointKey = "sourceTimepoint";

        internal static CameraStackRecoveryMetadata? FromCounts(int? planned, int? recovered, int sizeZ, int sizeT, int? sourceTimepoint) =>
            sizeT == 1 && planned is int target && target > 1 && recovered is int saved && saved > 0 && saved == sizeZ && saved <= target
                ? new CameraStackRecoveryMetadata(target, saved, sourceTimepoint is > 0 ? sourceTimepoint : null) : null;

        internal string Describe() => $"Recovered {RecoveredSlices:N0} of {PlannedSlices:N0} planned slices" +
            (SourceTimepoint is int timepoint ? $" from time point {timepoint:N0}" : "");
    }

    internal readonly record struct CameraTimeLapseRecoveryMetadata(int PlannedTimePoints, int RecoveredTimePoints)
    {
        internal const string XmlNamespace = "urn:bioimager:time-lapse-recovery:1";
        internal const string PlannedKey = "plannedTimePoints";
        internal const string RecoveredKey = "recoveredTimePoints";

        internal static CameraTimeLapseRecoveryMetadata? FromCounts(int? planned, int? recovered, int sizeT) =>
            planned is int target && target >= 2 && recovered is int saved && saved > 0 && saved == sizeT && saved <= target
                ? new CameraTimeLapseRecoveryMetadata(target, saved) : null;

        internal string Describe() => $"Recovered {RecoveredTimePoints:N0} of {PlannedTimePoints:N0} planned time points";
    }

    // Each time point stores its full-resolution logical planes in Z-major, channel-minor order.
    internal sealed record CameraPlaneChecksums(string? Algorithm, List<string?[]>? Timepoints)
    {
        internal const string XmlNamespace = "urn:bioimager:plane-checksums:1";
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        internal string ToJson() => JsonSerializer.Serialize(this, Json);

        internal static CameraPlaneChecksums Read(string? data)
        {
            try
            {
                if (!string.IsNullOrEmpty(data) && JsonSerializer.Deserialize<CameraPlaneChecksums>(data, Json) is { } checksums)
                    return checksums;
            }
            catch (JsonException)
            {
            }
            return new CameraPlaneChecksums(null, null);
        }
    }

    internal sealed record CameraPyramidChecksums(string? Algorithm, List<CameraPyramidChecksums.Level>? Levels)
    {
        internal const string XmlNamespace = "urn:bioimager:pyramid-checksums:1";
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        // Reduced levels follow the saved order, starting at resolution level 1. Each table uses T then Z/C order.
        internal sealed record Level(int Width, int Height, List<string[]>? Timepoints);
        internal readonly record struct RowBlock(byte[] Samples, CameraPixelLayout Layout, int Rows, Size Size);
        internal delegate IAsyncEnumerable<RowBlock> ReadRows(int level, int z, int c, int t, CancellationToken cancellationToken);

        internal string ToJson() => JsonSerializer.Serialize(this, Json);

        internal static CameraPyramidChecksums Read(string? data)
        {
            try
            {
                if (!string.IsNullOrEmpty(data) && JsonSerializer.Deserialize<CameraPyramidChecksums>(data, Json) is { } checksums)
                    return checksums;
            }
            catch (JsonException)
            {
            }
            return new CameraPyramidChecksums(null, null);
        }

        internal static async Task<CameraPyramidChecksums?> CaptureAsync(int reducedLevels, int sizeZ, int sizeT,
            int channels, ReadRows readRows, CancellationToken cancellationToken, Action<long>? pixelsRead = null)
        {
            if (reducedLevels == 0)
                return null;

            var levels = new List<Level>(reducedLevels);
            for (int level = 1; level <= reducedLevels; level++)
            {
                var timepoints = new List<string[]>(sizeT);
                Size size = Size.Empty;
                for (int t = 0; t < sizeT; t++)
                {
                    var planes = new string[checked(sizeZ * channels)];
                    for (int z = 0; z < sizeZ; z++)
                    for (int c = 0; c < channels; c++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (digest, observed) = await DigestAsync(readRows(level, z, c, t, cancellationToken), size, cancellationToken, pixelsRead)
                            .ConfigureAwait(false);
                        size = observed;
                        planes[z * channels + c] = digest;
                    }
                    timepoints.Add(planes);
                }
                levels.Add(new Level(size.Width, size.Height, timepoints));
            }
            return new CameraPyramidChecksums(CameraPixelChecksum.Algorithm, levels);
        }

        internal static async Task<(string Digest, Size Size)> DigestAsync(IAsyncEnumerable<RowBlock> blocks, Size expectedSize,
            CancellationToken cancellationToken, Action<long>? pixelsRead = null, CameraPixelLayout? expectedLayout = null,
            Action<RowBlock, int>? writeRows = null)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[]? packedRow = null;
            int read = 0;
            await foreach (var block in blocks.ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (samples, layout, rows, size) = block;
                if (expectedSize.IsEmpty)
                    expectedSize = size;
                expectedLayout ??= layout;
                int rowBytes = checked(size.Width * layout.OutputBytesPerPixel);
                if (size != expectedSize || rowBytes <= 0 || expectedLayout != layout || rows <= 0
                    || rows > size.Height - read || samples.LongLength != (long)rowBytes * rows)
                    throw new InvalidDataException("The pyramid pixels do not match the saved level dimensions or sample layout.");
                CameraPixelChecksum.AppendDecodedRows(hash, null, samples, layout, rowBytes, ref packedRow, cancellationToken);
                writeRows?.Invoke(block, read);
                read += rows;
                pixelsRead?.Invoke((long)size.Width * rows);
            }
            if (read == 0 || read != expectedSize.Height)
                throw new InvalidDataException("The pyramid plane contains missing rows.");
            return (CameraPixelChecksum.Finish(hash), expectedSize);
        }

        internal static int RowsPerBlock(int width) => (int)Math.Clamp(8 * 1024 * 1024 / (6L * width), 1, CameraZarr.ChunkSize);
    }
}
