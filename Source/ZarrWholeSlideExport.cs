using BioLib;
using OpenSlideGTK;
using ZarrNET.Core;

namespace BioImager;

internal static class ZarrWholeSlideExport
{
    internal static async Task SaveAsync(BioImage image, string destination, ZarrStageLayer? placement)
    {
        // Use an independent reader so changing the simulator source does not interrupt the export.
        using var slide = OpenSlideImage.Open(image.SourceFile);
        const int tileSize = 512;
        var levels = slide.GetLevelDimensions().Select((size, level) =>
            new ResolutionLevelDescriptor(checked((int)size.Width), checked((int)size.Height), slide.GetLevelDownsample(level))).ToArray();
        var first = levels[0];
        var physical = SimulatedSlideCamera.SlideSize(image);
        var descriptor = new BioImageDescriptor(first.SizeX, first.SizeY, new ZCT(1, 3, 1))
        {
            Name = Path.GetFileNameWithoutExtension(image.Filename),
            DataType = "uint8",
            PhysicalSizeX = (placement?.Width ?? physical.X) / first.SizeX,
            PhysicalSizeY = (placement?.Height ?? physical.Y) / first.SizeY,
            ChunkX = tileSize,
            ChunkY = tileSize
        };

        await using var writer = await OmeZarrWriter.CreateAsync(destination, descriptor, levels).ConfigureAwait(false);
        var samples = new byte[tileSize * tileSize];
        long totalTiles = levels.Sum(level => (long)CameraZarr.DivideRoundUp(level.SizeX, tileSize) *
            CameraZarr.DivideRoundUp(level.SizeY, tileSize));
        long written = 0;
        for (int level = 0; level < levels.Length; level++)
        {
            var size = levels[level];
            double downsample = size.Downsample;
            BioImage.Status = $"Saving {image.Filename} · level {level + 1} of {levels.Length}";
            for (int y = 0; y < size.SizeY; y += tileSize)
            for (int x = 0; x < size.SizeX; x += tileSize)
            {
                int width = Math.Min(tileSize, size.SizeX - x);
                int height = Math.Min(tileSize, size.SizeY - y);
                int count = width * height;
                byte[] pixels = slide.ReadRegion(level, (long)Math.Round(x * downsample), (long)Math.Round(y * downsample), width, height);
                if (pixels.Length != count * 4)
                    throw new InvalidDataException($"Could not read the slide at level {level + 1}, X={x}, Y={y}.");
                for (int c = 0; c < 3; c++)
                {
                    // OpenSlide returns premultiplied BGRA. Use the same white background as the simulator.
                    for (int pixel = 0; pixel < count; pixel++)
                    {
                        int offset = pixel * 4;
                        samples[pixel] = (byte)Math.Min(255, pixels[offset + 2 - c] + 255 - pixels[offset + 3]);
                    }
                    await writer.WriteRegionAsync(0, c, 0, y, x, height, width, samples.AsMemory(0, count), level)
                        .ConfigureAwait(false);
                }
                BioImage.Progress = (float)(++written * 100.0 / totalTiles);
            }
        }
    }
}
