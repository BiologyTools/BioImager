using AForge;
using BioLib;

namespace BioImager
{
    internal readonly record struct CameraPixelLayout(int SampleBytes, int SourceSamples)
    {
        internal int OutputSamples => Math.Min(SourceSamples, 3);
        internal int OutputBytesPerPixel => SampleBytes * OutputSamples;

        internal static CameraPixelLayout For(PixelFormat format) => format switch
        {
            PixelFormat.Format8bppIndexed => new(1, 1),
            PixelFormat.Format16bppGrayScale => new(2, 1),
            PixelFormat.Format24bppRgb => new(1, 3),
            PixelFormat.Format32bppRgb or PixelFormat.Format32bppArgb => new(1, 4),
            PixelFormat.Format48bppRgb => new(2, 3),
            _ => throw new NotSupportedException($"Camera export does not support {format}.")
        };
    }

    internal readonly record struct CameraFrameLayout(int Width, int Height, PixelFormat Format, int Channels)
    {
        internal static CameraFrameLayout Read(BioImage frame)
        {
            if (frame.Buffers.Count == 0 || frame.Buffers.Count != frame.SizeC || frame.SizeZ != 1 || frame.SizeT != 1)
                throw new InvalidDataException("The camera did not return one frame with the expected channels.");

            var first = frame.Buffers[frame.GetFrameIndex(0, 0, 0)];
            if (first.Width <= 0 || first.Height <= 0)
                throw new InvalidDataException("The camera returned an invalid frame size.");
            var pixel = CameraPixelLayout.For(first.PixelFormat);
            long expectedBytes = checked((long)first.Width * first.Height * pixel.SourceSamples * pixel.SampleBytes);
            for (int c = 0; c < frame.SizeC; c++)
            {
                var plane = frame.Buffers[frame.GetFrameIndex(0, c, 0)];
                if (plane.Width != first.Width || plane.Height != first.Height || plane.PixelFormat != first.PixelFormat
                    || plane.Bytes?.LongLength != expectedBytes)
                    throw new InvalidDataException($"Camera channel {c + 1} has an unexpected size, pixel format, or pixel data length.");
            }

            return new CameraFrameLayout(first.Width, first.Height, first.PixelFormat, frame.SizeC);
        }

        internal void ValidateNext(CameraFrameLayout current)
        {
            if (current.Width != Width || current.Height != Height)
                throw new InvalidDataException($"The camera changed its frame size from {Width} × {Height} to {current.Width} × {current.Height}.");
            if (current.Format != Format)
                throw new InvalidDataException($"The camera changed its pixel format from {Format} to {current.Format}.");
            if (current.Channels != Channels)
                throw new InvalidDataException($"The camera changed its channel count from {Channels} to {current.Channels}.");
        }
    }
}
