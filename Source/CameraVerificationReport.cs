using System.Globalization;
using System.Text;

namespace BioImager
{
    internal enum CameraVerificationCheck
    {
        FullResolutionPlane,
        MosaicField,
        PyramidPlane
    }

    internal sealed record CameraVerificationSummary(CameraVerificationCheck Check, int? Checked, int? Failed,
        CameraVerificationFailure? FirstFailure, string? Error = null);

    internal sealed class CameraVerificationReport : IDisposable
    {
        private const string Header = "record_type,source_dataset,format,verification_started_utc,check,status,checked_count,failed_count,"
            + "time_point_1based,z_slice_1based,channel_1based,channel_name,pyramid_level,field_row_1based,field_column_1based,message";
        private readonly CameraSeriesPreview source;
        private readonly List<CameraVerificationSummary> checks = [];
        private readonly string dataset;
        private readonly string format;
        private readonly string started = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        private FileStream? failureFile;
        private StreamWriter? failureWriter;

        private CameraVerificationReport(CameraSeriesPreview source)
        {
            this.source = source;
            dataset = CameraSeriesPreview.EscapeCsvText(Path.GetFileName(Path.TrimEndingDirectorySeparator(source.SourcePath)));
            format = source is CameraZarrPreview ? "OME-Zarr" : "OME-TIFF";
            try
            {
                string path = Path.Combine(Path.GetTempPath(), $"bioimager-verification-{Guid.NewGuid():N}.tmp");
                failureFile = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
                    FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                failureWriter = new StreamWriter(failureFile, new UTF8Encoding(false), 4096, leaveOpen: true) { NewLine = "\r\n" };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                StorageError = ex.Message;
                Dispose();
            }
        }

        internal IReadOnlyList<CameraVerificationSummary> Checks => checks;
        internal bool CanExport => failureFile != null;
        internal string? StorageError { get; private set; }

        internal static async Task<CameraVerificationReport> VerifyAsync(CameraSeriesPreview source, IProgress<int>? baseProgress,
            IProgress<int>? pyramidProgress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var report = new CameraVerificationReport(source);
            try
            {
                await using var reader = source.CreateReader();
                if (source.IsMosaicScan)
                    await CheckAsync(CameraVerificationCheck.MosaicField, failure =>
                        source.VerifyMosaicAsync(baseProgress, cancellationToken, reportFailure: failure, reader: reader)).ConfigureAwait(false);
                else
                    await CheckAsync(CameraVerificationCheck.FullResolutionPlane, failure =>
                        source.VerifySeriesAsync(baseProgress, cancellationToken, reportFailure: failure, reader: reader)).ConfigureAwait(false);
                if (source.ReducedLevels > 0 || source.PyramidChecksums != null)
                    await CheckAsync(CameraVerificationCheck.PyramidPlane, failure =>
                        source.VerifyPyramidAsync(pyramidProgress, cancellationToken, failure, reader)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                report.WriteFailures(writer => writer.Flush());
                cancellationToken.ThrowIfCancellationRequested();
                return report;
            }
            catch
            {
                report.Dispose();
                throw;
            }

            async Task CheckAsync(CameraVerificationCheck check,
                Func<Action<CameraVerificationFailure>, Task<(int Checked, int Failed, CameraVerificationFailure? FirstFailure)>> verify)
            {
                try
                {
                    var result = await verify(failure => report.RecordFailure(check, failure)).ConfigureAwait(false);
                    report.checks.Add(new CameraVerificationSummary(check, result.Checked, result.Failed, result.FirstFailure));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    report.checks.Add(new CameraVerificationSummary(check, null, null, null, ex.Message));
                }
            }
        }

        internal async Task SaveAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var failures = failureFile ?? throw new InvalidOperationException("The verification report is unavailable.");
            path = Path.GetFullPath(path);
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("An item already exists at the report path. Choose a new name.");
            string staging = Path.Combine(Path.GetDirectoryName(path)!, $".bioimager-verification-{Guid.NewGuid():N}.tmp");
            bool staged = false;
            try
            {
                await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    staged = true;
                    await using (var csv = new StreamWriter(file, new UTF8Encoding(true), 4096, leaveOpen: true) { NewLine = "\r\n" })
                    {
                        await csv.WriteLineAsync(Header.AsMemory(), cancellationToken).ConfigureAwait(false);
                        foreach (var check in checks)
                        {
                            string status = check.Error != null ? "error" : check.Checked == 0 ? "unavailable"
                                : check.Failed > 0 ? "failed" : "passed";
                            string row = ReportRow("summary", check.Check, status, check.Checked, check.Failed, null, check.Error);
                            await csv.WriteLineAsync(row.AsMemory(), cancellationToken).ConfigureAwait(false);
                        }
                    }
                    failures.Position = 0;
                    await failures.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staging, path);
            }
            finally
            {
                if (staged)
                    File.Delete(staging);
            }
        }

        private void RecordFailure(CameraVerificationCheck check, CameraVerificationFailure failure) =>
            WriteFailures(writer => writer.WriteLine(ReportRow("failure", check, "failed", null, null, failure.Location, failure.Message)));

        private void WriteFailures(Action<StreamWriter> write)
        {
            if (failureWriter == null)
                return;
            try
            {
                write(failureWriter);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StorageError = ex.Message;
                Dispose();
            }
        }

        private string ReportRow(string record, CameraVerificationCheck check, string status, int? inspected, int? failed,
            CameraVerificationLocation? location, string? message)
        {
            var field = location?.Field;
            var plane = field == null ? location : null;
            string checkName = check switch
            {
                CameraVerificationCheck.FullResolutionPlane => "full_resolution_plane",
                CameraVerificationCheck.MosaicField => "mosaic_field",
                CameraVerificationCheck.PyramidPlane => "pyramid_plane",
                _ => throw new ArgumentOutOfRangeException(nameof(check))
            };
            return string.Join(',', record, dataset, format, started, checkName, status, Number(inspected), Number(failed),
                Number(plane?.T + 1), Number(plane?.Z + 1), Number(plane?.Channel + 1),
                plane is { } coordinates ? CameraSeriesPreview.EscapeCsvText(source.Channels[coordinates.Channel]) : "",
                Number(location?.Level), Number(field?.Row + 1), Number(field?.Column + 1), CameraSeriesPreview.EscapeCsvText(message));
        }

        private static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

        public void Dispose()
        {
            var writer = failureWriter;
            var file = failureFile;
            failureWriter = null;
            failureFile = null;
            try
            {
                writer?.Dispose();
            }
            catch (IOException ex)
            {
                StorageError ??= ex.Message;
            }
            try
            {
                file?.Dispose();
            }
            catch (IOException ex)
            {
                StorageError ??= ex.Message;
            }
        }
    }
}
