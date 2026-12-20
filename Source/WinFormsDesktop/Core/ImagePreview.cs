using System.Buffers.Binary;

namespace BioImager.Desktop;

internal static class ImagePreview
{
    private const int MaximumEdge = 1024;

    internal static (byte[] Rgb, int Width, int Height) Create(MicroManagerImage image, int channel)
    {
        byte[] source = image.Channels[channel];
        var (width, height) = DisplayDimensions(image.Width, image.Height);
        var preview = new byte[width * height * 3];
        int pixelBytes = image.SampleBytes * image.SamplesPerPixel;
        double minimum = 0;
        double maximum = (1 << Math.Clamp(image.BitDepth, 1, Math.Min(16, image.SampleBytes * 8))) - 1;
        if (image.IsFloat)
            (minimum, maximum) = GetFloatLimits(source);

        double scale = maximum > minimum ? 255 / (maximum - minimum) : 0;
        int offset = 0;
        for (int row = 0; row < height; row++)
        {
            int sourceRow = (int)((long)row * image.Height / height) * image.Width;
            for (int column = 0; column < width; column++)
            {
                int sourcePixel = (sourceRow + (int)((long)column * image.Width / width)) * pixelBytes;
                for (int rgb = 0; rgb < 3; rgb++)
                {
                    int sampleOffset = sourcePixel + (image.SamplesPerPixel == 1 ? 0 : rgb * image.SampleBytes);
                    double value = image.SampleBytes switch
                    {
                        1 => source[sampleOffset],
                        2 => BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(sampleOffset, 2)),
                        _ => BinaryPrimitives.ReadSingleLittleEndian(source.AsSpan(sampleOffset, 4))
                    };
                    preview[offset++] = double.IsFinite(value)
                        ? (byte)Math.Clamp((value - minimum) * scale, 0, 255)
                        : (byte)0;
                }
            }
        }
        return (preview, width, height);
    }


    internal static (int Width, int Height) DisplayDimensions(int width, int height)
    {
        double ratio = Math.Min(1, (double)MaximumEdge / Math.Max(width, height));
        return (Math.Max(1, (int)(width * ratio)), Math.Max(1, (int)(height * ratio)));
    }

    private static (float Min, float Max) GetFloatLimits(ReadOnlySpan<byte> plane)
    {
        float minimum = float.PositiveInfinity;
        float maximum = float.NegativeInfinity;
        for (int offset = 0; offset < plane.Length; offset += sizeof(float))
        {
            float sample = BinaryPrimitives.ReadSingleLittleEndian(plane.Slice(offset, sizeof(float)));
            if (!float.IsFinite(sample))
                continue;
            minimum = Math.Min(minimum, sample);
            maximum = Math.Max(maximum, sample);
        }
        return (minimum, maximum);
    }
}
