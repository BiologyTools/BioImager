using System.Security.Cryptography;
using BioLib;

namespace BioImager
{
    internal static class CameraMosaicChecksum
    {
        internal static bool ValidateMetadata(CameraSeriesPreview source, CameraMosaicLayout mosaic)
        {
            var algorithm = source.MosaicPlan?.PixelChecksumAlgorithm;
            if (algorithm == null && !mosaic.FieldRecords.Any(field => field.PixelSha256 != null))
                return false;
            if (algorithm != null && algorithm != CameraPixelChecksum.Algorithm)
                throw new InvalidDataException("The scan uses an unsupported pixel checksum format.");
            if (!mosaic.HasExpectedFieldRecords || source.SizeZ != 1 || source.SizeT != 1)
                throw new InvalidDataException("The saved field records do not match the scan's recorded coverage.");
            return true;
        }

        internal static void ValidateFieldChecksum(CameraMosaicField field, bool required)
        {
            if ((required || field.PixelSha256 != null) && !CameraPixelChecksum.IsValid(field.PixelSha256))
                throw new InvalidDataException($"The saved pixel checksum for {DescribeField(field)} is missing or invalid.");
        }

        internal static async Task ReadFieldAsync(CameraSeriesPreview source, CameraMosaicField field,
            CameraPixelLayout? expectedLayout, CancellationToken cancellationToken, CameraPixelChecksum.SavedRow? copyRow = null,
            Action<long>? pixelsRead = null, CameraSeriesReader? reader = null)
        {
            using var hash = field.PixelSha256 == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var ownedReader = reader == null ? source.CreateReader() : null;
            reader ??= ownedReader!;
            try
            {
                for (int c = 0; c < source.Channels.Count; c++)
                    expectedLayout = await CameraPixelChecksum.ReadPlaneAsync(reader, 0, c, 0, field.PixelBounds, expectedLayout, hash,
                        cancellationToken, copyRow, pixelsRead).ConfigureAwait(false);
            }
            catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex))
            {
                throw new InvalidDataException($"Could not read the saved pixels for {DescribeField(field)}. {ex.Message}", ex);
            }

            if (hash != null)
                VerifyPixels(field, hash);
        }

        internal static void VerifyPixels(CameraMosaicField field, IncrementalHash hash)
        {
            if (!CameraPixelChecksum.Matches(hash, field.PixelSha256))
                throw new InvalidDataException($"The saved pixels for {DescribeField(field)} failed their checksum.");
        }

        private static string DescribeField(CameraMosaicField field) => $"row {field.Row + 1}, column {field.Column + 1}";

        internal static string Compute(BioImage frame, int width, int height, CameraPixelLayout layout,
            CancellationToken cancellationToken)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            // A mosaic field combines the cropped pixels of all its logical channels.
            for (int c = 0; c < frame.SizeC; c++)
                CameraPixelChecksum.AppendPlane(hash, frame.Buffers[frame.GetFrameIndex(0, c, 0)], width, height, layout, cancellationToken);
            return CameraPixelChecksum.Finish(hash);
        }
    }
}
