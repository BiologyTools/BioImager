using System.Xml.Linq;
using AForge;
using BitMiracle.LibTiff.Classic;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace BioImager
{
    internal static partial class CameraTiff
    {
        internal static async Task ExportReviewedSeriesAsync(string path, CameraSeriesPreview source, CameraSeries series,
            CameraPixelLayout layout, bool pyramidal, bool reverseZ, IReadOnlyList<string?[]>? expectedChecksums,
            CameraMosaicRoiData? rois, CameraPyramidResolution[]? nativePyramid,
            CameraExportTimeRange range,
            IProgress<(string Message, long Completed, long? Total)>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.Exists(path))
                throw new IOException($"The output already exists: {path}");

            var size = source.ImageSize;
            var bounds = new Rectangle(System.Drawing.Point.Empty, size);
            int channels = source.Channels.Count;
            int pages = checked(series.CaptureCount * channels);
            var reduced = nativePyramid != null
                ? GetNativeReducedSizes(nativePyramid, size)
                : pyramidal ? GetReducedSizes(size.Width, size.Height).ToArray() : [];
            bool tiled = reduced.Length > 0;
            bool separateTileCopy = tiled && CameraPyramidChecksums.RowsPerBlock(size.Width) < PyramidTileSize;
            var frame = new CameraFrameSize(size.Width, size.Height, layout.OutputBytesPerPixel);
            decimal bytes = nativePyramid != null
                ? CameraStorageEstimate.ForStoredTiffLevels(nativePyramid, frame.BytesPerPixel, pages)
                : CameraStorageEstimate.ForSeries(frame, pages, omeZarr: false, pyramidal);
            bool bigTiff = bytes >= 2L * 1024 * 1024 * 1024;
            var (pixelX, pixelY) = source.PixelSizeMicrometers;
            var pixels = CreatePixels((size.Width, size.Height, series.SizeZ, channels, series.SizeT), layout,
                (pixelX, pixelY, series.ZSpacing), pages, c => source.Channels[c]);
            if (series.SizeZ == 1)
                AddLength(pixels, "PhysicalSizeZ", series.ZSpacing, true);
            var origin = source.ExportImageOrigin(Position(source.GetExportPlane(reverseZ ? series.SizeZ - 1 : 0, 0, range.Start)));
            var checksums = new List<string?[]>(series.SizeT);
            var offsets = tiled ? new long[pages] : [];
            var tile = tiled ? new byte[PyramidTileSize * PyramidTileSize * layout.OutputBytesPerPixel] : null;
            var writing = new CameraWriteProgress(progress);
            var copying = new CameraWriteProgress(progress);
            long totalPixels = checked((long)size.Width * size.Height * pages);
            string scratch = CreateScratchDirectory(path);
            string staged = Path.Combine(scratch, "export.tif");
            try
            {
                using (var writer = Tiff.Open(staged, bigTiff ? "w8l" : "wl") ?? throw new IOException("Could not create the OME-TIFF export."))
                {
                    await using var reader = source.CreateReader();
                    copying.Begin("Copying camera frames", series.CaptureCount);
                    if (separateTileCopy)
                        writing.Begin("Writing full-resolution TIFF tiles", checked(CountTiles(size.Width, size.Height) * pages));
                    else
                        writing.Begin("Writing full-resolution TIFF pixels", totalPixels);

                    int page = 0;
                    for (int t = 0; t < series.SizeT; t++)
                    {
                        int sourceT = range.Start + t;
                        var hashes = new string?[checked(series.SizeZ * channels)];
                        for (int z = 0; z < series.SizeZ; z++)
                        {
                            int sourceZ = reverseZ ? series.SizeZ - 1 - z : z;
                            for (int c = 0; c < channels; c++, page++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                string location = $"time point {t + 1}, Z slice {sourceZ + 1}, channel {c + 1}";
                                string? expected = expectedChecksums?[sourceT][sourceZ * channels + c];
                                if (expectedChecksums != null && !CameraPixelChecksum.IsValid(expected))
                                    throw new InvalidDataException($"The pixel checksum for {location} is missing or invalid.");

                                if (tiled)
                                {
                                    SetTiledImageTags(writer, size.Width, size.Height, layout);
                                    ReservePyramidEntry(writer);
                                }
                                else
                                {
                                    SetScanlineTags(writer, size.Width, size.Height, layout.SampleBytes, layout.OutputSamples);
                                }
                                if (page == 0 && !SetDescription(writer, PendingDescription))
                                    throw new IOException("Could not reserve the OME image description.");

                                string checksum;
                                try
                                {
                                    if (separateTileCopy)
                                    {
                                        // Wide images use vertical stripes so a complete tile row need not fit in memory.
                                        await CopyTiledPlaneAsync(reader, bounds, writer, sourceZ, c, sourceT, layout, tile!, () => writing.Advance(1), cancellationToken)
                                            .ConfigureAwait(false);
                                        checksum = expected ?? (await CameraPyramidChecksums.DigestAsync(
                                            reader.ReadPyramidRowsAsync(0, sourceZ, c, sourceT, cancellationToken), size, cancellationToken,
                                            expectedLayout: layout).ConfigureAwait(false)).Digest;
                                    }
                                    else
                                    {
                                        (checksum, _) = await CameraPyramidChecksums.DigestAsync(
                                            reader.ReadPyramidRowsAsync(0, sourceZ, c, sourceT, cancellationToken), size, cancellationToken,
                                            writing.Advance, layout, (block, y) =>
                                            {
                                                if (!tiled)
                                                    WriteScanlines(writer, block.Samples, checked(size.Width * layout.OutputBytesPerPixel),
                                                        y, block.Rows, page, cancellationToken);
                                                else
                                                {
                                                    if (block.Rows != Math.Min(PyramidTileSize, size.Height - y))
                                                        throw new InvalidDataException("The source did not return a complete TIFF tile row.");
                                                    WriteTileRow(writer, block.Samples, tile!, layout, 0, y, size.Width, block.Rows, null, cancellationToken);
                                                }
                                            }).ConfigureAwait(false);
                                    }
                                }
                                catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex))
                                {
                                    throw new InvalidDataException($"Could not copy the saved pixels for {location}. {ex.Message}", ex);
                                }
                                if (expected != null && !string.Equals(checksum, expected, StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidDataException($"The saved pixels for {location} failed their checksum.");
                                hashes[z * channels + c] = checksum;
                                var plane = source.GetExportPlane(sourceZ, c, sourceT);
                                AddPlaneMetadata(pixels, Position(plane), z, c, t, plane.Exposure, plane.Elapsed);
                                if (tiled)
                                    offsets[page] = CheckpointDirectory(writer);
                                if (!writer.WriteDirectory())
                                    throw new IOException($"Could not finalize OME-TIFF page {page + 1}.");
                            }
                            copying.Advance(1);
                        }
                        checksums.Add(hashes);
                    }
                }

                var planeChecksums = new CameraPlaneChecksums(CameraPixelChecksum.Algorithm, checksums);
                if (separateTileCopy)
                {
                    // Verify stripe writes in row order before creating any reduced levels.
                    CameraTiffPyramidIndex.WriteDescription(staged, CreateDescription(path, new XElement(pixels), origin, checksums: planeChecksums));
                    await new CameraTiffPreview(staged).VerifyRebuildBaseAsync(writing, cancellationToken).ConfigureAwait(false);
                }
                CameraPyramidChecksums? pyramid = null;
                if (tiled)
                {
                    long tiles = checked(reduced.Sum(level => CountTiles(level.Width, level.Height)) * pages);
                    CameraPyramidChecksums.Level[]? copied = null;
                    if (nativePyramid != null)
                    {
                        writing.Begin("Copying native pyramid tiles", tiles);
                        copied = await CopyNativePyramidAsync(staged, source, layout, reduced, reverseZ, range, tile!, () => writing.Advance(1), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        writing.Begin("Building TIFF pyramid tiles", tiles);
                        AppendTiledPyramid(staged, offsets, size.Width, size.Height, layout, reduced, () => writing.Advance(1), cancellationToken);
                    }
                    CameraTiffPyramidIndex.Attach(staged, pages, reduced.Length, cancellationToken, basesFirst: true);
                    writing.Begin("Recording pyramid checksums", checked(reduced.Sum(level => (long)level.Width * level.Height) * pages));
                    pyramid = await CameraTiffPreview.CapturePyramidAsync(staged, series.SizeZ, series.SizeT, channels, cancellationToken,
                        reduced.Length, writing.Advance).ConfigureAwait(false);
                    if (copied != null)
                        VerifyNativePyramid(pyramid!, copied, cancellationToken);
                }

                if (rois?.LabelSourcePath != null)
                    writing.Begin("Converting OME-Zarr labels to OME-TIFF masks");
                var grid = new CameraZarrLabelMasks.ImageGrid(pixelX, pixelY, origin, channels, layout.OutputSamples, series.SizeZ, series.SizeT);
                var (mappedRois, regions, annotations) = await ReadTiffOutputAnnotationsAsync(rois, grid, reverseZ, cancellationToken,
                    timeRange: range)
                    .ConfigureAwait(false);

                writing.Begin("Saving OME-TIFF");
                cancellationToken.ThrowIfCancellationRequested();
                CameraTiffPyramidIndex.WriteDescription(staged, CreateDescription(path, pixels, origin,
                    checksums: planeChecksums, pyramid: pyramid, acquisitionStartUtc: source.AcquisitionStartUtc,
                    requestedInterval: series.TimeInterval, requestedExposureMilliseconds: series.RequestedExposureMilliseconds,
                    nominalIntervalSeconds: series.NominalTimeIntervalSeconds, labelMetadata: (regions, annotations),
                    recoveryMetadata: series.RecoveryMetadata, nativePyramid: nativePyramid, stackRecoveryMetadata: series.StackRecoveryMetadata,
                    editableRois: mappedRois));
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staged, path);
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }

            static Point3D Position(CameraCapturePlane plane) => new(plane.StageX ?? double.NaN, plane.StageY ?? double.NaN, plane.Focus ?? double.NaN);
        }

        private static (int Width, int Height)[] GetNativeReducedSizes(CameraPyramidResolution[] levels, Size baseSize)
        {
            if (levels[0].RasterSize != baseSize)
                throw new InvalidDataException("The saved pyramid does not match the output raster.");

            var reduced = new (int Width, int Height)[levels.Length - 1];
            var parent = baseSize;
            for (int i = 0; i < reduced.Length; i++)
            {
                var size = levels[i + 1].RasterSize;
                if (size.Width <= 0 || size.Height <= 0 || size.Width > parent.Width || size.Height > parent.Height || size == parent)
                    throw new InvalidDataException("Each TIFF pyramid level must reduce the previous raster.");
                reduced[i] = (size.Width, size.Height);
                parent = size;
            }
            return reduced;
        }

        private static async Task<CameraPyramidChecksums.Level[]> CopyNativePyramidAsync(string path, CameraSeriesPreview source,
            CameraPixelLayout layout, (int Width, int Height)[] reduced, bool reverseZ, CameraExportTimeRange range,
            byte[] tile, System.Action tileWritten,
            CancellationToken cancellationToken)
        {
            var expected = source.ReadPyramidChecksumLevels();
            int channels = source.Channels.Count;
            int planes = checked(source.SizeZ * channels);
            var copied = reduced.Select(level => new CameraPyramidChecksums.Level(level.Width, level.Height,
                Enumerable.Range(0, range.Count).Select(_ => new string[planes]).ToList())).ToArray();
            for (int i = 0; i < copied.Length; i++)
                if (expected?[i] is { } saved && (saved.Width != copied[i].Width || saved.Height != copied[i].Height))
                    throw new InvalidDataException($"Pyramid level {i + 1} does not match its saved checksum dimensions.");

            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using var writer = Tiff.ClientOpen(path, "al", stream, new TiffStream())
                ?? throw new IOException("Could not reopen the TIFF export to copy its pyramid.");
            await using var reader = source.CreateReader();
            for (int t = 0; t < range.Count; t++)
            for (int z = 0; z < source.SizeZ; z++)
            for (int c = 0; c < channels; c++)
            {
                int sourceT = range.Start + t;
                int sourceZ = reverseZ ? source.SizeZ - 1 - z : z;
                for (int i = 0; i < copied.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int level = i + 1;
                    var size = new Size(copied[i].Width, copied[i].Height);
                    string location = $"pyramid level {level}, time point {t + 1}, Z slice {sourceZ + 1}, channel {c + 1}";
                    string? saved = expected?[i].Timepoints![sourceT][sourceZ * channels + c];
                    if (expected != null && !CameraPixelChecksum.IsValid(saved))
                        throw new InvalidDataException($"The pixel checksum for {location} is missing or invalid.");
                    if (!writer.SetField(TiffTag.SUBFILETYPE, FileType.REDUCEDIMAGE))
                        throw new IOException("Could not mark the TIFF pyramid level as a reduced image.");
                    SetTiledImageTags(writer, size.Width, size.Height, layout);

                    bool useStripes = CameraPyramidChecksums.RowsPerBlock(size.Width) < PyramidTileSize;
                    string digest;
                    try
                    {
                        if (useStripes)
                            await CopyTiledPlaneAsync(reader, new Rectangle(System.Drawing.Point.Empty, size),
                                writer, sourceZ, c, sourceT, layout, tile, tileWritten, cancellationToken, level).ConfigureAwait(false);
                        (digest, _) = await CameraPyramidChecksums.DigestAsync(
                            reader.ReadPyramidRowsAsync(level, sourceZ, c, sourceT, cancellationToken), size, cancellationToken,
                            expectedLayout: layout, writeRows: useStripes ? null : (block, y) =>
                            {
                                if (block.Rows != Math.Min(PyramidTileSize, size.Height - y))
                                    throw new InvalidDataException("The source did not return a complete TIFF tile row.");
                                WriteTileRow(writer, block.Samples, tile, layout, 0, y, size.Width, block.Rows, tileWritten, cancellationToken);
                            }).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex))
                    {
                        throw new InvalidDataException($"Could not copy {location}. {ex.Message}", ex);
                    }
                    if (saved != null && !string.Equals(digest, saved, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"The saved pixels for {location} failed their pixel checksum.");
                    copied[i].Timepoints![t][z * channels + c] = digest;
                    if (!writer.WriteDirectory())
                        throw new IOException($"Could not write the TIFF directory for {location}.");
                }
            }
            return copied;
        }

        private static void VerifyNativePyramid(CameraPyramidChecksums written, CameraPyramidChecksums.Level[] copied,
            CancellationToken cancellationToken)
        {
            for (int i = 0; i < copied.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var actual = written.Levels![i];
                var expected = copied[i];
                if (actual.Width != expected.Width || actual.Height != expected.Height
                    || !actual.Timepoints!.Zip(expected.Timepoints!).All(level => level.First.SequenceEqual(level.Second)))
                    throw new InvalidDataException($"The written TIFF pyramid level {i + 1} differs from the original.");
            }
        }
    }
}
