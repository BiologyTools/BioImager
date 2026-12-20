extern alias BioGTKExport;

using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BioLib;
using Microsoft.VisualBasic.FileIO;
using ZarrNET.Core;
using ZarrNET.Core.Zarr.Store;
using Exporter = BioGTKExport::BioLib.Zarr;

namespace BioImager.ZarrExportRegression;

internal static class AcquisitionMetadataCsvRegression
{
    private static readonly string[] ExpectedHeader =
    [
        "source_dataset", "time_point_1based", "z_slice_1based", "channel_1based", "channel_name",
        "field_row_1based", "field_column_1based", "acquisition_start_utc", "field_start_utc",
        "elapsed_s", "exposure_ms", "focus_um", "stage_x_um", "stage_y_um", "requested_exposure_ms", "requested_interval_s"
    ];

    internal static async Task CheckPlanesAsync(BioImage image, bool reverseZ, bool expectMeasuredTiming, bool checkFileSafety)
    {
        var directory = Directory.CreateTempSubdirectory("BioGTK-PlaneCsv-");
        string original = image.Channels[0].Name;
        const string escapedName = " =\"Caméra, 1\"";
        try
        {
            string path = Path.Combine(directory.FullName, "planes.csv");
            if (checkFileSafety)
                image.Channels[0].Name = escapedName;
            var progress = new List<(long Rows, long? Total, bool Publishing)>();
            await ExportAsync(image, path, reportProgress: progress.Add);
            var rows = ReadRows(path);
            Require(rows.Count == image.SizeT * image.SizeZ * image.SizeC, "The CSV does not contain one row for each logical plane.");
            CheckProgress(progress, rows.Count, hasKnownTotal: true);
            int rowIndex = 0;
            for (int t = 0; t < image.SizeT; t++)
            for (int z = 0; z < image.SizeZ; z++)
            for (int c = 0; c < image.SizeC; c++)
            {
                var row = rows[rowIndex++];
                int capture = t * image.SizeZ + (reverseZ ? image.SizeZ - 1 - z : z);
                Require(row[0] == Path.GetFileName(image.SourceFile) && int.Parse(row[1], CultureInfo.InvariantCulture) == t + 1 &&
                    int.Parse(row[2], CultureInfo.InvariantCulture) == z + 1 && int.Parse(row[3], CultureInfo.InvariantCulture) == c + 1 &&
                    row[4] == (checkFileSafety && c == 0 ? "'" + escapedName : $"Caméra {c + 1}"),
                    "The CSV changed the image name, channel name or logical plane order.");
                Require(row[5] == "" && row[6] == "" && row[8] == "" &&
                    DateTimeOffset.Parse(row[7], CultureInfo.InvariantCulture) == new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
                    "The CSV did not retain the UTC acquisition start or populated mosaic fields on a stack.");
                Require(expectMeasuredTiming ? Close(row[9], capture * 0.31 + capture * capture * 0.019) : row[9] == "",
                    "The CSV changed the elapsed time for a plane.");
                Require(Close(row[10], 3 + capture) && Close(row[11], 60.3 - capture % image.SizeZ * 2.7) &&
                    Close(row[12], 123.25 + capture * 2.5) && Close(row[13], -77.5 + capture * 15.5),
                    "The CSV changed exposure or measured stage positions.");
                Require(Close(row[14], 17.625) && Close(row[15], 0.13),
                    "The CSV did not retain the requested exposure and interval alongside the measured values.");
            }

            if (checkFileSafety)
            {
                byte[] originalBytes = File.ReadAllBytes(path);
                await ExpectFailureAsync<IOException>(() => ExportAsync(image, path));
                Require(originalBytes.SequenceEqual(File.ReadAllBytes(path)), "Exporting to an existing CSV replaced it.");
                string canceled = Path.Combine(directory.FullName, "canceled.csv");
                await ExpectFailureAsync<OperationCanceledException>(() => ExportAsync(image, canceled, new CancellationToken(canceled: true)));
                using var stop = new CancellationTokenSource();
                var canceledUpdates = new List<(long Rows, long? Total, bool Publishing)>();
                await ExpectFailureAsync<OperationCanceledException>(() => ExportAsync(image, canceled, stop.Token, update =>
                {
                    canceledUpdates.Add(update);
                    if (update.Rows == 1)
                        stop.Cancel();
                }));
                Require(canceledUpdates.Count == 2 && canceledUpdates[1] == (1, rows.Count, false),
                    "Canceling after the first row reported publication or wrote extra rows.");
                Require(Directory.GetFiles(directory.FullName).SequenceEqual(new[] { path }),
                    "A canceled CSV export left a destination or temporary file.");
            }
        }
        finally
        {
            image.Channels[0].Name = original;
            directory.Delete(recursive: true);
        }
    }

    internal static async Task CheckConvertedMetadataAsync(BioImage source, BioImage converted, bool channelSpecific)
    {
        var directory = Directory.CreateTempSubdirectory("BioGTK-ConvertedTimingCsv-");
        try
        {
            string beforePath = Path.Combine(directory.FullName, "before.csv");
            string afterPath = Path.Combine(directory.FullName, "after.csv");
            await ExportAsync(source, beforePath);
            await ExportAsync(converted, afterPath);
            var before = ReadRows(beforePath);
            var after = ReadRows(afterPath);
            Require(before.Count == after.Count && before.Zip(after).All(pair =>
                pair.First.Skip(1).SequenceEqual(pair.Second.Skip(1))),
                "Conversion changed the recorded plane metadata in the CSV.");
            Require(after.All(row => row[7] == "2025-01-02T03:04:05.0000000Z"),
                "The converted Zarr CSV did not retain the UTC acquisition start.");
            if (channelSpecific)
            {
                var plane = after.Single(row => row[1] == "2" && row[2] == "2" && row[3] == "2");
                Require(Close(plane[11], 62.75) && Close(plane[12], 171.25) && Close(plane[13], -22.5),
                    "The converted Zarr CSV did not report measured positions in micrometers.");
                var incomplete = after.Single(row => row[1] == "2" && row[2] == "2" && row[3] == "3");
                Require(incomplete[11] == "" && Close(incomplete[12], 130.75) && incomplete[13] == "",
                    "The converted Zarr CSV filled in a missing stage measurement from another channel.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static async Task CheckMosaicAsync(BioImage image)
    {
        var directory = Directory.CreateTempSubdirectory("BioGTK-MosaicCsv-");
        try
        {
            string path = Path.Combine(directory.FullName, "mosaic.csv");
            var progress = new List<(long Rows, long? Total, bool Publishing)>();
            await ExportAsync(image, path, reportProgress: progress.Add);
            var rows = ReadRows(path);
            Require(rows.Count == 3 * image.SizeC, "The partial mosaic CSV did not contain exactly three captured fields.");
            CheckProgress(progress, rows.Count, hasKnownTotal: true);
            string[] fields = rows.Select(row => $"{row[5]},{row[6]}").Distinct().Order().ToArray();
            Require(fields.SequenceEqual(new[] { "1,1", "1,2", "2,2" }), "The mosaic CSV changed the field coordinates.");
            Require(rows.All(row => row[1] == "" && row[2] == "" && row[9] == "" &&
                DateTimeOffset.TryParse(row[7], CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                DateTimeOffset.TryParse(row[8], CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                Close(row[10], 50) && Close(row[11], 45) && Close(row[14], 50) && row[15] == ""),
                "The mosaic CSV did not retain the field acquisition time, measured exposure, focus or requested exposure.");
            Require(rows.Where(row => row[5] == "1" && row[6] == "1").All(row => Close(row[12], 12.5) && Close(row[13], 23.5)),
                "The mosaic CSV changed the first field's measured stage position.");
            Console.WriteLine($"PASS {Path.GetFileName(image.SourceFile)} acquisition CSV ({rows.Count} captured field/channel rows)");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static async Task CheckAcquisitionStartAsync(BioImage image, string path, DateTimeOffset? expected)
    {
        await ExportAsync(image, path);
        var rows = ReadRows(path);
        string start = expected?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? "";
        Require(rows.Count == image.SizeT * image.SizeZ * image.SizeC && rows.All(row => row[7] == start),
            $"Acquisition CSV did not retain the expected UTC start '{start}'.");
    }

    internal static async Task CheckFieldAsync(BioImage image, AForge.Point3D stage)
    {
        var directory = Directory.CreateTempSubdirectory("BioGTK-FieldCsv-");
        try
        {
            string path = Path.Combine(directory.FullName, "field.csv");
            await ExportAsync(image, path);
            var rows = ReadRows(path);
            Require(rows.Count == image.SizeC, "A field CSV should contain one row per logical camera channel.");
            for (int c = 0; c < rows.Count; c++)
            {
                var row = rows[c];
                Require(row[1] == "1" && row[2] == "1" && row[3] == (c + 1).ToString(CultureInfo.InvariantCulture) &&
                    row[4] == image.Channels[c].Name && row[5] == "" && row[6] == "" && row[8] == "" &&
                    DateTimeOffset.TryParse(row[7], CultureInfo.InvariantCulture, DateTimeStyles.None, out var acquired) &&
                    acquired.Offset == TimeSpan.Zero && row[9] == "" &&
                    Close(row[10], 50) && Close(row[11], stage.Z) && Close(row[12], stage.X) && Close(row[13], stage.Y) &&
                    Close(row[14], 50) && row[15] == "",
                    "The field CSV changed the channel, UTC timestamp, exposure or stage coordinates.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static async Task CheckRemoteMosaicAsync(string localPath, string remoteUrl, string? missingUrl, string? slowUrl,
        string? shortUrl, string? streamingUrl, string? exportDirectory)
    {
        var directory = Directory.CreateTempSubdirectory("BioGTK-RemoteMosaicCsv-");
        try
        {
            string protocol = new Uri(remoteUrl).Scheme == "s3" ? "S3" : "HTTP";
            using var local = await OpenMosaicAsync(Path.GetFullPath(localPath));
            using var remote = await OpenMosaicAsync(remoteUrl);
            string localCsv = Path.Combine(directory.FullName, "local.csv");
            string remoteCsv = Path.Combine(directory.FullName, "remote.csv");
            await ExportAsync(local, localCsv);
            var progress = new List<(long Rows, long? Total, bool Publishing)>();
            await ExportAsync(remote, remoteCsv, reportProgress: progress.Add);
            Require(File.ReadAllBytes(localCsv).SequenceEqual(File.ReadAllBytes(remoteCsv)),
                "Remote mosaic export changed the field or channel metadata.");
            var rows = ReadRows(remoteCsv);
            Require(rows.Count == 3 * remote.SizeC, "Remote export did not include all three captured fields.");
            var fields = remote.zarrReader.RawAttributes!.Value.GetProperty("bioimager").GetProperty("mosaicFields");
            bool hasKnownTotal = fields.TryGetProperty("count", out var declared) && declared.TryGetInt32(out int count) && count >= 0;
            CheckProgress(progress, rows.Count, hasKnownTotal);
            Console.WriteLine($"PASS {protocol} mosaic acquisition CSV matches the local CSV ({rows.Count} captured field/channel rows)");

            var exports = exportDirectory == null ? directory : Directory.CreateDirectory(exportDirectory);
            if (exportDirectory != null)
                Require(!exports.EnumerateFileSystemInfos().Any(), "Choose an empty export directory.");
            await Program.CheckRemoteMosaicReexportAsync(local, remote, exports.FullName);

            if (missingUrl != null)
            {
                using var missing = await OpenMosaicAsync(missingUrl);
                var failure = await ExpectFailureAsync<IOException>(() => ExportAsync(missing,
                    Path.Combine(directory.FullName, "missing.csv")));
                Require(failure.Message.Contains("missing its field record", StringComparison.Ordinal),
                    "Missing remote field records did not report the expected error.");
                Require(Directory.GetFiles(directory.FullName).Length == 2,
                    "A missing remote field log left a CSV or temporary file.");
                Console.WriteLine($"PASS {protocol} mosaic with a missing field log leaves no export files");

                string destination = Path.Combine(directory.FullName, "missing.ome.zarr");
                await ExpectFailureAsync<IOException>(() => Task.Run(() => Exporter.SaveZarr(missing, destination)));
                CheckUnpublishedZarr(destination);
                Console.WriteLine($"PASS missing {protocol} field log leaves no Zarr dataset or staging directory");
            }

            if (slowUrl != null)
            {
                using var slow = await OpenMosaicAsync(slowUrl);
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await ExpectFailureAsync<OperationCanceledException>(() => ExportAsync(slow,
                    Path.Combine(directory.FullName, "canceled.csv"), cancellation.Token));
                Require(Directory.GetFiles(directory.FullName).Length == 2,
                    "Canceling a remote field log read left a CSV or temporary file.");
                Console.WriteLine($"PASS canceled {protocol} field log read leaves no export files");

                using var zarrCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                string destination = Path.Combine(directory.FullName, "canceled.ome.zarr");
                await ExpectFailureAsync<OperationCanceledException>(() => Task.Run(() =>
                    Exporter.SaveZarr(slow, destination, includeV2: true, zarrCancellation.Token)));
                CheckUnpublishedZarr(destination);
                Console.WriteLine($"PASS canceled {protocol} field log read leaves no Zarr dataset or staging directory");
            }

            if (shortUrl != null)
            {
                using var incomplete = await OpenMosaicAsync(shortUrl);
                string destination = Path.Combine(directory.FullName, "incomplete.ome.zarr");
                var failure = await ExpectFailureAsync<InvalidDataException>(() => Task.Run(() => Exporter.SaveZarr(incomplete, destination)));
                Require(failure.Message.Contains("saved field count", StringComparison.Ordinal),
                    "An incomplete mosaic field log did not report the expected field count error.");
                CheckUnpublishedZarr(destination);
                Console.WriteLine($"PASS incomplete {protocol} field log leaves no Zarr dataset or staging directory");
            }

            if (streamingUrl != null)
            {
                using var malformed = await OpenMosaicAsync(streamingUrl);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                string destination = Path.Combine(directory.FullName, "malformed.csv");
                await ExpectFailureAsync<JsonException>(() => ExportAsync(malformed, destination, deadline.Token));
                Require(Directory.GetFiles(directory.FullName).Length == 2,
                    "A malformed remote field log left a CSV or temporary file.");
                Console.WriteLine($"PASS {protocol} CSV parser rejected the first record while the rest of the response was still pending");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static async Task<BioImage> OpenMosaicAsync(string source) =>
            await BioImage.OpenFile(source, 0, false, false, false, 0, 0, 0, 0).WaitAsync(TimeSpan.FromSeconds(30))
                ?? throw new InvalidDataException("The mosaic fixture did not open.");

        void CheckUnpublishedZarr(string destination) => Require(!Path.Exists(destination) &&
            !Directory.EnumerateFileSystemEntries(directory.FullName, ".biogtk-zarr-*").Any(),
            "An unsuccessful Zarr export left a dataset or staging directory.");
    }

    internal static async Task CheckSharedReaderAsync(string remoteUrl)
    {
        var directory = Directory.CreateTempSubdirectory("BioGTK-SharedZarrReader-");
        try
        {
            using var client = new HttpClient();
            using var denied = await client.GetAsync(remoteUrl.TrimEnd('/') + "/bioimager/mosaic-fields.jsonl",
                HttpCompletionOption.ResponseHeadersRead);
            Require(denied.StatusCode == System.Net.HttpStatusCode.Forbidden,
                "The fixture server must reject field-log requests without the shared reader's header.");

            using var image = await BioImage.OpenFile(remoteUrl, 0, false, false, false, 0, 0, 0, 0)
                ?? throw new InvalidDataException("The shared-reader fixture did not open.");
            using var original = image.zarrReader;
            using var authenticatedClient = new HttpClient();
            authenticatedClient.DefaultRequestHeaders.Add("X-BioTools-Fixture", "shared-reader");
            using var reader = await OmeZarrReader.OpenAsync(new HttpZarrStore(remoteUrl, authenticatedClient));
            image.zarrReader = reader;

            string csv = Path.Combine(directory.FullName, "fields.csv");
            await ExportAsync(image, csv);
            Require(ReadRows(csv).Count == 3 * image.SizeC, "The shared store did not provide all captured field records.");
            string copy = Path.Combine(directory.FullName, "shared-reader.ome.zarr");
            await Task.Run(() => Exporter.SaveZarr(image, copy, includeV2: true));
            Require(File.Exists(Path.Combine(copy, "bioimager", "mosaic-fields.jsonl")),
                "Saving the mosaic did not preserve the field log from the shared store.");
            Console.WriteLine("PASS the CSV and Zarr exports use the already-open store for protected field records");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void CheckProgress(List<(long Rows, long? Total, bool Publishing)> updates, long rows, bool hasKnownTotal)
    {
        long? expected = hasKnownTotal ? rows : null;
        Require(updates.Count >= 3 && updates[0] == (0, expected, false) && updates[1] == (1, expected, false) &&
            updates[^1] == (rows, rows, true), "CSV progress did not report the first row and final publication count.");
        Require(updates.Take(updates.Count - 1).All(update => !update.Publishing && update.Total == expected) &&
            updates.Zip(updates.Skip(1)).All(pair => pair.First.Rows <= pair.Second.Rows),
            "CSV progress changed the expected total or moved backwards.");
        if (hasKnownTotal)
            Require(updates[^2] == (rows, rows, false), "CSV progress omitted the last row before publishing.");
    }

    private static async Task ExportAsync(BioImage image, string path, CancellationToken token = default,
        Action<(long Rows, long? Total, bool Publishing)>? reportProgress = null)
    {
        var type = typeof(Exporter).Assembly.GetType("BioGTK.AcquisitionMetadataCsv", throwOnError: true)!;
        var method = type.GetMethod("ExportAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(null, [image, path, token, reportProgress])!;
    }

    private static List<string[]> ReadRows(string path)
    {
        using var csv = new TextFieldParser(path, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        csv.SetDelimiters(",");
        Require(csv.ReadFields()?.SequenceEqual(ExpectedHeader) == true, "The acquisition CSV header changed.");
        var rows = new List<string[]>();
        while (!csv.EndOfData)
        {
            var row = csv.ReadFields();
            Require(row?.Length == ExpectedHeader.Length, "The acquisition CSV has a row that does not match the header.");
            rows.Add(row!);
        }
        return rows;
    }

    private static async Task<T> ExpectFailureAsync<T>(Func<Task> run) where T : Exception
    {
        try
        {
            await run();
        }
        catch (T error)
        {
            return error;
        }
        throw new InvalidDataException($"The CSV export did not fail with {typeof(T).Name}.");
    }

    private static bool Close(string text, double expected) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double actual) && Math.Abs(actual - expected) < 1e-8;

    private static void Require(bool expected, string message)
    {
        if (!expected)
            throw new InvalidDataException(message);
    }
}
