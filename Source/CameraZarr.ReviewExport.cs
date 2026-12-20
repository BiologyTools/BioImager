using System.Security.Cryptography;
using AForge;
using ZarrNET.Core;
using Size = System.Drawing.Size;

namespace BioImager
{
    internal static partial class CameraZarr
    {
        internal static async Task ExportReviewedSeriesAsync(string path, CameraSeriesPreview source, CameraSeries series,
            CameraPixelLayout layout, bool pyramidal, bool reverseZ, IReadOnlyList<string?[]>? expectedChecksums,
            CameraMosaicRoiData? rois, NativePyramidCopy? nativePyramid, CameraExportTimeRange range,
            IProgress<(string Message, long Completed, long? Total)>? progress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.Exists(path))
                throw new IOException($"The output already exists: {path}");

            var size = source.ImageSize;
            var names = source.Channels.ToArray();
            var (pixelX, pixelY) = source.PixelSizeMicrometers;
            bool calibratedX = IsCalibrated(pixelX), calibratedY = IsCalibrated(pixelY), calibratedZ = IsCalibrated(series.ZSpacing);
            var descriptor = new BioImageDescriptor(size.Width, size.Height,
                new ZarrNET.Core.ZCT(series.SizeZ, checked(names.Length * layout.OutputSamples), series.SizeT))
            {
                Name = Path.GetFileNameWithoutExtension(path),
                DataType = layout.SampleBytes == 1 ? "uint8" : "uint16",
                PhysicalSizeX = calibratedX ? pixelX : 1,
                PhysicalSizeY = calibratedY ? pixelY : 1,
                PhysicalSizeZ = calibratedZ ? series.ZSpacing : 1,
                ChunkX = ChunkSize,
                ChunkY = ChunkSize
            };
            var levels = (nativePyramid?.ArrayLevels(size.Width, size.Height) ?? GetLevels(size.Width, size.Height, pyramidal)).ToList();
            var labels = new CameraReviewLabels(reverseZ, (source as CameraTiffPreview)?.LabelOrigin);
            var masks = rois?.Native is { } native
                ? await CameraTiffMask.ReadAsync(native, cancellationToken, series.SizeZ, series.SizeT).ConfigureAwait(false) : [];
            var labelLayers = rois?.Native is { } labelNative ? CameraTiffLabelReplay.ReadLayers(labelNative) : [];
            var writing = new CameraWriteProgress(progress);
            var frames = new CameraWriteProgress(progress);
            var planeChecksums = new List<string?[]>(series.SizeT);
            var timepoints = new List<CameraCapturePlane[][]>(series.SizeT);
            var firstPosition = Position(source.GetExportPlane(reverseZ ? 0 : series.SizeZ - 1, 0, range.Start));
            if (source is CameraTiffPreview { LabelOrigin: PointD xy })
                firstPosition = new Point3D(xy.X, xy.Y, firstPosition.Z);
            var lowestPosition = Position(source.GetExportPlane(reverseZ ? series.SizeZ - 1 : 0, 0, range.Start));
            var tile = new byte[ChunkSize * ChunkSize * layout.SampleBytes];
            string staging = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".bioimager-{Guid.NewGuid():N}");
            try
            {
                await using (var writer = await OmeZarrWriter.CreateAsync(staging, descriptor, levels, cancellationToken).ConfigureAwait(false))
                {
                    frames.Begin("Copying camera frames", series.CaptureCount);
                    writing.Begin("Writing full-resolution Zarr pixels", checked((long)size.Width * size.Height * names.Length * series.CaptureCount));
                    await using var reader = source.CreateReader();
                    for (int t = 0; t < series.SizeT; t++)
                    {
                        int sourceT = range.Start + t;
                        var measures = new CameraCapturePlane[series.SizeZ][];
                        var hashes = new string?[checked(series.SizeZ * names.Length)];
                        for (int z = series.SizeZ - 1; z >= 0; z--)
                        {
                            int sourceZ = reverseZ ? series.SizeZ - 1 - z : z;
                            var slice = new CameraCapturePlane[names.Length];
                            for (int c = 0; c < names.Length; c++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                string location = $"time point {t + 1}, Z slice {sourceZ + 1}, channel {c + 1}";
                                string? expected = expectedChecksums?[sourceT][sourceZ * names.Length + c];
                                if (expectedChecksums != null && !CameraPixelChecksum.IsValid(expected))
                                    throw new InvalidDataException($"The pixel checksum for {location} is missing or invalid.");
                                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                                await CopyReviewedPlaneAsync(writer, reader.ReadPyramidRowsAsync(0, sourceZ, c, sourceT, cancellationToken),
                                    size, layout, tile, (0, z, c, t), hash, writing,
                                    $"Could not read the saved pixels for {location}.", cancellationToken).ConfigureAwait(false);
                                string checksum = CameraPixelChecksum.Finish(hash);
                                if (expected != null && !string.Equals(checksum, expected, StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidDataException($"The saved pixels for {location} failed their checksum.");
                                hashes[z * names.Length + c] = checksum;
                                slice[c] = source.GetExportPlane(sourceZ, c, sourceT);
                            }
                            measures[z] = slice;
                            frames.Advance(1);
                        }
                        timepoints.Add(measures);
                        planeChecksums.Add(hashes);
                    }

                    if (nativePyramid != null)
                        await nativePyramid.CopyAsync(writer, layout, writing, cancellationToken, range).ConfigureAwait(false);
                    await WriteMetadataAsync(staging, descriptor, levels, layout, names, firstPosition, lowestPosition,
                        calibratedX, calibratedY, calibratedZ, source.AcquisitionStartUtc, series.TimeInterval, series.RequestedExposureMilliseconds,
                        PlaneMetadata.FromTimepoints(timepoints), null, new CameraPlaneChecksums(CameraPixelChecksum.Algorithm, planeChecksums),
                        writing, cancellationToken, pyramidWriter: nativePyramid == null ? writer : null,
                        nominalIntervalSeconds: series.NominalTimeIntervalSeconds, masks: masks, labelLayers: labelLayers,
                        reviewLabels: labels, recoveryMetadata: series.RecoveryMetadata, nativePyramid: nativePyramid,
                        stackRecoveryMetadata: series.StackRecoveryMetadata).ConfigureAwait(false);
                }

                if (rois?.LabelSourcePath is string labelSource)
                    await CameraZarrLabelReplay.CopyAsync(labelSource, staging, levels, writing, cancellationToken,
                        reverseZ: reverseZ, preserveLevels: nativePyramid?.PreserveLabelLevels == true, timeRange: range)
                        .ConfigureAwait(false);
                await WriteEditableRoisAsync(staging, rois, cancellationToken, reverseZ ? series.SizeZ : null).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(staging, path);
            }
            finally
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }

            static Point3D Position(CameraCapturePlane plane) => new(plane.StageX ?? double.NaN, plane.StageY ?? double.NaN, plane.Focus ?? double.NaN);
        }

        private static async Task CopyReviewedPlaneAsync(OmeZarrWriter writer, IAsyncEnumerable<CameraPyramidChecksums.RowBlock> blocks,
            Size size, CameraPixelLayout outputLayout, byte[] tile, (int Level, int Z, int C, int T) target,
            IncrementalHash? hash, CameraWriteProgress progress, string readError, CancellationToken cancellationToken)
        {
            int rowBytes = checked(size.Width * outputLayout.OutputBytesPerPixel);
            int y = 0;
            byte[]? packedRow = null;
            await using var reader = blocks.GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                CameraPyramidChecksums.RowBlock block;
                try
                {
                    if (!await reader.MoveNextAsync().ConfigureAwait(false))
                        break;
                    block = reader.Current;
                    if (block.Size != size || block.Layout.SampleBytes != outputLayout.SampleBytes ||
                        block.Layout.OutputSamples != outputLayout.OutputSamples || block.Rows <= 0 || block.Rows > ChunkSize ||
                        block.Rows > size.Height - y || block.Samples.LongLength != (long)rowBytes * block.Rows)
                        throw new InvalidDataException("The plane does not match the saved dimensions or sample layout.");
                }
                catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex))
                {
                    throw new InvalidDataException($"{readError} {ex.Message}", ex);
                }

                var (samples, layout, rows, _) = block;
                if (hash != null)
                    CameraPixelChecksum.AppendDecodedRows(hash, null, samples, layout, rowBytes, ref packedRow, cancellationToken);
                // Review readers return RGB. Store each sample in its own Zarr channel.
                for (int row = 0; row < rows;)
                {
                    int height = Math.Min(ChunkSize - (y + row) % ChunkSize, rows - row);
                    for (int sample = 0; sample < layout.OutputSamples; sample++)
                    for (int x = 0; x < size.Width;)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int width = Math.Min(ChunkSize, size.Width - x);
                        CopyTile(samples, tile, size.Width, x, row, width, height, 1, layout.SampleBytes,
                            layout.OutputBytesPerPixel, sample * layout.SampleBytes);
                        int length = width * height * layout.SampleBytes;
                        if (tile.AsSpan(0, length).ContainsAnyExcept((byte)0))
                            await writer.WriteRegionAsync(target.T, target.C * layout.OutputSamples + sample, target.Z,
                                y + row, x, height, width, tile.AsMemory(0, length), target.Level, cancellationToken).ConfigureAwait(false);
                        x += width;
                    }
                    row += height;
                }
                y += rows;
                progress.Advance((long)size.Width * rows);
            }
            if (y != size.Height)
                throw new InvalidDataException($"{readError} The plane is missing rows.");
        }
    }
}
