using AForge;
using BioLib;
using OpenSlideGTK;
using System.Globalization;
using Bitmap = AForge.Bitmap;
using PixelFormat = AForge.PixelFormat;

namespace BioImager
{
    internal static class SimulatedSlideCamera
    {
        private const int FrameWidth = 1024;
        private const int FrameHeight = 768;
        private const int BytesPerPixel = 3;
        private const int TileSide = 512;

        internal static CameraFrameSize FrameSize => new(FrameWidth, FrameHeight, BytesPerPixel);

        internal static BioImage? TryOpenNative(string path)
        {
            // Let Bio-Formats resolve OME series and native sub-IFDs.
            if (path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase))
                return null;

            OpenSlideImage? native = null;
            try
            {
                string? vendor = OpenSlideImage.DetectVendor(path);
                if (vendor == null)
                    return null;
                native = OpenSlideImage.Open(path);
                if (native.LevelCount < 1 || (native.LevelCount == 1 && vendor == "generic-tiff"))
                    return null;

                double pixelWidth = ReadMicronsPerPixel(native["openslide.mpp-x"]);
                double pixelHeight = ReadMicronsPerPixel(native["openslide.mpp-y"]);
                var image = new BioImage(path);
                int level = 0;
                foreach (var dimensions in native.GetLevelDimensions())
                {
                    double downsample = native.GetLevelDownsample(level++);
                    image.Resolutions.Add(new Resolution(checked((int)dimensions.Width), checked((int)dimensions.Height),
                        PixelFormat.Format32bppArgb, pixelWidth * downsample, pixelHeight * downsample, 0, 0, 0, 0));
                }
                image.openSlideImage = native;
                native = null;
                return image;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or OpenSlideException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not open simulated slide with OpenSlide: {error.Message}");
                return null;
            }
            finally
            {
                native?.Dispose();
            }
        }

        internal static bool IsSlide(BioImage source) => source.isPyramidal || source.openSlideImage != null;

        private static double ReadMicronsPerPixel(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
                ? MicronsPerPixel(result) : 1;

        internal static PointD NativeFieldSize(BioImage slide)
        {
            var resolution = slide.Resolutions[0];
            return new PointD(FrameWidth * MicronsPerPixel(resolution.PhysicalSizeX),
                FrameHeight * MicronsPerPixel(resolution.PhysicalSizeY));
        }

        internal static PointD SlideSize(BioImage slide)
        {
            var resolution = slide.Resolutions[0];
            return new PointD(resolution.SizeX * MicronsPerPixel(resolution.PhysicalSizeX),
                resolution.SizeY * MicronsPerPixel(resolution.PhysicalSizeY));
        }

        internal static BruTile.ITileSchema? CreateNativeTileSchema(BioImage slide)
        {
            if (slide.openSlideImage is not { } native || slide.Resolutions.Count == 0)
                return null;

            var resolution = slide.Resolutions[0];
            var schema = new BruTile.TileSchema
            {
                YAxis = BruTile.YAxis.OSM,
                Extent = new BruTile.Extent(0, -resolution.SizeY, resolution.SizeX, 0),
                OriginX = 0,
                OriginY = 0
            };
            for (int level = 0; level < Math.Min(native.LevelCount, slide.Resolutions.Count); level++)
                schema.Resolutions.Add(level, new BruTile.Resolution(level, native.GetLevelDownsample(level), TileSide, TileSide));
            return schema;
        }

        private static double MicronsPerPixel(double value) => double.IsFinite(value) && value > 0 ? value : 1;

        internal static Bitmap Capture(BioImage slide, string name, RectangleD field, bool preview = false)
        {
            if (!double.IsFinite(field.X) || !double.IsFinite(field.Y) ||
                !double.IsFinite(field.W) || !double.IsFinite(field.H) || field.W <= 0 || field.H <= 0)
                throw new InvalidOperationException("The simulated camera needs a finite stage position and a positive field of view.");

            int frameWidth = preview ? FrameWidth / 2 : FrameWidth;
            int frameHeight = preview ? FrameHeight / 2 : FrameHeight;
            var native = slide.openSlideImage;
            int levelCount = native?.LevelCount ?? slide.Resolutions.Count;
            int level = 0;
            for (int i = 1; i < Math.Min(levelCount, slide.Resolutions.Count); i++)
            {
                var candidate = slide.Resolutions[i];
                if (candidate.SizeX <= 0 || candidate.SizeY <= 0 ||
                    candidate.SizeX > slide.Resolutions[level].SizeX || candidate.SizeY > slide.Resolutions[level].SizeY)
                    continue;
                var size = LevelPixelSize(slide, i);
                if (size.X <= field.W / frameWidth && size.Y <= field.H / frameHeight)
                    level = i;
            }

            var resolution = slide.Resolutions[level];
            PointD pixelSize = LevelPixelSize(slide, level);
            // Stage (0, 0) corresponds to the top-left corner of the slide.
            var (columns, columnRuns) = SampleAxis(field.X, field.W, pixelSize.X, frameWidth, resolution.SizeX);
            var (rows, rowRuns) = SampleAxis(field.Y, field.H, pixelSize.Y, frameHeight, resolution.SizeY);
            byte[] frame = new byte[frameWidth * frameHeight * BytesPerPixel];
            Array.Fill(frame, byte.MaxValue);

            foreach (var row in rowRuns)
            foreach (var column in columnRuns)
            {
                int width = Math.Min(TileSide, resolution.SizeX - column.TileOrigin);
                int height = Math.Min(TileSide, resolution.SizeY - row.TileOrigin);
                // Some readers require at least two samples even at the last pixel of a level.
                int left = width == 1 && column.TileOrigin > 0 ? column.TileOrigin - 1 : column.TileOrigin;
                int top = height == 1 && row.TileOrigin > 0 ? row.TileOrigin - 1 : row.TileOrigin;
                width += column.TileOrigin - left;
                height += row.TileOrigin - top;
                byte[] pixels = ReadTile(slide, level, left, top, width, height);
                if (pixels.Length != checked(width * height * 4))
                    throw new InvalidDataException("The simulated camera received an incomplete slide tile.");

                for (int y = row.Start; y < row.End; y++)
                for (int x = column.Start; x < column.End; x++)
                {
                    int source = ((rows[y] - top) * width + columns[x] - left) * 4;
                    int destination = (y * frameWidth + x) * BytesPerPixel;
                    // OpenSlide uses premultiplied BGRA, so composite transparent areas over white.
                    int background = byte.MaxValue - pixels[source + 3];
                    for (int sample = 0; sample < BytesPerPixel; sample++)
                        frame[destination + sample] = (byte)Math.Min(byte.MaxValue, pixels[source + sample] + background);
                }
            }

            return new Bitmap(name, frameWidth, frameHeight, PixelFormat.Format24bppRgb, frame, new ZCT(0, 0, 0), 0);
        }

        private static PointD LevelPixelSize(BioImage slide, int level)
        {
            var first = slide.Resolutions[0];
            var resolution = slide.Resolutions[level];
            double? nativeScale = slide.openSlideImage?.GetLevelDownsample(level);
            return new PointD(MicronsPerPixel(first.PhysicalSizeX) * (nativeScale ?? (double)first.SizeX / resolution.SizeX),
                MicronsPerPixel(first.PhysicalSizeY) * (nativeScale ?? (double)first.SizeY / resolution.SizeY));
        }

        private static byte[] ReadTile(BioImage slide, int level, int left, int top, int width, int height)
        {
            if (slide.openSlideImage is { } native)
            {
                double downsample = native.GetLevelDownsample(level);
                return native.ReadRegion(level, (long)Math.Round(left * downsample),
                    (long)Math.Round(top * downsample), width, height);
            }

            using Bitmap tile = slide.GetTile(slide.GetFrameIndex(0, 0, 0), level, left, top, width, height, new ZCT(0, 0, 0))
                .GetAwaiter().GetResult();
            if (tile == null || tile.Width != width || tile.Height != height)
                throw new IOException($"Could not read the simulated camera field at slide level {level}.");

            using Bitmap? converted = tile.PixelFormat == PixelFormat.Format32bppArgb
                ? null : tile.GetImageRGBA(tile.LittleEndian);
            return (converted ?? tile).Bytes;
        }

        private readonly record struct SampleRun(int TileOrigin, int Start, int End);

        private static (int[] Pixels, List<SampleRun> Runs) SampleAxis(double origin, double extent,
            double micronsPerPixel, int count, int limit)
        {
            int[] pixels = new int[count];
            var runs = new List<SampleRun>();
            for (int i = 0; i < count; i++)
            {
                double pixel = (origin + extent * ((i + 0.5) / count)) / micronsPerPixel;
                if (!(pixel >= 0 && pixel < limit))
                    continue;
                pixels[i] = (int)pixel;
                int tileOrigin = pixels[i] / TileSide * TileSide;
                if (runs.Count == 0 || runs[^1].TileOrigin != tileOrigin)
                    runs.Add(new SampleRun(tileOrigin, i, i + 1));
                else
                    runs[^1] = runs[^1] with { End = i + 1 };
            }
            return (pixels, runs);
        }
    }
}
