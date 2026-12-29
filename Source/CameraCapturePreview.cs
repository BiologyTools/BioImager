using AForge;
using BioLib;

namespace BioImager
{
    internal sealed class CameraCapturePreview
    {
        internal sealed record Frame(RectangleD Bounds, int Width, int Height, byte[] Pixels);

        private const int MaxDimension = 256;
        private const int MaxFields = 128;
        private readonly Queue<Frame> frames = new();

        internal void Add(BioImage image, bool keepFields)
        {
            var origin = image.Volume.Location;
            var bounds = new RectangleD(origin.X, origin.Y, image.Volume.Width, image.Volume.Height);
            var plane = image.Buffers[image.GetFrameIndex(0, 0, 0)];
            var layout = CameraPixelLayout.For(plane.PixelFormat);
            int step = (Math.Max(plane.Width, plane.Height) - 1) / MaxDimension + 1;
            int width = (plane.Width - 1) / step + 1;
            int height = (plane.Height - 1) / step + 1;
            int sourcePixelBytes = layout.SourceSamples * layout.SampleBytes;
            // Keep monochrome samples at their native depth for display scaling. The
            // Viewer renders color previews as 8-bit BGR, regardless of camera depth.
            int previewPixelBytes = layout.SourceSamples == 1 ? layout.SampleBytes : 3;
            byte[] pixels = new byte[width * height * previewPixelBytes];
            byte[] source = plane.Bytes;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int from = ((y * step) * plane.Width + x * step) * sourcePixelBytes;
                    int to = (y * width + x) * previewPixelBytes;
                    if (sourcePixelBytes <= 4)
                        source.AsSpan(from, previewPixelBytes).CopyTo(pixels.AsSpan(to));
                    else
                    {
                        for (int color = 0; color < previewPixelBytes; color++)
                            pixels[to + color] = source[from + color * layout.SampleBytes + layout.SampleBytes - 1];
                    }
                }
            }

            // Camera writers dispose the source frame after writing it. The Viewer
            // keeps only these independent, bounded thumbnails.
            lock (frames)
            {
                if (!keepFields)
                    frames.Clear();
                if (frames.Count >= MaxFields)
                    frames.Dequeue();
                frames.Enqueue(new Frame(bounds, width, height, pixels));
            }
        }

        internal Frame[]? GetFramesSince(Frame? displayed)
        {
            lock (frames)
            {
                if (ReferenceEquals(frames.LastOrDefault(), displayed))
                    return null;
                return frames.ToArray();
            }
        }
    }
}
