using System;
using System.IO;
using mmcorej;

namespace BioImager
{
    internal sealed record MicroManagerImage(
        int Width, int Height, int SampleBytes, int SamplesPerPixel, int BitDepth, bool IsFloat, byte[][] Channels)
    {
        internal static MicroManagerImage Capture(CMMCore core)
        {
            core.snapImage();

            int width = checked((int)core.getImageWidth());
            int height = checked((int)core.getImageHeight());
            int channelCount = checked((int)core.getNumberOfCameraChannels());
            int bytesPerPixel = checked((int)core.getBytesPerPixel());
            int bitDepth = checked((int)core.getImageBitDepth());
            if (width <= 0 || height <= 0 || channelCount <= 0)
                throw new InvalidDataException("Micro-Manager returned an empty image.");

            (int sampleBytes, int samples, bool isFloat) = (core.getNumberOfComponents(), bytesPerPixel) switch
            {
                (1, 1) => (1, 1, false),
                (1, 2) => (2, 1, false),
                (1, 4) => (4, 1, true),
                (3 or 4, 4) => (1, 3, false),
                (3 or 4, 8) => (2, 3, false),
                _ => throw new NotSupportedException("Micro-Manager returned an unsupported pixel format.")
            };

            int pixelCount = checked(width * height);
            int inputBytes = checked(pixelCount * bytesPerPixel);
            var channels = new byte[channelCount][];
            for (int channel = 0; channel < channelCount; channel++)
            {
                object pixels = core.getImage(channel);
                bool expectedType = sampleBytes switch
                {
                    1 => pixels is byte[],
                    2 => pixels is short[],
                    4 => pixels is float[],
                    _ => false
                };
                if (!expectedType || pixels is not Array array || Buffer.ByteLength(array) != inputBytes)
                    throw new InvalidDataException($"Micro-Manager returned an invalid buffer for channel {channel + 1}.");

                var plane = new byte[inputBytes];
                Buffer.BlockCopy(array, 0, plane, 0, inputBytes);
                channels[channel] = samples == 3 ? PackRgb(plane, sampleBytes, pixelCount) : plane;
            }

            return new MicroManagerImage(width, height, sampleBytes, samples, bitDepth, isFloat, channels);
        }

        private static byte[] PackRgb(byte[] plane, int sampleBytes, int pixelCount)
        {
            // MMCore supplies B, G, R, padding on the little-endian Windows and macOS targets.
            int sourcePixelBytes = sampleBytes * 4;
            int destinationPixelBytes = sampleBytes * 3;
            var rgb = new byte[checked(pixelCount * destinationPixelBytes)];
            for (int pixel = 0; pixel < pixelCount; pixel++)
            {
                int source = pixel * sourcePixelBytes;
                int destination = pixel * destinationPixelBytes;
                for (int component = 0; component < 3; component++)
                {
                    plane.AsSpan(source + (2 - component) * sampleBytes, sampleBytes)
                        .CopyTo(rgb.AsSpan(destination + component * sampleBytes, sampleBytes));
                }
            }
            return rgb;
        }
    }
}
