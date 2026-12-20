using AForge;
using System.Globalization;

namespace BioImager
{
    internal sealed class CameraSeriesRecovery(string stagingPath, CameraSeriesCheckpoint.Header header,
        List<CameraSeriesCheckpoint.Entry> entries, int? sourceTimepoint = null)
    {
        internal sealed record Candidate(string StagingPath, string Name, DateTimeOffset? Started, int Completed, int Planned,
            bool Stack = false, int? SourceTimepoint = null);

        internal sealed class InsufficientSpaceException(decimal required, ulong available)
            : IOException($"Recovery needs at least {CameraStorageEstimate.FormatBytes(required)} to stage the completed capture. " +
                $"The destination is {CameraStorageEstimate.FormatBytes(required - available)} short. Choose a destination with more free space.")
        {
            internal decimal RequiredBytes { get; } = required;
            internal ulong AvailableBytes { get; } = available;
        }

        internal string StagingPath { get; } = stagingPath;
        internal CameraSeriesCheckpoint.Header Header { get; } = header;
        internal int? SourceTimepoint { get; } = sourceTimepoint;
        internal bool IsStack => Header.Series.IsZStack || SourceTimepoint.HasValue;
        internal int Completed => entries.Count;
        internal long RetainedTiffLength => entries[^1].TiffLength!.Value;
        internal int SizeZ => IsStack ? Completed : Header.Series.SizeZ;
        internal int SizeT => IsStack ? 1 : Completed;
        internal CameraTimeLapseRecoveryMetadata? Metadata => IsStack ? null : new(Header.Series.SizeT, Completed);
        internal CameraStackRecoveryMetadata? StackMetadata => IsStack ? new(Header.Series.SizeZ, Completed, SourceTimepoint) : null;
        internal string Describe() => StackMetadata?.Describe() ?? Metadata!.Value.Describe();

        private IEnumerable<CameraSeriesCheckpoint.Entry> OrderedSlices() => Header.Zarr ? entries.AsEnumerable().Reverse() : entries;
        internal List<CameraCapturePlane[][]> ReadPlaneTimepoints() => IsStack
            ? [OrderedSlices().Select(entry => entry.Planes[0]).ToArray()] : entries.Select(entry => entry.Planes).ToList();
        internal CameraPlaneChecksums Checksums => new(CameraPixelChecksum.Algorithm, IsStack
            ? [OrderedSlices().SelectMany(entry => entry.Checksums).ToArray()] : entries.Select(entry => entry.Checksums).ToList());
        internal Point3D Origin
        {
            get
            {
                if (SourceTimepoint.HasValue)
                {
                    var first = entries[0].Planes[0][0];
                    return new(first.StageX ?? double.NaN, first.StageY ?? double.NaN, first.Focus ?? double.NaN);
                }
                return new(Header.StageX ?? double.NaN, Header.StageY ?? double.NaN, Header.StageZ ?? double.NaN);
            }
        }

        internal static async Task<Candidate[]> FindAsync(string folder, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return [];

            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            // A browsed folder can also be an individual staging directory, including a moved copy.
            IEnumerable<string> paths = CameraSeriesCheckpoint.FindJournal(folder) != null
                ? [folder] : Directory.EnumerateDirectories(folder, ".bioimager-*", SearchOption.TopDirectoryOnly);
            var candidates = new List<Candidate>();
            foreach (string stage in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0 ||
                        CameraSeriesCheckpoint.FindJournal(stage) is not string journal)
                        continue;
                    var (header, completed, length) = await CameraSeriesCheckpoint.ReadSummaryAsync(journal, cancellationToken)
                        .ConfigureAwait(false);
                    if (completed > 0 && HasCaptureData(stage, header, completed, length))
                        candidates.Add(new Candidate(stage, header.OutputName, header.Started, completed, header.Series.RecoveryUnits,
                            header.Series.IsZStack));
                    var pending = await CameraSeriesCheckpoint.ReadPendingAsync(stage, header, completed, length, cancellationToken)
                        .ConfigureAwait(false);
                    if (pending.Count > 0 && HasPendingData(stage, header, completed, pending[^1]))
                        candidates.Add(new Candidate(stage, header.OutputName, header.Started, pending.Count, header.Series.SizeZ,
                            Stack: true, SourceTimepoint: completed + 1));
                }
                catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) || ex is ArgumentException)
                {
                    // This includes journals still locked by a live acquisition. Other captures remain available.
                    System.Diagnostics.Trace.WriteLine($"Could not list capture checkpoint at {stage}: {ex.Message}");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return candidates.OrderByDescending(candidate => candidate.Started)
                .ThenBy(candidate => candidate.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(candidate => candidate.StagingPath, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static bool HasCaptureData(string stage, CameraSeriesCheckpoint.Header header, int completed, long length)
        {
            if (!header.Zarr)
            {
                // A TIFF can already have been published while its staging journal is being cleaned up.
                var tiff = new FileInfo(Path.Combine(stage, "base.tif"));
                return tiff.Exists && (tiff.Attributes & FileAttributes.ReparsePoint) == 0 && tiff.Length >= length;
            }

            string lastPoint = (header.Series.IsZStack ? 0 : completed - 1).ToString(CultureInfo.InvariantCulture);
            for (int level = 0; level <= header.ReducedLevels; level++)
            {
                string levelName = level.ToString(CultureInfo.InvariantCulture);
                string path = Path.Combine(stage, levelName);
                string chunks = header.Series.IsZStack ? Path.Combine(path, "c") : CameraZarr.GetTimeLapseChunkDirectory(stage, levelName);
                if (!File.Exists(Path.Combine(path, "zarr.json")) || (!Directory.Exists(Path.Combine(chunks, lastPoint)) &&
                    (!header.Series.IsZStack || !Directory.Exists(Path.Combine(path, CameraZarr.UncompactedStackChunks, lastPoint)))))
                    return false;
            }
            return true;
        }

        private static bool HasPendingData(string stage, CameraSeriesCheckpoint.Header header, int preceding, CameraSeriesCheckpoint.Entry last)
        {
            if (!header.Zarr)
                return File.Exists(Path.Combine(stage, CameraTiff.PendingStackFileName)) ||
                    HasCaptureData(stage, header, preceding, last.TiffLength!.Value);

            string key = preceding.ToString(CultureInfo.InvariantCulture);
            for (int level = 0; level <= header.ReducedLevels; level++)
            {
                string path = Path.Combine(stage, level.ToString(CultureInfo.InvariantCulture));
                if (!File.Exists(Path.Combine(path, "zarr.json")) || (!Directory.Exists(Path.Combine(path, "c", key)) &&
                    !Directory.Exists(Path.Combine(path, CameraZarr.PendingTimepointDirectory))))
                    return false;
            }
            return true;
        }

        internal static async Task<CameraSeriesRecovery> OpenAsync(string stage, CancellationToken cancellationToken)
        {
            stage = ValidateStage(stage);
            string journal = CameraSeriesCheckpoint.FindJournal(stage)
                ?? throw new InvalidDataException("Choose a staging folder containing an acquisition checkpoint.");
            var (header, completed) = await CameraSeriesCheckpoint.ReadAsync(journal, cancellationToken).ConfigureAwait(false);
            if (completed.Count == 0)
                throw new InvalidDataException("The interrupted acquisition has no completed slices or time points.");
            if (!HasCaptureData(stage, header, completed.Count, completed[^1].TiffLength.GetValueOrDefault()))
                throw new InvalidDataException("The completed images are no longer in this staging folder.");
            return new CameraSeriesRecovery(stage, header, completed);
        }

        internal static async Task<CameraSeriesRecovery> OpenPendingStackAsync(string stage, int timepoint, CancellationToken token)
        {
            stage = ValidateStage(stage);
            string journal = Path.Combine(stage, CameraSeriesCheckpoint.FileName);
            var (header, completed, length) = await CameraSeriesCheckpoint.ReadSummaryAsync(journal, token).ConfigureAwait(false);
            if (timepoint != completed + 1)
                throw new InvalidDataException("This time point has changed since the recovery list was opened.");
            var pending = await CameraSeriesCheckpoint.ReadPendingAsync(stage, header, completed, length, token).ConfigureAwait(false);
            if (pending.Count == 0 || !HasPendingData(stage, header, completed, pending[^1]))
                throw new InvalidDataException("The selected time point has no recoverable Z-stack slices.");
            return new CameraSeriesRecovery(stage, header, pending, timepoint);
        }

        private static string ValidateStage(string stage)
        {
            stage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stage));
            if ((File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Select the original acquisition staging folder.");
            return stage;
        }

        internal string RecoveredFileName
        {
            get
            {
                int suffixLength = Header.Zarr ? ".ome.zarr".Length
                    : Header.OutputName.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase) ? ".ome.tiff".Length : ".ome.tif".Length;
                string suffix = SourceTimepoint is int timepoint ? $"-t{timepoint}-recovered-stack" : "-recovered";
                return Header.OutputName.Insert(Header.OutputName.Length - suffixLength, suffix);
            }
        }

        internal async Task SaveAsync(string destination, IProgress<(string Message, long Completed, long? Total)>? progress,
            CancellationToken cancellationToken, Func<string, ulong?>? readAvailableBytes = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            destination = ValidateDestination(StagingPath, destination, out bool destinationZarr);
            string parent = Path.GetDirectoryName(destination)!;
            var writing = new CameraWriteProgress(progress);
            writing.Begin("Checking destination space");
            cancellationToken.ThrowIfCancellationRequested();
            // Count the stored bytes recovery copies. Final metadata and file allocation can use additional space.
            decimal copyBytes = Header.Zarr ? CameraZarr.MeasureRecoveryCopyBytes(this, cancellationToken)
                : SourceTimepoint.HasValue ? CameraTiff.MeasurePendingArchiveBytes(this) : RetainedTiffLength;
            ulong? available = (readAvailableBytes ?? CameraStorageEstimate.AvailableBytes)(parent);
            cancellationToken.ThrowIfCancellationRequested();
            if (available is ulong free && copyBytes > free)
                throw new InsufficientSpaceException(copyBytes, free);

            string scratch = Path.Combine(parent, $".bioimager-recovery-{Guid.NewGuid():N}");
            Directory.CreateDirectory(scratch);
            try
            {
                string stagedOutput = Path.Combine(scratch, Path.GetFileName(destination));
                string nativeOutput = WithDestinationFormat(stagedOutput, Header.Zarr);
                if (Header.Zarr)
                    await CameraZarr.RecoverSeriesAsync(this, nativeOutput, writing, copyBytes, cancellationToken).ConfigureAwait(false);
                else if (SourceTimepoint.HasValue)
                    await CameraTiff.RecoverPendingStackAsync(this, nativeOutput, writing, cancellationToken).ConfigureAwait(false);
                else
                    await CameraTiff.RecoverSeriesAsync(this, nativeOutput, writing, cancellationToken).ConfigureAwait(false);

                var recovered = await CameraSeriesPreview.OpenAsync(nativeOutput).ConfigureAwait(false);
                VerifyLayout(recovered);
                await recovered.VerifyRebuildBaseAsync(writing, cancellationToken).ConfigureAwait(false);
                if (destinationZarr != Header.Zarr)
                {
                    writing.Begin(destinationZarr ? "Converting recovery to OME-Zarr" : "Converting recovery to OME-TIFF");
                    bool preservePyramid = Header.ReducedLevels > 0;
                    await recovered.ExportAsync(stagedOutput, progress, cancellationToken, pyramidal: preservePyramid,
                        preservePyramid: preservePyramid).ConfigureAwait(false);
                    VerifyLayout(await CameraSeriesPreview.OpenAsync(stagedOutput).ConfigureAwait(false));
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (destinationZarr)
                    Directory.Move(stagedOutput, destination);
                else
                    File.Move(stagedOutput, destination);
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }

        private void VerifyLayout(CameraSeriesPreview recovered)
        {
            if (recovered.SizeZ != SizeZ || recovered.SizeT != SizeT ||
                recovered.Channels.Count != Header.Channels.Length || recovered.ReducedLevels != Header.ReducedLevels ||
                recovered.ImageSize != new System.Drawing.Size(Header.Width, Header.Height) ||
                (recovered is CameraZarrPreview zarr && zarr.SamplesPerChannel != Header.Layout.OutputSamples))
                throw new InvalidDataException("The recovered image layout does not match the capture checkpoint.");
            if (recovered.RecoveryMetadata != Metadata || recovered.StackRecoveryMetadata != StackMetadata)
                throw new InvalidDataException("The recovery counts could not be verified in the saved metadata.");
        }

        internal async Task<CameraExportStorage> EstimateStorageAsync(string destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            destination = ValidateDestination(StagingPath, destination, out bool destinationZarr);
            string nativeOutput = WithDestinationFormat(destination, Header.Zarr);
            var native = Header.Zarr ? await CameraZarr.EstimateSeriesRecoveryStorageAsync(this, nativeOutput, token).ConfigureAwait(false)
                : SourceTimepoint.HasValue ? CameraTiff.EstimatePendingStackStorage(this, nativeOutput, token)
                : CameraTiff.EstimateSeriesRecoveryStorage(this, nativeOutput, token);
            if (destinationZarr == Header.Zarr)
                return native;

            var frame = new CameraFrameSize(Header.Width, Header.Height, checked(Header.Layout.OutputBytesPerPixel * Header.Channels.Length));
            long frames = (long)SizeZ * SizeT;
            decimal output;
            if (Header.ReducedLevels == 0)
            {
                output = CameraStorageEstimate.ForSeries(frame, frames, destinationZarr, pyramidal: false);
            }
            else if (destinationZarr)
            {
                var levels = CameraTiff.GetReducedSizes(frame.Width, frame.Height)
                    .Prepend((frame.Width, frame.Height))
                    .Select(size => new CameraPyramidResolution(new(size.Width, size.Height), 1, 1));
                output = CameraStorageEstimate.ForStoredZarrLevels(levels, frame.BytesPerPixel, frames);
            }
            else
            {
                var levels = CameraZarr.GetLevels(frame.Width, frame.Height, pyramidal: true)
                    .Select(level => new CameraPyramidResolution(new(level.SizeX, level.SizeY), level.Downsample, level.Downsample));
                output = CameraStorageEstimate.ForStoredTiffLevels(levels, frame.BytesPerPixel, frames);
            }
            return new(output, Math.Max(native.PeakBytes, native.OutputBytes + output)) { BeforeCompression = true };
        }

        internal static string WithDestinationFormat(string destination, bool zarr)
        {
            if (HasFormat(destination, zarr))
                return destination;
            if (HasFormat(destination, !zarr))
            {
                int suffixLength = destination.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase) ? ".ome.tiff".Length
                    : zarr ? ".ome.tif".Length : ".ome.zarr".Length;
                destination = destination[..^suffixLength];
            }
            return destination + (zarr ? ".ome.zarr" : ".ome.tif");
        }

        internal static string ValidateDestination(string stage, string destination, out bool zarr)
        {
            destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
            zarr = HasFormat(destination, zarr: true);
            if (!zarr && !HasFormat(destination, zarr: false))
                throw new ArgumentException("Choose an OME-TIFF or OME-Zarr filename for this recovery.");
            string relative = Path.GetRelativePath(stage, destination);
            if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new IOException("Choose a destination outside the interrupted acquisition folder.");
            if (Path.Exists(destination))
                throw new IOException("The recovery destination already exists. Choose a new name.");
            if (!Directory.Exists(Path.GetDirectoryName(destination)))
                throw new DirectoryNotFoundException("Choose an existing folder for the recovered image.");
            return destination;
        }

        internal static bool HasFormat(string path, bool zarr) => zarr ? path.EndsWith(".ome.zarr", StringComparison.OrdinalIgnoreCase) :
            path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase);
    }
}
