using System.Text;
using BitMiracle.LibTiff.Classic;

namespace BioImager
{
    internal static partial class CameraTiff
    {
        internal const string PendingStackFileName = "camera-pending-stack.tif";

        private static void ArchivePendingStack(CameraSeriesRecovery source, CameraWriteProgress writing, CancellationToken token)
        {
            string archive = Path.Combine(source.StagingPath, PendingStackFileName);
            string temporary = archive + ".tmp";
            WritePendingStackPages(source, temporary, writing, token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, archive);
        }

        internal static long MeasurePendingArchiveBytes(CameraSeriesRecovery source)
        {
            var file = new FileInfo(Path.Combine(source.StagingPath, PendingStackFileName));
            if (!file.Exists)
                return 0;
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The staged TIFF stack is a linked file.");
            return file.Length;
        }

        internal static CameraExportStorage EstimatePendingStackStorage(CameraSeriesRecovery source, string destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var header = source.Header;
            var reduced = PendingStackLevels(header);
            var pyramid = reduced.Length == 0 ? null : CameraStorageEstimate.MeasurePyramidLayout(reduced, 1,
                checked(source.SizeZ * header.Channels.Length));
            var description = RecoveredSeriesDescription(source, destination, pyramid, token);
            int metadataBytes = Encoding.UTF8.GetByteCount(description);
            long archiveBytes = MeasurePendingArchiveBytes(source);
            if (archiveBytes > 0)
            {
                long bytes = CameraTiffPyramidIndex.MeasureRecoveredLength(Path.Combine(source.StagingPath, PendingStackFileName),
                    archiveBytes, (long)source.SizeZ * header.Channels.Length, reduced.Length, metadataBytes);
                return new(bytes, bytes);
            }

            decimal estimated = PendingStackPixelBytes(source) + metadataBytes + 1;
            return new(estimated, estimated) { BeforeCompression = true };
        }

        internal static async Task RecoverPendingStackAsync(CameraSeriesRecovery source, string destination, CameraWriteProgress writing,
            CancellationToken token)
        {
            long archiveBytes = MeasurePendingArchiveBytes(source);
            if (archiveBytes == 0)
            {
                WritePendingStackPages(source, destination, writing, token);
            }
            else
            {
                writing.Begin("Copying archived TIFF stack", archiveBytes, bytes: true);
                await using var input = File.OpenRead(Path.Combine(source.StagingPath, PendingStackFileName));
                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[128 * 1024];
                for (long remaining = archiveBytes; remaining > 0;)
                {
                    var block = buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length));
                    await input.ReadExactlyAsync(block, token).ConfigureAwait(false);
                    await output.WriteAsync(block, token).ConfigureAwait(false);
                    remaining -= block.Length;
                    writing.Advance(block.Length);
                }
            }
            await FinalizeRecoveredTiffAsync(source, destination, writing, token).ConfigureAwait(false);
        }

        private static decimal PendingStackPixelBytes(CameraSeriesRecovery source)
        {
            var header = source.Header;
            return CameraStorageEstimate.ForSeries(new(header.Width, header.Height, header.Layout.OutputBytesPerPixel),
                (long)source.SizeZ * header.Channels.Length, omeZarr: false, pyramidal: header.ReducedLevels > 0);
        }

        private static (int Width, int Height)[] PendingStackLevels(CameraSeriesCheckpoint.Header header)
        {
            var reduced = header.ReducedLevels == 0 ? [] : GetReducedSizes(header.Width, header.Height).ToArray();
            if (reduced.Length != header.ReducedLevels)
                throw new InvalidDataException("The staged TIFF does not match the pending stack pyramid layout.");
            return reduced;
        }

        private static void WritePendingStackPages(CameraSeriesRecovery source, string destination, CameraWriteProgress writing,
            CancellationToken token)
        {
            var header = source.Header;
            var reduced = PendingStackLevels(header);
            var layout = header.Layout;
            bool tiled = reduced.Length > 0;
            var dimensions = ((int Width, int Height)[])[(header.Width, header.Height), .. reduced];
            long skipped = checked((long)(source.SourceTimepoint!.Value - 1) * header.Series.SizeZ * header.Channels.Length * dimensions.Length);
            long physicalPages = checked((long)source.SizeZ * header.Channels.Length * dimensions.Length);
            string path = Path.Combine(source.StagingPath, "base.tif");
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The staged TIFF is a linked file.");

            using var stream = File.OpenRead(path);
            using var input = Tiff.ClientOpen(path, "rh", stream, new TiffStream())
                ?? throw new IOException("Could not open the staged TIFF stack.");
            using var outputStream = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var output = Tiff.ClientOpen(destination, PendingStackPixelBytes(source) >= 2L * 1024 * 1024 * 1024 ? "w8l" : "wl",
                outputStream, new TiffStream()) ?? throw new IOException("Could not create the recovered TIFF stack.");
            int byteCount = checked((tiled ? PyramidTileSize * PyramidTileSize : header.Width) * layout.OutputBytesPerPixel);
            var buffer = new byte[byteCount];
            long written = 0;
            writing.Begin("Copying pending TIFF stack pages", physicalPages);
            foreach (long offset in CameraTiffPyramidIndex.ReadCommittedDirectoryOffsets(path, skipped, physicalPages,
                source.RetainedTiffLength, token))
            {
                int level = (int)(written % dimensions.Length);
                var (width, height) = dimensions[level];
                if (!input.SetSubDirectory(offset) || input.IsTiled() != tiled ||
                    input.GetField(TiffTag.IMAGEWIDTH)?[0].ToInt() != width || input.GetField(TiffTag.IMAGELENGTH)?[0].ToInt() != height ||
                    input.GetField(TiffTag.BITSPERSAMPLE)?[0].ToInt() != layout.SampleBytes * 8 ||
                    input.GetField(TiffTag.SAMPLESPERPIXEL)?[0].ToInt() != layout.OutputSamples ||
                    (tiled ? input.TileSize() : input.ScanlineSize()) != buffer.Length)
                    throw new InvalidDataException("A staged TIFF page does not match the pending stack checkpoint.");
                if (written == 0 && !SetDescription(output, PendingDescription))
                    throw new IOException("Could not reserve the recovered TIFF stack description.");
                if (tiled)
                {
                    if (level == 0)
                        ReservePyramidEntry(output);
                    else if (!output.SetField(TiffTag.SUBFILETYPE, FileType.REDUCEDIMAGE))
                        throw new IOException("Could not mark the recovered TIFF pyramid level.");
                    SetTiledImageTags(output, width, height, layout);
                    int count = input.NumberOfTiles();
                    if (count != CountTiles(width, height))
                        throw new InvalidDataException("The staged TIFF page has an unexpected tile layout.");
                    for (int tile = 0; tile < count; tile++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (input.ReadEncodedTile(tile, buffer, 0, buffer.Length) != buffer.Length ||
                            output.WriteEncodedTile(tile, buffer, buffer.Length) <= 0)
                            throw new IOException("Could not copy a staged TIFF tile.");
                    }
                }
                else
                {
                    SetScanlineTags(output, width, height, layout.SampleBytes, layout.OutputSamples);
                    for (int y = 0; y < height; y++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!input.ReadScanline(buffer, y) || !output.WriteScanline(buffer, y))
                            throw new IOException("Could not copy a staged TIFF scanline.");
                    }
                }
                if (!output.WriteDirectory())
                    throw new IOException("Could not finalize a recovered TIFF page.");
                written++;
                writing.Advance(1);
            }
        }
    }
}
