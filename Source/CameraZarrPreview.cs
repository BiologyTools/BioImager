using System.Runtime.CompilerServices;
using System.Text.Json;
using ZarrNET.Core;
using ZarrNET.Core.Nodes;
using ZarrNET.Core.OmeZarr.Metadata;

namespace BioImager
{
    internal sealed class CameraZarrPreview : CameraSeriesPreview
    {
        private readonly record struct AxisTransform(double Scale, double Origin);

        private readonly int bands;
        private readonly (AxisTransform X, AxisTransform Y) baseDatasetGrid;
        private readonly Size imageSize;
        private readonly double?[][]? elapsed;
        private readonly double?[][]? exposure;
        private readonly double?[][][]? channelElapsed;
        private readonly double?[][][]? channelExposure;
        private readonly double?[][]? focus;
        private readonly double?[][]? stageX;
        private readonly double?[][]? stageY;
        private readonly double?[][][]? channelFocus;
        private readonly double?[][][]? channelStageX;
        private readonly double?[][][]? channelStageY;

        internal override int SizeZ { get; }
        internal override int SizeT { get; }
        internal override Size ImageSize => imageSize;
        internal override int ReducedLevels { get; }
        internal override int InitialZ => SizeZ - 1;
        internal override IReadOnlyList<string> Channels { get; }
        internal int SamplesPerChannel => bands;
        internal (double X, double Y) LabelOriginMicrometers { get; }
        internal string DataType { get; }
        internal bool CanConvertToV3 { get; private set; }
        internal bool CanRewriteV3 { get; private set; }
        internal string? MosaicFieldLogKey { get; private set; }
        protected override bool HasMeasuredTimes => elapsed?.Any(row => row?.Any(time => time > 0) == true) == true
            || channelElapsed?.Any(row => row?.Any(plane => plane?.Any(time => time > 0) == true) == true) == true;
        protected override double? NominalIntervalSeconds { get; }

        private CameraZarrPreview(string path, ResolutionLevelNode source, JsonElement metadata) : base(path)
        {
            if (!source.EffectiveAxes.Select(axis => axis.Name).SequenceEqual(["t", "c", "z", "y", "x"])
                || source.Shape.Length != 5 || source.Shape.Any(size => size <= 0 || size > int.MaxValue))
                throw new NotSupportedException("The camera review window requires a single OME-Zarr image with T/C/Z/Y/X axes.");
            SizeT = (int)source.Shape[0];
            int samples = (int)source.Shape[1];
            SizeZ = (int)source.Shape[2];
            imageSize = new Size((int)source.Shape[4], (int)source.Shape[3]);
            ReducedLevels = source.Multiscale.Datasets.Length - 1;
            DataType = source.DataType;
            baseDatasetGrid = (TransformOnAxis(source.Dataset.CoordinateTransformations, 4), TransformOnAxis(source.Dataset.CoordinateTransformations, 3));
            PixelSizeMicrometers = (SpatialScale(4), SpatialScale(3));
            LabelOriginMicrometers = (SpatialOrigin(4), SpatialOrigin(3));
            ZSpacingMicrometers = SpatialScale(2);
            var description = Property(metadata, "fieldProvenance");
            Description = description.ValueKind == JsonValueKind.String ? description.GetString() : null;
            var start = Property(metadata, "acquisitionStartUtc");
            if (start.ValueKind == JsonValueKind.String)
                AcquisitionStartUtc = CameraPlane.ReadAcquisitionStart(start.GetString());

            double SpatialScale(int axis)
            {
                double dataset = ScaleOnAxis(source.Dataset.CoordinateTransformations, axis);
                double group = ScaleOnAxis(source.Multiscale.CoordinateTransformations, axis);
                return ToMicrometers(dataset * group, source.EffectiveAxes[axis].Unit);
            }

            double SpatialOrigin(int axis)
            {
                var dataset = TransformOnAxis(source.Dataset.CoordinateTransformations, axis);
                var group = TransformOnAxis(source.Multiscale.CoordinateTransformations, axis);
                return (dataset.Origin * group.Scale + group.Origin) * MicrometersPerUnit(source.EffectiveAxes[axis].Unit);
            }

            var display = source.Multiscale.Omero?.Channels ?? [];
            var names = Property(metadata, "cameraChannelNames");
            var sampleCount = Property(metadata, "samplesPerChannel");
            // Older BioImager files identify packed color through the channel colors.
            bands = sampleCount.ValueKind == JsonValueKind.Number ? sampleCount.GetInt32()
                : samples % 3 == 0 && display.Length == samples && Enumerable.Range(0, samples / 3).All(i =>
                    display[i * 3].Color == "FF0000" && display[i * 3 + 1].Color == "00FF00" && display[i * 3 + 2].Color == "0000FF")
                    ? 3 : 1;
            if (bands is not (1 or 3) || samples % bands != 0)
                throw new InvalidDataException("The Zarr image has an unsupported camera channel layout.");
            var logicalNames = names.ValueKind == JsonValueKind.Array ? names.Deserialize<string[]>() : null;
            Channels = Enumerable.Range(0, samples / bands).Select(c =>
                c < logicalNames?.Length && !string.IsNullOrWhiteSpace(logicalNames[c]) ? logicalNames[c]
                : bands == 1 && c < display.Length && !string.IsNullOrWhiteSpace(display[c].Label) ? display[c].Label!
                : bands == 3 && samples == 3 ? "RGB" : $"Channel {c + 1}").ToArray();

            elapsed = ReadTable("planeElapsedSeconds");
            exposure = ReadTable("planeExposureSeconds");
            channelElapsed = ReadChannelTable("planeElapsedSecondsByChannel");
            channelExposure = ReadChannelTable("planeExposureSecondsByChannel");
            focus = ReadTable("planeFocusMicrometers");
            stageX = ReadTable("planeStageXMicrometers");
            stageY = ReadTable("planeStageYMicrometers");
            channelFocus = ReadChannelTable("planeFocusMicrometersByChannel");
            channelStageX = ReadChannelTable("planeStageXMicrometersByChannel");
            channelStageY = ReadChannelTable("planeStageYMicrometersByChannel");
            RequestedExposureMilliseconds = ReadPositiveNumber("requestedExposureMilliseconds");
            RequestedIntervalSeconds = ReadPositiveNumber("requestedIntervalSeconds");
            var recovery = Property(metadata, "timeLapseRecovery");
            RecoveryMetadata = CameraTimeLapseRecoveryMetadata.FromCounts(ReadCount(recovery, CameraTimeLapseRecoveryMetadata.PlannedKey),
                ReadCount(recovery, CameraTimeLapseRecoveryMetadata.RecoveredKey), SizeT);
            var stack = Property(metadata, "zStackRecovery");
            StackRecoveryMetadata = CameraStackRecoveryMetadata.FromCounts(ReadCount(stack, CameraStackRecoveryMetadata.PlannedKey),
                ReadCount(stack, CameraStackRecoveryMetadata.RecoveredKey), SizeZ, SizeT, ReadCount(stack, CameraStackRecoveryMetadata.TimepointKey));

            static int? ReadCount(JsonElement counts, string key)
            {
                var value = Property(counts, key);
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) ? count : null;
            }

            double? ReadPositiveNumber(string key)
            {
                var value = Property(metadata, key);
                return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)
                    && number is > 0 and < double.PositiveInfinity ? number : null;
            }

            double?[][]? ReadTable(string key)
            {
                var table = Property(metadata, key);
                return table.ValueKind == JsonValueKind.Array ? table.Deserialize<double?[][]>() : null;
            }

            double?[][][]? ReadChannelTable(string key)
            {
                var table = Property(metadata, key);
                return table.ValueKind == JsonValueKind.Array ? table.Deserialize<double?[][][]>() : null;
            }

            double secondsPerUnit = SecondsPerUnit(source.EffectiveAxes[0].Unit);
            double datasetScale = TimeScale(source.Dataset.CoordinateTransformations);
            double groupScale = TimeScale(source.Multiscale.CoordinateTransformations);
            double nominal = datasetScale * groupScale * secondsPerUnit;
            NominalIntervalSeconds = double.IsFinite(nominal) && nominal > 0 ? nominal : RequestedIntervalSeconds;
        }

        internal static async Task<CameraZarrPreview> OpenAsync(string path)
        {
            await using var reader = await OmeZarrReader.OpenAsync(path).ConfigureAwait(false);
            var level = await reader.AsMultiscaleImage().OpenResolutionLevelAsync(0).ConfigureAwait(false);
            var metadata = Property(reader.RawAttributes ?? default, "bioimager");
            var preview = new CameraZarrPreview(path, level, metadata);
            preview.CanConvertToV3 = CameraZarrConversion.IsAvailable && reader.NgffVersion is (null or "0.4")
                && File.Exists(Path.Combine(path, ".zgroup")) && !File.Exists(Path.Combine(path, "zarr.json"));
            preview.CanRewriteV3 = reader.NgffVersion == "0.5" && await CameraZarrConversion.CanRewriteAsync(path).ConfigureAwait(false);
            var checksums = Property(metadata, "planeChecksums");
            if (checksums.ValueKind != JsonValueKind.Undefined)
                preview.PlaneChecksums = CameraPlaneChecksums.Read(checksums.GetRawText());
            var pyramidChecksums = Property(metadata, "pyramidChecksums");
            if (pyramidChecksums.ValueKind != JsonValueKind.Undefined)
                preview.PyramidChecksums = CameraPyramidChecksums.Read(pyramidChecksums.GetRawText());
            var plan = Property(metadata, "mosaicPlan");
            if (plan.ValueKind == JsonValueKind.Object)
                preview.MosaicPlan = CameraMosaicPlan.Read(plan.GetRawText());
            var mosaicFields = Property(metadata, "mosaicFields");
            var fieldLog = Property(mosaicFields, "path");
            preview.MosaicFieldLogKey = fieldLog.ValueKind == JsonValueKind.String ? fieldLog.GetString() : null;
            if (preview.MosaicFieldLogKey == CameraZarr.MosaicFieldsPath)
            {
                int? captured = ReadCount("count");
                int? planned = ReadCount("plannedCount");
                preview.Mosaic = await Task.Run(() => ReadMosaic(path, preview.imageSize, captured, planned)).ConfigureAwait(false);
            }
            return preview;

            int? ReadCount(string name)
            {
                var value = Property(mosaicFields, name);
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) ? count : null;
            }
        }

        private static CameraMosaicLayout? ReadMosaic(string path, Size size, int? captured, int? planned)
        {
            try
            {
                return CameraMosaicLayout.Create(CameraZarr.ReadMosaicFields(path, CancellationToken.None), size, captured, planned);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not read the Zarr mosaic field log: {ex.Message}");
                return null;
            }
        }

        protected override PlaneDetails GetPlaneDetails(int z, int c, int t) =>
            new(At(channelElapsed, t, z, c) ?? At(elapsed, t, z), At(channelExposure, t, z, c) ?? At(exposure, t, z),
                At(channelFocus, t, z, c) ?? At(focus, t, z), At(channelStageX, t, z, c) ?? At(stageX, t, z),
                At(channelStageY, t, z, c) ?? At(stageY, t, z));

        internal override async ValueTask<(Bitmap Image, AForge.RectangleD SourceBounds)> RenderAsync(int z, int c, int t, int maxEdge,
            CancellationToken cancellationToken, int? level = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEdge);
            ValidatePlane(z, c, t);
            await using var reader = await OmeZarrReader.OpenAsync(SourcePath, cancellationToken).ConfigureAwait(false);
            var multiscale = reader.AsMultiscaleImage();
            ResolutionLevelNode source;
            if (level is int exact)
            {
                if ((uint)exact > ReducedLevels)
                    throw new ArgumentOutOfRangeException(nameof(level));
                source = await multiscale.OpenResolutionLevelAsync(0, datasetIndex: exact, ct: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var levels = await multiscale.OpenAllResolutionLevelsAsync(ct: cancellationToken).ConfigureAwait(false);
                source = levels[0];
                foreach (var candidate in levels.Skip(1))
                {
                    if (Math.Max(candidate.Shape[3], candidate.Shape[4]) < maxEdge)
                        break;
                    source = candidate;
                }
            }
            var resolution = ReadResolution(source);
            int width = resolution.RasterSize.Width, height = resolution.RasterSize.Height;
            double scale = Math.Min(1, (double)maxEdge / Math.Max(width, height));
            var output = new Size(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
            var (samples, layout) = await ReadWindowAsync(source, bands, z, c, t, new Rectangle(0, 0, width, height), output,
                cancellationToken).ConfigureAwait(false);
            var bounds = new AForge.RectangleD(resolution.SourceOrigin.X, resolution.SourceOrigin.Y,
                width * resolution.DownsampleX, height * resolution.DownsampleY);
            return (CreateBitmap(samples, output, layout, cancellationToken), bounds);
        }

        internal override async IAsyncEnumerable<(byte[] Samples, CameraPixelLayout Layout, int Rows)> ReadRegionRowsAsync(
            int z, int c, int t, Rectangle region, int rowsPerBlock, [EnumeratorCancellation] CancellationToken cancellationToken,
            int level = 0)
        {
            await using var reader = CreateReader();
            await foreach (var block in reader.ReadRegionRowsAsync(z, c, t, region, rowsPerBlock, cancellationToken, level: level).ConfigureAwait(false))
                yield return block;
        }

        internal override async IAsyncEnumerable<CameraPyramidChecksums.RowBlock> ReadPyramidRowsAsync(int level, int z, int c, int t,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await using var reader = CreateReader();
            await foreach (var block in reader.ReadPyramidRowsAsync(level, z, c, t, cancellationToken).ConfigureAwait(false))
                yield return block;
        }

        internal override CameraSeriesReader CreateReader() => new ZarrSeriesReader(this);

        protected override async ValueTask<CameraPyramidResolution> ReadPyramidResolutionAsync(int level, int z, int c, int t)
        {
            await using var reader = await OmeZarrReader.OpenAsync(SourcePath).ConfigureAwait(false);
            var resolution = await reader.AsMultiscaleImage().OpenResolutionLevelAsync(0, datasetIndex: level).ConfigureAwait(false);
            return ReadResolution(resolution);
        }

        internal async Task<CameraZarr.NativePyramidCopy> ReadNativePyramidCopyAsync(CancellationToken cancellationToken)
        {
            await using var reader = await OmeZarrReader.OpenAsync(SourcePath, cancellationToken).ConfigureAwait(false);
            var image = reader.AsMultiscaleImage();
            var levels = new CameraPyramidResolution[ReducedLevels + 1];
            var grids = new CameraZarr.PyramidGrid[levels.Length];
            for (int level = 0; level < levels.Length; level++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resolution = await image.OpenResolutionLevelAsync(0, datasetIndex: level, ct: cancellationToken).ConfigureAwait(false);
                levels[level] = ReadResolution(resolution);
                grids[level] = ReadGrid(resolution);
            }
            return new(this, levels, reverseZ: false, grids);

            static CameraZarr.PyramidGrid ReadGrid(ResolutionLevelNode resolution)
            {
                var dataset = resolution.Dataset.CoordinateTransformations;
                var shared = resolution.Multiscale.CoordinateTransformations;
                ValidateTransforms(dataset);
                ValidateTransforms(shared);
                var scale = new double[5];
                var translation = new double[5];
                double seconds = SecondsPerUnit(resolution.EffectiveAxes[0].Unit);
                for (int axis = 0; axis < scale.Length; axis++)
                {
                    var local = TransformOnAxis(dataset, axis);
                    var group = TransformOnAxis(shared, axis);
                    double factor = axis switch
                    {
                        0 => seconds,
                        1 => 1,
                        _ => MicrometersPerUnit(resolution.EffectiveAxes[axis].Unit)
                    };
                    if (!(factor > 0) || !double.IsFinite(factor))
                        factor = 1;
                    scale[axis] = local.Scale * group.Scale * factor;
                    translation[axis] = (local.Origin * group.Scale + group.Origin) * factor;
                    if (!double.IsFinite(scale[axis]) || scale[axis] == 0 || !double.IsFinite(translation[axis]))
                        throw new InvalidDataException("The Zarr pyramid has invalid coordinate transformations.");
                }
                return new(scale, translation, seconds > 0);
            }

            static void ValidateTransforms(CoordinateTransformation[]? transforms)
            {
                foreach (var transform in transforms ?? [])
                    if (transform.Type != "identity" && !(transform.Type == "scale" && transform.Scale is { Length: 5 })
                        && !(transform.Type == "translation" && transform.Translation is { Length: 5 }))
                        throw new InvalidDataException("The saved Zarr pyramid requires inline scale and translation coordinates.");
            }
        }

        private CameraPyramidResolution ReadResolution(ResolutionLevelNode level)
        {
            ValidatePyramidShape(level, SizeZ, SizeT, checked(Channels.Count * bands));
            var size = new Size(checked((int)level.Shape[4]), checked((int)level.Shape[3]));
            if (size.Width <= 0 || size.Height <= 0)
                throw new InvalidDataException("The Zarr pyramid has invalid raster dimensions.");

            // Both levels share the multiscale transform, so it cancels when converting to base pixels.
            var transforms = level.Dataset.CoordinateTransformations;
            var x = ToBaseGrid(TransformOnAxis(transforms, 4), baseDatasetGrid.X, imageSize.Width, size.Width);
            var y = ToBaseGrid(TransformOnAxis(transforms, 3), baseDatasetGrid.Y, imageSize.Height, size.Height);
            return new(size, x.Scale, y.Scale) { SourceOrigin = (x.Origin, y.Origin) };

            static AxisTransform ToBaseGrid(AxisTransform current, AxisTransform basis, int full, int raster)
            {
                double scale = current.Scale / basis.Scale;
                double origin = (current.Origin - basis.Origin) / basis.Scale;
                return scale is > 0 and < double.PositiveInfinity && double.IsFinite(origin + raster * scale)
                    ? new(scale, origin) : new((double)full / raster, 0);
            }
        }

        private sealed class ZarrSeriesReader(CameraZarrPreview source) : CameraSeriesReader(source)
        {
            private readonly Dictionary<int, ResolutionLevelNode> levels = [];
            private OmeZarrReader? reader;
            private MultiscaleNode? image;
            private bool disposed;

            internal override async IAsyncEnumerable<(byte[] Samples, CameraPixelLayout Layout, int Rows)> ReadRegionRowsAsync(
                int z, int c, int t, Rectangle region, int rowsPerBlock, [EnumeratorCancellation] CancellationToken cancellationToken,
                bool alignChunkRows = true, int level = 0)
            {
                source.ValidatePlane(z, c, t);
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowsPerBlock);
                var resolution = await OpenLevelAsync(level, cancellationToken).ConfigureAwait(false);
                await foreach (var (samples, layout, rows, _) in ReadLevelRowsAsync(resolution, source.bands, z, c, t,
                    region, rowsPerBlock, cancellationToken, alignChunkRows).ConfigureAwait(false))
                    yield return (samples, layout, rows);
            }

            internal override async IAsyncEnumerable<CameraPyramidChecksums.RowBlock> ReadPyramidRowsAsync(int level, int z, int c, int t,
                [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                source.ValidatePlane(z, c, t);
                var resolution = await OpenLevelAsync(level, cancellationToken).ConfigureAwait(false);
                await foreach (var block in ReadLevelRowsAsync(resolution, source.bands, z, c, t, null, null, cancellationToken).ConfigureAwait(false))
                    yield return block;
            }

            private async ValueTask<ResolutionLevelNode> OpenLevelAsync(int level, CancellationToken cancellationToken)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (levels.TryGetValue(level, out var resolution))
                    return resolution;

                reader ??= await OmeZarrReader.OpenAsync(source.SourcePath, cancellationToken).ConfigureAwait(false);
                image ??= reader.AsMultiscaleImage();
                if (image.Multiscales.Length == 0 || (uint)level >= image.Multiscales[0].Datasets.Length)
                    throw new InvalidDataException($"The Zarr dataset is missing resolution level {level}.");
                resolution = await image.OpenResolutionLevelAsync(0, datasetIndex: level, ct: cancellationToken).ConfigureAwait(false);
                ValidatePyramidShape(resolution, source.SizeZ, source.SizeT, checked(source.Channels.Count * source.bands));
                levels.Add(level, resolution);
                return resolution;
            }

            public override async ValueTask DisposeAsync()
            {
                if (disposed)
                    return;
                disposed = true;
                levels.Clear();
                image = null;
                if (reader != null)
                {
                    var opened = reader;
                    reader = null;
                    await opened.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        internal static async Task<CameraPyramidChecksums?> CapturePyramidAsync(string path, int reducedLevels, int sizeZ, int sizeT,
            int channels, int bands, CancellationToken cancellationToken, Action<long>? pixelsRead = null)
        {
            await using var reader = await OmeZarrReader.OpenAsync(path, cancellationToken).ConfigureAwait(false);
            var multiscale = reader.AsMultiscaleImage();
            var levels = await multiscale.OpenAllResolutionLevelsAsync(ct: cancellationToken).ConfigureAwait(false);
            if (levels.Count != reducedLevels + 1)
                throw new InvalidDataException("The staged Zarr pyramid contains an unexpected number of levels.");
            foreach (var level in levels)
                ValidatePyramidShape(level, sizeZ, sizeT, checked(channels * bands));
            return await CameraPyramidChecksums.CaptureAsync(reducedLevels, sizeZ, sizeT, channels, (level, z, c, t, token) =>
                ReadLevelRowsAsync(levels[level], bands, z, c, t, null, null, token), cancellationToken, pixelsRead).ConfigureAwait(false);
        }

        private static void ValidatePyramidShape(ResolutionLevelNode source, int sizeZ, int sizeT, int samples)
        {
            if (source.Shape.Length != 5 || source.Shape[0] != sizeT || source.Shape[1] != samples || source.Shape[2] != sizeZ
                || !source.EffectiveAxes.Select(axis => axis.Name).SequenceEqual(["t", "c", "z", "y", "x"]))
                throw new InvalidDataException("The Zarr pyramid level has unexpected T/C/Z/Y/X dimensions.");
        }

        private static async IAsyncEnumerable<CameraPyramidChecksums.RowBlock> ReadLevelRowsAsync(ResolutionLevelNode level, int bands,
            int z, int c, int t, Rectangle? region, int? rowsPerBlock, [EnumeratorCancellation] CancellationToken cancellationToken,
            bool alignChunkRows = true)
        {
            var size = new Size(checked((int)level.Shape[4]), checked((int)level.Shape[3]));
            var bounds = region ?? new Rectangle(Point.Empty, size);
            ValidateRegion(bounds, size);
            int blockHeight = rowsPerBlock ?? CameraPyramidChecksums.RowsPerBlock(size.Width);
            for (int y = bounds.Y; y < bounds.Bottom;)
            {
                int rows = Math.Min(blockHeight, bounds.Bottom - y);
                // Long exports align subsequent blocks to chunk rows so a boundary chunk is decoded once.
                if (alignChunkRows && y + rows < bounds.Bottom && rows >= CameraZarr.ChunkSize)
                    rows -= (y + rows) % CameraZarr.ChunkSize;
                var block = new Rectangle(bounds.X, y, bounds.Width, rows);
                var (samples, layout) = await ReadWindowAsync(level, bands, z, c, t, block, block.Size, cancellationToken).ConfigureAwait(false);
                yield return new CameraPyramidChecksums.RowBlock(samples, layout, rows, size);
                y += rows;
            }
        }

        private void ValidatePlane(int z, int c, int t)
        {
            if ((uint)z >= SizeZ || (uint)c >= Channels.Count || (uint)t >= SizeT)
                throw new ArgumentOutOfRangeException(nameof(z), $"Plane Z{z}, C{c}, T{t} is outside the series.");
        }

        private static async ValueTask<(byte[] Samples, CameraPixelLayout Layout)> ReadWindowAsync(ResolutionLevelNode source, int bands, int z, int c, int t,
            Rectangle bounds, Size output, CancellationToken cancellationToken)
        {
            int outWidth = output.Width, outHeight = output.Height;
            int sampleBytes = source.DataType switch
            {
                "uint8" => 1,
                "uint16" => 2,
                _ => throw new NotSupportedException("The camera review window requires unsigned 8-bit or 16-bit Zarr samples.")
            };
            var layout = new CameraPixelLayout(sampleBytes, bands);
            int pixelBytes = layout.OutputBytesPerPixel;
            byte[] pixels = new byte[checked(outWidth * outHeight * pixelBytes)];

            // Read only the tile regions supplying pixels to the requested view.
            const int tileSize = CameraZarr.ChunkSize;
            for (int y = 0; y < outHeight;)
            {
                int sourceY = bounds.Y + Nearest(y, bounds.Height, outHeight);
                int tileY = Math.Max(bounds.Y, sourceY / tileSize * tileSize);
                int tileHeight = Math.Min(tileSize - tileY % tileSize, bounds.Bottom - tileY);
                int endY = DivideUp((long)(tileY + tileHeight - bounds.Y) * outHeight, bounds.Height);
                for (int x = 0; x < outWidth;)
                {
                    int sourceX = bounds.X + Nearest(x, bounds.Width, outWidth);
                    int tileX = Math.Max(bounds.X, sourceX / tileSize * tileSize);
                    int tileWidth = Math.Min(tileSize - tileX % tileSize, bounds.Right - tileX);
                    int endX = DivideUp((long)(tileX + tileWidth - bounds.X) * outWidth, bounds.Width);
                    for (int band = 0; band < bands; band++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        byte[]? samples;
                        try
                        {
                            var region = await source.ReadTileAsync(tileX, tileY, tileWidth, tileHeight,
                                t: t, c: c * bands + band, z: z, ct: cancellationToken).ConfigureAwait(false);
                            samples = region?.Data;
                        }
                        catch (ArgumentOutOfRangeException ex)
                        {
                            // A truncated chunk can reach a codec's span bounds checks.
                            throw new InvalidDataException($"Could not decode the Zarr tile starting at pixel ({tileX}, {tileY}).", ex);
                        }
                        if (samples == null || samples.Length != tileWidth * tileHeight * sampleBytes)
                            throw new InvalidDataException("A camera preview tile contains incomplete pixel data.");
                        CopySamples(samples, band, x, y, endX, endY, tileX, tileY, tileWidth);
                    }
                    x = endX;
                }
                y = endY;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (pixels, layout);

            void CopySamples(byte[] samples, int band, int x, int y, int endX, int endY, int tileX, int tileY, int tileWidth)
            {
                for (int row = y; row < endY; row++)
                {
                    int sourceRow = (bounds.Y + Nearest(row, bounds.Height, outHeight) - tileY) * tileWidth;
                    int output = (row * outWidth + x) * pixelBytes + band * sampleBytes;
                    for (int column = x; column < endX; column++, output += pixelBytes)
                    {
                        int pixel = sourceRow + (bounds.X + Nearest(column, bounds.Width, outWidth) - tileX);
                        int input = pixel * sampleBytes;
                        pixels[output] = samples[input];
                        if (sampleBytes == 2)
                            pixels[output + 1] = samples[input + 1];
                    }
                }
            }
        }

        private static int Nearest(int index, int sourceSize, int targetSize) => (int)((long)index * sourceSize / targetSize);
        private static int DivideUp(long value, int divisor) => (int)((value + divisor - 1) / divisor);

        private static double TimeScale(ZarrNET.Core.OmeZarr.Metadata.CoordinateTransformation[]? transforms) =>
            transforms?.FirstOrDefault(transform => transform.Type == "scale")?.Scale?.FirstOrDefault() ?? 1;

        private static double SecondsPerUnit(string? unit) => unit switch
        {
            "second" => 1,
            "millisecond" => 0.001,
            "microsecond" => 0.000001,
            "minute" => 60,
            "hour" => 3600,
            _ => 0
        };

        internal static double ScaleOnAxis(CoordinateTransformation[]? transforms, int axis) =>
            TransformOnAxis(transforms, axis).Scale;

        private static AxisTransform TransformOnAxis(CoordinateTransformation[]? transforms, int axis)
        {
            double scale = 1, origin = 0;
            foreach (var transform in transforms ?? [])
            {
                if (transform.Type == "scale")
                {
                    double factor = transform.Scale is { } values && axis < values.Length ? values[axis] : double.NaN;
                    scale *= factor;
                    origin *= factor;
                }
                else if (transform.Type == "translation" && transform.Translation is { } values && axis < values.Length)
                {
                    origin += values[axis];
                }
            }
            return new(scale, origin);
        }

        private static double? At(double?[][]? table, int row, int column) =>
            (uint)row < table?.Length && (uint)column < table[row]?.Length && table[row][column] is double value && double.IsFinite(value)
                ? value : null;

        private static double? At(double?[][][]? table, int time, int z, int channel) =>
            (uint)time < table?.Length ? At(table[time], z, channel) : null;

        private static JsonElement Property(JsonElement json, string name) =>
            json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var property) ? property : default;
    }
}
