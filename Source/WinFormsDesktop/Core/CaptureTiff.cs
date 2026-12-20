using System.Text;
using System.Xml.Linq;
using BitMiracle.LibTiff.Classic;

namespace BioImager.Desktop;

internal readonly record struct CapturedFrame(MicroManagerImage Image, double? PositionZ, TimeSpan? Elapsed);

internal static class CaptureTiff
{
    private static readonly XNamespace Ome = "http://www.openmicroscopy.org/Schemas/OME/2016-06";

    internal static void Save(MicroManagerImage image, string path)
    {
        WriteStaged(path, temporary =>
        {
            using var tiff = OpenWriter(temporary, image, 1);
            WriteFrame(tiff, image, default);
            return image;
        }, default);
    }

    internal static MicroManagerImage SaveSeries(string path, CameraSeries series,
        IEnumerable<CapturedFrame> frames, double pixelSize, double exposure,
        Action<int>? progress, CancellationToken cancellationToken)
    {
        int frameCount = series.CaptureCount;
        return WriteStaged(path, temporary =>
        {
            using var planes = frames.GetEnumerator();
            cancellationToken.ThrowIfCancellationRequested();
            if (!planes.MoveNext())
                throw new InvalidDataException("The acquisition contains no camera images.");

            var first = planes.Current.Image;
            var pixels = CreateSeriesPixels(first, series, pixelSize);
            MicroManagerImage last;
            using (var tiff = OpenWriter(temporary, first, frameCount))
            {
                for (int index = 0; index < frameCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (index > 0 && !planes.MoveNext())
                        throw new InvalidDataException("The camera returned fewer frames than planned.");

                    var (image, measuredZ, elapsed) = planes.Current;
                    if (image.Width != first.Width || image.Height != first.Height ||
                        image.Channels.Length != first.Channels.Length || image.SamplesPerPixel != first.SamplesPerPixel ||
                        image.SampleBytes != first.SampleBytes || image.BitDepth != first.BitDepth ||
                        image.IsFloat != first.IsFloat)
                        throw new InvalidDataException("The camera changed its image layout during acquisition.");

                    WriteFrame(tiff, image, cancellationToken);
                    var (z, t) = series.GetCoordinates(index);
                    for (int c = 0; c < image.Channels.Length; c++)
                        AddPlane(pixels, z, c, t, measuredZ, elapsed, exposure);
                    progress?.Invoke(index + 1);
                }

                last = planes.Current.Image;
                if (planes.MoveNext())
                    throw new InvalidDataException("The camera returned more frames than planned.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var metadata = new XElement(Ome + "OME", new XElement(Ome + "Image",
                new XAttribute("ID", "Image:0"), new XAttribute("Name", Path.GetFileName(path)), pixels));
            string description = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + metadata.ToString(SaveOptions.DisableFormatting);
            // LibTiff.NET encodes TIFF strings as Latin-1. Retain the XML's UTF-8 bytes.
            string utf8Tag = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(description));
            using var update = Tiff.Open(temporary, "r+")
                ?? throw new IOException("Could not reopen the OME-TIFF series.");
            if (!update.SetDirectory(0) || !update.SetField(TiffTag.IMAGEDESCRIPTION, utf8Tag) || !update.RewriteDirectory())
                throw new IOException("Could not save the OME-TIFF metadata.");
            return last;
        }, cancellationToken);
    }

    private static MicroManagerImage WriteStaged(string path, Func<string, MicroManagerImage> write,
        CancellationToken cancellationToken)
    {
        string destination = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".bioimager-{Guid.NewGuid():N}.tif");
        try
        {
            var result = write(temporary);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            return result;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static Tiff OpenWriter(string path, MicroManagerImage image, int frames)
    {
        double totalBytes = (double)image.Channels[0].Length * image.Channels.Length * frames;
        return Tiff.Open(path, totalBytes >= 2L * 1024 * 1024 * 1024 ? "w8l" : "wl")
            ?? throw new IOException("Could not create the TIFF file.");
    }

    private static void WriteFrame(Tiff tiff, MicroManagerImage image, CancellationToken cancellationToken)
    {
        int stride = checked(image.Width * image.SampleBytes * image.SamplesPerPixel);
        foreach (byte[] plane in image.Channels)
        {
            if (plane.Length != checked(stride * image.Height))
                throw new InvalidDataException("The camera buffer does not match the image layout.");

            if (!tiff.SetField(TiffTag.IMAGEWIDTH, image.Width) ||
                !tiff.SetField(TiffTag.IMAGELENGTH, image.Height) ||
                !tiff.SetField(TiffTag.BITSPERSAMPLE, image.SampleBytes * 8) ||
                !tiff.SetField(TiffTag.SAMPLESPERPIXEL, image.SamplesPerPixel) ||
                !tiff.SetField(TiffTag.PHOTOMETRIC, image.SamplesPerPixel == 3 ? Photometric.RGB : Photometric.MINISBLACK) ||
                !tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG) ||
                !tiff.SetField(TiffTag.SAMPLEFORMAT, image.IsFloat ? SampleFormat.IEEEFP : SampleFormat.UINT) ||
                !tiff.SetField(TiffTag.ROWSPERSTRIP, tiff.DefaultStripSize(0)))
                throw new IOException("Could not initialize the TIFF image.");

            for (int row = 0; row < image.Height; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!tiff.WriteScanline(plane, row * stride, row, 0))
                    throw new IOException($"Could not write TIFF row {row}.");
            }
            if (!tiff.WriteDirectory())
                throw new IOException("Could not finish the TIFF image.");
        }
    }

    private static XElement CreateSeriesPixels(MicroManagerImage image, CameraSeries series, double pixelSize)
    {
        int channels = image.Channels.Length;
        int samples = image.SamplesPerPixel;
        string type = image.IsFloat ? "float" : image.SampleBytes == 1 ? "uint8" : "uint16";
        var pixels = new XElement(Ome + "Pixels",
            new XAttribute("ID", "Pixels:0"), new XAttribute("DimensionOrder", "XYCZT"),
            new XAttribute("Type", type), new XAttribute("Interleaved", samples > 1),
            new XAttribute("SizeX", image.Width), new XAttribute("SizeY", image.Height),
            new XAttribute("SizeZ", series.SizeZ), new XAttribute("SizeC", checked(channels * samples)),
            new XAttribute("SizeT", series.SizeT));
        if (double.IsFinite(pixelSize) && pixelSize > 0)
        {
            pixels.Add(new XAttribute("PhysicalSizeX", pixelSize), new XAttribute("PhysicalSizeXUnit", "µm"),
                new XAttribute("PhysicalSizeY", pixelSize), new XAttribute("PhysicalSizeYUnit", "µm"));
        }
        if (series.SizeZ > 1)
            pixels.Add(new XAttribute("PhysicalSizeZ", series.ZSpacing), new XAttribute("PhysicalSizeZUnit", "µm"));
        for (int c = 0; c < channels; c++)
        {
            pixels.Add(new XElement(Ome + "Channel", new XAttribute("ID", $"Channel:0:{c}"),
                new XAttribute("SamplesPerPixel", samples)));
        }
        pixels.Add(new XElement(Ome + "TiffData", new XAttribute("IFD", 0),
            new XAttribute("PlaneCount", checked(series.CaptureCount * channels))));
        return pixels;
    }

    private static void AddPlane(XElement pixels, int z, int c, int t, double? position,
        TimeSpan? elapsed, double exposure)
    {
        var plane = new XElement(Ome + "Plane", new XAttribute("TheZ", z),
            new XAttribute("TheC", c), new XAttribute("TheT", t));
        if (position is { } measuredZ)
        {
            if (!double.IsFinite(measuredZ))
                throw new InvalidDataException("The focus stage returned an invalid Z position.");
            plane.Add(new XAttribute("PositionZ", measuredZ), new XAttribute("PositionZUnit", "µm"));
        }
        if (elapsed is { } time)
            plane.Add(new XAttribute("DeltaT", time.TotalSeconds), new XAttribute("DeltaTUnit", "s"));
        if (double.IsFinite(exposure) && exposure > 0)
            plane.Add(new XAttribute("ExposureTime", exposure), new XAttribute("ExposureTimeUnit", "ms"));
        pixels.Add(plane);
    }
}
