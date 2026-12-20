using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AForge;
using BioImager;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private const string MosaicCrashReady = "MOSAIC CHECKPOINT READY";
    private const int CompletedMosaicFields = 2;

    private static async Task<int> StageMosaicForCrashAsync(string directory, bool zarr, bool finalizing)
    {
        ConfigureSimulation();
        BioLib.BioImage.Initialize(string.Empty);
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        SetFocusMarker(camera, 0);
        using var stop = new CancellationTokenSource();
        var frames = new InlineProgress<int>(count =>
        {
            SetFocusMarker(camera, count);
            if (count != CompletedMosaicFields)
                return;
            if (finalizing)
                stop.Cancel();
            else
                PauseForTermination();
        });
        var writing = new InlineProgress<CameraTiffMosaicProgress>(status =>
        {
            if (finalizing && status.Phase == CameraTiffMosaicPhase.WritingPyramid)
                PauseForTermination();
        });
        string destination = Path.Combine(directory, zarr ? "crashed.ome.zarr" : "crashed.ome.tif");
        await Microscope.TakeSlideAsync(destination, new RectangleD(12.5, 23.5, 350.25, 250.5), 0, 45, true,
            frames, CancellationToken.None, writing, stop.Token);
        return 1;

        static void PauseForTermination()
        {
            Console.WriteLine(MosaicCrashReady);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private static async Task CheckCrashedMosaicsAsync(string output)
    {
        const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraMosaicRecovery", throwOnError: true)!;
        foreach (var (zarr, phase) in new[] { (true, "capture"), (false, "capture"), (false, "pyramid") })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, $"mosaic-crash-{zarr}-{phase}")).FullName;
            string extension = zarr ? ".ome.zarr" : ".ome.tif";
            string stage = await InterruptSimulatedCaptureAsync(directory,
                ["--stage-crashed-mosaic", directory, zarr ? "zarr" : "tiff", phase], MosaicCrashReady, async () =>
                    Require((await FindAsync(directory)).Length == 0, "A still-running mosaic was offered for recovery."));
            string data = zarr ? stage : Path.Combine(stage, "capture.ome.zarr");
            string journal = Path.Combine(data, "bioimager", "mosaic-fields.jsonl");
            var records = await ReadCrashedJournalAsync(journal);
            Require(records.Length == CompletedMosaicFields, "The crashed mosaic did not flush each completed field.");
            await File.AppendAllTextAsync(journal, "{\"row\":0,");
            if (phase == "capture")
            {
                // The next field shares this chunk with the second saved field. Simulate a torn chunk replacement.
                string key = Path.Combine("c", "0", "0", "0", "0", "2");
                string chunk = Path.Combine(data, "0", key);
                string backup = Path.Combine(stage, "camera-mosaic-chunk", key);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(chunk, backup);
                await File.WriteAllBytesAsync(chunk, [0]);
                await File.WriteAllBytesAsync(backup + ".pending", [0, 1, 2]);
            }
            else
            {
                Require(File.Exists(Path.Combine(stage, "mosaic.tif")) && Directory.Exists(data),
                    "The TIFF writer deleted the camera fields before publishing the pyramid.");
            }

            var before = await ReadAfterProcessExitAsync(() => Task.FromResult(Snapshot(stage)));
            Require((await FindAsync(directory)).Length == 1, "The interrupted mosaic was missing from recovery.");
            var opening = (Task)type.GetMethod("OpenAsync", Methods)!.Invoke(null, [stage, CancellationToken.None])!;
            await opening;
            var recovery = opening.GetType().GetProperty("Result")!.GetValue(opening)!;
            string restored = Path.Combine(directory, "restored" + extension);
            var estimate = await EstimateRecoveryStorageAsync(recovery, restored);
            long copyBytes = Directory.EnumerateFiles(Path.Combine(data, "0"), "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length);
            Require(estimate.OutputBytes > 0 && estimate.PeakBytes >= estimate.OutputBytes + copyBytes
                && Directory.EnumerateFileSystemEntries(directory).SequenceEqual([stage]) && before.SequenceEqual(Snapshot(stage)),
                "The estimate omitted the coexisting mosaic copy or wrote to the destination.");
            try
            {
                await RecoverAsync(restored, null, CancellationToken.None, parent =>
                {
                    Require(parent == directory && Directory.EnumerateFileSystemEntries(parent).SequenceEqual([stage]),
                        "Mosaic recovery checked free space after making its scratch folder.");
                    return (ulong)copyBytes - 1;
                });
                throw new InvalidDataException("Mosaic recovery started with insufficient space for its snapshot.");
            }
            catch (IOException ex) when (ex.GetType().Name == "InsufficientSpaceException")
            {
                Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([stage]) && before.SequenceEqual(Snapshot(stage)),
                    "The mosaic space check left scratch files or changed the checkpoint.");
            }
            using (var cancellation = new CancellationTokenSource())
            {
                string canceled = Path.Combine(directory, zarr ? "canceled.ome.tif" : "canceled.ome.zarr");
                var progress = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
                {
                    if (update.Message.StartsWith("Copying acquired fields", StringComparison.Ordinal) && update.Completed > 0)
                        cancellation.Cancel();
                });
                try
                {
                    await RecoverAsync(canceled, progress, cancellation.Token);
                    throw new InvalidOperationException("A canceled scan recovery published a mosaic.");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    Require(!Path.Exists(canceled) && Directory.EnumerateDirectories(directory, ".bioimager-*").Single() == stage
                        && before.SequenceEqual(Snapshot(stage)), "Canceling recovery changed the checkpoint or left temporary files.");
                }
            }
            await RecoverAsync(restored, null, CancellationToken.None);
            var review = await OpenCameraReviewAsync(restored);
            Require(HasPartialSlideScan(review) && await VerifySavedScanAsync(restored) == (CompletedMosaicFields, 0, null)
                && await VerifySavedPyramidAsync(restored) == (2 * Channels, 0, null),
                "The recovered partial scan did not verify its fields, coverage and pyramid.");
            var pixel = ((double X, double Y))review.GetType().GetProperty("PixelSizeMicrometers", Methods)!.GetValue(review)!;
            Require(pixel == (0.5, 0.4) && before.SequenceEqual(Snapshot(stage)),
                "Recovery changed the calibration in microns or wrote to the interrupted scan.");
            for (int column = 0; column < CompletedMosaicFields; column++)
            {
                var saved = ReadMosaicField(review, 0, column);
                var record = JsonNode.Parse(records[column])!;
                Require((string?)saved.GetType().GetProperty("PixelSha256")!.GetValue(saved) == (string?)record["pixelSha256"]
                    && (double?)saved.GetType().GetProperty("StageXMicrometers")!.GetValue(saved) == (double?)record["stageXMicrometers"]
                    && (double?)saved.GetType().GetProperty("StageYMicrometers")!.GetValue(saved) == (double?)record["stageYMicrometers"]
                    && ((double?[])saved.GetType().GetProperty("ExposureSeconds")!.GetValue(saved)!)
                        .SequenceEqual(record["exposureSeconds"]!.AsArray().Select(value => (double?)value)),
                    "A recovered mosaic field lost its checksum, stage position or exposure.");
            }
            if (zarr)
            {
                using var camera = CreateMonoCamera();
                MicroscopeSetup.simImage = camera;
                string resumed = Path.Combine(directory, "resumed" + extension);
                var scan = await Microscope.ResumeSlideScanAsync(restored, resumed);
                Require(scan is { CapturedTiles: 9, PlannedTiles: 9 } && await VerifySavedScanAsync(resumed) == (9, 0, null),
                    "The recovered mosaic did not resume from its first missing field.");
                var completed = await OpenCameraReviewAsync(resumed);
                for (int column = 0; column < CompletedMosaicFields; column++)
                    Require(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(ReadMosaicField(review, 0, column)),
                            JsonSerializer.SerializeToNode(ReadMosaicField(completed, 0, column))),
                        "Resuming the recovered mosaic changed a previously saved field.");
            }
            Console.WriteLine($"PASS recovered {CompletedMosaicFields} fields from a terminated {(zarr ? "OME-Zarr" : "OME-TIFF")} mosaic during {phase}.");

            Task RecoverAsync(string path, IProgress<(string, long, long?)>? progress, CancellationToken token,
                Func<string, ulong?>? available = null) =>
                (Task)type.GetMethod("SaveAsync", Methods)!.Invoke(recovery, [path, progress, token, available])!;
        }

        async Task<Array> FindAsync(string directory)
        {
            var task = (Task)type.GetMethod("FindAsync", Methods)!.Invoke(null, [directory, CancellationToken.None])!;
            await task;
            return (Array)task.GetType().GetProperty("Result")!.GetValue(task)!;
        }
    }
}
