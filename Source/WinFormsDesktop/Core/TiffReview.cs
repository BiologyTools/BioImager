using System.Text;
using System.Xml;
using System.Xml.Linq;
using BitMiracle.LibTiff.Classic;
using Orientation = BitMiracle.LibTiff.Classic.Orientation;

namespace BioImager.Desktop;

internal sealed class TiffReview
{
    private readonly string path;
    private readonly string dimensionOrder;
    private readonly int imageWidth;
    private readonly int imageHeight;
    private readonly Dictionary<int, PlaneDetails> planes = [];
    private readonly double? nominalInterval;

    private readonly record struct PlaneDetails(double? Elapsed, double? Exposure, double? Focus);

    internal IReadOnlyList<string> Channels { get; }
    internal int SizeZ { get; }
    internal int SizeT { get; }
    internal string PlaneLabel { get; }

    internal TiffReview(string path)
    {
        this.path = path;
        using var tiff = OpenTiff();
        int directories = tiff.NumberOfDirectories();
        imageWidth = Field(tiff, TiffTag.IMAGEWIDTH);
        imageHeight = Field(tiff, TiffTag.IMAGELENGTH);
        if (directories <= 0 || imageWidth <= 0 || imageHeight <= 0)
            throw new InvalidDataException("This TIFF has no readable images.");

        var root = ReadOme(tiff);
        if (root is null)
        {
            SizeZ = directories;
            SizeT = 1;
            Channels = ["Image"];
            PlaneLabel = "Page";
            dimensionOrder = "XYCZT";
            return;
        }

        XNamespace ome = root.Name.Namespace;
        var pixels = root.Element(ome + "Image")?.Element(ome + "Pixels")
            ?? throw new InvalidDataException("The OME-TIFF has no image metadata.");
        var mappings = pixels.Elements(ome + "TiffData").ToArray();
        if (root.Elements(ome + "Image").Skip(1).Any())
            throw new NotSupportedException("The review window supports one image series per OME-TIFF.");

        SizeZ = (int?)pixels.Attribute("SizeZ") ?? 0;
        SizeT = (int?)pixels.Attribute("SizeT") ?? 0;
        Channels = pixels.Elements(ome + "Channel")
            .Select((channel, index) => (string?)channel.Attribute("Name") is { Length: > 0 } name
                ? name : $"Channel {index + 1}")
            .ToArray();
        PlaneLabel = "Z";
        dimensionOrder = (string?)pixels.Attribute("DimensionOrder") ?? "";
        if (SizeZ <= 0 || SizeT <= 0 || Channels.Count == 0 ||
            (int?)pixels.Attribute("SizeX") != imageWidth || (int?)pixels.Attribute("SizeY") != imageHeight)
            throw new InvalidDataException("The OME-TIFF image dimensions are invalid.");

        int count = checked(SizeZ * SizeT * Channels.Count);
        if (dimensionOrder is not ("XYCZT" or "XYCTZ" or "XYZCT" or "XYZTC" or "XYTCZ" or "XYTZC") ||
            mappings.Length != 1 || mappings[0].HasElements || Index(mappings[0], "IFD") != 0 ||
            Index(mappings[0], "FirstZ") != 0 || Index(mappings[0], "FirstC") != 0 ||
            Index(mappings[0], "FirstT") != 0 || (int?)mappings[0].Attribute("PlaneCount") is int planned && planned != count)
            throw new NotSupportedException("The review window requires a single OME-TIFF with contiguous planes.");

        if (count > directories)
            throw new InvalidDataException("The OME-TIFF is missing one or more planes.");

        nominalInterval = ReadSeconds(pixels, "TimeIncrement");
        foreach (var plane in pixels.Elements(ome + "Plane"))
        {
            int z = (int?)plane.Attribute("TheZ") ?? -1;
            int c = (int?)plane.Attribute("TheC") ?? -1;
            int t = (int?)plane.Attribute("TheT") ?? -1;
            if ((uint)z >= SizeZ || (uint)c >= Channels.Count || (uint)t >= SizeT)
                continue;
            planes[GetPage(z, c, t)] = new PlaneDetails(
                ReadSeconds(plane, "DeltaT"), ReadSeconds(plane, "ExposureTime"),
                (string?)plane.Attribute("PositionZUnit") == "µm" ? ReadNumber(plane, "PositionZ") : null);
        }
    }

    internal double PlaybackDelay(int z, int c, int t)
    {
        var current = planes.GetValueOrDefault(GetPage(z, c, t));
        var next = planes.GetValueOrDefault(GetPage(z, c, t + 1));
        if (current.Elapsed is >= 0 && next.Elapsed > current.Elapsed)
            return next.Elapsed.Value - current.Elapsed.Value;
        return nominalInterval is > 0 ? nominalInterval.Value : 1;
    }

    internal string Describe(int z, int c, int t)
    {
        var plane = planes.GetValueOrDefault(GetPage(z, c, t));
        var values = new List<string>(3);
        if (plane.Elapsed is double elapsed)
            values.Add($"Elapsed {elapsed:G6} s");
        if (plane.Exposure is double exposure)
            values.Add($"Exposure {exposure * 1000:G6} ms");
        if (plane.Focus is double focus)
            values.Add($"Focus {focus:G6} µm");
        return string.Join(" · ", values);
    }

    internal (byte[] Rgb, int Width, int Height) Render(int z, int c, int t, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var tiff = OpenTiff();
        short page = checked((short)GetPage(z, c, t));
        if (!tiff.SetDirectory(page))
            throw new InvalidDataException("Could not read the selected TIFF plane.");
        if (Field(tiff, TiffTag.IMAGEWIDTH) != imageWidth || Field(tiff, TiffTag.IMAGELENGTH) != imageHeight)
            throw new NotSupportedException("The TIFF pages must have matching dimensions.");

        SelectPreviewLevel(tiff, page);
        int sourceWidth = Field(tiff, TiffTag.IMAGEWIDTH);
        int sourceHeight = Field(tiff, TiffTag.IMAGELENGTH);
        int samples = Field(tiff, TiffTag.SAMPLESPERPIXEL, 1);
        int bits = Field(tiff, TiffTag.BITSPERSAMPLE, 1);
        var format = (SampleFormat)Field(tiff, TiffTag.SAMPLEFORMAT, (int)SampleFormat.UINT);
        var photometric = (Photometric)Field(tiff, TiffTag.PHOTOMETRIC);
        var planar = (PlanarConfig)Field(tiff, TiffTag.PLANARCONFIG, (int)PlanarConfig.CONTIG);
        var orientation = (Orientation)Field(tiff, TiffTag.ORIENTATION, (int)Orientation.TOPLEFT);
        bool supportedFormat = (format == SampleFormat.UINT && bits is 8 or 16) ||
            (format == SampleFormat.IEEEFP && bits == 32 && samples == 1);
        if (!supportedFormat || orientation != Orientation.TOPLEFT || planar != PlanarConfig.CONTIG ||
            !(samples == 1 && photometric == Photometric.MINISBLACK || samples == 3 && photometric == Photometric.RGB))
            throw new NotSupportedException("Review supports top-left grayscale TIFF and interleaved RGB TIFF with 8-bit, 16-bit, or grayscale float samples.");

        var (width, height) = ImagePreview.DisplayDimensions(sourceWidth, sourceHeight);
        int sampleBytes = bits / 8;
        var reduced = ReadReducedPlane(tiff, sourceWidth, sourceHeight, width, height, samples * sampleBytes, token);
        var frame = new MicroManagerImage(width, height, sampleBytes, samples, bits,
            format == SampleFormat.IEEEFP, [reduced]);
        token.ThrowIfCancellationRequested();
        return ImagePreview.Create(frame, 0);
    }

    private void SelectPreviewLevel(Tiff tiff, short page)
    {
        if (tiff.GetField(TiffTag.SUBIFD) is not { Length: > 1 } field ||
            field[1].TolongArray() is not { Length: > 0 } offsets)
            return;

        var (width, height) = ImagePreview.DisplayDimensions(imageWidth, imageHeight);
        int smallest = Math.Max(imageWidth, imageHeight);
        long selected = 0;
        foreach (long offset in offsets)
        {
            if (offset <= 0 || !tiff.SetSubDirectory(offset))
                continue;

            int levelWidth = Field(tiff, TiffTag.IMAGEWIDTH);
            int levelHeight = Field(tiff, TiffTag.IMAGELENGTH);
            int edge = Math.Max(levelWidth, levelHeight);
            if (levelWidth >= width && levelHeight >= height && edge < smallest)
            {
                selected = offset;
                smallest = edge;
            }
        }

        if (!(selected == 0 ? tiff.SetDirectory(page) : tiff.SetSubDirectory(selected)))
            throw new InvalidDataException("Could not select the TIFF preview resolution.");
    }

    private byte[] ReadReducedPlane(Tiff tiff, int sourceWidth, int sourceHeight, int width, int height,
        int pixelBytes, CancellationToken token)
    {
        var preview = new byte[checked(width * height * pixelBytes)];
        bool tiled = tiff.IsTiled();
        int blockWidth = tiled ? Field(tiff, TiffTag.TILEWIDTH) : sourceWidth;
        int blockHeight = tiled ? Field(tiff, TiffTag.TILELENGTH) : Field(tiff, TiffTag.ROWSPERSTRIP, sourceHeight);
        if (!tiled && (blockHeight <= 0 || blockHeight > sourceHeight))
            blockHeight = sourceHeight;
        int blockBytes = tiled ? tiff.TileSize() : tiff.StripSize();
        if (blockWidth <= 0 || blockHeight <= 0 || blockBytes <= 0)
            throw new InvalidDataException("The TIFF contains an invalid strip or tile size.");
        var block = new byte[blockBytes];
        int rowBytes = checked(blockWidth * pixelBytes);

        for (int y = 0; y < height;)
        {
            int sourceY = SourceIndex(y, sourceHeight, height);
            int blockY = sourceY / blockHeight * blockHeight;
            int endY = EndOfBlock(blockY, blockHeight, sourceHeight, height);
            for (int x = 0; x < width;)
            {
                token.ThrowIfCancellationRequested();
                int sourceX = SourceIndex(x, sourceWidth, width);
                int blockX = sourceX / blockWidth * blockWidth;
                int endX = EndOfBlock(blockX, blockWidth, sourceWidth, width);
                int read = tiled
                    ? tiff.ReadEncodedTile(tiff.ComputeTile(blockX, blockY, 0, 0), block, 0, block.Length)
                    : tiff.ReadEncodedStrip(tiff.ComputeStrip(blockY, 0), block, 0, block.Length);
                int lastRow = SourceIndex(endY - 1, sourceHeight, height) - blockY;
                int lastColumn = SourceIndex(endX - 1, sourceWidth, width) - blockX;
                if (read < checked(lastRow * rowBytes + (lastColumn + 1) * pixelBytes))
                    throw new InvalidDataException("The TIFF ended inside a strip or tile.");

                for (int outputY = y; outputY < endY; outputY++)
                {
                    int fromRow = (SourceIndex(outputY, sourceHeight, height) - blockY) * rowBytes;
                    for (int outputX = x; outputX < endX; outputX++)
                    {
                        int fromColumn = (SourceIndex(outputX, sourceWidth, width) - blockX) * pixelBytes;
                        int destination = (outputY * width + outputX) * pixelBytes;
                        block.AsSpan(fromRow + fromColumn, pixelBytes).CopyTo(preview.AsSpan(destination, pixelBytes));
                    }
                }
                x = endX;
            }
            y = endY;
        }
        return preview;
    }

    private static int SourceIndex(int index, int original, int reduced) => (int)((long)index * original / reduced);

    private static int EndOfBlock(int start, int blockSize, int original, int reduced) =>
        (int)Math.Min(reduced, (((long)start + blockSize) * reduced + original - 1) / original);

    private int GetPage(int z, int c, int t)
    {
        if ((uint)z >= SizeZ || (uint)c >= Channels.Count || (uint)t >= SizeT)
            throw new ArgumentOutOfRangeException(nameof(z), $"Plane Z{z}, C{c}, T{t} is outside this TIFF.");

        int page = 0;
        int stride = 1;
        foreach (char axis in dimensionOrder.AsSpan(2))
        {
            var (index, size) = axis switch
            {
                'Z' => (z, SizeZ),
                'C' => (c, Channels.Count),
                _ => (t, SizeT)
            };
            page += index * stride;
            stride *= size;
        }
        return page;
    }

    private Tiff OpenTiff() => Tiff.Open(path, "r") ?? throw new IOException("Could not open the TIFF.");

    private static int Field(Tiff tiff, TiffTag tag, int fallback = 0) =>
        tiff.GetField(tag)?[0].ToInt() ?? fallback;

    private static int Index(XElement element, string name) => (int?)element.Attribute(name) ?? 0;

    private static XElement? ReadOme(Tiff tiff)
    {
        if (tiff.GetField(TiffTag.IMAGEDESCRIPTION)?[0].ToByteArray() is not byte[] data)
            return null;

        string description = Encoding.UTF8.GetString(data).TrimStart('\uFEFF').TrimEnd('\0');
        if (!description.TrimStart().StartsWith('<'))
            return null;

        using var text = new StringReader(description);
        using var xml = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var root = XElement.Load(xml);
        return root.Name.LocalName == "OME" ? root : null;
    }

    private static double? ReadNumber(XElement element, string name) =>
        (double?)element.Attribute(name) is double value && double.IsFinite(value) ? value : null;

    private static double? ReadSeconds(XElement element, string name)
    {
        double? value = ReadNumber(element, name);
        double? seconds = (string?)element.Attribute(name + "Unit") switch
        {
            null or "s" => value,
            "ms" => value / 1000,
            "µs" => value / 1_000_000,
            "min" => value * 60,
            "h" => value * 3600,
            _ => null
        };
        return seconds is double number && double.IsFinite(number) ? number : null;
    }
}
