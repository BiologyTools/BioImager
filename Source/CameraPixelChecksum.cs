using System.Security.Cryptography;
using Bitmap = AForge.Bitmap;

namespace BioImager
{
    internal static class CameraPixelChecksum
    {
        // The digest covers row-major little-endian grayscale or BGR samples.
        internal const string Algorithm = "sha256-bgr-v1";

        internal delegate void SavedRow(int channel, int row, ReadOnlySpan<byte> pixels);

        internal static bool IsValid(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

        internal static bool IsReadError(Exception ex) => ex is IOException or InvalidDataException or NetVips.VipsException
            or NotSupportedException or FormatException or UnauthorizedAccessException or OverflowException;

        internal static bool Matches(IncrementalHash hash, string? expected) =>
            string.Equals(Finish(hash), expected, StringComparison.OrdinalIgnoreCase);

        internal static string Finish(IncrementalHash hash) => Convert.ToHexString(hash.GetHashAndReset());

        internal static string ComputePlane(Bitmap plane, CameraPixelLayout layout, CancellationToken cancellationToken)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendPlane(hash, plane, plane.Width, plane.Height, layout, cancellationToken);
            return Finish(hash);
        }

        internal static void AppendPlane(IncrementalHash hash, Bitmap plane, int width, int height,
            CameraPixelLayout layout, CancellationToken cancellationToken)
        {
            int rawPixelBytes = layout.SourceSamples * layout.SampleBytes;
            int savedPixelBytes = layout.OutputBytesPerPixel;
            int rawRowBytes = checked(width * rawPixelBytes);
            int stride = checked(plane.Width * rawPixelBytes);
            // The camera writer omits alpha from packed BGRA frames.
            byte[]? packedRow = rawPixelBytes == savedPixelBytes ? null : new byte[checked(width * savedPixelBytes)];
            for (int row = 0; row < height; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = plane.Bytes.AsSpan(row * stride, rawRowBytes);
                if (packedRow == null)
                    hash.AppendData(source);
                else
                {
                    for (int pixel = 0; pixel < width; pixel++)
                        source.Slice(pixel * rawPixelBytes, savedPixelBytes).CopyTo(packedRow.AsSpan(pixel * savedPixelBytes));
                    hash.AppendData(packedRow);
                }
            }
        }

        internal static async Task<CameraPixelLayout> ReadPlaneAsync(CameraSeriesReader reader, int z, int c, int t, Rectangle bounds,
            CameraPixelLayout? expectedLayout, IncrementalHash? hash, CancellationToken cancellationToken, SavedRow? copyRow = null,
            Action<long>? pixelsRead = null)
        {
            int read = 0;
            byte[]? packedRow = null;
            await foreach (var (samples, layout, rows) in reader.ReadRegionRowsAsync(z, c, t,
                bounds, CameraZarr.ChunkSize, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                expectedLayout ??= layout;
                int rowBytes = checked(bounds.Width * layout.OutputBytesPerPixel);
                if (layout.SampleBytes != expectedLayout.Value.SampleBytes || layout.OutputSamples != expectedLayout.Value.OutputSamples
                    || rows <= 0 || rows > bounds.Height - read || samples.Length != checked(rowBytes * rows))
                    throw new InvalidDataException("Unexpected pixel layout or sample count.");

                if (copyRow == null)
                {
                    if (hash != null)
                        AppendDecodedRows(hash, null, samples, layout, rowBytes, ref packedRow, cancellationToken);
                }
                else
                {
                    if (layout.OutputSamples == 3)
                        packedRow ??= new byte[rowBytes];
                    for (int row = 0; row < rows; row++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ReadOnlySpan<byte> pixels = samples.AsSpan(row * rowBytes, rowBytes);
                        if (packedRow != null)
                        {
                            CopyAsBgr(pixels, packedRow, layout);
                            pixels = packedRow;
                        }
                        hash?.AppendData(pixels);
                        copyRow(c, read + row, pixels);
                    }
                }
                read += rows;
                pixelsRead?.Invoke((long)bounds.Width * rows);
            }
            if (read != bounds.Height)
                throw new InvalidDataException("Incomplete pixel data.");
            return expectedLayout ?? throw new InvalidDataException("Missing pixel layout.");
        }

        internal static void AppendDecodedRows(IncrementalHash hash, IncrementalHash? fieldHash, ReadOnlySpan<byte> samples,
            CameraPixelLayout layout, int rowBytes, ref byte[]? packedRow, CancellationToken cancellationToken)
        {
            if (layout.OutputSamples == 1)
            {
                hash.AppendData(samples);
                fieldHash?.AppendData(samples);
                return;
            }

            if (packedRow?.Length != rowBytes)
                packedRow = new byte[rowBytes];
            for (int offset = 0; offset < samples.Length; offset += rowBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CopyAsBgr(samples.Slice(offset, rowBytes), packedRow, layout);
                hash.AppendData(packedRow);
                fieldHash?.AppendData(packedRow);
            }
        }

        private static void CopyAsBgr(ReadOnlySpan<byte> rgb, Span<byte> bgr, CameraPixelLayout layout)
        {
            // TIFF and Zarr readers return RGB, while the camera checksum uses BGR order.
            for (int index = 0; index < rgb.Length; index += layout.OutputBytesPerPixel)
            for (int sample = 0; sample < layout.OutputSamples; sample++)
                rgb.Slice(index + sample * layout.SampleBytes, layout.SampleBytes)
                    .CopyTo(bgr.Slice(index + (2 - sample) * layout.SampleBytes));
        }
    }
}
