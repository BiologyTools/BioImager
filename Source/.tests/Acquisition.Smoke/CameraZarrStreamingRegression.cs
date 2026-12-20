using System.Xml.Linq;
using BitMiracle.LibTiff.Classic;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private static async Task CheckLargeSeriesExportCancellationAsync(string directory)
    {
        const int side = 32769, tileSide = 256;
        const long planePixels = (long)side * side;
        long managedArrayLimit = Array.MaxLength;
        Require(planePixels * sizeof(ushort) > managedArrayLimit, "The streaming fixture would fit in a managed plane buffer.");
        string source = Path.Combine(directory, "large-logical-plane.ome.tif");

        var pixels = new XElement(Ome + "Pixels", new XAttribute("ID", "Pixels:0"), new XAttribute("DimensionOrder", "XYCZT"),
            new XAttribute("Type", "uint16"), new XAttribute("SizeX", side), new XAttribute("SizeY", side),
            new XAttribute("SizeZ", 1), new XAttribute("SizeC", 1), new XAttribute("SizeT", 1),
            new XElement(Ome + "Channel", new XAttribute("ID", "Channel:0:0"), new XAttribute("SamplesPerPixel", 1)),
            new XElement(Ome + "TiffData", new XAttribute("IFD", 0), new XAttribute("PlaneCount", 1)));
        var metadata = new XElement(Ome + "OME", new XElement(Ome + "Image", new XAttribute("ID", "Image:0"), pixels));
        using (var tiff = Tiff.Open(source, "w8l") ?? throw new IOException("Could not create the sparse BigTIFF fixture."))
        {
            Require(tiff.SetField(TiffTag.IMAGEWIDTH, side) && tiff.SetField(TiffTag.IMAGELENGTH, side) &&
                tiff.SetField(TiffTag.TILEWIDTH, tileSide) && tiff.SetField(TiffTag.TILELENGTH, tileSide) &&
                tiff.SetField(TiffTag.BITSPERSAMPLE, 16) && tiff.SetField(TiffTag.SAMPLESPERPIXEL, 1) &&
                tiff.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK) && tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG) &&
                tiff.SetField(TiffTag.COMPRESSION, Compression.DEFLATE) &&
                tiff.SetField(TiffTag.IMAGEDESCRIPTION, metadata.ToString(SaveOptions.DisableFormatting)),
                "Could not configure the sparse BigTIFF fixture.");
            // Only the leading tiles are needed. Each export stops as soon as its first block has been written.
            var tile = new byte[tileSide * tileSide * sizeof(ushort)];
            Array.Fill(tile, (byte)42);
            for (int y = 0; y < 2 * tileSide; y += tileSide)
            for (int x = 0; x < side; x += tileSide)
                Require(tiff.WriteEncodedTile(tiff.ComputeTile(x, y, 0, 0), tile, tile.Length) > 0,
                    "Could not populate the leading tiles of the sparse BigTIFF fixture.");
            Require(tiff.WriteDirectory(), "Could not finalize the sparse BigTIFF fixture.");
        }

        var review = await OpenCameraReviewAsync(source);
        foreach (var (suffix, pyramidal, phase) in new[]
        {
            (".ome.zarr", false, "Writing full-resolution Zarr pixels"),
            (".ome.tif", false, "Writing full-resolution TIFF pixels"),
            ("-pyramid.ome.tif", true, "Writing full-resolution TIFF tiles")
        })
        {
            string destination = Path.Combine(directory, "canceled-large-plane" + suffix);
            using var cancel = new CancellationTokenSource();
            long copied = 0;
            var progress = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
            {
                if (!update.Message.StartsWith(phase, StringComparison.Ordinal) || update.Completed == 0)
                    return;
                Require(pyramidal ? update.Completed == 1 : update.Total == planePixels && update.Completed <= (long)side * tileSide,
                    "The exporter read more than a strip before reporting the first full-resolution write.");
                var staging = Directory.EnumerateDirectories(directory, ".bioimager-*").Single();
                if (suffix.EndsWith(".zarr", StringComparison.Ordinal))
                    Require(Directory.Exists(Path.Combine(staging, "0", "c")), "The first row block did not reach the Zarr array.");
                else
                    Require(File.Exists(Path.Combine(staging, "export.tif")), "The staged TIFF was unavailable during the first block write.");
                copied = update.Completed;
                cancel.Cancel();
            });
            try
            {
                await ExportSavedCameraImageAsync(review, destination, progress, cancel.Token, pyramidal);
                throw new InvalidOperationException("The large TIFF export ignored cancellation during the first row block.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Require(copied > 0 && !Path.Exists(destination) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "The large TIFF export left staging data after canceling inside a plane.");
            }
        }
        Console.WriteLine("PASS a TIFF plane larger than a managed buffer writes bounded Zarr, TIFF, and pyramidal TIFF blocks and cancels inside the plane.");
    }
}
