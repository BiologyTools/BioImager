using System.Text.Json;
using AForge;

namespace BioImager
{
    internal readonly record struct CameraCapturePlane(double? Elapsed, double? Exposure, double? Focus, double? StageX, double? StageY)
    {
        internal static CameraCapturePlane Measure(Plane? plane, Point3D fallback, bool timeLapse)
        {
            var location = plane?.Location ?? fallback;
            double? elapsed = plane is CameraPlane camera ? camera.ElapsedSeconds : timeLapse ? plane?.Delta : null;
            return new(Finite(elapsed), plane is { Exposure: > 0 } ? Finite(plane.Exposure) : null,
                Finite(location.Z), Finite(location.X), Finite(location.Y));
        }

        internal static double? Finite(double? value) => value is double number && double.IsFinite(number) ? number : null;
    }

    // The journal commits complete time points or complete slices, depending on the acquisition.
    internal sealed class CameraSeriesCheckpoint : IDisposable
    {
        internal const string FileName = "camera-timepoints.jsonl";
        internal const string StackFileName = "camera-slices.jsonl";
        internal const string PendingFileName = "camera-pending-slices.jsonl";
        private const int Version = 1;
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly StreamWriter writer;
        private readonly string stage;
        private readonly string output;
        private readonly CameraSeries series;
        private long committedLength;
        private StreamWriter? pendingWriter;
        private long pendingLength;
        private bool disposed;

        internal int Completed { get; private set; }
        internal Header Capture { get; }
        internal bool CanRecover => Completed > 0 || PendingSlices.Count > 0;
        internal List<Entry> PendingSlices { get; } = [];
        internal bool RetainStaging { get; private set; }
        internal string JournalName => series.IsZStack ? StackFileName : FileName;

        internal sealed record Header(int Version, string OutputName, bool Zarr, int Width, int Height, CameraPixelLayout Layout,
            string?[] Channels, CameraSeries Series, int ReducedLevels, double? PixelSizeX, double? PixelSizeY, double? PixelSizeZ,
            double? StageX, double? StageY, double? StageZ, DateTimeOffset? Started);

        internal sealed record Entry(int Number, long? TiffLength, CameraCapturePlane[][] Planes, string?[] Checksums);
        internal readonly record struct PendingCapture(string StagingPath, int Slices);

        private CameraSeriesCheckpoint(StreamWriter writer, string stage, string output, Header capture)
        {
            this.writer = writer;
            this.stage = stage;
            this.output = output;
            Capture = capture;
            series = capture.Series;
            committedLength = writer.BaseStream.Position;
        }

        internal static CameraSeriesCheckpoint Create(string stage, string output, bool zarr, int width, int height,
            CameraPixelLayout layout, string?[] channels, CameraSeries series, int reducedLevels, double pixelSizeX, double pixelSizeY,
            double pixelSizeZ, Point3D origin, DateTimeOffset? started)
        {
            string journal = Path.Combine(stage, series.IsZStack ? StackFileName : FileName);
            var writer = new StreamWriter(new FileStream(journal, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            try
            {
                var header = new Header(Version, Path.GetFileName(output), zarr, width, height, layout, channels, series, reducedLevels,
                    CameraCapturePlane.Finite(pixelSizeX), CameraCapturePlane.Finite(pixelSizeY), CameraCapturePlane.Finite(pixelSizeZ),
                    CameraCapturePlane.Finite(origin.X), CameraCapturePlane.Finite(origin.Y), CameraCapturePlane.Finite(origin.Z), started);
                writer.WriteLine(JsonSerializer.Serialize(header, Json));
                writer.Flush();
                return new CameraSeriesCheckpoint(writer, stage, output, header);
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }

        internal void Append(int number, long? tiffLength, CameraCapturePlane[][] planes, string?[] checksums)
        {
            writer.WriteLine(JsonSerializer.Serialize(new Entry(number, tiffLength, planes, checksums), Json));
            writer.Flush();
            committedLength = writer.BaseStream.Position;
            Completed = number;
            if (pendingWriter != null)
            {
                PendingSlices.Clear();
                pendingLength = 0;
                pendingWriter.Dispose();
                pendingWriter = null;
                File.Delete(Path.Combine(stage, PendingFileName));
            }
        }

        internal void AppendPendingSlice(int timepoint, int slice, long? tiffLength, CameraCapturePlane[] planes, string?[] checksums)
        {
            if (pendingWriter == null)
            {
                pendingWriter = new StreamWriter(new FileStream(Path.Combine(stage, PendingFileName),
                    FileMode.Create, FileAccess.Write, FileShare.Read));
                pendingWriter.WriteLine(JsonSerializer.Serialize(timepoint, Json));
            }
            var entry = new Entry(slice, tiffLength, [planes], checksums);
            pendingWriter.WriteLine(JsonSerializer.Serialize(entry, Json));
            pendingWriter.Flush();
            pendingLength = pendingWriter.BaseStream.Position;
            PendingSlices.Add(entry);
        }

        internal IOException RetainAfterSaveFailure(Exception cause)
        {
            RetainStaging = true;
            try { Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not close the capture checkpoint: {ex.Message}");
            }
            try
            {
                // A failed append can leave a partly written record. Keep the last successfully flushed journal boundary.
                TrimJournal(JournalName, committedLength);
                TrimJournal(PendingFileName, pendingLength);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not trim the capture checkpoint: {ex.Message}");
            }
            return series.IsZStack ? new CameraStackSaveException(output, stage, Completed, series.SizeZ, cause)
                : new CameraTimeLapseSaveException(output, stage, Completed, series.SizeT, cause, PendingSlices.Count);

            void TrimJournal(string name, long length)
            {
                var journal = new FileInfo(Path.Combine(stage, name));
                if (!journal.Exists || journal.Length <= length)
                    return;
                using var stream = new FileStream(journal.FullName, FileMode.Open, FileAccess.Write, FileShare.Read);
                stream.SetLength(length);
            }
        }

        internal void RetainPendingStack(Action<PendingCapture>? report)
        {
            if (report == null || PendingSlices.Count == 0)
                return;
            RetainStaging = true;
            report(new(stage, PendingSlices.Count));
        }

        internal static string? FindJournal(string stage)
        {
            string time = Path.Combine(stage, FileName);
            if (File.Exists(time))
                return time;
            string stack = Path.Combine(stage, StackFileName);
            return File.Exists(stack) ? stack : null;
        }

        internal static async Task<(Header Header, List<Entry> Entries)> ReadAsync(string journal, CancellationToken cancellationToken)
        {
            var entries = new List<Entry>();
            var (header, _, _) = await ReadCoreAsync(journal, entries, cancellationToken).ConfigureAwait(false);
            return (header, entries);
        }

        internal static Task<(Header Header, int Completed, long LastTiffLength)> ReadSummaryAsync(string journal,
            CancellationToken cancellationToken) => ReadCoreAsync(journal, null, cancellationToken);

        internal static async Task<List<Entry>> ReadPendingAsync(string stage, Header header, int completed, long lastTiffLength,
            CancellationToken token)
        {
            string path = Path.Combine(stage, PendingFileName);
            if (!header.Series.IsTimeLapse || header.Series.SizeZ == 1 || completed >= header.Series.SizeT || !File.Exists(path))
                return [];
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The pending stack checkpoint is a linked file.");
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            if (!int.TryParse(await reader.ReadLineAsync(token).ConfigureAwait(false), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int timepoint) || timepoint != completed + 1)
                return [];

            var slices = new List<Entry>();
            await ReadEntriesAsync(reader, header, 1, header.Series.SizeZ, lastTiffLength, slices, token).ConfigureAwait(false);
            return slices;
        }

        private static async Task<(Header Header, int Completed, long LastTiffLength)> ReadCoreAsync(string journal,
            List<Entry>? entries, CancellationToken cancellationToken)
        {
            // Share only reads so a staged acquisition can be inspected once its writer has exited.
            if ((File.GetAttributes(journal) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The capture checkpoint is a linked file.");
            using var reader = new StreamReader(new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.Read));
            var header = Read<Header>(await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false));
            bool stack = Path.GetFileName(journal).Equals(StackFileName, StringComparison.OrdinalIgnoreCase);
            if (header == null || header.Version != Version || string.IsNullOrEmpty(header.OutputName) ||
                Path.GetFileName(header.OutputName) != header.OutputName || header.OutputName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !CameraSeriesRecovery.HasFormat(header.OutputName, header.Zarr) || header.Width <= 0 || header.Height <= 0 ||
                header.Channels is not { Length: > 0 } || header.Series.SizeZ <= 0 ||
                (stack ? !header.Series.IsZStack : !header.Series.IsTimeLapse) || header.ReducedLevels < 0 ||
                header.Layout is not ({ SampleBytes: 1, SourceSamples: 4 } or { SampleBytes: 1 or 2, SourceSamples: 1 or 3 }))
                throw new InvalidDataException("The staged acquisition has an invalid checkpoint header.");

            var (completed, lastLength) = await ReadEntriesAsync(reader, header, stack ? 1 : header.Series.SizeZ,
                header.Series.RecoveryUnits, 0, entries, cancellationToken).ConfigureAwait(false);
            return (header, completed, lastLength);
        }

        private static async Task<(int Completed, long LastTiffLength)> ReadEntriesAsync(StreamReader reader, Header header,
            int slicesPerEntry, int planned, long lastLength, List<Entry>? entries, CancellationToken cancellationToken)
        {
            int completed = 0;
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is string line)
            {
                Entry? point = Read<Entry>(line);
                if (point == null && await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) == null)
                    break; // An abrupt exit can leave a partly written final line.
                if (point == null || point.Number != completed + 1L || point.Number > planned ||
                    (header.Zarr ? point.TiffLength != null : point.TiffLength.GetValueOrDefault() <= lastLength) ||
                    point.Planes?.Length != slicesPerEntry || point.Planes.Any(slice => slice?.Length != header.Channels.Length) ||
                    point.Checksums?.LongLength != (long)slicesPerEntry * header.Channels.Length ||
                    point.Checksums.Any(checksum => !CameraPixelChecksum.IsValid(checksum)))
                    throw new InvalidDataException("The staged acquisition has an invalid checkpoint.");
                entries?.Add(point);
                completed = point.Number;
                lastLength = point.TiffLength.GetValueOrDefault();
            }
            return (completed, lastLength);
        }

        private static T? Read<T>(string? line) where T : class
        {
            try { return line == null ? null : JsonSerializer.Deserialize<T>(line, Json); }
            catch (JsonException) { return null; }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            try { pendingWriter?.Dispose(); }
            finally { writer.Dispose(); }
        }
    }
}
