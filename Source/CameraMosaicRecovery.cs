using System.Text.Json;
using AForge;

namespace BioImager
{
    internal sealed partial class CameraMosaicRecovery
    {
        private const string HeaderName = "camera-mosaic.json";
        private const string LockName = "camera-mosaic.lock";
        private const string RollbackName = "camera-mosaic-chunk";
        internal const string TiffCaptureName = "capture.ome.zarr";
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        internal sealed record Header(int Version, string Name, bool Zarr, CameraMosaicPlan Plan, int Width, int Height,
            string[] Channels, double X, double Y, double? Z, DateTimeOffset? Started, AnnotationSnapshot? Annotations = null);

        internal sealed partial class Recorder : IDisposable
        {
            private readonly FileStream active;
            private readonly string stage;
            private readonly string finalPath;

            internal int Completed { get; set; }

            internal Recorder(string stage, string finalPath)
            {
                this.stage = stage;
                this.finalPath = finalPath;
                Directory.CreateDirectory(stage);
                active = new FileStream(Path.Combine(stage, LockName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }

            internal Task WriteHeaderAsync(CameraMosaicPlan plan, int width, int height, string[] channels, Point3D origin,
                DateTimeOffset? started, CancellationToken token) =>
                File.WriteAllTextAsync(Path.Combine(stage, HeaderName), JsonSerializer.Serialize(
                    new Header(1, Path.GetFileName(finalPath), CameraSeriesRecovery.HasFormat(finalPath, zarr: true), plan,
                        width, height, channels, origin.X, origin.Y, CameraCapturePlane.Finite(origin.Z), started, annotations), Json), token);

            internal string BackUpChunk(string data, int channel, int y, int x)
            {
                string chunk = Path.Combine("c", "0", Number(channel), "0", Number(y), Number(x));
                string original = Path.Combine(data, "0", chunk);
                string backup = Path.Combine(stage, RollbackName, chunk);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                string pending = backup + ".pending";
                if (File.Exists(original))
                    File.Copy(original, pending);
                else
                    using (File.Create(pending)) { }
                // A zero-length backup means the chunk used the array's fill value before the write.
                File.Move(pending, backup);
                return backup;
            }

            internal void RemovePublishedCheckpoint()
            {
                string annotationPath = Path.Combine(finalPath, AnnotationDirectory);
                try
                {
                    if (Directory.Exists(annotationPath))
                        Directory.Delete(annotationPath, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not remove the published mosaic annotation checkpoint: {ex.Message}");
                }
                foreach (string name in new[] { HeaderName, LockName })
                {
                    try { File.Delete(Path.Combine(finalPath, name)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Trace.WriteLine($"Could not remove the published mosaic checkpoint: {ex.Message}");
                    }
                }
            }

            internal void ReleaseForPublish()
            {
                string backups = Path.Combine(stage, RollbackName);
                if (Directory.Exists(backups))
                    Directory.Delete(backups, recursive: true);
                Dispose();
            }

            internal IOException SaveFailure(Exception inner) =>
                new($"Could not finish saving the mosaic. Recover its {Completed:N0} completed fields from {stage}. {inner.Message}", inner);

            public void Dispose() => active.Dispose();
        }

        internal string StagingPath { get; }
        internal Header Capture { get; }
        internal IReadOnlyList<CameraMosaicField> Fields { get; }
        internal string DataPath => Capture.Zarr ? StagingPath : Path.Combine(StagingPath, TiffCaptureName);
        internal string RecoveredFileName
        {
            get
            {
                string extension = Capture.Zarr ? ".ome.zarr" : Capture.Name.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase)
                    ? ".ome.tiff" : ".ome.tif";
                return Capture.Name[..^extension.Length] + "-recovered" + extension;
            }
        }

        private CameraMosaicRecovery(string stage, Header capture, List<CameraMosaicField> fields)
        {
            StagingPath = stage;
            Capture = capture;
            Fields = fields;
        }

        internal static async Task<CameraSeriesRecovery.Candidate[]> FindAsync(string folder, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(folder))
                return [];
            var candidates = new List<CameraSeriesRecovery.Candidate>();
            IEnumerable<string> stages = File.Exists(Path.Combine(folder, HeaderName)) ? [folder]
                : Directory.EnumerateDirectories(folder, ".bioimager-*", SearchOption.TopDirectoryOnly);
            foreach (string stage in stages)
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(Path.Combine(stage, HeaderName)))
                    continue;
                try
                {
                    var recovery = await OpenAsync(stage, token).ConfigureAwait(false);
                    if (!Path.Exists(Path.Combine(Path.GetDirectoryName(recovery.StagingPath)!, recovery.Capture.Name)))
                        candidates.Add(new(recovery.StagingPath, recovery.Capture.Name, recovery.Capture.Started,
                            recovery.Fields.Count, recovery.Capture.Plan.Grid.TileCount));
                }
                catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) || ex is JsonException or ArgumentException or OverflowException)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not list mosaic checkpoint at {stage}. {ex.Message}");
                }
            }
            return candidates.OrderByDescending(candidate => candidate.Started).ThenBy(candidate => candidate.Name).ToArray();
        }

        internal static async Task<CameraMosaicRecovery> OpenAsync(string stage, CancellationToken token)
        {
            stage = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stage));
            using var guard = ReadLock(stage);
            string metadata = Path.Combine(stage, HeaderName);
            CheckUnlinked(metadata);
            var header = JsonSerializer.Deserialize<Header>(await File.ReadAllTextAsync(metadata, token).ConfigureAwait(false), Json);
            if (header is not { Version: 1, Plan: { Version: 1, Columns: > 0, Rows: > 0, FrameWidth: > 0, FrameHeight: > 0 },
                    Width: > 0, Height: > 0, Channels.Length: > 0 }
                || string.IsNullOrEmpty(header.Name) || Path.GetFileName(header.Name) != header.Name
                || header.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !CameraSeriesRecovery.HasFormat(header.Name, header.Zarr)
                || header.Plan.PixelChecksumAlgorithm != CameraPixelChecksum.Algorithm
                || !double.IsFinite(header.X) || !double.IsFinite(header.Y))
                throw new InvalidDataException("The interrupted mosaic has an invalid checkpoint.");

            string data = header.Zarr ? stage : Path.Combine(stage, TiffCaptureName);
            CheckUnlinked(data);
            CameraZarrLabelReplay.CheckLocalPath(data, "0/zarr.json");
            CheckUnlinked(Path.Combine(data, "0", "zarr.json"));
            string log = CameraZarrLabelReplay.LocalPath(data, CameraZarr.MosaicFieldsPath);
            CameraZarrLabelReplay.CheckLocalPath(data, CameraZarr.MosaicFieldsPath);
            using var stream = File.OpenRead(log);
            bool completeLastLine = stream.Length > 0 && stream.Seek(-1, SeekOrigin.End) >= 0 && stream.ReadByte() == '\n';
            stream.Position = 0;
            using var reader = new StreamReader(stream);
            var fields = new List<CameraMosaicField>();
            var plan = header.Plan;
            var grid = plan.Grid;
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is string line)
            {
                if (!completeLastLine && reader.EndOfStream)
                    break;
                var field = JsonSerializer.Deserialize<CameraMosaicField>(line, Json);
                if (fields.Count == grid.TileCount || field == null)
                    throw new InvalidDataException("The interrupted mosaic has an invalid field record.");
                var (column, row) = grid.GetTile(fields.Count);
                int x = checked(column * plan.FrameWidth);
                int y = checked(row * plan.FrameHeight);
                if (field.Column != column || field.Row != row || field.PixelX != x || field.PixelY != y ||
                    field.PixelWidth != Math.Min(plan.FrameWidth, header.Width - x) ||
                    field.PixelHeight != Math.Min(plan.FrameHeight, header.Height - y) ||
                    field.PixelWidth <= 0 || field.PixelHeight <= 0 || field.ExposureSeconds?.Length != header.Channels.Length)
                    throw new InvalidDataException("The interrupted mosaic's field records do not match its saved scan order.");
                CameraMosaicChecksum.ValidateFieldChecksum(field, required: true);
                fields.Add(field);
            }
            if (fields.Count == 0)
                throw new InvalidDataException("The interrupted mosaic has no completed fields.");
            return new(stage, header, fields);
        }

        internal async Task<CameraExportStorage> EstimateStorageAsync(string destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            CameraSeriesRecovery.ValidateDestination(StagingPath, destination, out bool destinationZarr);
            using var guard = ReadLock(StagingPath);
            var snapshot = await MeasureSnapshotAsync(new(null), token).ConfigureAwait(false);
            var plan = Capture.Plan;
            var raster = new System.Drawing.Size(Capture.Width, Capture.Height);
            var layout = CameraPixelLayout.For(plan.FrameFormat);
            var pixels = CameraStorageEstimate.ForMosaicExport(new(plan.FrameWidth, plan.FrameHeight,
                checked(layout.OutputBytesPerPixel * Capture.Channels.Length)), plan.Grid, raster, Fields.Count);
            var levels = CameraZarr.GetLevels(raster.Width, raster.Height, plan.Pyramidal).ToArray();
            bool pyramidal = plan.Pyramidal && (destinationZarr ? levels.Length > 1 : CameraTiff.GetReducedSizes(raster.Width, raster.Height).Any());
            var variants = pyramidal ? pixels.Pyramid : pixels.Flat;
            var image = destinationZarr ? variants.Zarr : variants.Tiff;
            var annotations = await ReadAnnotationsAsync(token).ConfigureAwait(false);
            if (annotations != null)
            {
                var origin = new Point3D(Capture.X, Capture.Y, Capture.Z ?? double.NaN);
                var grid = new CameraZarrLabelMasks.ImageGrid(plan.FieldWidth / plan.FrameWidth,
                    plan.FieldHeight / plan.FrameHeight, origin, Capture.Channels.Length, layout.OutputSamples);
                string? labelPath = annotations.LabelSourcePath;
                decimal bytes;
                if (destinationZarr)
                {
                    bytes = await CameraZarrRoiNotes.MeasureZarrRoisAsync(annotations, token).ConfigureAwait(false);
                    if (labelPath != null)
                        bytes += await CameraZarrLabelReplay.EstimateOutputBytesAsync(labelPath, levels, token,
                            reverseZ: false, preserveLevels: false).ConfigureAwait(false);
                    else if (annotations.Native is { } native)
                        bytes += await CameraZarr.EstimateTiffLabelOutputBytesAsync(raster, native, grid,
                            plan.PixelSizeZ ?? double.NaN, pyramidal, origin, null, null, token).ConfigureAwait(false);
                }
                else
                {
                    bytes = await CameraTiff.EstimateAnnotationBytesAsync(annotations, grid, reverseZ: false, token)
                        .ConfigureAwait(false);
                }
                image = CameraStorageEstimate.WithOutputAnnotations(image, bytes, flatTiffMosaic: !destinationZarr && !pyramidal);
            }
            return new(image.OutputBytes, Math.Max(snapshot.Peak, snapshot.RestoredBytes + image.PeakBytes)) { BeforeCompression = true };
        }

        internal async Task SaveAsync(string destination, IProgress<(string Message, long Completed, long? Total)>? progress,
            CancellationToken token, Func<string, ulong?>? readAvailableBytes = null)
        {
            token.ThrowIfCancellationRequested();
            destination = CameraSeriesRecovery.ValidateDestination(StagingPath, destination, out _);
            using var guard = ReadLock(StagingPath);
            var annotations = await ReadAnnotationsAsync(token).ConfigureAwait(false);
            string parent = Path.GetDirectoryName(destination)!;
            var working = new CameraWriteProgress(progress);
            working.Begin("Checking destination space");
            string stagedArray = Path.Combine(DataPath, "0");
            var snapshot = await MeasureSnapshotAsync(working, token).ConfigureAwait(false);
            ulong? available = (readAvailableBytes ?? CameraStorageEstimate.AvailableBytes)(parent);
            token.ThrowIfCancellationRequested();
            if (available is ulong free && (ulong)snapshot.Peak > free)
                throw new CameraSeriesRecovery.InsufficientSpaceException(snapshot.Peak, free);
            string scratch = Path.Combine(parent, $".bioimager-recovery-{Guid.NewGuid():N}");
            Directory.CreateDirectory(scratch);
            try
            {
                string source = Path.Combine(scratch, "fields.ome.zarr");
                working.Begin("Copying staged mosaic pixels", snapshot.CopyBytes, bytes: true);
                await CameraZarr.CopyArrayAsync(stagedArray, Path.Combine(source, "0"), working, token).ConfigureAwait(false);
                working.FinishCopy();
                RestoreChunks(source, snapshot.Chunks, token);
                await CameraZarr.WriteMosaicRecoverySourceAsync(this, source, working, token).ConfigureAwait(false);
                var preview = await CameraZarrPreview.OpenAsync(source).ConfigureAwait(false);
                var (path, zarr) = preview.GetExportDestination(destination);
                bool pyramidal = Capture.Plan.Pyramidal && preview.CanBuildExportPyramid(zarr);
                await CameraMosaicReplay.ExportAsync(preview, path, zarr, pyramidal, null, null, progress, token, annotations)
                    .ConfigureAwait(false);
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }

        private async Task<(long CopyBytes, long RestoredBytes, long Peak, (string Path, FileInfo File)[] Chunks)>
            MeasureSnapshotAsync(CameraWriteProgress progress, CancellationToken token)
        {
            CheckUnlinked(DataPath);
            string stagedArray = Path.Combine(DataPath, "0");
            long copyBytes = CameraZarr.ReadStoredArrayBytes(stagedArray, token);
            var chunks = ReadRollbackChunks(token).ToArray();
            long bytes = copyBytes, peak = copyBytes;
            foreach (var (relative, file) in chunks)
            {
                token.ThrowIfCancellationRequested();
                var current = new FileInfo(Path.Combine(stagedArray, relative));
                bytes = checked(bytes + file.Length - (current.Exists ? current.Length : 0));
                peak = Math.Max(peak, bytes);
            }
            bytes = checked(bytes + await CameraZarr.WriteMosaicRecoverySourceAsync(this, null, progress, token).ConfigureAwait(false));
            return (copyBytes, bytes, Math.Max(peak, bytes), chunks);
        }

        private IEnumerable<(string Path, FileInfo File)> ReadRollbackChunks(CancellationToken token)
        {
            string backup = Path.Combine(StagingPath, RollbackName);
            if (!Directory.Exists(backup))
                yield break;
            foreach (var file in CameraZarr.EnumerateArrayEntries(new DirectoryInfo(backup), token).OfType<FileInfo>())
            {
                if (file.Extension == ".pending")
                    continue; // The source chunk had not been opened for writing yet.
                string relative = Path.GetRelativePath(backup, file.FullName);
                var parts = relative.Split(Path.DirectorySeparatorChar);
                if (parts.Length != 6 || parts[0] != "c" || parts[1] != "0" || parts[3] != "0" ||
                    !ValidIndex(parts[2]) || !ValidIndex(parts[4]) || !ValidIndex(parts[5]))
                    throw new InvalidDataException("The interrupted mosaic has an invalid chunk backup.");
                yield return (relative, file);
            }

            static bool ValidIndex(string value) => int.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int index) && index >= 0;
        }

        private static void RestoreChunks(string source, (string Path, FileInfo File)[] chunks, CancellationToken token)
        {
            foreach (var (relative, file) in chunks)
            {
                token.ThrowIfCancellationRequested();
                string destination = Path.Combine(source, "0", relative);
                if (file.Length == 0)
                    File.Delete(destination);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(file.FullName, destination, overwrite: true);
                }
            }
        }

        private static FileStream ReadLock(string stage)
        {
            CheckUnlinked(stage);
            string path = Path.Combine(stage, LockName);
            CheckUnlinked(path);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        private static void CheckUnlinked(string path)
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Choose the original interrupted mosaic folder.");
        }

        private static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
