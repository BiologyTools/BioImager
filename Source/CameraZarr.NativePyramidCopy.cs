using System.Security.Cryptography;
using ZarrNET.Core;
using Point3D = AForge.Point3D;

namespace BioImager
{
    internal static partial class CameraZarr
    {
        internal sealed record PyramidGrid(double[] Scale, double[] Translation, bool HasTimeUnit);

        internal sealed class NativePyramidCopy(CameraSeriesPreview source, CameraPyramidResolution[] levels, bool reverseZ,
            PyramidGrid[]? zarrGrids = null)
        {
            private CameraSeriesPreview[]? acquiredLevelSources;

            internal static NativePyramidCopy FromAcquiredObjectives(CameraSeriesPreview[] coarseToFine,
                CameraPyramidResolution[] fineToCoarse)
            {
                if (coarseToFine.Length != fineToCoarse.Length - 1 || coarseToFine.Length == 0)
                    throw new ArgumentException("Each reduced pyramid level needs one acquired image.");
                var copy = new NativePyramidCopy(coarseToFine[0], fineToCoarse, reverseZ: false);
                copy.acquiredLevelSources = coarseToFine.Reverse().ToArray();
                return copy;
            }

            internal bool PreserveLabelLevels => zarrGrids != null;
            internal CameraExportTimeRange? TimeRange { get; set; }
            internal Point3D ImageOrigin(Point3D fallback) => source.ExportImageOrigin(fallback);

            internal IEnumerable<ResolutionLevelDescriptor> ArrayLevels(int width, int height)
            {
                if (levels[0].RasterSize != new Size(width, height))
                    throw new InvalidDataException("The saved pyramid does not match the output raster.");
                return levels.Select(level => new ResolutionLevelDescriptor(level.RasterSize.Width, level.RasterSize.Height,
                    level.DownsampleX, level.DownsampleY));
            }

            internal double AxisScale(int index, bool calibrated, bool x)
            {
                var level = levels[index];
                if (!calibrated)
                    return x ? level.DownsampleX : level.DownsampleY;
                var basis = source.PixelSizeMicrometers;
                var spacing = level.PixelSizeMicrometers(basis.X, basis.Y);
                return x ? spacing.X : spacing.Y;
            }

            internal double AxisOffset(int index, bool calibrated, bool x)
            {
                var origin = levels[index].SourceOrigin;
                return (x ? origin.X : origin.Y) * AxisScale(0, calibrated, x);
            }

            internal (double[] Scale, double[] Translation) DatasetGrid(int level, double[] generatedScale,
                double[] generatedTranslation, bool calibratedX, bool calibratedY, bool hasTimeUnit)
            {
                if (zarrGrids == null)
                {
                    generatedScale[4] = AxisScale(level, calibratedX, x: true);
                    generatedScale[3] = AxisScale(level, calibratedY, x: false);
                    double timeOffset = generatedTranslation[0] + (TimeRange is { IsSubset: true } selected
                        ? selected.Start * generatedScale[0] : 0);
                    return (generatedScale, [timeOffset, generatedTranslation[1], generatedTranslation[2],
                        generatedTranslation[3] + AxisOffset(level, calibratedY, x: false),
                        generatedTranslation[4] + AxisOffset(level, calibratedX, x: true)]);
                }

                var grid = zarrGrids[level];
                var scale = (double[])grid.Scale.Clone();
                var translation = (double[])grid.Translation.Clone();
                if (hasTimeUnit && !grid.HasTimeUnit)
                {
                    scale[0] = generatedScale[0];
                    translation[0] = generatedTranslation[0];
                }
                if (TimeRange is { IsSubset: true } range)
                    translation[0] += range.Start * scale[0];
                return (scale, translation);
            }

            internal async Task CopyAsync(OmeZarrWriter writer, CameraPixelLayout outputLayout, CameraWriteProgress progress,
                CancellationToken cancellationToken, CameraExportTimeRange? timeRange = null)
            {
                var range = CameraExportTimeRange.Resolve(timeRange, source.SizeT);
                var checksums = acquiredLevelSources == null ? source.ReadPyramidChecksumLevels() : null;
                long pixels = levels.Skip(1).Sum(level => (long)level.RasterSize.Width * level.RasterSize.Height);
                string format = source is CameraTiffPreview ? "TIFF" : "Zarr";
                progress.Begin($"Copying {format} pyramid pixels", checked(pixels * range.Count * source.SizeZ * source.Channels.Count));
                var tile = new byte[ChunkSize * ChunkSize * outputLayout.SampleBytes];
                for (int level = 1; level < levels.Length; level++)
                {
                    var size = levels[level].RasterSize;
                    var levelSource = acquiredLevelSources?[level - 1] ?? source;
                    // Only separately acquired levels are read from the base raster of their own image.
                    if (acquiredLevelSources != null && (levelSource.ImageSize != size || levelSource.SizeZ != source.SizeZ ||
                        levelSource.SizeT != source.SizeT || levelSource.Channels.Count != source.Channels.Count))
                        throw new InvalidDataException($"The acquired image for pyramid level {level} has incompatible dimensions or channels.");
                    await using var reader = levelSource.CreateReader();
                    var saved = checksums?[level - 1];
                    if (saved != null && (saved.Width != size.Width || saved.Height != size.Height))
                        throw new InvalidDataException($"{format} pyramid level {level} does not match its saved checksum dimensions.");

                    for (int t = 0; t < range.Count; t++)
                    for (int z = 0; z < source.SizeZ; z++)
                    for (int c = 0; c < source.Channels.Count; c++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int sourceT = range.Start + t;
                        string error = $"Could not copy {format} pyramid level {level}, time point {sourceT + 1}, Z slice {z + 1}, channel {c + 1}.";
                        string? expected = saved?.Timepoints![sourceT][z * source.Channels.Count + c];
                        if (saved != null && !CameraPixelChecksum.IsValid(expected))
                            throw new InvalidDataException($"{error} The saved pyramid checksum is missing or invalid.");
                        using var hash = expected == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        int outputZ = reverseZ ? source.SizeZ - 1 - z : z;
                        await CopyReviewedPlaneAsync(writer, reader.ReadPyramidRowsAsync(acquiredLevelSources == null ? level : 0,
                                z, c, sourceT, cancellationToken),
                            size, outputLayout, tile, (level, outputZ, c, t), hash, progress, error, cancellationToken).ConfigureAwait(false);
                        if (hash != null && !CameraPixelChecksum.Matches(hash, expected))
                            throw new InvalidDataException($"{error} The reduced plane failed its saved pixel checksum.");
                    }
                }
            }
        }
    }
}
