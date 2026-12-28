using System.Reflection;
using AForge;
using BioImager;
using BioLib;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private static void CheckViewerCursor(BioImage image, int level, double spacingX, double? spacingY)
    {
        const BindingFlags Internal = BindingFlags.NonPublic;
        var type = typeof(ImageView).Assembly.GetType("BioImager.ImageCursorGrid", throwOnError: true)!;
        var schema = image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema;
        double zoom = schema?.Resolutions[level].UnitsPerPixel ?? 1;
        var grid = type.GetMethod("ForDisplay", BindingFlags.Static | Internal)!.Invoke(null, [image, zoom]);
        Require(grid != null && (int)type.GetProperty("Level")!.GetValue(grid)! == level,
            "The main viewer did not select the same pyramid level as the renderer.");

        var origin = schema == null
            ? new PointD(image.Volume.Location.X, image.Volume.Location.Y)
            : new PointD(schema.Extent.MinX, -schema.Extent.MaxY);
        double gridX = schema == null ? image.Volume.Width / image.SizeX : zoom;
        double gridY = schema == null ? image.Volume.Height / image.SizeY : zoom;
        var world = new PointD(origin.X + 16 * gridX, origin.Y + 12 * gridY);
        var cursorPixel = type.GetMethod("CursorPixel", BindingFlags.Instance | Internal)!;
        var pixel = (PointD?)cursorPixel.Invoke(grid, [world]);
        Require(pixel is { } p && Math.Abs(p.X - 16) < 1e-8 && Math.Abs(p.Y - 12) < 1e-8,
            "The main viewer did not map the cursor relative to the displayed image origin.");
        string position = (string)type.GetMethod("DescribePosition", BindingFlags.Instance | Internal)!.Invoke(grid, [pixel])!;
        string expectedY = spacingY is double y ? $"{12 * y:G6} µm" : "12 px";
        Require(position == $"Image X {16 * spacingX:G6} µm, Y {expectedY}",
            $"The main viewer displayed the wrong spatial calibration at level {level}: {position}.");
        Require(cursorPixel.Invoke(grid, [new PointD(origin.X - gridX, world.Y)]) == null &&
            cursorPixel.Invoke(grid, [new PointD(world.X, origin.Y + (schema?.Extent.Height ?? image.Volume.Height) + gridY)]) == null,
            "The main viewer reported cursor pixels outside the raster.");
        Console.WriteLine($"PASS main viewer level {level} cursor uses image-relative calibration for {Path.GetFileName(image.SourceFile)}.");
    }

    private static async Task CheckViewerZarrPreviewAsync(BioImage image)
    {
        int previewLevel = image.levels.Count;
        var stored = image.Resolutions[previewLevel - 1];
        bool added = previewLevel == image.Resolutions.Count;
        if (added)
        {
            image.Resolutions.Add(new Resolution((stored.SizeX + 1) / 2, (stored.SizeY + 1) / 2,
                stored.PixelFormat, stored.PhysicalSizeX * 2, stored.PhysicalSizeY * 2, stored.PhysicalSizeZ,
                stored.StageSizeX, stored.StageSizeY, stored.StageSizeZ));
        }

        try
        {
            var type = typeof(ImageView).Assembly.GetType("BioImager.ZarrChannelView", throwOnError: true)!;
            var read = type.GetMethod("ReadRgbTileAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var preview = image.Resolutions[previewLevel];
            int x = preview.SizeX - 1, y = preview.SizeY - 1;
            int sourceX = (int)((x + 0.5) * stored.SizeX / preview.SizeX);
            int sourceY = (int)((y + 0.5) * stored.SizeY / preview.SizeY);
            int[] channels = [0, 0, -1];
            var coordinate = new ZCT(0, 0, 0);
            var native = await (Task<byte[]>)read.Invoke(null,
                [image, previewLevel - 1, sourceX, sourceY, 1, 1, coordinate, channels])!;
            var reduced = await (Task<byte[]>)read.Invoke(null,
                [image, previewLevel, x, y, 2, 2, coordinate, channels])!;
            Require(native[3] == 255 && reduced.Take(4).SequenceEqual(native) && reduced.Skip(4).All(value => value == 0),
                "The Viewer did not sample the stored Zarr level or pad the preview tile at the image edge.");
        }
        finally
        {
            if (added)
                image.Resolutions.RemoveAt(previewLevel);
        }
    }
}
