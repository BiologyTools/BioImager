extern alias BioGTKExport;

using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using BioLib;
using ZarrNET.Core;
using ZarrNET.Core.Zarr.Store;
using Exporter = BioGTKExport::BioLib.Zarr;

namespace BioImager.ZarrExportRegression;

internal static class OmeTiffCancellationRegression
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    internal static async Task CheckAsync(string fixtures)
    {
        var tabs = typeof(Exporter).Assembly.GetType("BioGTK.TabsView", throwOnError: true)!;
        const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        var write = (tabs.GetMethod("WriteOmeExport", privateStatic)
            ?? throw new InvalidDataException("BioGTK does not have a cancellable OME-TIFF write path."))
            .CreateDelegate<Action<BioImage[], string, bool, CancellationToken>>();
        var prepare = tabs.GetMethod("GetOmeExportImageAsync", privateStatic)!
            .CreateDelegate<Func<BioImage, CancellationToken, Task<(BioImage Image, bool IsTemporary)>>>();
        var stores = (ConcurrentDictionary<string, IZarrStore>)typeof(OmeZarrReader)
            .GetField("s_storeCache", privateStatic)!.GetValue(null)!;
        string tiffPath = Path.Combine(fixtures, "recovered.ome.tif");
        byte[] existingTiff = await File.ReadAllBytesAsync(tiffPath);

        foreach (bool replaceExisting in new[] { true, false })
        {
            var workspace = Directory.CreateTempSubdirectory("BioGTK-CancelOmeTiff-");
            string target = Path.Combine(workspace.FullName, "export.ome.tif");
            string source = $"https://fixture.invalid/{Guid.NewGuid():N}.ome.zarr";
            // Pause partway through the first Zarr plane of a mixed export or just before the first reduced Zarr level.
            string pauseAt = replaceExisting ? "0/c/0/0/0/0/1" : "1/c/0/0/0/0/0";
            using var handler = new PausedTileHandler(source, Path.Combine(fixtures, "recovered.ome.zarr"), pauseAt);
            using var client = new HttpClient(handler, disposeHandler: false);
            await using var store = new HttpZarrStore(source, client);
            Require(stores.TryAdd(source, store), "The HTTP fixture store is already registered.");

            try
            {
                if (replaceExisting)
                    await File.WriteAllBytesAsync(target, existingTiff);
                using var selected = new BioImage(source);
                var (prepared, temporary) = await prepare(selected, CancellationToken.None);
                using var export = prepared;
                Require(temporary && export.Buffers.Count == 0, "The cancellation fixture must stream its Zarr planes.");
                using var tiff = replaceExisting ? await BioImage.OpenFile(tiffPath, 0, false, false, false, 0, 0, 0, 0) : null;
                Require(!replaceExisting || tiff != null, "The mixed export needs the recovered TIFF series.");
                BioImage[] series = tiff == null ? [export] : [tiff, export];
                long tiffBytes = tiff == null ? 0 : PyramidBytes(tiff);
                long totalBytes = tiffBytes + PyramidBytes(export);
                long bytesAtPause = tiff == null ? PixelBytes(export, 0) : tiffBytes + 256 * 256 * 2;

                await ExpectCancellationAsync(() => Task.Run(() => write(series, target, true, new CancellationToken(true))));
                CheckDestination();

                using var cancel = new CancellationTokenSource();
                Task pending = Task.Run(() => write(series, target, true, cancel.Token));
                try
                {
                    if (await Task.WhenAny(handler.TileRequested, pending).WaitAsync(Deadline) == pending)
                    {
                        await pending;
                        throw new InvalidDataException("The export finished before reaching the delayed tile.");
                    }

                    Require(workspace.EnumerateDirectories(".biolib-ome-*").Any(stage =>
                            stage.EnumerateFiles().Any(file => file.Length > 1024)),
                        "The test must cancel after the TIFF writer has written pixel data.");
                    double percent = Volatile.Read(ref BioImage.Progress);
                    double expectedPercent = 99d * bytesAtPause / totalBytes;
                    Require(Math.Abs(percent - expectedPercent) < 0.001,
                        $"OME-TIFF progress at chunk {pauseAt} was {percent:F3}%, expected {expectedPercent:F3}% of the full export.");
                    CheckUnchangedDestination();
                    cancel.Cancel();
                    await ExpectCancellationAsync(() => pending.WaitAsync(Deadline));
                    await handler.RequestCanceled.WaitAsync(Deadline);
                    Require(Volatile.Read(ref BioImage.Progress) == percent, "A canceled export reported additional work or completion.");
                    CheckDestination();
                }
                finally
                {
                    handler.ReleaseTile();
                    try { await pending; }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                }

                await Task.Run(() => write(series, target, true, CancellationToken.None));
                Require(File.Exists(target) && Volatile.Read(ref BioImage.Progress) == 100 && !workspace.EnumerateDirectories().Any(),
                    "Retrying the canceled export did not publish its destination and report completion.");
                for (int i = 0; i < series.Length; i++)
                {
                    using var saved = await BioImage.OpenFile(target, i, false, false, false, 0, 0, 0, 0);
                    Require(saved.SizeT == series[i].SizeT && saved.SizeZ == series[i].SizeZ && saved.SizeC == series[i].SizeC &&
                        saved.PyramidNativeLevelCount == series[i].PyramidNativeLevelCount,
                        $"The published TIFF did not contain the complete pyramid for series {i + 1}.");
                }
            }
            finally
            {
                stores.TryRemove(source, out _);
                workspace.Delete(recursive: true);
            }

            void CheckDestination()
            {
                Require(!workspace.EnumerateDirectories(".biolib-ome-*").Any(), "Cancellation left TIFF staging files behind.");
                CheckUnchangedDestination();
            }

            void CheckUnchangedDestination()
            {
                Require(replaceExisting ? File.ReadAllBytes(target).SequenceEqual(existingTiff) : !File.Exists(target),
                    "An unfinished export created or replaced the destination TIFF.");
            }
        }
        Console.WriteLine("PASS OME-TIFF cancellation before writing and during an HTTP tile read preserves the destination and allows a retry.");
        Console.WriteLine("PASS OME-TIFF progress counts completed TIFF and Zarr pixels across series, tiles and pyramid levels.");
    }

    private static long PyramidBytes(BioImage image) =>
        Enumerable.Range(0, image.PyramidNativeLevelCount).Sum(level => PixelBytes(image, level));

    private static long PixelBytes(BioImage image, int level) =>
        (long)image.Resolutions[level].SizeX * image.Resolutions[level].SizeY * image.SizeT * image.SizeC * image.SizeZ * 2;

    private static async Task ExpectCancellationAsync(Func<Task> write)
    {
        try { await write(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidDataException("The canceled OME-TIFF export returned successfully.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }

    private sealed class PausedTileHandler(string source, string directory, string pauseAt) : HttpMessageHandler
    {
        private readonly TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task TileRequested => requested.Task;
        internal Task RequestCanceled => canceled.Task;
        internal void ReleaseTile() => release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string key = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri[(source.Length + 1)..]);
            if (request.Method == HttpMethod.Get && key == pauseAt && !release.Task.IsCompleted)
            {
                requested.TrySetResult();
                try { await release.Task.WaitAsync(cancellationToken); }
                catch (OperationCanceledException)
                {
                    canceled.TrySetResult();
                    throw;
                }
            }

            string path = Path.Combine(directory, key);
            if (!File.Exists(path))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.Method != HttpMethod.Head)
                response.Content = new ByteArrayContent(await File.ReadAllBytesAsync(path, cancellationToken));
            return response;
        }
    }
}
