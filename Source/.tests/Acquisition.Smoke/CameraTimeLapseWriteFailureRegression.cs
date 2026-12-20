using System.Reflection;
using System.Text.Json.Nodes;
using BioImager;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private static async Task CheckTimeLapseWriteFailuresAsync(string output)
    {
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        const int planned = 5, completedBeforeFinalization = 2;
        var takeTimeLapse = typeof(Microscope).GetMethod("TakeTimeLapseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var recoveries = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesRecovery", throwOnError: true)!
            .GetMethod("FindAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (bool zarr in new[] { false, true })
        {
            string format = zarr ? "OME-Zarr" : "OME-TIFF";
            foreach (string phase in new[] { "capture", "finalize", "publish" })
            {
                string directory = Directory.CreateDirectory(Path.Combine(output, $"write-failure-{format}-{phase}")).FullName;
                using var finish = new CancellationTokenSource();
                var diskFull = new IOException("Simulated full disk.", unchecked((int)0x80070070));
                const string existingContent = "Output created by another process.";
                string? existing = null;
                var frames = new InlineProgress<int>(captured =>
                {
                    SetFocusMarker(camera, captured);
                    if (phase == "capture" && captured == PlaneCount + 1)
                        throw diskFull;
                    if (captured == completedBeforeFinalization * PlaneCount)
                        finish.Cancel();
                });
                var finalizing = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
                {
                    if (phase == "finalize" && update.Message.StartsWith("Recording pyramid checksums", StringComparison.Ordinal))
                        throw diskFull;
                    if (phase == "publish" && update.Message.StartsWith($"Publishing {format}", StringComparison.Ordinal))
                    {
                        string stage = Directory.EnumerateDirectories(directory, ".bioimager-*").Single();
                        using var journal = new StreamReader(new FileStream(Path.Combine(stage, "camera-timepoints.jsonl"),
                            FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                        string name = (string)JsonNode.Parse(journal.ReadLine()!)!["outputName"]!;
                        existing = Path.Combine(directory, name);
                        File.WriteAllText(existing, existingContent);
                    }
                });
                CameraTimeLapseSaveException failure;
                try
                {
                    await CaptureAsync(directory, zarr, finish.Token, CancellationToken.None, frames, finalizing);
                    throw new InvalidDataException("A failed time-lapse save did not report its recovery folder.");
                }
                catch (CameraTimeLapseSaveException ex)
                {
                    failure = ex;
                }

                int expected = phase == "capture" ? 1 : completedBeforeFinalization;
                Require(failure.CompletedTimePoints == expected && failure.PlannedTimePoints == planned &&
                    failure.PendingSlices == (phase == "capture" ? 1 : 0) &&
                    failure.StagingPath == Directory.EnumerateDirectories(directory, ".bioimager-*").Single(),
                    "A save failure did not retain the last committed time-point boundary.");
                if (phase == "publish")
                    Require(failure.InnerException is IOException && existing == failure.RequestedPath && File.ReadAllText(existing) == existingContent,
                        "Failed publication modified the existing destination.");
                else
                    Require(ReferenceEquals(failure.InnerException, diskFull) && !Path.Exists(failure.RequestedPath),
                        "The original write error was lost or a partial image was published.");

                var find = (Task)recoveries.Invoke(null, [directory, CancellationToken.None])!;
                await find;
                var candidates = ((Array)find.GetType().GetProperty("Result")!.GetValue(find)!).Cast<object>().ToArray();
                var candidate = candidates.Single(item => item.GetType().GetProperty("Stack")!.GetValue(item) is false);
                Require((string)candidate.GetType().GetProperty("StagingPath")!.GetValue(candidate)! == failure.StagingPath &&
                    candidates.Length == (phase == "capture" ? 2 : 1),
                    "The failed save is missing from the recovery list.");
                string[] before = Snapshot(failure.StagingPath);
                string recovered = Path.Combine(directory, zarr ? "recovered.ome.zarr" : "recovered.ome.tif");
                await SaveTimeLapseRecoveryAsync(await OpenTimeLapseRecoveryAsync(failure.StagingPath), recovered);
                await CheckStoppedOutputAsync(recovered, zarr, PlaneCount, expected, pyramidal: true);
                Require(Snapshot(failure.StagingPath).SequenceEqual(before), "Recovery modified the retained time-lapse.");
            }

            foreach (bool discard in new[] { false, true })
            {
                string directory = Directory.CreateDirectory(Path.Combine(output, $"write-failure-{format}-discard-{discard}")).FullName;
                using var cancellation = new CancellationTokenSource();
                var writeError = new IOException("Simulated interrupted write.");
                var frames = new InlineProgress<int>(captured =>
                {
                    if (captured == (discard ? PlaneCount : 1))
                    {
                        if (discard)
                            cancellation.Cancel();
                        throw writeError;
                    }
                });
                try
                {
                    await CaptureAsync(directory, zarr, CancellationToken.None, cancellation.Token, frames, null);
                    throw new InvalidDataException("An unfinished or discarded acquisition returned a saved time-lapse.");
                }
                catch (OperationCanceledException) when (discard && cancellation.IsCancellationRequested) { }
                catch (CameraTimeLapseSaveException ex) when (!discard && ReferenceEquals(ex.InnerException, writeError))
                {
                    Require(ex.CompletedTimePoints == 0 && ex.PendingSlices == 1 &&
                        Directory.EnumerateFileSystemEntries(directory).SequenceEqual([ex.StagingPath]),
                        "A failed first time point lost its recoverable slice or published an incomplete time-lapse.");
                    continue;
                }
                Require(!Directory.EnumerateFileSystemEntries(directory).Any(), "A discarded acquisition left staging data.");
            }
            Console.WriteLine($"PASS {format} preserved recoverable time points after write and publication errors and honored explicit discard.");
        }

        Task CaptureAsync(string directory, bool zarr, CancellationToken stop, CancellationToken cancel, IProgress<int> frames,
            IProgress<(string Message, long Completed, long? Total)>? finalizing)
        {
            SetFocusMarker(camera, 0);
            return (Task)takeTimeLapse.Invoke(null, [planned, TimeSpan.FromMilliseconds(30), stop, zarr, directory, true,
                (10d, 5d, 2.5d), frames, cancel, finalizing, null, null, null, null])!;
        }
    }
}
