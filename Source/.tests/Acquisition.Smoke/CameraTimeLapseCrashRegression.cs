using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using BioImager;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private const string CrashReady = "TIME-LAPSE CHECKPOINT READY";
    private const int CompletedBeforeCrash = 2;

    private static async Task<int> StageTimeLapseForCrashAsync(string directory, bool zarr, string phase)
    {
        ConfigureSimulation();
        BioLib.BioImage.Initialize(string.Empty);
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        SetFocusMarker(camera, 0);
        using var finish = new CancellationTokenSource();
        var frames = new InlineProgress<int>(completed =>
        {
            SetFocusMarker(camera, completed);
            if (phase == "capture" && completed == CompletedBeforeCrash * PlaneCount + 1)
                PauseForTermination();
            if (phase != "capture" && completed == CompletedBeforeCrash * PlaneCount)
                finish.Cancel();
        });
        var finalizing = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
        {
            string indexing = zarr ? "Updating Zarr array dimensions" : "Indexing TIFF pyramid pages";
            string publishing = zarr ? "Publishing OME-Zarr" : "Publishing OME-TIFF";
            if ((phase == "indexing" && update.Completed == 1 && update.Message.StartsWith(indexing, StringComparison.Ordinal)) ||
                (phase == "publishing" && update.Message.StartsWith(publishing, StringComparison.Ordinal)))
                PauseForTermination();
        });
        var takeTimeLapse = typeof(Microscope).GetMethod("TakeTimeLapseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        int plannedTimepoints = !zarr && phase == "indexing" ? 10_000 : 5;
        await (Task)takeTimeLapse.Invoke(null,
            [plannedTimepoints, TimeSpan.FromMilliseconds(30), finish.Token, zarr, directory, true, (10d, 5d, 2.5d), frames,
                CancellationToken.None, finalizing, null, null, null, null])!;
        return 1;

        static void PauseForTermination()
        {
            Console.WriteLine(CrashReady);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private static async Task CheckCrashedTimeLapsesAsync(string output)
    {
        string discovery = Directory.CreateDirectory(Path.Combine(output, "recovery-list")).FullName;
        foreach (bool zarr in new[] { false, true })
        foreach (string phase in new[] { "capture", "indexing", "publishing" })
        {
            bool duringCapture = phase == "capture";
            string format = zarr ? "zarr" : "tiff";
            string formatLabel = zarr ? "OME-Zarr" : phase == "indexing" ? "OME-TIFF (BigTIFF)" : "OME-TIFF";
            string directory = Directory.CreateDirectory(Path.Combine(output, $"crashed-{format}-{phase}")).FullName;
            string stage = await InterruptSimulatedTimeLapseAsync(directory, zarr, phase);
            string journal = Path.Combine(stage, "camera-timepoints.jsonl");
            string[] lines = await ReadCrashedJournalAsync(journal);
            Require(lines.Length == CompletedBeforeCrash + 1, "The crash journal missed a completed time point or included the incomplete time point.");
            var header = JsonNode.Parse(lines[0])!;
            var checkpoint = JsonNode.Parse(lines[1])!;
            Require((bool)header["zarr"]! == zarr && (int)header["height"]! == CameraHeight && (int)header["width"]! == CameraWidth &&
                (int)header["series"]!["sizeZ"]! == PlaneCount && (double)header["series"]!["zSpacing"]! == 2.5 &&
                (double)header["pixelSizeX"]! == 0.5 && (double)header["pixelSizeY"]! == 0.4 &&
                (int)header["reducedLevels"]! > 0 && (int)checkpoint["number"]! == 1,
                "The staged time-lapse lost its format, calibration, or planned Z layout.");
            var planes = checkpoint["planes"]!.AsArray();
            Require(planes.Count == PlaneCount && planes.All(slice => slice!.AsArray().Count == Channels) &&
                (double)planes[0]![0]!["focus"]! == (zarr ? 5 : 10) && (double)planes[0]![0]!["exposure"]! > 0 &&
                checkpoint["checksums"]!.AsArray().Count == PlaneCount * Channels,
                "Completed time-point metadata was missing or had the wrong Z/C order.");

            if (zarr && duringCapture)
            {
                using var store = new LocalFileSystemStore(stage);
                var root = await ZarrGroup.OpenRootAsync(store);
                for (int level = 0; level <= (int)header["reducedLevels"]!; level++)
                {
                    var array = await root.OpenArrayAsync(level.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var saved = await array.ReadRegionAsync([0, 1, 0, 0, 0], [1, 2, 1, 1, 1]);
                    var pending = await array.ReadRegionAsync([CompletedBeforeCrash, 1, PlaneCount - 1, 0, 0],
                        [CompletedBeforeCrash + 1, 2, PlaneCount, 1, 1]);
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(saved) == FocusMarker(PlaneCount - 1, 1) &&
                        BinaryPrimitives.ReadUInt16LittleEndian(pending) == FocusMarker(CompletedBeforeCrash * PlaneCount, 1),
                        "The crashed Zarr did not have both committed pixels and an uncommitted slice at the pyramid level.");
                }
            }
            else if (duringCapture)
            {
                string path = Path.Combine(stage, "base.tif");
                long retainedLength = (long)JsonNode.Parse(lines[^1])!["tiffLength"]!;
                Require(retainedLength < new FileInfo(path).Length, "The crashed TIFF did not contain trailing uncommitted pages.");
            }
            else if (zarr)
            {
                var full = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(stage, "0", "zarr.json")))!;
                var reduced = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(stage, "1", "zarr.json")))!;
                Require((int)full["shape"]![0]! == CompletedBeforeCrash &&
                    (int)reduced["shape"]![0]! == (phase == "indexing" ? 5 : CompletedBeforeCrash),
                    "The test did not interrupt Zarr during the expected metadata transition.");
                if (phase == "indexing")
                    await File.WriteAllTextAsync(Path.Combine(stage, "1", "zarr.json.tmp"), "{\"shape\":[");
            }
            else
            {
                string directories = Path.Combine(stage, "camera-tiff-directories.bin");
                long retainedLength = (long)JsonNode.Parse(lines[^1])!["tiffLength"]!;
                Require(File.Exists(directories) && new FileInfo(directories).Length < retainedLength,
                    "The TIFF finalization checkpoint did not contain a directory-only snapshot.");
                string stagedTiff = Path.Combine(stage, "base.tif");
                using (var stream = File.OpenRead(stagedTiff))
                {
                    var bytes = new byte[4];
                    stream.ReadExactly(bytes);
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2)) == (phase == "indexing" ? 43 : 42),
                        "The TIFF crash test staged the wrong TIFF container.");
                }
                using var tiff = OpenTiff(stagedTiff);
                Require(tiff.GetField(BitMiracle.LibTiff.Classic.TiffTag.SUBIFD) != null,
                    "The test did not interrupt TIFF after indexing the first pyramid page.");
            }

            await File.AppendAllTextAsync(journal, $"{{\"number\":{CompletedBeforeCrash + 1},");
            string[] original = Snapshot(stage);
            string suffix = zarr ? ".ome.zarr" : ".ome.tif";
            string outputPath = Path.Combine(directory, "restored" + suffix);
            var recovery = await OpenTimeLapseRecoveryAsync(stage);
            var estimate = await EstimateRecoveryStorageAsync(recovery, outputPath);
            Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([stage]) && Snapshot(stage).SequenceEqual(original),
                "Estimating time-lapse recovery wrote to the checkpoint or destination.");
            Func<string, ulong?>? availableBytes = phase == "publishing" ? _ => null : null;
            if (duringCapture)
            {
                ulong copyBytes = zarr ? ZarrRecoveryCopyBytes(stage, (int)header["reducedLevels"]!)
                    : (ulong)JsonNode.Parse(lines[^1])!["tiffLength"]!;
                var preflight = new List<string>();
                var beforeCopy = new InlineProgress<(string Message, long Completed, long? Total)>(update => preflight.Add(update.Message));
                try
                {
                    await SaveTimeLapseRecoveryAsync(recovery, outputPath, beforeCopy, readAvailableBytes: parent =>
                    {
                        Require(parent == directory && Directory.EnumerateFileSystemEntries(parent).SequenceEqual([stage]),
                            "Recovery did not check the destination before creating its scratch folder.");
                        return copyBytes - 1;
                    });
                    throw new InvalidDataException("The low-space recovery preflight permitted a copy.");
                }
                catch (IOException ex) when (ex.GetType().Name == "InsufficientSpaceException")
                {
                    const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
                    decimal required = (decimal)ex.GetType().GetProperty("RequiredBytes", Internal)!.GetValue(ex)!;
                    ulong available = (ulong)ex.GetType().GetProperty("AvailableBytes", Internal)!.GetValue(ex)!;
                    Require(required == copyBytes && available == copyBytes - 1 && preflight.Count == 1 &&
                        preflight[0].StartsWith("Checking destination space", StringComparison.Ordinal) &&
                        Directory.EnumerateFileSystemEntries(directory).SequenceEqual([stage]) && Snapshot(stage).SequenceEqual(original),
                        "The disk-space check counted assets outside the completed time points or began writing on failure.");
                }
                availableBytes = _ => copyBytes;

                using var cancellation = new CancellationTokenSource();
                var cancelCopy = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
                {
                    if (update.Message.StartsWith("Copying completed", StringComparison.Ordinal))
                        cancellation.Cancel();
                });
                try
                {
                    await SaveTimeLapseRecoveryAsync(recovery, outputPath, cancelCopy, cancellation.Token);
                    throw new InvalidDataException("Canceling recovery published an image.");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([stage]), "Canceling recovery retained temporary output.");
                }
            }

            await SaveTimeLapseRecoveryAsync(recovery, outputPath, readAvailableBytes: availableBytes);
            decimal written = zarr ? Directory.EnumerateFiles(outputPath, "*", SearchOption.AllDirectories)
                .Sum(path => (decimal)new FileInfo(path).Length) : new FileInfo(outputPath).Length;
            Require(estimate.OutputBytes == written && estimate.PeakBytes >= written,
                $"The {format} {phase} recovery estimated {estimate.OutputBytes} output bytes and {estimate.PeakBytes} peak bytes, but wrote {written} bytes.");
            await CheckStoppedOutputAsync(outputPath, zarr, PlaneCount, CompletedBeforeCrash, pyramidal: true);
            var review = await OpenCameraReviewAsync(outputPath);
            int planned = (int)header["series"]!["sizeT"]!;
            string recoverySummary = $"Recovered {CompletedBeforeCrash:N0} of {planned:N0} planned time points";
            Require(RecoveryCounts(outputPath, zarr) == (planned, CompletedBeforeCrash),
                "The image metadata lost the planned and recovered time-point counts.");
            for (int t = 0; t < CompletedBeforeCrash; t++)
            for (int z = 0; z < PlaneCount; z++)
            for (int c = 0; c < Channels; c++)
            {
                int capturedSlice = zarr ? PlaneCount - 1 - z : z;
                var (frame, read) = await RenderCameraRegionAsync(review, z, c, t, new System.Drawing.Rectangle(0, 0, 1, 1));
                using (frame)
                    Require(read(System.Drawing.Point.Empty).First == FocusMarker(t * PlaneCount + capturedSlice, c), "Recovery changed a camera plane.");
            }
            string metadata = DescribeReviewPlane(review, 0, 0, 0);
            Require(metadata.Contains(zarr ? "Focus 5 µm" : "Focus 10 µm", StringComparison.Ordinal) &&
                metadata.Contains($"Requested interval {0.03:G6} s", StringComparison.Ordinal) &&
                metadata.Contains(recoverySummary, StringComparison.Ordinal),
                $"Recovery lost the measured focus, interval, or time-point counts. Review metadata: {metadata}");
            double elapsed = (double)planes[0]![0]!["elapsed"]!;
            double nextElapsed = (double)JsonNode.Parse(lines[2])!["planes"]![0]![0]!["elapsed"]!;
            Require(nextElapsed > elapsed && Math.Abs(PlaybackDelay(review, 0, 0, 0, 1, 0) - (nextElapsed - elapsed)) < 1e-8,
                "Timeline playback did not use the recovered camera timestamps.");
            Require(Snapshot(stage).SequenceEqual(original), "Recovery changed the interrupted acquisition.");
            if (!zarr)
                CheckTiffPyramidCalibration(outputPath, (0.5, 0.4, 2.5), new System.Drawing.Size(150, 128));
            Console.WriteLine($"PASS Recovered the completed time points of a terminated {formatLabel} time-lapse during {phase} with its pyramid, checksums, and micron calibration.");

            if (phase == "publishing")
            {
                string entry = Path.Combine(discovery, ".bioimager-" + format);
                Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(stage, entry);
                string log = Path.Combine(entry, "camera-timepoints.jsonl");
                var records = await File.ReadAllLinesAsync(log);
                var entryHeader = JsonNode.Parse(records[0])!;
                entryHeader["outputName"] = zarr ? "Brightfield.ome.zarr" : "Darkfield.ome.tif";
                entryHeader["started"] = zarr ? "2026-03-03T08:30:00+00:00" : "2026-03-02T08:30:00+00:00";
                records[0] = entryHeader.ToJsonString();
                await File.WriteAllLinesAsync(log, records);
            }

            if (!duringCapture)
                continue;

            string copies = Directory.CreateDirectory(Path.Combine(output, $"recovery-metadata-{format}")).FullName;
            string converted = Path.Combine(copies, zarr ? "converted.ome.tiff" : "converted.ome.zarr");
            await CheckRecoveryFormatAsync(recovery, outputPath, converted, pyramidal: true, checkCancellation: true);
            Require(RecoveryCounts(converted, zarr: !zarr) == (planned, CompletedBeforeCrash),
                "Converting the recovered series lost its time-point counts.");
            await CheckInvalidRecoveryCountsAsync(converted, zarr: !zarr);

            string[] savedSnapshot = Snapshot(outputPath);
            try
            {
                await SaveTimeLapseRecoveryAsync(recovery, outputPath);
                throw new InvalidDataException("Recovery overwrote a saved image.");
            }
            catch (IOException ex) when (ex.Message.Contains("already exists", StringComparison.Ordinal))
            {
                Require(Snapshot(outputPath).SequenceEqual(savedSnapshot), "Retrying recovery modified the existing output.");
            }

            checkpoint["checksums"]![0] = new string('0', 64);
            lines[1] = checkpoint.ToJsonString();
            await File.WriteAllLinesAsync(journal, lines);
            string invalidPath = Path.Combine(directory, "invalid" + suffix);
            try
            {
                await SaveTimeLapseRecoveryAsync(await OpenTimeLapseRecoveryAsync(stage), invalidPath);
                throw new InvalidDataException("Recovery published pixels that failed their capture checksum.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("verification failed", StringComparison.OrdinalIgnoreCase))
            {
                Require(Directory.EnumerateFileSystemEntries(directory).ToHashSet().SetEquals([stage, outputPath]),
                    "Failed recovery published an image or left temporary data.");
            }
        }
        await CheckRecoveryListAsync(discovery);
    }

    private static async Task CheckRecoveryFormatAsync(object recovery, string native, string converted, bool pyramidal,
        bool checkCancellation = false)
    {
        string intermediate = Path.ChangeExtension(converted, Directory.Exists(native) ? ".zarr" : ".tif");
        var sourceEstimate = await EstimateRecoveryStorageAsync(recovery, intermediate);
        var estimate = await EstimateRecoveryStorageAsync(recovery, converted);
        Require(estimate.OutputBytes > 0 &&
            estimate.PeakBytes == Math.Max(sourceEstimate.PeakBytes, sourceEstimate.OutputBytes + estimate.OutputBytes) &&
            !Path.Exists(intermediate) && !Path.Exists(converted),
            "The conversion estimate did not account for the temporary native image or created an output file.");
        var before = Snapshot(native);
        string parent = Path.GetDirectoryName(converted)!;
        if (checkCancellation)
        {
            var originalEntries = Directory.EnumerateFileSystemEntries(parent).ToHashSet();
            using var cancel = new CancellationTokenSource();
            var progress = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
            {
                if (update.Message.StartsWith("Copying camera frames", StringComparison.Ordinal) && update.Completed > 0)
                    cancel.Cancel();
            });
            try
            {
                await SaveTimeLapseRecoveryAsync(recovery, converted, progress, cancel.Token);
                throw new InvalidDataException("A recovery canceled during conversion still published an image.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Require(originalEntries.SetEquals(Directory.EnumerateFileSystemEntries(parent)),
                    "A canceled format conversion left an output or a scratch directory.");
            }
        }
        await SaveTimeLapseRecoveryAsync(recovery, converted);
        await CheckSavedSeriesMatchAsync(native, converted, await OpenCameraReviewAsync(native), pyramidal: pyramidal, preservePyramid: pyramidal);
        Require(!Path.Exists(intermediate) && !Directory.EnumerateDirectories(parent, ".bioimager-recovery-*").Any() &&
            before.SequenceEqual(Snapshot(native)), "Cross-format recovery left temporary files or changed the native reference.");
        Console.WriteLine($"PASS recovered a camera series directly to {(Directory.Exists(converted) ? "OME-Zarr" : "OME-TIFF")} with calibration in microns.");
    }

    private static async Task<int> WriteRecoveredTimeLapseFixturesAsync(string directory)
    {
        try
        {
            directory = Directory.CreateDirectory(directory).FullName;
            string tiff = Path.Combine(directory, "recovered.ome.tif"), zarr = Path.Combine(directory, "recovered.ome.zarr");
            if (Path.Exists(tiff) || Path.Exists(zarr))
                throw new IOException("Choose a new directory for the recovered time-lapse fixtures.");

            foreach (bool saveZarr in new[] { false, true })
            {
                var scratch = Directory.CreateTempSubdirectory("BioImager-RecoveredFixture-");
                try
                {
                    string stage = await InterruptSimulatedTimeLapseAsync(scratch.FullName, saveZarr, "capture");
                    await ReadCrashedJournalAsync(Path.Combine(stage, "camera-timepoints.jsonl"));
                    string output = saveZarr ? zarr : tiff;
                    await SaveTimeLapseRecoveryAsync(await OpenTimeLapseRecoveryAsync(stage), output);
                    await CheckStoppedOutputAsync(output, saveZarr, PlaneCount, CompletedBeforeCrash, pyramidal: true);
                    Console.WriteLine($"PASS wrote {Path.GetFileName(output)} from an interrupted camera time-lapse.");
                }
                finally
                {
                    scratch.Delete(recursive: true);
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static Task<string> InterruptSimulatedTimeLapseAsync(string directory, bool zarr, string phase) =>
        InterruptSimulatedCaptureAsync(directory, ["--stage-crashed-time-lapse", directory, zarr ? "zarr" : "tiff", phase], CrashReady);

    private static async Task<string> InterruptSimulatedCaptureAsync(string directory, string[] arguments, string ready,
        Func<Task>? verifyWhileActive = null)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the acquisition crash fixture.");
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            string? line;
            do { line = await child.StandardOutput.ReadLineAsync(deadline.Token); }
            while (line != null && line != ready);
            if (line == null)
                throw new InvalidDataException($"The simulated capture exited before the crash: {await errors.WaitAsync(deadline.Token)}");
            Require(!child.HasExited, "The simulated capture was not running at the crash point.");
            if (verifyWhileActive != null)
                await verifyWhileActive();
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        string stage = Directory.EnumerateFileSystemEntries(directory).Single();
        Require(Path.GetFileName(stage).StartsWith(".bioimager-", StringComparison.Ordinal), "The crashed acquisition published an unfinished image.");
        return stage;
    }

    private static (int Planned, int Recovered) RecoveryCounts(string file, bool zarr)
    {
        if (zarr)
        {
            var recovery = ReadZarrRoot(file)["attributes"]!["bioimager"]!["timeLapseRecovery"]!;
            return ((int)recovery["plannedTimePoints"]!, (int)recovery["recoveredTimePoints"]!);
        }

        using var tiff = OpenTiff(file);
        var annotation = RecoveryAnnotation(ReadOme(tiff));
        return ((int)RecoveryMapValue(annotation, "plannedTimePoints"), (int)RecoveryMapValue(annotation, "recoveredTimePoints"));
    }

    private static async Task CheckInvalidRecoveryCountsAsync(string path, bool zarr)
    {
        // Simulate an external editor leaving stale provenance after changing the saved extent.
        if (zarr)
        {
            var root = ReadZarrRoot(path);
            root["attributes"]!["bioimager"]!["timeLapseRecovery"]!["recoveredTimePoints"] = CompletedBeforeCrash + 1;
            await File.WriteAllTextAsync(Path.Combine(path, "zarr.json"), root.ToJsonString());
        }
        else
        {
            System.Xml.Linq.XDocument document;
            using (var tiff = OpenTiff(path))
                document = ReadOme(tiff);
            RecoveryMapValue(RecoveryAnnotation(document), "recoveredTimePoints").Value = "invalid";
            WriteDescription(path, document);
        }

        var review = await OpenCameraReviewAsync(path);
        Require(!DescribeReviewPlane(review, 0, 0, 0).Contains("Recovered", StringComparison.Ordinal) &&
            (int)review.GetType().GetProperty("SizeT", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(review)! == CompletedBeforeCrash,
            "Invalid recovery provenance affected the time-axis extent or was still shown in Camera Review.");
    }

    private static JsonNode ReadZarrRoot(string path) => JsonNode.Parse(File.ReadAllText(Path.Combine(path, "zarr.json")))!;

    private static System.Xml.Linq.XElement RecoveryAnnotation(System.Xml.Linq.XDocument document)
    {
        var annotation = document.Descendants(Ome + "MapAnnotation").Single(item =>
            (string?)item.Attribute("Namespace") == "urn:bioimager:time-lapse-recovery:1");
        Require(document.Descendants(Ome + "Image").Single().Elements(Ome + "AnnotationRef").Any(reference =>
            (string?)reference.Attribute("ID") == (string?)annotation.Attribute("ID")),
            "Recovery metadata is missing its OME image annotation reference.");
        return annotation;
    }

    private static System.Xml.Linq.XElement RecoveryMapValue(System.Xml.Linq.XElement annotation, string key) =>
        annotation.Descendants(Ome + "M").Single(value => (string?)value.Attribute("K") == key);

    private static ulong ZarrRecoveryCopyBytes(string stage, int reducedLevels)
    {
        ulong bytes = 0;
        for (int level = 0; level <= reducedLevels; level++)
        {
            string array = Path.Combine(stage, level.ToString(System.Globalization.CultureInfo.InvariantCulture));
            bytes += (ulong)new FileInfo(Path.Combine(array, "zarr.json")).Length;
            for (int t = 0; t < CompletedBeforeCrash; t++)
            {
                string point = Path.Combine(array, "c", t.ToString(System.Globalization.CultureInfo.InvariantCulture));
                bytes += (ulong)Directory.EnumerateFiles(point, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
            }
        }
        return bytes;
    }

    private static async Task CheckRecoveryListAsync(string directory)
    {
        string tiff = Path.Combine(directory, ".bioimager-tiff");
        string zarr = Path.Combine(directory, ".bioimager-zarr");
        const string journal = "camera-timepoints.jsonl";
        string locked = Path.Combine(directory, ".bioimager-locked");
        string broken = Path.Combine(directory, ".bioimager-broken");
        string archived = Path.Combine(directory, "archived-stage");
        Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(tiff, locked);
        Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(tiff, broken);
        Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(tiff, archived);
        string[] records = await File.ReadAllLinesAsync(Path.Combine(tiff, journal));
        records[1] = "damaged journal record";
        await File.WriteAllLinesAsync(Path.Combine(broken, journal), records);
        string empty = Directory.CreateDirectory(Path.Combine(directory, ".bioimager-empty")).FullName;
        await File.WriteAllLinesAsync(Path.Combine(empty, journal), [records[0]]);
        string published = Directory.CreateDirectory(Path.Combine(directory, ".bioimager-already-moved")).FullName;
        File.Copy(Path.Combine(tiff, journal), Path.Combine(published, journal));
        Directory.CreateDirectory(Path.Combine(directory, ".bioimager-other-export"));

        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesRecovery", throwOnError: true)!;
        var find = type.GetMethod("FindAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        string[] original = Snapshot(directory);
        using (var live = new FileStream(Path.Combine(locked, journal), FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            var choices = await FindAsync(directory);
            Require(choices.SequenceEqual([
                (zarr, "Brightfield.ome.zarr", new DateTimeOffset(2026, 3, 3, 8, 30, 0, TimeSpan.Zero), CompletedBeforeCrash, 5),
                (tiff, "Darkfield.ome.tif", new DateTimeOffset(2026, 3, 2, 8, 30, 0, TimeSpan.Zero), CompletedBeforeCrash, 5)
            ]), "The recovery list included unusable acquisitions or lost their names, start dates, or completed counts.");
        }
        Require((await FindAsync(locked)).Single().Path == locked && (await FindAsync(archived)).Single().Path == archived,
            "Browsing directly to an interrupted or archived time-lapse did not list its checkpoint.");
        Require((await FindAsync(empty)).Length == 0 && Snapshot(directory).SequenceEqual(original),
            "Searching for interrupted captures modified their staging data or offered an empty acquisition.");
        Console.WriteLine("PASS The time-lapse recovery list shows recent TIFF and Zarr captures and excludes active, empty, invalid, and already moved stages.");

        async Task<(string Path, string Name, DateTimeOffset? Started, int Completed, int Planned)[]> FindAsync(string folder)
        {
            var task = (Task)find.Invoke(null, [folder, CancellationToken.None])!;
            await task;
            var entries = (Array)task.GetType().GetProperty("Result")!.GetValue(task)!;
            return entries.Cast<object>().Select(entry =>
            {
                var data = entry.GetType();
                return ((string)data.GetProperty("StagingPath")!.GetValue(entry)!, (string)data.GetProperty("Name")!.GetValue(entry)!,
                    (DateTimeOffset?)data.GetProperty("Started")!.GetValue(entry), (int)data.GetProperty("Completed")!.GetValue(entry)!,
                    (int)data.GetProperty("Planned")!.GetValue(entry)!);
            }).ToArray();
        }
    }

    private static async Task<object> OpenTimeLapseRecoveryAsync(string stage)
    {
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesRecovery", throwOnError: true)!;
        var open = (Task)type.GetMethod("OpenAsync", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
            [stage, CancellationToken.None])!;
        await open;
        return open.GetType().GetProperty("Result")!.GetValue(open)!;
    }

    private static Task SaveTimeLapseRecoveryAsync(object recovery, string path,
        IProgress<(string Message, long Completed, long? Total)>? progress = null, CancellationToken cancellationToken = default,
        Func<string, ulong?>? readAvailableBytes = null) =>
        (Task)recovery.GetType().GetMethod("SaveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(recovery,
            [path, progress, cancellationToken, readAvailableBytes])!;

    private static async Task<(decimal OutputBytes, decimal PeakBytes)> EstimateRecoveryStorageAsync(object recovery, string path)
    {
        var estimate = (Task)recovery.GetType().GetMethod("EstimateStorageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(recovery, [path, CancellationToken.None])!;
        await estimate;
        var value = estimate.GetType().GetProperty("Result")!.GetValue(estimate)!;
        return ((decimal)value.GetType().GetProperty("OutputBytes")!.GetValue(value)!,
            (decimal)value.GetType().GetProperty("PeakBytes")!.GetValue(value)!);
    }

    private static Task<string[]> ReadCrashedJournalAsync(string path) => ReadAfterProcessExitAsync(() => File.ReadAllLinesAsync(path));

    private static async Task<T> ReadAfterProcessExitAsync<T>(Func<Task<T>> read)
    {
        // Windows can signal process exit while its filesystem handles are still closing.
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try { return await read(); }
            catch (IOException error) when ((error.HResult & 0xFFFF) == 32 && timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(50);
            }
        }
    }
}
