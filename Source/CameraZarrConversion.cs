using ZarrNET.Core;
using ZarrNET.Core.Zarr.Store;

namespace BioImager
{
    internal static class CameraZarrConversion
    {
        // BioLib may supply an older ZarrNET build. Resolve the optional API
        // from the same assembly that owns the store types.
        private static readonly Type? converterType =
            typeof(LocalFileSystemStore).Assembly.GetType("ZarrNET.ZarrV2ToV3Converter");
        private static readonly Func<IZarrStore, IZarrStore, IEnumerable<string>?, CancellationToken, Task>? convert =
            converterType?.GetMethod("ConvertOmeImageAsync", [typeof(IZarrStore), typeof(IZarrStore), typeof(IEnumerable<string>),
                    typeof(CancellationToken)])?
                .CreateDelegate<Func<IZarrStore, IZarrStore, IEnumerable<string>?, CancellationToken, Task>>();
        private delegate Task ConvertWithProgress(IZarrStore input, IZarrStore output, IEnumerable<string>? companions,
            IProgress<(int Level, int Levels, long CopiedChunks, long? TotalChunks)>? progress, CancellationToken token);
        private static readonly ConvertWithProgress? convertWithProgress =
            converterType?.GetMethod("ConvertOmeImageAsync", [typeof(IZarrStore), typeof(IZarrStore), typeof(IEnumerable<string>),
                typeof(IProgress<(int, int, long, long?)>), typeof(CancellationToken)])?.CreateDelegate<ConvertWithProgress>();
        private delegate Task ConvertWithCompression(IZarrStore input, IZarrStore output, IEnumerable<string>? companions,
            ZarrCompression compression, IProgress<(int Level, int Levels, long CopiedChunks, long? TotalChunks)>? progress,
            CancellationToken token);
        private static readonly ConvertWithCompression? convertWithCompression =
            converterType?.GetMethod("ConvertOmeImageAsync", [typeof(IZarrStore), typeof(IZarrStore), typeof(IEnumerable<string>),
                typeof(ZarrCompression), typeof(IProgress<(int, int, long, long?)>), typeof(CancellationToken)])?
                .CreateDelegate<ConvertWithCompression>();
        private static readonly ConvertWithCompression? rewrite =
            converterType?.GetMethod("RewriteOmeImageAsync", [typeof(IZarrStore), typeof(IZarrStore), typeof(IEnumerable<string>),
                typeof(ZarrCompression), typeof(IProgress<(int, int, long, long?)>), typeof(CancellationToken)])?
                .CreateDelegate<ConvertWithCompression>();
        private static readonly Func<IZarrStore, CancellationToken, Task<bool>>? canRewrite =
            converterType?.GetMethod("CanRewriteOmeImageAsync", [typeof(IZarrStore), typeof(CancellationToken)])?
                .CreateDelegate<Func<IZarrStore, CancellationToken, Task<bool>>>();
        private static readonly Func<IZarrStore, IEnumerable<string>?, CancellationToken, Task<decimal?>>? estimateBytes =
            converterType?.GetMethod("EstimateOmeImageBytesAsync", [typeof(IZarrStore), typeof(IEnumerable<string>), typeof(CancellationToken)])?
                .CreateDelegate<Func<IZarrStore, IEnumerable<string>?, CancellationToken, Task<decimal?>>>();
        private static readonly Func<IZarrStore, IEnumerable<string>?, CancellationToken, Task<decimal?>>? estimateRewriteBytes =
            converterType?.GetMethod("EstimateOmeImageRewriteBytesAsync", [typeof(IZarrStore), typeof(IEnumerable<string>), typeof(CancellationToken)])?
                .CreateDelegate<Func<IZarrStore, IEnumerable<string>?, CancellationToken, Task<decimal?>>>();

        internal static bool IsAvailable => convert != null || convertWithProgress != null || SupportsCompression;
        internal static bool SupportsCompression => convertWithCompression != null;

        internal static async Task<bool> CanRewriteAsync(string path)
        {
            if (rewrite == null || canRewrite == null)
                return false;
            await using var input = new LocalFileSystemStore(path);
            return await canRewrite(input, CancellationToken.None).ConfigureAwait(false);
        }

        internal static async Task<decimal?> EstimateBytesAsync(CameraZarrPreview source, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var estimate = source.CanRewriteV3 ? estimateRewriteBytes : estimateBytes;
            if (estimate == null)
                return null;
            await using var input = new LocalFileSystemStore(source.SourcePath);
            return await estimate(input, CompanionKeys(source), cancellationToken).ConfigureAwait(false);
        }

        internal static string GetDestination(CameraZarrPreview source, string path)
        {
            if (!source.CanConvertToV3 && !source.CanRewriteV3)
                throw new NotSupportedException("Saving a Zarr copy requires a supported OME-Zarr image and converter.");
            path = Path.GetFullPath(path);
            if (!path.EndsWith(".ome.zarr", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a copy path ending in .ome.zarr.", nameof(path));
            source.CheckCopyOutsideZarrSource(path);
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("An item already exists at the copy path. Choose a new name.");
            return path;
        }

        internal static async Task SaveCopyAsync(CameraZarrPreview source, string path,
            IProgress<(string Message, long Completed, long? Total)>? progress, CancellationToken cancellationToken,
            ZarrCompression compression)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var copyWithCompression = source.CanRewriteV3 ? rewrite : convertWithCompression;
            if (compression != ZarrCompression.None && copyWithCompression == null)
                throw new NotSupportedException("The installed ZarrNET converter does not support saving compressed copies.");
            path = GetDestination(source, path);
            string staging = Path.Combine(Path.GetDirectoryName(path)!, ".bioimager-" + Guid.NewGuid().ToString("N"));
            bool published = false;
            try
            {
                Directory.CreateDirectory(staging);
                progress?.Report(("Reading Zarr metadata…", 0, null));
                await using (var input = new LocalFileSystemStore(source.SourcePath))
                await using (var output = new LocalFileSystemStore(staging))
                {
                    if (copyWithCompression != null || convertWithProgress != null)
                    {
                        var writing = new CameraWriteProgress(progress);
                        var levels = new CameraWriteProgress.Reporter<(int Level, int Levels, long CopiedChunks, long? TotalChunks)>(update =>
                        {
                            if (update.CopiedChunks == 0)
                                writing.Begin($"Copying resolution level {update.Level} of {update.Levels}", update.TotalChunks);
                            else
                                writing.Advance(1);
                        });
                        if (copyWithCompression != null)
                            await copyWithCompression(input, output, CompanionKeys(source), compression, levels, cancellationToken)
                                .ConfigureAwait(false);
                        else
                            await convertWithProgress!(input, output, CompanionKeys(source), levels, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        progress?.Report(("Converting stored Zarr chunks…", 0, null));
                        await convert!(input, output, CompanionKeys(source), cancellationToken).ConfigureAwait(false);
                    }
                }

                progress?.Report(("Saving the converted copy…", 0, null));
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(staging, path);
                published = true;
            }
            finally
            {
                if (!published && Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
        }

        private static IEnumerable<string> CompanionKeys(CameraZarrPreview source)
        {
            if (source.MosaicFieldLogKey is string key)
                yield return key;

            if (File.Exists(Path.Combine(source.SourcePath, BioLib.Zarr.RoiFileName)))
                yield return BioLib.Zarr.RoiFileName;
            if (File.Exists(CameraZarrRoiNotes.PathInStore(source.SourcePath)))
            {
                CameraZarrLabelReplay.CheckLocalPath(source.SourcePath, CameraZarrRoiNotes.RelativePath);
                yield return CameraZarrRoiNotes.RelativePath;
            }
        }
    }
}
