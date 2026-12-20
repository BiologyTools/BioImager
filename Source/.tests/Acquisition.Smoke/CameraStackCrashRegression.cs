using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json.Nodes;
using BioImager;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private const string StackCrashReady = "Z-STACK CHECKPOINT READY";
    private const int PlannedStackSlices = 5;
    private const int RecoveredStackSlices = 3;
    private const double StackUpper = 12.5;
    private const double StackStep = 2.5;
    private const double StackLower = StackUpper - (PlannedStackSlices - 1) * StackStep;

    private static async Task<int> StageStackForCrashAsync(string directory, bool zarr, string phase)
    {
        ConfigureSimulation();
        BioLib.BioImage.Initialize(string.Empty);
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        SetFocusMarker(camera, 0);
        using var stop = new CancellationTokenSource();
        int committed = phase == "single" ? 1 : RecoveredStackSlices;
        var frames = new InlineProgress<int>(completed =>
        {
            SetFocusMarker(camera, completed);
            if (phase == "capture" && completed == RecoveredStackSlices + 1)
                Pause();
            if (phase != "capture" && completed == committed)
                stop.Cancel();
        });
        var finalizing = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
        {
            string indexing = zarr ? "Compacting Zarr stack chunks at level 2" : "Indexing TIFF pyramid pages";
            string publishing = zarr ? "Publishing OME-Zarr" : "Publishing OME-TIFF";
            if ((phase == "indexing" && update.Completed == 1 && update.Message.StartsWith(indexing, StringComparison.Ordinal)) ||
                (phase is "publishing" or "single" && update.Message.StartsWith(publishing, StringComparison.Ordinal)))
                Pause();
        });
        var takeStack = typeof(Microscope).GetMethod("TakeImageStackAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)takeStack.Invoke(null, [StackUpper, StackLower, StackStep, stop.Token, zarr, directory, phase != "single",
            frames, CancellationToken.None, finalizing, null, null, null])!;
        return 1;

        static void Pause()
        {
            Console.WriteLine(StackCrashReady);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private static async Task CheckCrashedStacksAsync(string output)
    {
        const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var recoveryType = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesRecovery", throwOnError: true)!;
        foreach (bool zarr in new[] { false, true })
        foreach (string phase in new[] { "capture", "indexing", "publishing", "single" })
        {
            string format = zarr ? "zarr" : "tiff";
            bool pyramidal = phase != "single";
            int committed = pyramidal ? RecoveredStackSlices : 1;
            string directory = Directory.CreateDirectory(Path.Combine(output, $"stack-crash-{format}-{phase}")).FullName;
            string stage = await InterruptSimulatedCaptureAsync(directory,
                ["--stage-crashed-stack", directory, format, phase], StackCrashReady,
                phase is "publishing" or "single" && zarr ? null :
                    async () => Require((await FindAsync(directory)).Length == 0, "A still-running stack was offered for recovery."));
            string journal = Path.Combine(stage, "camera-slices.jsonl");
            string[] lines = await ReadCrashedJournalAsync(journal);
            var header = JsonNode.Parse(lines[0])!;
            Require((int)header["series"]!["sizeZ"]! == PlannedStackSlices &&
                (int)header["series"]!["sizeT"]! == 1 && (double)header["series"]!["zSpacing"]! == StackStep &&
                lines.Length == committed + (phase == "capture" ? 2 : 1),
                "The stack checkpoint lost its planned dimensions, units, or completed slices.");

            if (phase == "capture")
            {
                // Leave the fourth slice's pixels in place and simulate a torn commit of its checkpoint.
                await File.WriteAllTextAsync(journal, string.Join(Environment.NewLine, lines[..^1]) +
                    Environment.NewLine + "{\"number\":4,");
            }
            if (zarr && phase == "indexing")
            {
                var full = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(stage, "0", "zarr.json")))!;
                var reduced = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(stage, "1", "zarr.json")))!;
                Require((int)full["shape"]![2]! == RecoveredStackSlices && (int)reduced["shape"]![2]! == PlannedStackSlices
                    && Directory.Exists(Path.Combine(stage, "1", "camera-original-chunks", "0", "0", "3"))
                    && Directory.Exists(Path.Combine(stage, "1", "c", "0", "0", "0")),
                    "The crash did not leave both shifted and original keys in the staged Zarr pyramid.");
            }

            var candidate = (await FindAsync(directory)).Cast<object>().Single();
            Require(candidate.GetType().GetProperty("Stack")!.GetValue(candidate) is true &&
                (int)candidate.GetType().GetProperty("Completed")!.GetValue(candidate)! == committed,
                "The recovery list lost the stack kind or its completed slice count.");
            var before = Snapshot(stage);
            var recovery = await OpenTimeLapseRecoveryAsync(stage);
            string destination = Path.Combine(directory, zarr ? "restored.ome.zarr" : "restored.ome.tif");
            var estimate = await EstimateRecoveryStorageAsync(recovery, destination);
            Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([stage]) && Snapshot(stage).SequenceEqual(before),
                "Estimating stack recovery changed the checkpoint or destination.");
            await SaveTimeLapseRecoveryAsync(recovery, destination);
            decimal bytes = zarr ? Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
                .Sum(path => (decimal)new FileInfo(path).Length) : new FileInfo(destination).Length;
            Require(bytes == estimate.OutputBytes && estimate.PeakBytes >= bytes,
                $"The recovered {format} stack used {bytes} bytes, with {estimate.OutputBytes} bytes estimated.");
            await CheckStoppedOutputAsync(destination, zarr, committed, 1, pyramidal);
            var review = await OpenCameraReviewAsync(destination);
            Require((double)review.GetType().GetProperty("ZSpacingMicrometers", Methods)!.GetValue(review)! == StackStep,
                "The recovered stack lost its Z spacing in microns.");
            string summary = $"Recovered {committed} of {PlannedStackSlices} planned slices";
            for (int z = 0; z < committed; z++)
            for (int c = 0; c < Channels; c++)
            {
                int captured = zarr ? committed - 1 - z : z;
                var (frame, read) = await RenderCameraRegionAsync(review, z, c, 0, new System.Drawing.Rectangle(0, 0, 1, 1));
                using (frame)
                    Require(read(System.Drawing.Point.Empty).First == FocusMarker(captured, c),
                        "A recovered stack slice has the wrong pixels or channel order.");
                string details = DescribeReviewPlane(review, z, c, 0);
                Require(details.Contains($"Focus {StackUpper - captured * StackStep:G6} µm", StringComparison.Ordinal) &&
                    details.Contains("Exposure ", StringComparison.Ordinal) && details.Contains(summary, StringComparison.Ordinal),
                    $"A recovered slice lost its focus, exposure, or recovery counts. {details}");
            }
            if (zarr && pyramidal)
            {
                using var store = new LocalFileSystemStore(destination);
                var root = await ZarrGroup.OpenRootAsync(store);
                var pyramid = await root.OpenArrayAsync("1");
                for (int z = 0; z < committed; z++)
                for (int c = 0; c < Channels; c++)
                {
                    var sample = await pyramid.ReadRegionAsync([0, c, z, 0, 0], [1, c + 1, z + 1, 1, 1]);
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(sample) == FocusMarker(committed - 1 - z, c),
                        "A reduced Zarr slice used the wrong original or compacted chunk key.");
                }
            }
            if (phase is "capture" or "single")
            {
                string converted = Path.Combine(directory, zarr ? "converted.ome.tif" : "converted.ome.zarr");
                await CheckRecoveryFormatAsync(recovery, destination, converted, pyramidal);
                var reopened = await OpenCameraReviewAsync(converted);
                Require(DescribeReviewPlane(reopened, 0, 0, 0).Contains(summary, StringComparison.Ordinal)
                    && await VerifySavedSeriesAsync(converted) == (committed * Channels, 0, null),
                    "A cross-format export lost the stack's recovery summary or base pixels.");
            }
            Require(Snapshot(stage).SequenceEqual(before), "Recovering the stack changed its source checkpoint.");
            Console.WriteLine($"PASS recovered {committed} of {PlannedStackSlices} Z-stack slices in {format} after {phase}, with exact storage and micron calibration.");
        }

        async Task<Array> FindAsync(string directory)
        {
            var task = (Task)recoveryType.GetMethod("FindAsync", Methods)!.Invoke(null, [directory, CancellationToken.None])!;
            await task;
            return (Array)task.GetType().GetProperty("Result")!.GetValue(task)!;
        }
    }
}
