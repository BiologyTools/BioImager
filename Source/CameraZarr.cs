using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AForge;
using BioLib;
using ZarrNET.Core;
using Rectangle = System.Drawing.Rectangle;

namespace BioImager
{
    internal readonly record struct CameraScanGrid(int Columns, int Rows)
    {
        internal PointD? PhysicalSize { get; init; }
        internal int TileCount => checked(Columns * Rows);

        internal (int Width, int Height) GetRasterSize(int fieldWidth, int fieldHeight, double pixelSizeX, double pixelSizeY)
        {
            int width = checked(fieldWidth * Columns);
            int height = checked(fieldHeight * Rows);
            if (PhysicalSize is not PointD physicalSize)
                return (width, height);
            if (!double.IsFinite(pixelSizeX) || pixelSizeX <= 0 || !double.IsFinite(pixelSizeY) || pixelSizeY <= 0)
                throw new InvalidOperationException("The selected objective has no pixel calibration.");
            return (Math.Min(width, CountAcross(physicalSize.X, pixelSizeX)),
                Math.Min(height, CountAcross(physicalSize.Y, pixelSizeY)));
        }

        internal static int CountAcross(double size, double step)
        {
            double count = size / step;
            if (!double.IsFinite(count) || count > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(size), "The scan dimension is too large.");
            // Treat a quotient within floating-point error of an integer as an exact boundary.
            double nearest = Math.Round(count);
            if (Math.Abs(count - nearest) <= 4 * (Math.BitIncrement(count) - count))
                count = nearest;
            return Math.Max(1, (int)Math.Ceiling(count));
        }

        internal (int Column, int Row) GetTile(int index)
        {
            int row = index / Columns;
            int offset = index % Columns;
            return (row % 2 == 0 ? offset : Columns - 1 - offset, row);
        }
    }

    internal sealed record CameraCaptureInfo(BioImageDescriptor Image, CameraPixelLayout Layout,
        string[] ChannelNames, Point3D Origin, int CapturedCount, CameraMosaicPlan? MosaicPlan, DateTimeOffset? AcquisitionStartUtc);

    // Grid and pixel coordinates are zero-based. Exposure entries follow the original camera channel order.
    internal readonly record struct CameraMosaicField(int Row, int Column, int PixelX, int PixelY, int PixelWidth, int PixelHeight,
        double? StageXMicrometers, double? StageYMicrometers, double? StageZMicrometers, double?[] ExposureSeconds,
        string? PixelSha256 = null, DateTimeOffset? AcquisitionStartUtc = null, double? RequestedExposureMilliseconds = null)
    {
        internal const string XmlNamespace = "urn:bioimager:mosaic-fields:1";
        internal Rectangle PixelBounds => new(PixelX, PixelY, PixelWidth, PixelHeight);
    }

    internal static partial class CameraZarr
    {
        private sealed record PlaneMetadata(double?[][]? Elapsed, double?[][]? Exposure,
            double?[][]? Focus, double?[][]? StageX, double?[][]? StageY,
            double?[][][]? ExposureByChannel = null, double?[][][]? ElapsedByChannel = null,
            double?[][][]? FocusByChannel = null, double?[][][]? StageXByChannel = null, double?[][][]? StageYByChannel = null)
        {
            internal static PlaneMetadata FromTimepoints(List<CameraCapturePlane[][]> timepoints)
            {
                var elapsed = ReadTable(plane => plane.Elapsed);
                var exposure = ReadTable(plane => plane.Exposure);
                var focus = ReadTable(plane => plane.Focus);
                var stageX = ReadTable(plane => plane.StageX);
                var stageY = ReadTable(plane => plane.StageY);
                return new(elapsed.Shared, exposure.Shared, focus.Shared, stageX.Shared, stageY.Shared,
                    exposure.ByChannel, elapsed.ByChannel, focus.ByChannel, stageX.ByChannel, stageY.ByChannel);

                (double?[][]? Shared, double?[][][]? ByChannel) ReadTable(Func<CameraCapturePlane, double?> select)
                {
                    if (!timepoints.Any(point => point.Any(slice => slice.Any(plane => select(plane).HasValue))))
                        return default;
                    if (timepoints.All(point => point.All(slice => slice.All(plane => select(plane) == select(slice[0])))))
                        return (timepoints.Select(point => point.Select(slice => select(slice[0])).ToArray()).ToArray(), null);
                    return (null, timepoints.Select(point => point.Select(slice => slice.Select(select).ToArray()).ToArray()).ToArray());
                }
            }
        }

        internal const int ChunkSize = 256;
        internal const string MosaicFieldsPath = "bioimager/mosaic-fields.jsonl";
        private static readonly JsonSerializerOptions MetadataOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        internal static IEnumerable<ResolutionLevelDescriptor> GetLevels(int width, int height, bool pyramidal,
            bool fullDepth = false)
        {
            yield return new ResolutionLevelDescriptor(width, height, 1);
            int levelWidth = width;
            int levelHeight = height;
            for (long factor = 2; pyramidal && Math.Max(levelWidth, levelHeight) > (fullDepth ? 1 : ChunkSize); factor *= 2)
            {
                levelWidth = (int)(1 + (width - 1) / factor);
                levelHeight = (int)(1 + (height - 1) / factor);
                yield return new ResolutionLevelDescriptor(levelWidth, levelHeight, factor);
            }
        }

        internal static Task SaveAsync(string path, int planeCount, double zSpacing, bool pyramidal,
            Func<int, BioImage> capture, IProgress<int>? progress, CancellationToken cancellationToken,
            bool synchronousCapture = false, int? levelCount = null)
        {
            return SaveSeriesAsync(path, new CameraSeries(planeCount, 1, zSpacing, TimeSpan.Zero), pyramidal,
                index => ValueTask.FromResult<BioImage?>(capture(index)), progress, cancellationToken,
                synchronousCapture: synchronousCapture, levelCount: levelCount);
        }

        internal static async Task RebuildPyramidAsync(CameraZarrPreview source, string path,
            IProgress<(string Message, long Completed, long? Total)>? progress, CancellationToken cancellationToken)
        {
            string stagingPath = Path.Combine(Path.GetDirectoryName(path)!, ".bioimager-" + Guid.NewGuid().ToString("N"));
            var size = source.ImageSize;
            var levels = GetLevels(size.Width, size.Height, true).ToArray();
            if (levels.Length <= 1)
                throw new InvalidDataException("The Zarr image geometry does not support a reduced level.");
            var metadata = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(source.SourcePath, "zarr.json"), cancellationToken)
                .ConfigureAwait(false))!.AsObject();
            var attributes = metadata["attributes"]?.AsObject() ?? throw new InvalidDataException("The Zarr root has no attributes.");
            var bioimager = attributes["bioimager"]?.AsObject() ?? throw new InvalidDataException("The Zarr root has no camera metadata.");
            var datasets = attributes["ome"]?["multiscales"]?[0]?["datasets"]?.AsArray();
            if (datasets?.Count != levels.Length || datasets.Where((dataset, level) =>
                (string?)dataset?["path"] != level.ToString(CultureInfo.InvariantCulture)).Any())
                throw new InvalidDataException("The source Zarr pyramid has an unsupported dataset layout.");
            var descriptor = new BioImageDescriptor(size.Width, size.Height,
                new ZarrNET.Core.ZCT(source.SizeZ, checked(source.Channels.Count * source.SamplesPerChannel), source.SizeT))
            {
                DataType = source.DataType,
                ChunkX = ChunkSize,
                ChunkY = ChunkSize
            };

            var work = new CameraWriteProgress(progress);
            try
            {
                string baseArray = Path.Combine(source.SourcePath, "0");
                long? storedBytes = null;
                if (progress != null)
                {
                    work.Begin("Measuring full-resolution Zarr data");
                    storedBytes = ReadStoredArrayBytes(baseArray, cancellationToken);
                }
                await using (var writer = await OmeZarrWriter.CreateAsync(stagingPath, descriptor, levels, cancellationToken).ConfigureAwait(false))
                {
                    work.Begin("Copying full-resolution Zarr data", storedBytes, bytes: true);
                    await CopyArrayAsync(baseArray, Path.Combine(stagingPath, "0"), work, cancellationToken).ConfigureAwait(false);
                    work.FinishCopy();
                    if (source.IsMosaicScan)
                    {
                        string log = Path.Combine(stagingPath, MosaicFieldsPath);
                        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                        await CopyFileAsync(Path.Combine(source.SourcePath, MosaicFieldsPath), log, cancellationToken).ConfigureAwait(false);
                    }
                    await WriteRootAsync().ConfigureAwait(false);
                    var staged = await CameraZarrPreview.OpenAsync(stagingPath).ConfigureAwait(false);
                    await staged.VerifyRebuildBaseAsync(work, cancellationToken).ConfigureAwait(false);
                    await RebuildZarrLevelsAsync(stagingPath, writer, descriptor, levels, work, cancellationToken).ConfigureAwait(false);
                }

                long reducedPixels = levels.Skip(1).Sum(level => (long)level.SizeX * level.SizeY);
                work.Begin("Checksumming pyramid pixels", checked(reducedPixels * source.SizeZ * source.SizeT * source.Channels.Count));
                var pyramid = await CameraZarrPreview.CapturePyramidAsync(stagingPath, levels.Length - 1, source.SizeZ, source.SizeT,
                    source.Channels.Count, source.SamplesPerChannel, cancellationToken, work.Advance).ConfigureAwait(false);
                work.Begin("Saving rebuilt pyramid");
                bioimager["pyramidChecksums"] = JsonNode.Parse(pyramid!.ToJson());
                await WriteRootAsync().ConfigureAwait(false);
                await CameraZarrLabelReplay.CopyAsync(source.SourcePath, stagingPath, levels, work, cancellationToken).ConfigureAwait(false);
                string roiPath = Path.Combine(source.SourcePath, BioLib.Zarr.RoiFileName);
                if (File.Exists(roiPath))
                    await CopyFileAsync(roiPath, Path.Combine(stagingPath, BioLib.Zarr.RoiFileName), cancellationToken).ConfigureAwait(false);
                string notesPath = CameraZarrRoiNotes.PathInStore(source.SourcePath);
                if (File.Exists(notesPath))
                {
                    CameraZarrLabelReplay.CheckLocalPath(source.SourcePath, CameraZarrRoiNotes.RelativePath);
                    string destination = CameraZarrRoiNotes.PathInStore(stagingPath);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    await CopyFileAsync(notesPath, destination, cancellationToken).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(stagingPath, path);
            }
            finally
            {
                if (Directory.Exists(stagingPath))
                    Directory.Delete(stagingPath, recursive: true);
            }

            async Task WriteRootAsync()
            {
                await using var stream = File.Create(Path.Combine(stagingPath, "zarr.json"));
                await JsonSerializer.SerializeAsync(stream, metadata, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        internal static decimal EstimatePyramidRebuildBytes(CameraZarrPreview source, CancellationToken cancellationToken)
        {
            decimal stored = new FileInfo(Path.Combine(source.SourcePath, "zarr.json")).Length;
            if (source.IsMosaicScan)
                stored += new FileInfo(Path.Combine(source.SourcePath, MosaicFieldsPath)).Length;
            stored += ReadStoredArrayBytes(Path.Combine(source.SourcePath, "0"), cancellationToken);
            if (CameraZarrLabelReplay.HasLabels(source.SourcePath))
                stored += ReadStoredArrayBytes(Path.Combine(source.SourcePath, "labels"), cancellationToken);
            var roiFile = new FileInfo(Path.Combine(source.SourcePath, BioLib.Zarr.RoiFileName));
            if (roiFile.Exists)
                stored += roiFile.Length;
            var notesFile = new FileInfo(CameraZarrRoiNotes.PathInStore(source.SourcePath));
            if (notesFile.Exists)
            {
                CameraZarrLabelReplay.CheckLocalPath(source.SourcePath, CameraZarrRoiNotes.RelativePath);
                stored += notesFile.Length;
            }
            var size = source.ImageSize;
            int sampleBytes = source.DataType switch
            {
                "uint8" => 1,
                "uint16" => 2,
                _ => throw new NotSupportedException("Rebuilding requires 8-bit or 16-bit grayscale or RGB samples.")
            };
            var plane = new CameraFrameSize(size.Width, size.Height, sampleBytes * source.SamplesPerChannel);
            return CameraStorageEstimate.ForPyramidRebuild(plane, checked((long)source.SizeT * source.SizeZ * source.Channels.Count), stored);
        }

        internal static long ReadStoredArrayBytes(string path, CancellationToken cancellationToken) =>
            EnumerateArrayEntries(new DirectoryInfo(path), cancellationToken).OfType<FileInfo>().Sum(file => file.Length);

        internal static async Task CopyArrayAsync(string source, string destination, CameraWriteProgress? progress,
            CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(destination);
            foreach (var entry in EnumerateArrayEntries(new DirectoryInfo(source), cancellationToken))
            {
                string path = Path.Combine(destination, Path.GetRelativePath(source, entry.FullName));
                if (entry is DirectoryInfo)
                    Directory.CreateDirectory(path);
                else
                {
                    long bytes = await CopyFileAsync(entry.FullName, path, cancellationToken).ConfigureAwait(false);
                    progress?.Advance(bytes);
                }
            }
        }

        internal static IEnumerable<FileSystemInfo> EnumerateArrayEntries(DirectoryInfo directory, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.GetAttributes(directory.FullName).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The Zarr array contains a linked directory.");
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("The Zarr array contains a linked file or directory.");
                yield return entry;
                if (entry is DirectoryInfo child)
                    foreach (var descendant in EnumerateArrayEntries(child, cancellationToken))
                        yield return descendant;
            }
        }

        private static async Task<long> CopyFileAsync(string source, string destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The Zarr dataset contains a linked file.");
            await using var input = File.OpenRead(source);
            await using var output = File.Create(destination);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            return output.Length;
        }

        private static async Task RebuildZarrLevelsAsync(string path, OmeZarrWriter writer, BioImageDescriptor descriptor,
            IReadOnlyList<ResolutionLevelDescriptor> levels, CameraWriteProgress progress, CancellationToken cancellationToken,
            string phase = "Rebuilding Zarr pyramid tiles")
        {
            long tiles = levels.Skip(1).Sum(level => (long)DivideRoundUp(level.SizeX, ChunkSize) * DivideRoundUp(level.SizeY, ChunkSize));
            progress.Begin(phase, checked(tiles * descriptor.SizeT * descriptor.SizeZ * descriptor.SizeC));
            int sampleBytes = descriptor.DataType == "uint16" ? 2 : 1;
            var tile = new byte[ChunkSize * ChunkSize * sampleBytes];
            await using var reader = await OmeZarrReader.OpenAsync(path, cancellationToken).ConfigureAwait(false);
            var multiscale = reader.AsMultiscaleImage();
            for (int level = 1; level < levels.Count; level++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = await multiscale.OpenResolutionLevelAsync(0, datasetIndex: level - 1, ct: cancellationToken).ConfigureAwait(false);
                for (int t = 0; t < descriptor.SizeT; t++)
                for (int z = 0; z < descriptor.SizeZ; z++)
                for (int c = 0; c < descriptor.SizeC; c++)
                for (int y = 0; y < levels[level].SizeY; y += ChunkSize)
                for (int x = 0; x < levels[level].SizeX; x += ChunkSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int width = Math.Min(ChunkSize, levels[level].SizeX - x);
                    int height = Math.Min(ChunkSize, levels[level].SizeY - y);
                    int parentWidth = Math.Min(width * 2, levels[level - 1].SizeX - x * 2);
                    int parentHeight = Math.Min(height * 2, levels[level - 1].SizeY - y * 2);
                    var block = await parent.ReadTileAsync(x * 2, y * 2, parentWidth, parentHeight,
                        t: t, c: c, z: z, ct: cancellationToken).ConfigureAwait(false);
                    if (block?.Data is not { } pixels || pixels.Length != parentWidth * parentHeight * sampleBytes)
                        throw new InvalidDataException("The preceding Zarr level returned an incomplete tile.");
                    CopyTile(pixels, tile, parentWidth, 0, 0, width, height, 2, sampleBytes, sampleBytes, 0);
                    int length = width * height * sampleBytes;
                    if (tile.AsSpan(0, length).ContainsAnyExcept((byte)0))
                        await writer.WriteRegionAsync(t, c, z, y, x, height, width, tile.AsMemory(0, length), level, cancellationToken)
                            .ConfigureAwait(false);
                    progress.Advance(1);
                }
            }
        }

        internal static Task<CameraCaptureInfo?> SaveSeriesAsync(string path, CameraSeries series, bool pyramidal,
            Func<int, ValueTask<BioImage?>> capture, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<(string Message, long Completed, long? Total)>? finalizationProgress = null,
            bool synchronousCapture = false, Action<CameraSeriesCheckpoint.PendingCapture>? pendingStackReady = null,
            int? levelCount = null)
        {
            return SaveCaptureAsync(path, series, null, pyramidal, capture, progress, cancellationToken,
                finalizationProgress: finalizationProgress, synchronousCapture: synchronousCapture,
                recordCheckpoints: series.IsTimeLapse || series.IsZStack, pendingStackReady: pendingStackReady,
                levelCount: levelCount);
        }

        internal static Task<CameraCaptureInfo?> SaveMosaicAsync(string path, CameraMosaicPlan plan, bool pyramidal,
            Func<int, ValueTask<BioImage?>> capture, IProgress<int>? progress, CancellationToken cancellationToken, int copiedFields = 0,
            IProgress<(string Message, long Completed, long? Total)>? finalizationProgress = null, CameraMosaicRoiData? editableRois = null,
            NativePyramidCopy? nativePyramid = null, bool recordRecovery = false, CameraMosaicRecovery.Recorder? mosaicRecovery = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(plan.Columns);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(plan.Rows);
            return SaveCaptureAsync(path, new CameraSeries(1, 1, 0, TimeSpan.Zero), plan, pyramidal,
                capture, progress, cancellationToken, copiedFields, finalizationProgress, editableRois: editableRois,
                nativePyramid: nativePyramid, recordMosaicRecovery: recordRecovery, mosaicRecovery: mosaicRecovery);
        }

        internal static async Task ExportMosaicFieldAsync(string path, CameraSeriesPreview source, CameraSeriesReader reader,
            CameraMosaicField field, int z, int t, bool pyramidal, CameraWriteProgress work, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.Exists(path))
                throw new IOException("An item already exists at the export path. Choose a new filename.");

            var region = field.PixelBounds;
            work.Begin("Writing full-resolution Zarr pixels", checked((long)region.Width * region.Height * source.Channels.Count));
            var (pixelX, pixelY) = source.PixelSizeMicrometers;
            string staging = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".bioimager-{Guid.NewGuid():N}");
            var levels = GetLevels(region.Width, region.Height, pyramidal).ToList();
            var checksums = new string?[source.Channels.Count];
            var tile = new byte[ChunkSize * ChunkSize * sizeof(ushort)];
            int rowsPerBlock = (int)Math.Clamp(8 * 1024 * 1024 / (6L * region.Width), 1, ChunkSize);
            using var fieldHash = source.CreateFieldChecksum(field);
            using var planeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            CameraPixelLayout layout = default;
            BioImageDescriptor? descriptor = null;
            byte[]? packedRow = null;
            try
            {
                OmeZarrWriter? writer = null;
                try
                {
                    for (int c = 0; c < source.Channels.Count; c++)
                    {
                        int y = 0;
                        await foreach (var (pixels, blockLayout, rows) in reader.ReadRegionRowsAsync(z, c, t, region, rowsPerBlock,
                            cancellationToken).ConfigureAwait(false))
                        {
                            if (writer == null)
                            {
                                layout = blockLayout;
                                descriptor = new BioImageDescriptor(region.Width, region.Height,
                                    new ZarrNET.Core.ZCT(1, checked(source.Channels.Count * layout.OutputSamples), 1))
                                {
                                    Name = Path.GetFileNameWithoutExtension(path),
                                    DataType = layout.SampleBytes == 1 ? "uint8" : "uint16",
                                    PhysicalSizeX = IsCalibrated(pixelX) ? pixelX : 1,
                                    PhysicalSizeY = IsCalibrated(pixelY) ? pixelY : 1,
                                    PhysicalSizeZ = 1,
                                    ChunkX = ChunkSize,
                                    ChunkY = ChunkSize
                                };
                                writer = await OmeZarrWriter.CreateAsync(staging, descriptor, levels, cancellationToken).ConfigureAwait(false);
                            }
                            int rowBytes = checked(region.Width * layout.OutputBytesPerPixel);
                            if (blockLayout != layout || rows <= 0 || rows > region.Height - y ||
                                pixels.LongLength != (long)rowBytes * rows)
                                throw new InvalidDataException("A source channel contains an unexpected set of field pixels.");
                            CameraPixelChecksum.AppendDecodedRows(planeHash, fieldHash, pixels, layout, rowBytes, ref packedRow, cancellationToken);
                            // Review readers return RGB samples in display order.
                            for (int sample = 0; sample < layout.OutputSamples; sample++)
                            for (int x = 0; x < region.Width;)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                int width = Math.Min(ChunkSize, region.Width - x);
                                CopyTile(pixels, tile, region.Width, x, 0, width, rows, 1, layout.SampleBytes,
                                    layout.OutputBytesPerPixel, sample * layout.SampleBytes);
                                await writer.WriteRegionAsync(0, c * layout.OutputSamples + sample, 0, y, x, rows, width,
                                    tile.AsMemory(0, width * rows * layout.SampleBytes), 0, cancellationToken).ConfigureAwait(false);
                                x += width;
                            }
                            y += rows;
                            work.Advance((long)region.Width * rows);
                        }
                        if (y != region.Height)
                            throw new InvalidDataException("A source channel did not provide every row of the field.");
                        checksums[c] = CameraPixelChecksum.Finish(planeHash);
                    }

                    if (descriptor == null)
                        throw new InvalidDataException("The selected field has no pixel data.");
                    if (fieldHash != null)
                        CameraMosaicChecksum.VerifyPixels(field, fieldHash);
                    var origin = new Point3D(field.StageXMicrometers ?? double.NaN, field.StageYMicrometers ?? double.NaN,
                        field.StageZMicrometers ?? double.NaN);
                    var exposures = Enumerable.Range(0, source.Channels.Count).Select(channel =>
                        field.ExposureSeconds?.ElementAtOrDefault(channel) is double value && IsCalibrated(value) ? (double?)value : null).ToArray();
                    var metadata = new PlaneMetadata(null, null, [[Finite(origin.Z)]], [[Finite(origin.X)]], [[Finite(origin.Y)]],
                        [[exposures]]);
                    await WriteMetadataAsync(staging, descriptor, levels, layout, source.Channels.ToArray(), origin, origin,
                        IsCalibrated(pixelX), IsCalibrated(pixelY), double.IsFinite(origin.Z), field.AcquisitionStartUtc, TimeSpan.Zero,
                        field.RequestedExposureMilliseconds, metadata, null, new CameraPlaneChecksums(CameraPixelChecksum.Algorithm, [checksums]),
                        work, cancellationToken, source.GetFieldSource(field), writer).ConfigureAwait(false);
                }
                finally
                {
                    if (writer != null)
                        await writer.DisposeAsync().ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(staging, path);
            }
            finally
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
        }

        private static async Task<CameraCaptureInfo?> SaveCaptureAsync(string path, CameraSeries series, CameraMosaicPlan? plan,
            bool pyramidal, Func<int, ValueTask<BioImage?>> capture, IProgress<int>? progress, CancellationToken cancellationToken,
            int copiedFields = 0, IProgress<(string Message, long Completed, long? Total)>? finalizationProgress = null,
            bool synchronousCapture = false, CameraMosaicRoiData? editableRois = null,
            bool recordCheckpoints = false, NativePyramidCopy? nativePyramid = null, bool recordMosaicRecovery = false,
            CameraMosaicRecovery.Recorder? mosaicRecovery = null, Action<CameraSeriesCheckpoint.PendingCapture>? pendingStackReady = null,
            int? levelCount = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(series.SizeZ);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(series.SizeT);
            if (levelCount is < 2)
                throw new ArgumentOutOfRangeException(nameof(levelCount), "A pyramid needs at least two levels.");
            CameraScanGrid? grid = plan?.Grid;
            int captureCount = grid?.TileCount ?? series.CaptureCount;
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException($"The output already exists: {path}");
            var native = editableRois?.Native;
            var masks = native != null
                ? await CameraTiffMask.ReadAsync(native, cancellationToken, series.SizeZ, series.SizeT)
                    .ConfigureAwait(false) : [];
            var labelLayers = native != null ? CameraTiffLabelReplay.ReadLayers(native) : [];
            List<string?[]>? checksums = grid.HasValue ? null : [];
            var planeTimepoints = new List<CameraCapturePlane[][]>();
            var pendingPlanes = new List<CameraCapturePlane[]>();
            var pendingChecksums = new List<string?>();

            void CompleteTimepoint()
            {
                // Reverse the capture order to match the increasing physical Z axis.
                pendingPlanes.Reverse();
                pendingChecksums.Reverse();
                planeTimepoints.Add(pendingPlanes.ToArray());
                checksums!.Add(pendingChecksums.ToArray());
                pendingPlanes.Clear();
                pendingChecksums.Clear();
            }

            bool captureInPlace = mosaicRecovery != null;
            string stagingPath = captureInPlace ? path : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,
                ".bioimager-" + Guid.NewGuid().ToString("N"));
            CameraMosaicRecovery.Recorder? ownedMosaicRecovery = null;
            bool retainMosaic = false;
            CameraSeriesCheckpoint? checkpoint = null;
            try
            {
                if (recordMosaicRecovery)
                {
                    mosaicRecovery = ownedMosaicRecovery = new(stagingPath, path);
                    editableRois = await ownedMosaicRecovery.SnapshotAnnotationsAsync(editableRois, new(finalizationProgress), cancellationToken)
                        .ConfigureAwait(false);
                }
                if (!grid.HasValue)
                {
                    Directory.CreateDirectory(stagingPath);
                    // Confirm the store can accept files before requesting a frame.
                    using var probe = new FileStream(Path.Combine(stagingPath, ".write-check"), FileMode.CreateNew,
                        FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
                }
                BioImageDescriptor? descriptor = null;
                var levels = new List<ResolutionLevelDescriptor>();
                CameraPixelLayout layout = default;
                PixelFormat format = default;
                int fieldWidth = 0;
                int fieldHeight = 0;
                string[] channelNames = [];
                Point3D firstPosition = default;
                Point3D lowestPosition = default;
                DateTimeOffset? acquisitionStartUtc = null;
                bool calibratedX = false;
                bool calibratedY = false;
                bool calibratedZ = false;
                int captured = 0;
                var writing = new CameraWriteProgress(finalizationProgress);
                OmeZarrWriter? writer = null;
                try
                {
                    await using var fieldLog = grid.HasValue ? OpenMosaicFieldLog(stagingPath) : null;
                    for (int index = 0; index < captureCount; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // Keep capture on the caller's context for microscope backends that require the UI thread.
                        using var frame = await capture(index);
                        if (frame == null)
                            break;
                        if (frame.Buffers.Count == 0 || frame.SizeC != frame.Buffers.Count
                            || frame.SizeZ != 1 || frame.SizeT != 1)
                            throw new InvalidOperationException("The camera did not return one frame with the expected channels.");
                        var first = frame.Buffers[0];
                        var position = first.Plane?.Location ?? frame.Volume.Location;

                        if (writer == null)
                        {
                            firstPosition = lowestPosition = position;
                            acquisitionStartUtc = (first.Plane as CameraPlane)?.AcquisitionStartUtc;
                            format = first.PixelFormat;
                            fieldWidth = first.Width;
                            fieldHeight = first.Height;
                            layout = CameraPixelLayout.For(format);
                            channelNames = Enumerable.Range(0, frame.SizeC)
                                .Select(c => GetChannelName(frame, c))
                                .ToArray();
                            if (masks.Any(mask => mask.Channel >= channelNames.Length))
                                throw new InvalidDataException("A TIFF mask refers to a channel outside this mosaic.");
                            calibratedX = IsCalibrated(frame.PhysicalSizeX);
                            calibratedY = IsCalibrated(frame.PhysicalSizeY);
                            double spacing = series.SizeZ > 1 ? series.ZSpacing : frame.PhysicalSizeZ;
                            calibratedZ = IsCalibrated(spacing);
                            if (plan != null)
                                plan = plan with
                                {
                                    FrameWidth = fieldWidth, FrameHeight = fieldHeight, FrameFormat = format,
                                    Focus = plan.Focus ?? (double.IsFinite(position.Z) ? position.Z : null),
                                    PixelSizeZ = calibratedZ ? spacing : null,
                                    PixelChecksumAlgorithm = CameraPixelChecksum.Algorithm
                                };
                            var (mosaicWidth, mosaicHeight) = grid?.GetRasterSize(fieldWidth, fieldHeight,
                                frame.PhysicalSizeX, frame.PhysicalSizeY) ?? (fieldWidth, fieldHeight);
                            descriptor = new BioImageDescriptor(mosaicWidth, mosaicHeight,
                                new ZarrNET.Core.ZCT(series.SizeZ, checked(frame.SizeC * layout.OutputSamples), series.SizeT))
                            {
                                Name = Path.GetFileNameWithoutExtension(path),
                                DataType = layout.SampleBytes == 1 ? "uint8" : "uint16",
                                PhysicalSizeX = calibratedX ? frame.PhysicalSizeX : 1,
                                PhysicalSizeY = calibratedY ? frame.PhysicalSizeY : 1,
                                PhysicalSizeZ = calibratedZ ? spacing : 1,
                                ChunkX = ChunkSize,
                                ChunkY = ChunkSize
                            };
                            levels.AddRange(nativePyramid?.ArrayLevels(mosaicWidth, mosaicHeight) ??
                                GetLevels(mosaicWidth, mosaicHeight, pyramidal, fullDepth: levelCount.HasValue)
                                    .Take(levelCount ?? int.MaxValue));
                            if (levelCount is int requested && levels.Count != requested)
                                throw new InvalidOperationException("The camera image is too small for the requested pyramid levels.");
                            Task<OmeZarrWriter> CreateWriter() => OmeZarrWriter.CreateAsync(stagingPath, descriptor, levels, cancellationToken);
                            writer = synchronousCapture
                                ? Task.Run(CreateWriter, cancellationToken).GetAwaiter().GetResult()
                                : await CreateWriter();
                            if (recordCheckpoints)
                                checkpoint = CameraSeriesCheckpoint.Create(stagingPath, path, zarr: true, fieldWidth, fieldHeight, layout,
                                    channelNames, series, levels.Count - 1, frame.PhysicalSizeX, frame.PhysicalSizeY, spacing, firstPosition, acquisitionStartUtc);
                            if (mosaicRecovery != null)
                                await mosaicRecovery.WriteHeaderAsync(plan!, mosaicWidth, mosaicHeight, channelNames, firstPosition,
                                    acquisitionStartUtc, cancellationToken);
                        }

                        if (frame.SizeC != channelNames.Length)
                            throw new InvalidOperationException("The camera changed its channel count during acquisition.");
                        var (column, row) = grid?.GetTile(index) ?? (0, 0);
                        // The stage visits higher focus positions first. Store the stack in increasing physical Z.
                        var (captureZ, t) = grid.HasValue ? (0, 0) : series.GetCoordinates(index);
                        int z = series.SizeZ - 1 - captureZ;
                        var field = new Rectangle(column * fieldWidth, row * fieldHeight, fieldWidth, fieldHeight);
                        async Task WriteCapturedFrame()
                        {
                            await WriteFrameAsync(writer, frame, format, layout, levels, field, z, t, cancellationToken,
                                baseOnly: nativePyramid != null, mosaicRecovery: mosaicRecovery, stagingPath: stagingPath)
                                .ConfigureAwait(false);
                            if (fieldLog != null)
                            {
                                var fieldMetadata = DescribeMosaicField(frame, position, row, column, field, descriptor!, layout, cancellationToken);
                                string record = JsonSerializer.Serialize(fieldMetadata, MetadataOptions);
                                await fieldLog.WriteLineAsync(record.AsMemory(), cancellationToken).ConfigureAwait(false);
                                if (mosaicRecovery != null)
                                {
                                    await fieldLog.FlushAsync(cancellationToken).ConfigureAwait(false);
                                    mosaicRecovery.Completed = captured + 1;
                                }
                            }
                            if (checksums != null)
                            {
                                if (t == 0)
                                    lowestPosition = position;
                                var measurements = new CameraCapturePlane[frame.SizeC];
                                // Reversing the full list restores ascending channel order at each Z.
                                for (int c = frame.SizeC - 1; c >= 0; c--)
                                {
                                    var buffer = frame.Buffers[frame.GetFrameIndex(0, c, 0)];
                                    var plane = buffer.Plane;
                                    var location = plane?.Location ?? frame.Volume.Location;
                                    double? exposureSeconds = plane is { Exposure: > 0 } && double.IsFinite(plane.Exposure)
                                        ? plane.Exposure : null;
                                    double? elapsedSeconds = plane is CameraPlane camera ? camera.ElapsedSeconds
                                        : series.IsTimeLapse ? plane?.Delta ?? 0 : null;
                                    measurements[c] = new(elapsedSeconds, exposureSeconds, Finite(location.Z),
                                        Finite(location.X), Finite(location.Y));
                                    pendingChecksums.Add(CameraPixelChecksum.ComputePlane(buffer, layout, cancellationToken));
                                }
                                pendingPlanes.Add(measurements);
                                if (series.SizeZ > 1 && checkpoint != null)
                                {
                                    // The journal follows acquisition order. Each slice records channels in saved order.
                                    int firstChannel = pendingChecksums.Count - frame.SizeC;
                                    var sliceChecksums = pendingChecksums.GetRange(firstChannel, frame.SizeC).ToArray();
                                    Array.Reverse(sliceChecksums);
                                    if (series.IsZStack)
                                        checkpoint.Append(captured + 1, null, [measurements], sliceChecksums);
                                    else
                                        checkpoint.AppendPendingSlice(t + 1, captureZ + 1, null, measurements, sliceChecksums);
                                }
                                if (z == 0)
                                {
                                    CompleteTimepoint();
                                    if (series.IsTimeLapse)
                                        checkpoint?.Append(t + 1, null, planeTimepoints[^1], checksums[^1]);
                                }
                            }
                        }
                        // Finish writing and recording this field before requesting the next camera frame.
                        Task write = Task.Run(WriteCapturedFrame, cancellationToken);
                        if (synchronousCapture)
                            write.GetAwaiter().GetResult();
                        else
                            await write;
                        captured++;
                        progress?.Report(captured);
                    }
                    if (writer != null && nativePyramid != null)
                        await Task.Run(() => nativePyramid.CopyAsync(writer, layout, writing, cancellationToken),
                            cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (writer != null)
                        await writer.DisposeAsync().ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                int incomplete = series.IsTimeLapse ? captured % series.SizeZ : 0;
                captured -= incomplete;
                if (descriptor == null || captured <= copiedFields)
                {
                    checkpoint?.RetainPendingStack(pendingStackReady);
                    return null;
                }
                // Compacting Z chunks and reading saved pyramids do not use the camera or the UI context.
                var saved = await Task.Run(async () =>
                {
                    writing.Begin("Preparing OME-Zarr");
                    var extent = descriptor;
                    if (!grid.HasValue && captured < captureCount)
                    {
                        int slices = series.IsTimeLapse ? series.SizeZ : captured;
                        int timepoints = series.IsTimeLapse ? series.CompletedTimepoints(captured) : 1;
                        if (slices < series.SizeZ)
                            CompleteTimepoint();
                        extent = await FinalizeCaptureExtentAsync(stagingPath, extent, levels.Count,
                            slices, timepoints, incomplete > 0, cancellationToken, progress: checkpoint != null ? writing : null);
                    }

                    var planes = PlaneMetadata.FromTimepoints(planeTimepoints);
                    await WriteMetadataAsync(stagingPath, extent, levels, layout, channelNames,
                        nativePyramid?.ImageOrigin(firstPosition) ?? firstPosition, lowestPosition, calibratedX, calibratedY, calibratedZ,
                        acquisitionStartUtc, series.TimeInterval, series.RequestedExposureMilliseconds, planes,
                        plan != null ? (plan, captured) : null,
                        checksums == null ? null : new CameraPlaneChecksums(CameraPixelChecksum.Algorithm, checksums),
                        writing, cancellationToken, nominalIntervalSeconds: series.NominalTimeIntervalSeconds, masks: masks,
                        labelLayers: labelLayers, recoveryMetadata: series.RecoveryMetadata,
                        nativePyramid: nativePyramid, stackRecoveryMetadata: series.StackRecoveryMetadata);
                    await WriteEditableRoisAsync(stagingPath, editableRois, cancellationToken).ConfigureAwait(false);
                    if (editableRois?.LabelSourcePath is string labelSource)
                        await CameraZarrLabelReplay.CopyAsync(labelSource, stagingPath, levels, writing, cancellationToken,
                            preserveLevels: nativePyramid?.PreserveLabelLevels == true)
                            .ConfigureAwait(false);
                    bool removeCheckpoint = checkpoint != null;
                    bool retainPending = pendingStackReady != null && checkpoint is { PendingSlices.Count: > 0 };
                    string publication = retainPending
                        ? PrepareTimeLapsePublication(stagingPath, levels.Count, writing, cancellationToken)
                        : stagingPath;
                    checkpoint?.Dispose();
                    if (removeCheckpoint)
                        writing.Begin("Publishing OME-Zarr");
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!captureInPlace)
                    {
                        ownedMosaicRecovery?.ReleaseForPublish();
                        Directory.Move(publication, path);
                        ownedMosaicRecovery?.RemovePublishedCheckpoint();
                    }
                    if (retainPending)
                    {
                        checkpoint!.RetainPendingStack(pendingStackReady);
                    }
                    else if (removeCheckpoint)
                    {
                        // Keep the journal in the staging tree until the dataset has been published.
                        try
                        {
                            File.Delete(Path.Combine(path, checkpoint!.JournalName));
                            File.Delete(Path.Combine(path, CameraSeriesCheckpoint.PendingFileName));
                            for (int level = 0; level < levels.Count; level++)
                            {
                                string archive = Path.Combine(path, level.ToString(CultureInfo.InvariantCulture), PendingTimepointDirectory);
                                if (Directory.Exists(archive))
                                    Directory.Delete(archive, recursive: true);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            System.Diagnostics.Trace.WriteLine($"Could not remove the published acquisition checkpoint: {ex.Message}");
                        }
                    }
                    return extent;
                }, cancellationToken).ConfigureAwait(false);
                return new CameraCaptureInfo(saved, layout, channelNames, firstPosition, captured, plan, acquisitionStartUtc);
            }
            catch (Exception ex) when (checkpoint is { CanRecover: true })
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw checkpoint.RetainAfterSaveFailure(ex);
            }
            catch (Exception ex) when (ownedMosaicRecovery is { Completed: > 0 } && !cancellationToken.IsCancellationRequested)
            {
                retainMosaic = true;
                throw ownedMosaicRecovery.SaveFailure(ex);
            }
            finally
            {
                try { checkpoint?.Dispose(); }
                finally
                {
                    ownedMosaicRecovery?.Dispose();
                    if (!captureInPlace && !retainMosaic && checkpoint?.RetainStaging != true && Directory.Exists(stagingPath))
                        Directory.Delete(stagingPath, recursive: true);
                }
            }
        }

        internal static decimal MeasureRecoveryCopyBytes(CameraSeriesRecovery source, CancellationToken cancellationToken)
        {
            decimal bytes = 0;
            foreach (var (path, _) in EnumerateRecoveryPaths(source, cancellationToken))
            {
                if (path is DirectoryInfo chunks)
                    bytes += EnumerateArrayEntries(chunks, cancellationToken).OfType<FileInfo>().Sum(file => (decimal)file.Length);
                else
                    bytes += ((FileInfo)path).Length;
            }
            return bytes;
        }

        private static IEnumerable<(FileSystemInfo Source, string Relative)> EnumerateRecoveryPaths(CameraSeriesRecovery source, CancellationToken cancellationToken)
        {
            for (int level = 0; level <= source.Header.ReducedLevels; level++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string levelName = level.ToString(CultureInfo.InvariantCulture);
                string from = Path.Combine(source.StagingPath, levelName);
                CheckRecoveryPath(from);
                var metadata = new FileInfo(Path.Combine(from, "zarr.json"));
                CheckRecoveryPath(metadata.FullName);
                yield return (metadata, Path.Combine(levelName, "zarr.json"));
                if (source.IsStack)
                {
                    foreach (var (slice, relative) in EnumerateStackSlices(source, from, metadata.FullName, cancellationToken))
                        yield return (slice, Path.Combine(levelName, relative));
                }
                else
                {
                    string chunks = GetTimeLapseChunkDirectory(source.StagingPath, levelName);
                    if (!Directory.Exists(Path.Combine(from, "c")))
                    {
                        CheckRecoveryPath(Path.Combine(source.StagingPath, TimeLapsePublicationDirectory));
                        CheckRecoveryPath(Path.GetDirectoryName(chunks)!);
                    }
                    CheckRecoveryPath(chunks);
                    for (int t = 0; t < source.SizeT; t++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string time = t.ToString(CultureInfo.InvariantCulture);
                        yield return (new DirectoryInfo(Path.Combine(chunks, time)), Path.Combine(levelName, "c", time));
                    }
                }
            }
        }

        internal const string UncompactedStackChunks = "camera-original-chunks";
        internal const string PendingTimepointDirectory = "camera-pending-timepoint";
        private const string TimeLapsePublicationDirectory = "camera-completed-timepoints";

        internal static string GetTimeLapseChunkDirectory(string stage, string levelName)
        {
            string original = Path.Combine(stage, levelName, "c");
            return Directory.Exists(original) ? original : Path.Combine(stage, TimeLapsePublicationDirectory, levelName, "c");
        }

        private static string PrepareTimeLapsePublication(string stage, int levels, CameraWriteProgress writing, CancellationToken token)
        {
            // Only the completed array chunks enter the published dataset. The original level metadata
            // stays in staging so both captures can be recovered while these directories are being moved.
            string publication = Path.Combine(stage, TimeLapsePublicationDirectory);
            writing.Begin("Staging completed Zarr time points", levels);
            Directory.CreateDirectory(publication);
            File.Move(Path.Combine(stage, "zarr.json"), Path.Combine(publication, "zarr.json"));
            for (int level = 0; level < levels; level++)
            {
                token.ThrowIfCancellationRequested();
                string levelName = level.ToString(CultureInfo.InvariantCulture);
                string from = Path.Combine(stage, levelName);
                string to = Path.Combine(publication, levelName);
                Directory.CreateDirectory(to);
                File.Copy(Path.Combine(from, "zarr.json"), Path.Combine(to, "zarr.json"));
                string chunks = Path.Combine(from, "c");
                if (Directory.Exists(chunks))
                    Directory.Move(chunks, Path.Combine(to, "c"));
                writing.Advance(1);
            }
            return publication;
        }

        private static IEnumerable<(DirectoryInfo Source, string Relative)> EnumerateStackSlices(CameraSeriesRecovery source, string level,
            string metadata, CancellationToken token)
        {
            string current = Path.Combine(level, "c");
            string original = Path.Combine(level, UncompactedStackChunks);
            int offset = source.Header.Series.SizeZ - source.SizeZ;
            bool moving = !source.SourceTimepoint.HasValue && Directory.Exists(original);
            if (moving)
                CheckRecoveryPath(original);
            if (offset > 0 && !moving && !source.SourceTimepoint.HasValue)
            {
                using var input = File.OpenRead(metadata);
                var shape = JsonNode.Parse(input)?["shape"] as JsonArray;
                if (shape?.Count != 5 || shape[2] is not JsonValue value || !value.TryGetValue<int>(out int storedSlices)
                    || (storedSlices != source.SizeZ && storedSlices != source.Header.Series.SizeZ))
                    throw new InvalidDataException("The staged Zarr stack has an invalid Z dimension.");
                if (storedSlices == source.SizeZ)
                    offset = 0;
            }
            if (Directory.Exists(current))
                CheckRecoveryPath(current);

            string currentTime = Path.Combine(current, "0");
            string originalTime = Path.Combine(original, "0");
            if (source.SourceTimepoint is int timepoint)
            {
                string archive = Path.Combine(level, PendingTimepointDirectory);
                currentTime = Directory.Exists(archive) ? archive : Path.Combine(current, (timepoint - 1).ToString(CultureInfo.InvariantCulture));
            }
            if (Directory.Exists(currentTime))
                CheckRecoveryPath(currentTime);
            else if (!moving)
                throw new InvalidDataException("The interrupted Z-stack has no staged chunks.");
            if (moving && Directory.Exists(originalTime))
                CheckRecoveryPath(originalTime);

            int channels = checked(source.Header.Channels.Length * source.Header.Layout.OutputSamples);
            for (int c = 0; c < channels; c++)
            {
                string channel = c.ToString(CultureInfo.InvariantCulture);
                string currentChannel = Path.Combine(currentTime, channel);
                string originalChannel = Path.Combine(originalTime, channel);
                if (Directory.Exists(currentChannel))
                    CheckRecoveryPath(currentChannel);
                if (moving && Directory.Exists(originalChannel))
                    CheckRecoveryPath(originalChannel);

                for (int z = 0; z < source.SizeZ; z++)
                {
                    token.ThrowIfCancellationRequested();
                    string compact = z.ToString(CultureInfo.InvariantCulture);
                    string saved = (offset + z).ToString(CultureInfo.InvariantCulture);
                    string path = Path.Combine(currentChannel, saved);
                    if (moving)
                    {
                        string unshifted = Path.Combine(originalChannel, saved);
                        path = Directory.Exists(unshifted) ? unshifted : Path.Combine(currentChannel, compact);
                    }
                    var directory = new DirectoryInfo(path);
                    if (directory.Exists)
                        yield return (directory, Path.Combine("c", "0", channel, compact));
                }
            }
        }

        private static void CheckRecoveryPath(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The staged Zarr contains a linked path.");
        }

        internal static async Task RecoverSeriesAsync(CameraSeriesRecovery source, string destination, CameraWriteProgress writing,
            decimal copyBytes, CancellationToken cancellationToken)
        {
            var header = source.Header;
            int slices = source.SizeZ, timepoints = source.SizeT;
            var (planned, levels) = PlanSeriesRecovery(source, destination, header.Series.SizeZ, header.Series.SizeT);

            writing.Begin("Copying completed Zarr chunks", copyBytes <= long.MaxValue ? (long)copyBytes : null, bytes: true);
            foreach (var (path, relative) in EnumerateRecoveryPaths(source, cancellationToken))
            {
                string to = Path.Combine(destination, relative);
                if (path is DirectoryInfo)
                    await CopyArrayAsync(path.FullName, to, writing, cancellationToken).ConfigureAwait(false);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    writing.Advance(await CopyFileAsync(path.FullName, to, cancellationToken).ConfigureAwait(false));
                }
            }
            writing.FinishCopy();
            var extent = await FinalizeCaptureExtentAsync(destination, planned, levels.Count, slices, timepoints,
                removePartialTimepoint: false, cancellationToken, recovering: true,
                precedingTimepoints: source.SourceTimepoint - 1).ConfigureAwait(false);
            await WriteRecoveredSeriesMetadataAsync(destination, source, extent, levels, writing, cancellationToken).ConfigureAwait(false);
        }

        internal static async Task<CameraExportStorage> EstimateSeriesRecoveryStorageAsync(CameraSeriesRecovery source, string destination,
            CancellationToken token)
        {
            var header = source.Header;
            int slices = source.SizeZ, timepoints = source.SizeT;
            var (planned, levels) = PlanSeriesRecovery(source, destination, header.Series.SizeZ, header.Series.SizeT);
            var (extent, _) = PlanSeriesRecovery(source, destination, slices, timepoints);
            decimal bytes = MeasureRecoveryCopyBytes(source, token);
            decimal peak = bytes;
            for (int level = 0; level < levels.Count; level++)
            {
                string path = Path.Combine(source.StagingPath, level.ToString(CultureInfo.InvariantCulture), "zarr.json");
                var resized = await ReadCaptureExtentMetadataAsync(path, planned, slices, timepoints, recovering: true,
                    requireDefaultEncoding: true, token, precedingTimepoints: source.SourceTimepoint - 1).ConfigureAwait(false);
                long resizedBytes = await CameraStorageEstimate.MeasureJsonBytesAsync(resized, null, token).ConfigureAwait(false);
                // The old and resized metadata files coexist until the replacement is published.
                peak = Math.Max(peak, bytes + resizedBytes);
                bytes += resizedBytes - new FileInfo(path).Length;
            }
            var pyramid = levels.Count == 1 ? null : CameraStorageEstimate.MeasurePyramidLayout(
                levels.Skip(1).Select(level => (level.SizeX, level.SizeY)), timepoints, checked(slices * header.Channels.Length));
            bytes += await WriteRecoveredSeriesMetadataAsync(null, source, extent, levels, new(null), token, pyramid).ConfigureAwait(false);
            return new(bytes, Math.Max(peak, bytes));
        }

        private static (BioImageDescriptor Descriptor, List<ResolutionLevelDescriptor> Levels) PlanSeriesRecovery(
            CameraSeriesRecovery source, string destination, int slices, int timepoints)
        {
            var header = source.Header;
            var descriptor = new BioImageDescriptor(header.Width, header.Height,
                new ZarrNET.Core.ZCT(slices, checked(header.Channels.Length * header.Layout.OutputSamples), timepoints))
            {
                Name = Path.GetFileNameWithoutExtension(destination),
                DataType = header.Layout.SampleBytes == 1 ? "uint8" : "uint16",
                PhysicalSizeX = IsCalibrated(header.PixelSizeX ?? double.NaN) ? header.PixelSizeX!.Value : 1,
                PhysicalSizeY = IsCalibrated(header.PixelSizeY ?? double.NaN) ? header.PixelSizeY!.Value : 1,
                PhysicalSizeZ = IsCalibrated(header.PixelSizeZ ?? double.NaN) ? header.PixelSizeZ!.Value : 1,
                ChunkX = ChunkSize,
                ChunkY = ChunkSize
            };
            var levels = GetLevels(header.Width, header.Height, header.ReducedLevels > 0, fullDepth: true)
                .Take(header.ReducedLevels + 1).ToList();
            if (levels.Count != header.ReducedLevels + 1)
                throw new InvalidDataException("The Zarr checkpoint does not match the capture pyramid layout.");
            return (descriptor, levels);
        }

        private static Task<long> WriteRecoveredSeriesMetadataAsync(string? destination, CameraSeriesRecovery source, BioImageDescriptor extent,
            List<ResolutionLevelDescriptor> levels, CameraWriteProgress writing, CancellationToken token,
            CameraPyramidChecksums? plannedChecksums = null)
        {
            var header = source.Header;
            bool calibratedX = IsCalibrated(header.PixelSizeX ?? double.NaN), calibratedY = IsCalibrated(header.PixelSizeY ?? double.NaN),
                calibratedZ = IsCalibrated(header.PixelSizeZ ?? double.NaN);
            var origin = source.Origin;
            var measurements = source.ReadPlaneTimepoints();
            var lowest = new Point3D(origin.X, origin.Y, measurements[0][0][0].Focus ?? double.NaN);
            var names = header.Channels.Select((name, c) => name ?? $"Channel {c + 1}").ToArray();
            var planes = PlaneMetadata.FromTimepoints(measurements);
            return WriteMetadataAsync(destination, extent, levels, header.Layout, names, origin, lowest, calibratedX, calibratedY,
                calibratedZ, header.Started, source.IsStack ? TimeSpan.Zero : header.Series.TimeInterval,
                header.Series.RequestedExposureMilliseconds, planes,
                null, source.Checksums, writing, token, recoveryMetadata: source.Metadata, plannedChecksums: plannedChecksums,
                stackRecoveryMetadata: source.StackMetadata);
        }

        internal static string GetChannelName(BioImage frame, int channel) =>
            channel < frame.Channels.Count && !string.IsNullOrWhiteSpace(frame.Channels[channel].Name)
                ? frame.Channels[channel].Name : $"Channel {channel + 1}";

        private static StreamWriter OpenMosaicFieldLog(string stagingPath)
        {
            string path = Path.Combine(stagingPath, MosaicFieldsPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new StreamWriter(path);
        }

        private static CameraMosaicField DescribeMosaicField(BioImage frame, Point3D position,
            int row, int column, Rectangle field, BioImageDescriptor mosaic, CameraPixelLayout layout, CancellationToken cancellationToken)
        {
            var exposureSeconds = new double?[frame.SizeC];
            for (int channel = 0; channel < exposureSeconds.Length; channel++)
            {
                var plane = frame.Buffers[frame.GetFrameIndex(0, channel, 0)].Plane;
                if (plane is { Exposure: > 0 } && double.IsFinite(plane.Exposure))
                    exposureSeconds[channel] = plane.Exposure;
            }
            int width = Math.Max(0, Math.Min(field.Right, mosaic.SizeX) - field.X);
            int height = Math.Max(0, Math.Min(field.Bottom, mosaic.SizeY) - field.Y);
            var captured = frame.Buffers[frame.GetFrameIndex(0, 0, 0)].Plane as CameraPlane;
            return new CameraMosaicField(row, column, field.X, field.Y, width, height,
                Finite(position.X), Finite(position.Y), Finite(position.Z), exposureSeconds,
                CameraMosaicChecksum.Compute(frame, width, height, layout, cancellationToken),
                captured?.AcquisitionStartUtc, captured?.RequestedExposureMilliseconds);
        }

        private static double? Finite(double value) => double.IsFinite(value) ? value : null;

        internal static IEnumerable<CameraMosaicField> ReadMosaicFields(string path, CancellationToken cancellationToken)
        {
            foreach (string line in File.ReadLines(Path.Combine(path, MosaicFieldsPath)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return JsonSerializer.Deserialize<CameraMosaicField>(line, MetadataOptions);
            }
        }

        private static async Task<BioImageDescriptor> FinalizeCaptureExtentAsync(string path, BioImageDescriptor planned,
            int levels, int slices, int timepoints, bool removePartialTimepoint, CancellationToken cancellationToken, bool recovering = false,
            CameraWriteProgress? progress = null, int? precedingTimepoints = null)
        {
            int firstCapturedSlice = planned.SizeZ - slices;
            bool compact = firstCapturedSlice > 0 && !recovering;
            if (!compact)
                progress?.Begin("Updating Zarr array dimensions", levels);
            for (int level = 0; level < levels; level++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string levelPath = Path.Combine(path, level.ToString(CultureInfo.InvariantCulture));
                string metadataPath = Path.Combine(levelPath, "zarr.json");
                var metadata = await ReadCaptureExtentMetadataAsync(metadataPath, planned, slices, timepoints, recovering,
                    removePartialTimepoint || firstCapturedSlice > 0 || recovering, cancellationToken, precedingTimepoints).ConfigureAwait(false);
                if (removePartialTimepoint)
                {
                    string partial = Path.Combine(levelPath, "c", timepoints.ToString(CultureInfo.InvariantCulture));
                    if (Directory.Exists(partial))
                        Directory.Move(partial, Path.Combine(levelPath, PendingTimepointDirectory));
                }
                if (compact)
                {
                    progress?.Begin($"Compacting Zarr stack chunks at level {level + 1:N0} of {levels:N0}", (long)planned.SizeC * slices);
                    MoveCapturedSlices(levelPath, planned.SizeC, firstCapturedSlice, slices, progress, cancellationToken);
                }
                // Recovery can use either complete shape while finalization updates the arrays one at a time.
                string pending = metadataPath + ".tmp";
                await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await JsonSerializer.SerializeAsync(output, metadata, cancellationToken: cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(pending, metadataPath, overwrite: true);
                if (compact)
                {
                    string original = Path.Combine(levelPath, UncompactedStackChunks);
                    if (Directory.Exists(original))
                        Directory.Delete(original, recursive: true);
                }
                else
                {
                    progress?.Advance(1);
                }
            }

            return new BioImageDescriptor(planned.SizeX, planned.SizeY, new ZarrNET.Core.ZCT(slices, planned.SizeC, timepoints))
            {
                Name = planned.Name,
                DataType = planned.DataType,
                Compression = planned.Compression,
                PhysicalSizeX = planned.PhysicalSizeX,
                PhysicalSizeY = planned.PhysicalSizeY,
                PhysicalSizeZ = planned.PhysicalSizeZ,
                ChunkT = planned.ChunkT,
                ChunkC = planned.ChunkC,
                ChunkZ = planned.ChunkZ,
                ChunkX = planned.ChunkX,
                ChunkY = planned.ChunkY
            };
        }

        private static async Task<JsonObject> ReadCaptureExtentMetadataAsync(string path, BioImageDescriptor planned,
            int slices, int timepoints, bool recovering, bool requireDefaultEncoding, CancellationToken token,
            int? precedingTimepoints = null)
        {
            await using var input = File.OpenRead(path);
            var metadata = (await JsonNode.ParseAsync(input, cancellationToken: token).ConfigureAwait(false))!.AsObject();
            var shape = metadata["shape"]?.AsArray();
            var chunkShape = metadata["chunk_grid"]?["configuration"]?["chunk_shape"]?.AsArray();
            long? storedTimepoints = shape?[0]?.GetValue<long>();
            if (shape?.Count != 5 || (storedTimepoints != planned.SizeT && (!recovering ||
                (storedTimepoints != timepoints && !(precedingTimepoints > 0 && storedTimepoints == precedingTimepoints))))
                || (shape[2]?.GetValue<long>() != planned.SizeZ && (!recovering || shape[2]?.GetValue<long>() != slices))
                || chunkShape?.Count != 5 || chunkShape[0]?.GetValue<int>() != 1
                || chunkShape[2]?.GetValue<int>() != 1
                || metadata["dimension_names"]?[0]?.GetValue<string>() != "t"
                || metadata["dimension_names"]?[2]?.GetValue<string>() != "z")
                throw new InvalidDataException("Could not finalize the captured Zarr volume.");
            if (requireDefaultEncoding)
            {
                var encoding = metadata["chunk_key_encoding"];
                if (encoding?["name"]?.GetValue<string>() != "default"
                    || encoding["configuration"]?["separator"]?.GetValue<string>() != "/")
                    throw new InvalidDataException("Could not locate the staged Zarr chunks.");
            }
            shape[0] = timepoints;
            shape[2] = slices;
            return metadata;
        }

        private static void MoveCapturedSlices(string levelPath, int channels, int firstCapturedSlice, int slices,
            CameraWriteProgress? progress, CancellationToken cancellationToken)
        {
            string chunks = Path.Combine(levelPath, "c");
            if (!Directory.Exists(chunks))
                return;
            string original = Path.Combine(levelPath, UncompactedStackChunks);
            // Separate the two sets of keys before moving slices. During recovery an unfinished slice
            // can still be found at its old key, and a moved slice is already at its final key.
            Directory.Move(chunks, original);
            for (int c = 0; c < channels; c++)
            {
                string channel = c.ToString(CultureInfo.InvariantCulture);
                string from = Path.Combine(original, "0", channel);
                string to = Path.Combine(chunks, "0", channel);
                Directory.CreateDirectory(to);
                for (int z = 0; z < slices; z++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string source = Path.Combine(from, (firstCapturedSlice + z).ToString(CultureInfo.InvariantCulture));
                    if (Directory.Exists(source))
                        Directory.Move(source, Path.Combine(to, z.ToString(CultureInfo.InvariantCulture)));
                    progress?.Advance(1);
                }
            }
        }

        private static async Task WriteFrameAsync(OmeZarrWriter writer, BioImage frame, PixelFormat format,
            CameraPixelLayout layout, List<ResolutionLevelDescriptor> levels, Rectangle field, int z, int t,
            CancellationToken cancellationToken, bool baseOnly = false,
            CameraMosaicRecovery.Recorder? mosaicRecovery = null, string? stagingPath = null)
        {
            int pixelBytes = layout.SampleBytes * layout.SourceSamples;
            long expectedBytes = (long)field.Width * field.Height * pixelBytes;
            var tile = new byte[ChunkSize * ChunkSize * layout.SampleBytes];
            for (int c = 0; c < frame.SizeC; c++)
            {
                var plane = frame.Buffers[frame.GetFrameIndex(0, c, 0)];
                if (plane.Width != field.Width || plane.Height != field.Height || plane.PixelFormat != format
                    || plane.Bytes.LongLength != expectedBytes)
                    throw new InvalidDataException("The camera changed its frame layout during acquisition.");

                for (int sample = 0; sample < layout.OutputSamples; sample++)
                {
                    int targetChannel = c * layout.OutputSamples + sample;
                    // AForge stores packed camera pixels in BGR(A) order.
                    int sampleOffset = (layout.SourceSamples == 1 ? 0 : 2 - sample) * layout.SampleBytes;
                    for (int level = 0; level < (baseOnly ? 1 : levels.Count); level++)
                    {
                        int factor = (int)levels[level].Downsample;
                        // Sample one global pyramid grid so odd field dimensions do not shift subsequent tiles.
                        int left = DivideRoundUp(field.X, factor);
                        int right = DivideRoundUp(Math.Min(field.Right, levels[0].SizeX), factor);
                        int top = DivideRoundUp(field.Y, factor);
                        int bottom = DivideRoundUp(Math.Min(field.Bottom, levels[0].SizeY), factor);
                        for (int y = top; y < bottom;)
                        {
                            int height = Math.Min(ChunkSize - y % ChunkSize, bottom - y);
                            for (int x = left; x < right;)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                int width = Math.Min(ChunkSize - x % ChunkSize, right - x);
                                int sourceX = x * factor - field.X;
                                int sourceY = y * factor - field.Y;
                                CopyTile(plane.Bytes, tile, field.Width, sourceX, sourceY, width, height, factor,
                                    layout.SampleBytes, pixelBytes, sampleOffset);
                                int length = width * height * layout.SampleBytes;
                                // Only partial base chunks can contain pixels from an earlier field.
                                string? backup = null;
                                if (mosaicRecovery != null && level == 0 &&
                                    (x % ChunkSize != 0 || y % ChunkSize != 0 ||
                                        width != Math.Min(ChunkSize, levels[0].SizeX - x) ||
                                        height != Math.Min(ChunkSize, levels[0].SizeY - y)))
                                    backup = mosaicRecovery.BackUpChunk(stagingPath!, targetChannel, y / ChunkSize, x / ChunkSize);
                                await writer.WriteRegionAsync(t, targetChannel, z, y, x, height, width,
                                    tile.AsMemory(0, length), level, cancellationToken).ConfigureAwait(false);
                                if (backup != null)
                                    File.Delete(backup);
                                x += width;
                            }
                            y += height;
                        }
                    }
                }
            }
        }

        internal static int DivideRoundUp(int value, int divisor) =>
            value / divisor + (value % divisor == 0 ? 0 : 1);

        private static void CopyTile(byte[] source, byte[] tile, int baseWidth, int x, int y, int width, int height,
            int factor, int sampleBytes, int pixelBytes, int sampleOffset)
        {
            int rowBytes = width * sampleBytes;
            for (int row = 0; row < height; row++)
            {
                int sourceOffset = ((y + row * factor) * baseWidth + x) * pixelBytes + sampleOffset;
                int targetOffset = row * rowBytes;
                if (factor == 1 && sampleBytes == pixelBytes)
                {
                    source.AsSpan(sourceOffset, rowBytes).CopyTo(tile.AsSpan(targetOffset, rowBytes));
                    continue;
                }
                for (int column = 0; column < width; column++)
                {
                    tile[targetOffset] = source[sourceOffset];
                    if (sampleBytes == 2)
                        tile[targetOffset + 1] = source[sourceOffset + 1];
                    sourceOffset += factor * pixelBytes;
                    targetOffset += sampleBytes;
                }
            }
        }

        private static bool IsCalibrated(double value) => double.IsFinite(value) && value > 0;

        private static async Task<long> WriteMetadataAsync(string? path, BioImageDescriptor descriptor,
            List<ResolutionLevelDescriptor> levels, CameraPixelLayout layout, string[] channelNames,
            Point3D firstPosition, Point3D lowestPosition, bool calibratedX, bool calibratedY, bool calibratedZ,
            DateTimeOffset? acquisitionStartUtc, TimeSpan timeInterval, double? requestedExposureMilliseconds, PlaneMetadata planes,
            (CameraMosaicPlan Plan, int Captured)? mosaic, CameraPlaneChecksums? checksums,
            CameraWriteProgress writing, CancellationToken cancellationToken, CameraFieldSource? sourceField = null,
            OmeZarrWriter? pyramidWriter = null, double? nominalIntervalSeconds = null, IReadOnlyList<CameraTiffMask>? masks = null,
            IReadOnlyList<CameraZarrLabelLayer>? labelLayers = null, CameraReviewLabels? reviewLabels = null,
            CameraTimeLapseRecoveryMetadata? recoveryMetadata = null, NativePyramidCopy? nativePyramid = null,
            CameraPyramidChecksums? plannedChecksums = null, CameraStackRecoveryMetadata? stackRecoveryMetadata = null)
        {
            var translation = ExportTranslation(firstPosition, lowestPosition, calibratedX, calibratedY, calibratedZ);
            double? requestedIntervalSeconds = timeInterval > TimeSpan.Zero ? timeInterval.TotalSeconds : null;
            double? intervalSeconds = nominalIntervalSeconds ?? requestedIntervalSeconds;
            bool hasTimeInterval = intervalSeconds is > 0 and < double.PositiveInfinity;
            double timeScale = hasTimeInterval ? intervalSeconds!.Value : 1;
            var datasets = ExportDatasets(levels, descriptor, nativePyramid, translation, timeScale, hasTimeInterval, calibratedX, calibratedY);
            var axes = ExportAxes(hasTimeInterval, calibratedX, calibratedY, calibratedZ);
            string[] rgbNames = ["Red", "Green", "Blue"];
            string[] rgbColors = ["FF0000", "00FF00", "0000FF"];
            int maximum = layout.SampleBytes == 1 ? byte.MaxValue : ushort.MaxValue;
            var channels = Enumerable.Range(0, descriptor.SizeC).Select(c =>
            {
                int sample = c % layout.OutputSamples;
                string name = channelNames[c / layout.OutputSamples];
                return new
                {
                    label = layout.OutputSamples == 1 ? name : channelNames.Length == 1 ? rgbNames[sample] : $"{name} {rgbNames[sample]}",
                    color = layout.OutputSamples == 1 ? "FFFFFF" : rgbColors[sample],
                    active = true,
                    window = new { min = 0, max = maximum, start = 0, end = maximum }
                };
            });
            // The writer creates the arrays. Publish root metadata for readers that implement NGFF 0.5.
            object Root(CameraPyramidChecksums? pyramid) => new
            {
                zarr_format = 3,
                node_type = "group",
                attributes = new
                {
                    ome = new
                    {
                        version = "0.5",
                        multiscales = new[] { new { name = descriptor.Name, axes, datasets, type = levels.Count > 1 && nativePyramid == null ? "nearest" : null } },
                        omero = new { channels, rdefs = new { defaultT = 0, defaultZ = descriptor.SizeZ - 1,
                            model = descriptor.SizeC == 1 ? "greyscale" : "color" } }
                    },
                    bioimager = new
                    {
                        acquisitionStartUtc,
                        fieldProvenance = sourceField?.Describe(),
                        sourceField,
                        requestedExposureMilliseconds,
                        requestedIntervalSeconds,
                        timeLapseRecovery = recoveryMetadata,
                        zStackRecovery = stackRecoveryMetadata,
                        cameraChannelNames = channelNames,
                        samplesPerChannel = layout.OutputSamples,
                        planeElapsedSeconds = planes.Elapsed,
                        planeElapsedSecondsByChannel = planes.ElapsedByChannel,
                        planeExposureSeconds = planes.Exposure,
                        planeExposureSecondsByChannel = planes.ExposureByChannel,
                        planeFocusMicrometers = planes.Focus,
                        planeFocusMicrometersByChannel = planes.FocusByChannel,
                        planeStageXMicrometers = planes.StageX,
                        planeStageXMicrometersByChannel = planes.StageXByChannel,
                        planeStageYMicrometers = planes.StageY,
                        planeStageYMicrometersByChannel = planes.StageYByChannel,
                        planeChecksums = checksums,
                        pyramidChecksums = pyramid,
                        mosaicFields = mosaic is { } fields
                            ? new { path = MosaicFieldsPath, count = fields.Captured, plannedCount = fields.Plan.Grid.TileCount } : null,
                        mosaicPlan = mosaic?.Plan
                    }
                }
            };
            if (path == null)
                return await CameraStorageEstimate.MeasureJsonBytesAsync(Root(plannedChecksums), MetadataOptions, cancellationToken).ConfigureAwait(false);

            CameraPyramidChecksums? pyramid = null;
            if (levels.Count > 1)
            {
                // Open the staged pyramid with its final axes and captured T extent before publishing it.
                await WriteRootAsync(null).ConfigureAwait(false);
                if (pyramidWriter != null)
                    await RebuildZarrLevelsAsync(path, pyramidWriter, descriptor, levels, writing, cancellationToken, "Building Zarr pyramid tiles")
                        .ConfigureAwait(false);
                long reducedPixels = levels.Skip(1).Sum(level => (long)level.SizeX * level.SizeY);
                writing.Begin("Recording pyramid checksums",
                    checked(reducedPixels * descriptor.SizeZ * descriptor.SizeT * channelNames.Length));
                pyramid = await CameraZarrPreview.CapturePyramidAsync(path, levels.Count - 1, descriptor.SizeZ,
                    descriptor.SizeT, channelNames.Length, layout.OutputSamples, cancellationToken, writing.Advance).ConfigureAwait(false);
            }
            writing.Begin("Saving OME-Zarr");
            cancellationToken.ThrowIfCancellationRequested();
            await WriteRootAsync(pyramid).ConfigureAwait(false);
            if (masks is { Count: > 0 } || labelLayers is { Count: > 0 })
            {
                // TIFF masks have their own sampling grid and are rasterized onto regular label levels.
                var labelLevels = nativePyramid == null ? levels : GetLevels(descriptor.SizeX, descriptor.SizeY, pyramidal: true).ToList();
                await CameraZarrLabels.WriteAsync(path, masks ?? [], labelLayers ?? [], descriptor, firstPosition, layout.OutputSamples,
                    labelLevels, axes, ExportDatasets(labelLevels, descriptor, null, translation, timeScale, hasTimeInterval, calibratedX, calibratedY),
                    writing, cancellationToken, reviewLabels).ConfigureAwait(false);
            }
            return 0;

            async Task WriteRootAsync(CameraPyramidChecksums? pyramid)
            {
                await using var stream = File.Create(Path.Combine(path, "zarr.json"));
                await JsonSerializer.SerializeAsync(stream, Root(pyramid), MetadataOptions, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
