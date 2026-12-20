using System.Reflection;
using System.Text.Json.Nodes;
using BioImager;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private const string PendingStackReady = "PENDING Z-STACK CHECKPOINT READY";

    private static async Task<int> StagePendingStackForCrashAsync(string directory, bool zarr, string phase)
    {
        ConfigureSimulation();
        BioLib.BioImage.Initialize(string.Empty);
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        SetFocusMarker(camera, 0);
        bool first = phase == "first";
        int captureCount = first ? 1 : 2 * PlaneCount + 2;
        var frames = new InlineProgress<int>(captured =>
        {
            SetFocusMarker(camera, captured);
            if (captured != captureCount)
                return;
            if (phase is "first" or "capture")
                Pause();
            else
                MicroscopeSetup.simImage = null!;
        });
        var finalizing = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
        {
            string indexing = zarr ? "Updating Zarr array dimensions" : "Indexing TIFF pyramid pages";
            string publishing = zarr ? "Publishing OME-Zarr" : "Publishing OME-TIFF";
            if ((phase == "indexing" && update.Completed == 1 && update.Message.StartsWith(indexing, StringComparison.Ordinal)) ||
                (phase == "separating" && update.Completed == 1 && update.Message.StartsWith("Staging completed Zarr time points", StringComparison.Ordinal)) ||
                (phase == "publishing" && update.Message.StartsWith(publishing, StringComparison.Ordinal)))
                Pause();
        });
        var takeTimeLapse = typeof(Microscope).GetMethod("TakeTimeLapseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)takeTimeLapse.Invoke(null, [5, TimeSpan.FromMilliseconds(20), CancellationToken.None, zarr, directory,
            !first, (10d, 5d, 2.5d), frames, CancellationToken.None, finalizing, null, null, null, null])!;
        return 1;

        static void Pause()
        {
            Console.WriteLine(PendingStackReady);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private static async Task CheckCrashedPendingStacksAsync(string output)
    {
        const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var recoveryType = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesRecovery", throwOnError: true)!;
        foreach (bool zarr in new[] { false, true })
        foreach (string phase in zarr ? new[] { "first", "capture", "indexing", "separating", "publishing" }
            : ["first", "capture", "indexing", "publishing"])
        {
            string format = zarr ? "zarr" : "tiff";
            string extension = zarr ? ".ome.zarr" : ".ome.tif";
            string directory = Directory.CreateDirectory(Path.Combine(output, $"pending-stack-{format}-{phase}")).FullName;
            string stage = await InterruptSimulatedCaptureAsync(directory,
                ["--stage-crashed-pending-stack", directory, format, phase], PendingStackReady);
            string pending = Path.Combine(stage, "camera-pending-slices.jsonl");
            string[] lines = await ReadCrashedJournalAsync(pending);
            bool first = phase == "first";
            bool archived = phase is "indexing" or "separating" or "publishing";
            int savedSlices = first ? 1 : 2;
            int preceding = first ? 0 : 2;
            int timepoint = preceding + 1;
            Require(lines[0] == timepoint.ToString(System.Globalization.CultureInfo.InvariantCulture) && lines.Length == savedSlices + 1,
                "The pending stack journal lost the time point or its slice boundary.");
            await File.AppendAllTextAsync(pending, "{\"number\":");
            if (archived)
            {
                if (zarr)
                {
                    Require(Directory.Exists(Path.Combine(stage, "0", "camera-pending-timepoint")) &&
                        Directory.Exists(Path.Combine(stage, "1", phase == "indexing" ? "c" : "camera-pending-timepoint")),
                        "The Zarr fixture did not interrupt the expected chunk archival phase.");
                    if (phase == "indexing")
                        Require(Directory.Exists(Path.Combine(stage, "1", "c", preceding.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                            "The reduced Zarr level was already archived.");
                    if (phase == "separating")
                        Require(Directory.Exists(Path.Combine(stage, "camera-completed-timepoints", "0", "c")) &&
                            Directory.Exists(Path.Combine(stage, "1", "c")),
                            "The Zarr fixture did not stop between moving completed base and pyramid chunks.");
                }
                else
                {
                    Require(File.Exists(Path.Combine(stage, "camera-pending-stack.tif")) &&
                        new FileInfo(Path.Combine(stage, "base.tif")).Length < (long)JsonNode.Parse(lines[^1])!["tiffLength"]!,
                        "The parent TIFF still contained the pending slice pages after archival.");
                }
            }

            var before = Snapshot(stage);
            var list = (Task)recoveryType.GetMethod("FindAsync", Methods)!.Invoke(null, [directory, CancellationToken.None])!;
            await list;
            var candidates = ((Array)list.GetType().GetProperty("Result")!.GetValue(list)!).Cast<object>().ToArray();
            var partial = candidates.Single(item => item.GetType().GetProperty("SourceTimepoint")!.GetValue(item) is int);
            Require(candidates.Length == (first ? 1 : 2) &&
                (int)partial.GetType().GetProperty("SourceTimepoint")!.GetValue(partial)! == timepoint &&
                (int)partial.GetType().GetProperty("Completed")!.GetValue(partial)! == savedSlices,
                "Discovery did not distinguish the recoverable stack from the complete time points.");
            var open = (Task)recoveryType.GetMethod("OpenPendingStackAsync", Methods)!.Invoke(null, [stage, timepoint, CancellationToken.None])!;
            await open;
            var recovery = open.GetType().GetProperty("Result")!.GetValue(open)!;
            var suggested = (string)recoveryType.GetProperty("RecoveredFileName", Methods)!.GetValue(recovery)!;
            Require(suggested.EndsWith($"-t{timepoint}-recovered-stack{extension}", StringComparison.Ordinal), "The recovered filename lost its source time point.");
            string destination = Path.Combine(directory, suggested);
            var estimate = await EstimateRecoveryStorageAsync(recovery, destination);
            await SaveTimeLapseRecoveryAsync(recovery, destination);
            decimal bytes = zarr ? Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories)
                .Sum(path => (decimal)new FileInfo(path).Length) : new FileInfo(destination).Length;
            Require(estimate.PeakBytes >= bytes && (!(zarr || archived) || estimate.OutputBytes == bytes),
                $"The pending {format} stack estimate was {estimate.OutputBytes}, compared with {bytes} written bytes.");
            await CheckStoppedOutputAsync(destination, zarr, savedSlices, 1, pyramidal: !first);
            var review = await OpenCameraReviewAsync(destination);
            Require((double)review.GetType().GetProperty("ZSpacingMicrometers", Methods)!.GetValue(review)! == 2.5,
                "The recovered pending stack lost its slice spacing in microns.");
            string summary = $"Recovered {savedSlices} of {PlaneCount} planned slices from time point {timepoint}";
            for (int z = 0; z < savedSlices; z++)
            for (int c = 0; c < Channels; c++)
            {
                int capturedZ = zarr ? savedSlices - 1 - z : z;
                var (frame, read) = await RenderCameraRegionAsync(review, z, c, 0, new System.Drawing.Rectangle(0, 0, 1, 1));
                using (frame)
                    Require(read(System.Drawing.Point.Empty).First == FocusMarker(preceding * PlaneCount + capturedZ, c),
                        "The recovered pending stack included pixels from a different time point, channel, or slice.");
                string details = DescribeReviewPlane(review, z, c, 0);
                Require(details.Contains(summary, StringComparison.Ordinal) && details.Contains("Exposure ", StringComparison.Ordinal) &&
                    details.Contains($"Focus {10 - capturedZ * 2.5:G6} µm", StringComparison.Ordinal),
                    $"The recovered pending slice lost its source time point, exposure, or micron focus. {details}");
            }
            if (phase == "capture")
            {
                string converted = Path.Combine(directory, zarr ? "converted-pending.ome.tif" : "converted-pending.ome.zarr");
                await CheckRecoveryFormatAsync(recovery, destination, converted, pyramidal: true);
                Require(DescribeReviewPlane(await OpenCameraReviewAsync(converted), 0, 0, 0).Contains(summary, StringComparison.Ordinal),
                    "Conversion lost the recovered stack's source time point.");
            }
            if (phase is "capture" or "separating" or "publishing")
            {
                string timeLapse = Path.Combine(directory, "complete-timepoints" + extension);
                await SaveTimeLapseRecoveryAsync(await OpenTimeLapseRecoveryAsync(stage), timeLapse);
                await CheckStoppedOutputAsync(timeLapse, zarr, PlaneCount, preceding, pyramidal: true);
            }
            Require(Snapshot(stage).SequenceEqual(before), "Recovering the pending stack changed the checkpoint.");
            Console.WriteLine($"PASS recovered {savedSlices} pending slices from time point {timepoint} in {format} after {phase}.");
        }
    }

    private static async Task CheckHandledPendingStackAsync(CameraTimeLapseInterruptedException failure, string directory,
        bool zarr, bool pyramidal)
    {
        const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesRecovery", throwOnError: true)!;
        string? published = failure.SavedTimeLapsePath;
        string stage = failure.PendingStackStagingPath ?? throw new InvalidDataException("A completed slice was lost when the camera or stage failed.");
        Require(failure.PendingSlices == 1 && failure.FailedTimePoint == failure.CompletedTimePoints + 1 &&
            Directory.EnumerateFileSystemEntries(directory).ToHashSet().SetEquals(published == null ? [stage] : [stage, published]) &&
            (published != null || !Path.Exists(failure.FilePath)),
            "The interruption published an incomplete time-lapse or failed to retain the separate checkpoint.");
        if (zarr && published != null)
            Require(!Directory.EnumerateFileSystemEntries(published, "camera-*", SearchOption.AllDirectories).Any(),
                "The published OME-Zarr still contains recovery-only directories or journals.");

        var listed = (Task)type.GetMethod("FindAsync", Methods)!.Invoke(null, [directory, CancellationToken.None])!;
        await listed;
        var candidates = ((Array)listed.GetType().GetProperty("Result")!.GetValue(listed)!).Cast<object>();
        var candidate = candidates.Single();
        Require((string)candidate.GetType().GetProperty("StagingPath")!.GetValue(candidate)! == stage &&
            (int)candidate.GetType().GetProperty("SourceTimepoint")!.GetValue(candidate)! == failure.FailedTimePoint,
            "The recovery list did not distinguish the retained slice from the published time points.");

        var open = (Task)type.GetMethod("OpenPendingStackAsync", Methods)!.Invoke(null, [stage, failure.FailedTimePoint, CancellationToken.None])!;
        await open;
        var recovery = open.GetType().GetProperty("Result")!.GetValue(open)!;
        string destination = Path.Combine(directory, zarr ? "recovered-slice.ome.zarr" : "recovered-slice.ome.tif");
        var original = Snapshot(stage);
        await SaveTimeLapseRecoveryAsync(recovery, destination);
        await CheckStoppedOutputAsync(destination, zarr, 1, 1, pyramidal);
        var review = await OpenCameraReviewAsync(destination);
        Require((double)review.GetType().GetProperty("ZSpacingMicrometers", Methods)!.GetValue(review)! == 2.5 &&
            DescribeReviewPlane(review, 0, 0, 0).Contains($"planned slices from time point {failure.FailedTimePoint}", StringComparison.Ordinal),
            "The recovered slice lost its source time point or spacing in microns.");
        var (image, read) = await RenderCameraRegionAsync(review, 0, 1, 0, new System.Drawing.Rectangle(0, 0, 1, 1));
        using (image)
            Require(read(System.Drawing.Point.Empty).First == FocusMarker(failure.CompletedTimePoints * PlaneCount, 1),
                "The slice recovered after the handled error came from the wrong time point.");
        Require(Snapshot(stage).SequenceEqual(original), "Recovering the slice changed its checkpoint.");
    }
}
