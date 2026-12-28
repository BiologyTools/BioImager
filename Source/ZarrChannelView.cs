using BioLib;
using AForge;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ZarrNET.Core.Helpers;
using ZarrNET.Core.Nodes;
using ZarrNET.Core.OmeZarr.Nodes;

namespace BioImager
{
    internal static class ZarrChannelView
    {
        private const int HistogramSampleSide = 1024;
        private static readonly ConditionalWeakTable<BioImage,
            ConcurrentDictionary<(int Z, int C, int T), Lazy<Task<int>>>> displayMaximums = new();

        internal static void InitializeChannels(BioImage image)
        {
            if (!image.IsZarrSource || image.levels == null || image.levels.Count == 0)
                return;
            var level = image.levels[0];
            int storedChannels = StoredChannelCount(level);
            int samples = CameraSamplesPerChannel(image, storedChannels);
            int count = storedChannels / samples;
            int bits = level.DataType.Equals("uint16", StringComparison.OrdinalIgnoreCase) ? 16 : 8;
            while (image.Channels.Count < count)
                image.Channels.Add(new Channel(image.Channels.Count, bits, samples));
        }

        internal static int[] SelectDisplayChannels(BioImage image, int channel, int[]? rgbSelection)
        {
            int storedChannels = image.levels?.Count > 0 ? StoredChannelCount(image.levels[0]) : 1;
            int samples = CameraSamplesPerChannel(image, storedChannels);
            if (samples == 1)
            {
                int selected = Math.Clamp(channel, 0, Math.Max(0, image.SizeC - 1));
                return rgbSelection ?? [selected, selected, selected];
            }

            // Camera RGB is stored as consecutive R, G, B samples per logical channel.
            var storedSelection = new int[samples];
            for (int component = 0; component < samples; component++)
            {
                int selected = rgbSelection?[component] ?? channel;
                storedSelection[component] = selected < 0 ? -1
                    : Math.Clamp(selected, 0, storedChannels / samples - 1) * samples + component;
            }
            return storedSelection;
        }

        private static int StoredChannelCount(ResolutionLevelNode level)
        {
            int axis = Array.FindIndex(level.EffectiveAxes, a => string.Equals(a.Name, "c", StringComparison.OrdinalIgnoreCase));
            return axis >= 0 ? checked((int)level.Shape[axis]) : 1;
        }

        private static int CameraSamplesPerChannel(BioImage image, int storedChannels)
        {
            if (storedChannels < 3 || storedChannels % 3 != 0 ||
                image.zarrReader?.RawAttributes is not { ValueKind: JsonValueKind.Object } attributes ||
                !attributes.TryGetProperty("bioimager", out var camera) || camera.ValueKind != JsonValueKind.Object ||
                !camera.TryGetProperty("samplesPerChannel", out var samples) || samples.ValueKind != JsonValueKind.Number)
                return 1;

            return samples.TryGetInt32(out int count) && count == 3 ? 3 : 1;
        }

        internal static async Task<byte[]> ReadRgbTileAsync(BioImage image, int levelIndex, int x, int y,
            int width, int height, AForge.ZCT coordinate, int[] channels)
        {
            var levels = image.Type == BioImage.ImageType.well && image.ZarrWellLevels.Count > 0
                ? image.ZarrWellLevels[Math.Clamp(image.WellIndex, 0, image.ZarrWellLevels.Count - 1)]
                : image.levels;
            if ((uint)levelIndex >= (uint)levels.Count)
            {
                if (levels.Count == 0 || (uint)levelIndex >= (uint)image.Resolutions.Count)
                    throw new ArgumentOutOfRangeException(nameof(levelIndex));
                return await ReadPreviewRgbTileAsync(image, levels, levelIndex, x, y, width, height, coordinate, channels)
                    .ConfigureAwait(false);
            }

            return await ReadStoredRgbTileAsync(image, levels, levelIndex, x, y, width, height, coordinate, channels)
                .ConfigureAwait(false);
        }

        private static async Task<byte[]> ReadPreviewRgbTileAsync(BioImage image,
            IReadOnlyList<ResolutionLevelNode> levels, int levelIndex, int x, int y,
            int width, int height, ZCT coordinate, int[] channels)
        {
            int sourceIndex = levels.Count - 1;
            var source = image.Resolutions[sourceIndex];
            var target = image.Resolutions[levelIndex];
            int firstColumn = (int)Math.Clamp(-(long)x, 0, width);
            int firstRow = (int)Math.Clamp(-(long)y, 0, height);
            int columns = (int)Math.Clamp((long)target.SizeX - x, 0, width);
            int rows = (int)Math.Clamp((long)target.SizeY - y, 0, height);
            var result = new byte[checked(width * height * 4)];
            if (columns <= firstColumn || rows <= firstRow)
                return result;

            double scaleX = (double)source.SizeX / target.SizeX;
            double scaleY = (double)source.SizeY / target.SizeY;
            // A preview tile can span thousands of native pixels. Read bounded blocks
            // and anchor sampling to the full level so adjacent tiles share one pixel grid.
            const int maxSourceSide = 1024;
            int blockColumns = Math.Max(1, (int)(maxSourceSide / scaleX));
            int blockRows = Math.Max(1, (int)(maxSourceSide / scaleY));
            int SampleX(int column) => Math.Min(source.SizeX - 1, (int)((x + column + 0.5) * scaleX));
            int SampleY(int row) => Math.Min(source.SizeY - 1, (int)((y + row + 0.5) * scaleY));

            for (int row = firstRow; row < rows; row += blockRows)
            for (int column = firstColumn; column < columns; column += blockColumns)
            {
                int endRow = Math.Min(row + blockRows, rows);
                int endColumn = Math.Min(column + blockColumns, columns);
                int sourceX = SampleX(column), sourceY = SampleY(row);
                int sourceWidth = SampleX(endColumn - 1) - sourceX + 1;
                int sourceHeight = SampleY(endRow - 1) - sourceY + 1;
                byte[] pixels = await ReadStoredRgbTileAsync(image, levels, sourceIndex, sourceX, sourceY,
                    sourceWidth, sourceHeight, coordinate, channels).ConfigureAwait(false);
                for (int destY = row; destY < endRow; destY++)
                {
                    int sourceRow = (SampleY(destY) - sourceY) * sourceWidth;
                    for (int destX = column; destX < endColumn; destX++)
                    {
                        int sourceOffset = (sourceRow + SampleX(destX) - sourceX) * 4;
                        pixels.AsSpan(sourceOffset, 4).CopyTo(result.AsSpan((destY * width + destX) * 4, 4));
                    }
                }
            }
            return result;
        }

        private static async Task<byte[]> ReadStoredRgbTileAsync(BioImage image,
            IReadOnlyList<ResolutionLevelNode> levels, int levelIndex, int x, int y,
            int width, int height, ZCT coordinate, int[] channels)
        {
            var level = levels[levelIndex];
            int axisX = Array.FindIndex(level.EffectiveAxes, a => string.Equals(a.Name, "x", StringComparison.OrdinalIgnoreCase));
            int axisY = Array.FindIndex(level.EffectiveAxes, a => string.Equals(a.Name, "y", StringComparison.OrdinalIgnoreCase));
            if (axisX < 0 || axisY < 0)
                throw new InvalidDataException("The Zarr image has no X or Y axis.");
            int readWidth = Math.Min(width, checked((int)level.Shape[axisX]) - x);
            int readHeight = Math.Min(height, checked((int)level.Shape[axisY]) - y);
            var result = new byte[checked(width * height * 4)];
            if (readWidth <= 0 || readHeight <= 0)
                return result;
            bool sixteenBit = level.DataType.Equals("uint16", StringComparison.OrdinalIgnoreCase);
            if (!sixteenBit && !level.DataType.Equals("uint8", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"Zarr RGB display does not support {level.DataType}.");
            int bytesPerSample = sixteenBit ? 2 : 1;
            for (int color = 0; color < 3; color++)
            {
                if (channels[color] < 0)
                    continue;
                var plane = await level.ReadTileAsync(x, y, readWidth, readHeight,
                    z: coordinate.Z, c: channels[color], t: coordinate.T).ConfigureAwait(false);
                if (plane?.Data == null)
                    throw new InvalidDataException("The Zarr channel tile is incomplete.");
                var (sourceWidth, sourceHeight) = GetSpatialDimensions(plane, readWidth, readHeight);
                if (sourceWidth < readWidth || sourceHeight < readHeight ||
                    plane.Data.Length < checked(sourceWidth * sourceHeight * bytesPerSample))
                    throw new InvalidDataException("The Zarr channel tile does not match its spatial dimensions.");
                int displayMaximum = sixteenBit
                    ? await GetDisplayMaximumAsync(image, levels, coordinate, channels[color]).ConfigureAwait(false)
                    : byte.MaxValue;
                for (int row = 0; row < readHeight; row++)
                for (int col = 0; col < readWidth; col++)
                {
                    int source = (row * sourceWidth + col) * bytesPerSample;
                    int value = sixteenBit ? plane.Data[source] | plane.Data[source + 1] << 8 : plane.Data[source];
                    result[(row * width + col) * 4 + color] = sixteenBit
                        ? (byte)Math.Clamp((long)value * 255 / displayMaximum, 0, 255)
                        : (byte)value;
                }
            }
            for (int row = 0; row < readHeight; row++)
            for (int col = 0; col < readWidth; col++)
                result[(row * width + col) * 4 + 3] = 255;
            return result;
        }

        private static (int Width, int Height) GetSpatialDimensions(RegionResult plane,
            int fallbackWidth, int fallbackHeight)
        {
            int sourceWidth = fallbackWidth, sourceHeight = fallbackHeight;
            if (plane.Shape is { Length: >= 2 })
            {
                if (plane.Axes != null && plane.Axes.Length == plane.Shape.Length)
                {
                    for (int axis = 0; axis < plane.Axes.Length; axis++)
                    {
                        if (string.Equals(plane.Axes[axis].Name, "x", StringComparison.OrdinalIgnoreCase))
                            sourceWidth = checked((int)plane.Shape[axis]);
                        else if (string.Equals(plane.Axes[axis].Name, "y", StringComparison.OrdinalIgnoreCase))
                            sourceHeight = checked((int)plane.Shape[axis]);
                    }
                }
                else
                {
                    sourceWidth = checked((int)plane.Shape[^1]);
                    sourceHeight = checked((int)plane.Shape[^2]);
                }
            }
            return (sourceWidth, sourceHeight);
        }

        private static async Task<int> GetDisplayMaximumAsync(BioImage image,
            IReadOnlyList<ResolutionLevelNode> levels, ZCT coordinate, int channel)
        {
            if (image.ZarrDisplayMax > image.ZarrDisplayMin && image.ZarrDisplayMax < ushort.MaxValue)
                return image.ZarrDisplayMax;

            var key = (coordinate.Z, channel, coordinate.T);
            var values = displayMaximums.GetOrCreateValue(image);
            var lazy = values.GetOrAdd(key, _ => new Lazy<Task<int>>(() => SampleDisplayMaximumAsync(
                levels, coordinate, channel), LazyThreadSafetyMode.ExecutionAndPublication));
            try { return await lazy.Value.ConfigureAwait(false); }
            catch
            {
                values.TryRemove(new KeyValuePair<(int Z, int C, int T), Lazy<Task<int>>>(key, lazy));
                throw;
            }
        }

        private static async Task<int> SampleDisplayMaximumAsync(IReadOnlyList<ResolutionLevelNode> levels,
            ZCT coordinate, int channel)
        {
            ResolutionLevelNode level = SelectHistogramLevel(levels);
            int axisX = Array.FindIndex(level.EffectiveAxes,
                axis => string.Equals(axis.Name, "x", StringComparison.OrdinalIgnoreCase));
            int axisY = Array.FindIndex(level.EffectiveAxes,
                axis => string.Equals(axis.Name, "y", StringComparison.OrdinalIgnoreCase));
            if (axisX < 0 || axisY < 0)
                throw new InvalidDataException("The Zarr display sample has no X or Y axis.");
            int imageWidth = checked((int)level.Shape[axisX]);
            int imageHeight = checked((int)level.Shape[axisY]);
            int width = Math.Min(imageWidth, HistogramSampleSide);
            int height = Math.Min(imageHeight, HistogramSampleSide);
            var plane = await level.ReadTileAsync((imageWidth - width) / 2, (imageHeight - height) / 2,
                width, height, z: ClampCoordinate(level, "z", coordinate.Z),
                c: ClampCoordinate(level, "c", channel), t: ClampCoordinate(level, "t", coordinate.T))
                .ConfigureAwait(false);
            if (plane?.Data == null)
                throw new InvalidDataException("The Zarr display sample is incomplete.");
            var (sourceWidth, sourceHeight) = GetSpatialDimensions(plane, width, height);
            if (sourceWidth < width || sourceHeight < height ||
                plane.Data.Length < checked(sourceWidth * sourceHeight * 2))
                throw new InvalidDataException("The Zarr display sample does not match its spatial dimensions.");

            int maximum = 0;
            for (int row = 0; row < height; row++)
            for (int col = 0; col < width; col++)
            {
                int offset = (row * sourceWidth + col) * 2;
                maximum = Math.Max(maximum, plane.Data[offset] | plane.Data[offset + 1] << 8);
            }
            if (maximum == 0)
                return ushort.MaxValue;
            int ceiling = 1;
            while (ceiling <= maximum && ceiling < 65536)
                ceiling <<= 1;
            return Math.Min(ushort.MaxValue, ceiling - 1);
        }

        internal static async Task EnsureHistogramStatisticsAsync(BioImage image, ZCT coordinate)
        {
            if (!image.IsZarrSource || image.levels == null || image.levels.Count == 0)
            {
                await Task.Run(() => CalculateBufferedFrameStatistics(image, coordinate));
                return;
            }

            var levels = image.Type == BioImage.ImageType.well && image.ZarrWellLevels.Count > 0
                ? image.ZarrWellLevels[Math.Clamp(image.WellIndex, 0, image.ZarrWellLevels.Count - 1)]
                : image.levels;
            if (levels == null || levels.Count == 0)
                return;

            ResolutionLevelNode level = SelectHistogramLevel(levels);
            int axisX = Array.FindIndex(level.EffectiveAxes,
                a => string.Equals(a.Name, "x", StringComparison.OrdinalIgnoreCase));
            int axisY = Array.FindIndex(level.EffectiveAxes,
                a => string.Equals(a.Name, "y", StringComparison.OrdinalIgnoreCase));
            if (axisX < 0 || axisY < 0)
                return;

            int levelWidth = checked((int)level.Shape[axisX]);
            int levelHeight = checked((int)level.Shape[axisY]);
            int width = Math.Min(levelWidth, HistogramSampleSide);
            int height = Math.Min(levelHeight, HistogramSampleSide);
            int x = Math.Max(0, (levelWidth - width) / 2);
            int y = Math.Max(0, (levelHeight - height) / 2);
            int sourceChannels = StoredChannelCount(level);
            int samples = CameraSamplesPerChannel(image, sourceChannels);
            bool sixteenBit = level.DataType.Equals("uint16", StringComparison.OrdinalIgnoreCase);
            if (!sixteenBit && !level.DataType.Equals("uint8", StringComparison.OrdinalIgnoreCase))
                return;

            int bits = sixteenBit ? 16 : 8;
            int stride = checked(width * (sixteenBit ? 2 : 1));
            AForge.PixelFormat pixelFormat = sixteenBit
                ? AForge.PixelFormat.Format16bppGrayScale
                : AForge.PixelFormat.Format8bppIndexed;
            var combined = new Statistics(bits);
            var sourceStatistics = new Statistics[sourceChannels];
            int z = ClampCoordinate(level, "z", coordinate.Z);
            int t = ClampCoordinate(level, "t", coordinate.T);

            for (int sourceChannel = 0; sourceChannel < sourceChannels; sourceChannel++)
            {
                var plane = await level.ReadTileAsync(x, y, width, height,
                    z: z, c: sourceChannel, t: t);
                if (plane?.Data == null || plane.Data.Length < checked(stride * height))
                    continue;

                Statistics[] planeStatistics = Statistics.FromBytes(plane.Data, width, height,
                    1, bits, stride, pixelFormat);
                if (planeStatistics == null || planeStatistics.Length == 0)
                    continue;

                var aggregate = new Statistics(bits);
                aggregate.AddStatistics(planeStatistics[0]);
                aggregate.MeanHistogram();
                sourceStatistics[sourceChannel] = aggregate;
                combined.AddStatistics(planeStatistics[0]);
            }

            if (sourceStatistics.Any(s => s == null))
                return;

            combined.MeanHistogram();
            for (int i = 0; i < image.Channels.Count; i++)
            {
                int sampleCount = Math.Max(1, image.Channels[i].range?.Length ?? 0);
                var statistics = new Statistics[sampleCount];
                for (int sample = 0; sample < sampleCount; sample++)
                {
                    int sourceChannel = samples == 3 ? i * samples + sample : sampleCount > 1 ? sample : i;
                    statistics[sample] = sourceStatistics[
                        Math.Clamp(sourceChannel, 0, sourceStatistics.Length - 1)];
                }
                image.Channels[i].stats = statistics;
                for (int sample = 0; sample < Math.Min(statistics.Length, image.Channels[i].range.Length); sample++)
                {
                    image.Channels[i].range[sample].Min = (int)statistics[sample].StackMin;
                    image.Channels[i].range[sample].Max = (int)statistics[sample].StackMax;
                }
            }
            image.Statistics = combined;
        }

        private static void CalculateBufferedFrameStatistics(BioImage image, ZCT coordinate)
        {
            if (image.Buffers.Count == 0 || image.Channels.Count == 0)
                return;

            var combined = new Statistics(image.bitsPerPixel);
            bool found = false;
            for (int channelIndex = 0; channelIndex < image.Channels.Count; channelIndex++)
            {
                int frameIndex = image.GetFrameIndex(
                    Math.Clamp(coordinate.Z, 0, Math.Max(0, image.SizeZ - 1)),
                    Math.Clamp(channelIndex, 0, Math.Max(0, image.SizeC - 1)),
                    Math.Clamp(coordinate.T, 0, Math.Max(0, image.SizeT - 1)));
                if (frameIndex < 0 || frameIndex >= image.Buffers.Count || image.Buffers[frameIndex] == null)
                    continue;

                var buffer = image.Buffers[frameIndex];
                buffer.Stats ??= Statistics.FromBytes(buffer);
                if (buffer.Stats == null || buffer.Stats.Length == 0)
                    continue;

                int sampleCount = Math.Max(1, image.Channels[channelIndex].range?.Length ?? 0);
                var statistics = new Statistics[sampleCount];
                for (int sample = 0; sample < sampleCount; sample++)
                {
                    Statistics raw = buffer.Stats[Math.Clamp(sample, 0, buffer.Stats.Length - 1)];
                    var aggregate = new Statistics(image.bitsPerPixel);
                    aggregate.AddStatistics(raw);
                    aggregate.MeanHistogram();
                    statistics[sample] = aggregate;
                    combined.AddStatistics(raw);
                    image.Channels[channelIndex].range[sample].Min = (int)aggregate.StackMin;
                    image.Channels[channelIndex].range[sample].Max = (int)aggregate.StackMax;
                    found = true;
                }
                image.Channels[channelIndex].stats = statistics;
            }
            if (found)
            {
                combined.MeanHistogram();
                image.Statistics = combined;
            }
        }

        internal static bool HasHistogramStatistics(BioImage image)
        {
            return image?.Statistics?.StackValues != null &&
                image.Channels.Count > 0 &&
                image.Channels.All(channel => channel.range?.Length > 0 &&
                    channel.stats != null && channel.stats.Length >= channel.range.Length &&
                    channel.stats.All(stat => stat?.StackValues != null));
        }

        private static ResolutionLevelNode SelectHistogramLevel(IReadOnlyList<ResolutionLevelNode> levels)
        {
            for (int i = 0; i < levels.Count; i++)
            {
                var level = levels[i];
                int axisX = Array.FindIndex(level.EffectiveAxes,
                    a => string.Equals(a.Name, "x", StringComparison.OrdinalIgnoreCase));
                int axisY = Array.FindIndex(level.EffectiveAxes,
                    a => string.Equals(a.Name, "y", StringComparison.OrdinalIgnoreCase));
                if (axisX >= 0 && axisY >= 0 &&
                    level.Shape[axisX] <= HistogramSampleSide &&
                    level.Shape[axisY] <= HistogramSampleSide)
                    return level;
            }
            return levels[^1];
        }

        private static int ClampCoordinate(ResolutionLevelNode level, string axisName, int value)
        {
            int axis = Array.FindIndex(level.EffectiveAxes,
                a => string.Equals(a.Name, axisName, StringComparison.OrdinalIgnoreCase));
            return axis < 0 ? 0 : Math.Clamp(value, 0, checked((int)level.Shape[axis]) - 1);
        }
    }
}
