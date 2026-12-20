extern alias BioGTKExport;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AForge;
using BioLib;
using BitMiracle.LibTiff.Classic;
using Exporter = BioGTKExport::BioLib.Zarr;
using OmeZarrReader = ZarrNET.Core.OmeZarrReader;

namespace BioImager.ZarrExportRegression;

internal static class TiffInterop
{
    private const int Width = 603;
    private const int Height = 519;
    private const int Slices = 2;
    private const int Times = 3;
    private const int Levels = 3;

    internal static async Task CheckFixturesAsync(string directory, string? exports)
    {
        await CheckDescriptionlessTiffAsync();
        await CheckImageJTiffTimingAsync();
        if (Directory.Exists(Path.Combine(directory, "camera-exports")))
            await CameraExportInterop.CheckFixturesAsync(directory);
        var fixtures = new[]
        {
            (Name: "mono8", Format: PixelFormat.Format8bppIndexed, Channels: 3, Samples: 1, SampleBytes: 1),
            (Name: "mono16", Format: PixelFormat.Format16bppGrayScale, Channels: 3, Samples: 1, SampleBytes: 2),
            (Name: "mono16-ms", Format: PixelFormat.Format16bppGrayScale, Channels: 3, Samples: 1, SampleBytes: 2),
            (Name: "mono16-big", Format: PixelFormat.Format16bppGrayScale, Channels: 3, Samples: 1, SampleBytes: 2),
            (Name: "mono16-interval", Format: PixelFormat.Format16bppGrayScale, Channels: 3, Samples: 1, SampleBytes: 2),
            (Name: "rgb8", Format: PixelFormat.Format24bppRgb, Channels: 2, Samples: 3, SampleBytes: 1),
            (Name: "rgb16", Format: PixelFormat.Format48bppRgb, Channels: 2, Samples: 3, SampleBytes: 2)
        };
        foreach (var fixture in fixtures)
        {
            string path = Path.Combine(directory, fixture.Name + ".ome.tif");
            try
            {
                await CheckPyramidAsync(path, fixture.Format, fixture.Channels, fixture.Samples, fixture.SampleBytes,
                    expectBigTiff: fixture.Name == "mono16-big", expectMeasuredTiming: fixture.Name != "mono16-interval");
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"Unable to verify {path}. {ex.Message}", ex);
            }
        }
        using var channelTiming = await BioImage.OpenFile(Path.Combine(directory, "mono16-channel-timing.ome.tif"),
            0, false, false, false, 0, 0, 0, 0) ?? throw new InvalidDataException("BioLib could not open the channel timing fixture.");
        var channelOrigin = channelTiming.Volume.Location;
        Require(Close(channelOrigin.X, 123.25) && Close(channelOrigin.Y, -77.5) && channelOrigin.Z == 0,
            "The TIFF viewer did not convert the measured stage axes or used a reference-frame Z as microns.");
        var delayed = channelTiming.GetPlaneMetadata(new ZCT(1, 1, 1));
        Require(delayed != null && Close(delayed.Location.X, 171.25) && Close(delayed.Location.Y, -22.5) &&
            Close(delayed.Location.Z, 62.75), "The TIFF viewer did not convert the mixed-unit plane position.");
        await CheckZarrConversionAsync(channelTiming, 1, 2, expectMeasuredTiming: true, channelSpecific: true, nominalInterval: 0.25);
        using var globalTiming = await BioImage.OpenFile(Path.Combine(directory, "mono16-global-interval.ome.tif"),
            0, false, false, false, 0, 0, 0, 0) ?? throw new InvalidDataException("BioLib could not open the global interval fixture.");
        await CheckZarrConversionAsync(globalTiming, 1, 2, expectMeasuredTiming: false, nominalInterval: 0.125, requestedInterval: null);
        string mosaic = Path.Combine(directory, "partial-mosaic.ome.tif");
        using var scan = await BioImage.OpenFile(mosaic, 0, false, false, false, 0, 0, 0, 0)
            ?? throw new InvalidDataException("BioLib could not open the partial OME-TIFF mosaic.");
        await AcquisitionMetadataCsvRegression.CheckMosaicAsync(scan);
        await FieldInterop.CheckFixturesAsync(directory, scan, ".ome.tif");
        await CheckMosaicConversionAsync(scan, exports);
    }

    private static async Task CheckDescriptionlessTiffAsync()
    {
        const int width = 32, height = 17, planes = 2;
        const double pixelX = 0.2, pixelY = 0.25;
        byte[][] expected = Enumerable.Range(0, planes).Select(z => Enumerable.Range(0, width * height)
            .Select(i => (byte)(i / width + 3 * (i % width) + 71 * z)).ToArray()).ToArray();
        var fixtures = new (string Name, bool Big, ResUnit? Unit, double? MicronsPerUnit)[]
        {
            ("ordinary", false, null, null),
            ("centimeter", false, ResUnit.CENTIMETER, 10_000),
            ("inch", true, ResUnit.INCH, 25_400),
            ("default-inch", false, null, 25_400)
        };
        var workspace = Directory.CreateTempSubdirectory("BioGTK-TiffWithoutDescription-");
        bool passed = false;
        try
        {
            foreach (var (name, big, unit, micronsPerUnit) in fixtures)
            {
                string path = Path.Combine(workspace.FullName, name + (big ? ".TiFF" : ".tif"));
                using (var tiff = Tiff.Open(path, big ? "w8l" : "wl")
                    ?? throw new InvalidDataException("Could not create an ordinary TIFF fixture."))
                {
                    foreach (var pixels in expected)
                    {
                        tiff.SetField(TiffTag.IMAGEWIDTH, width);
                        tiff.SetField(TiffTag.IMAGELENGTH, height);
                        tiff.SetField(TiffTag.BITSPERSAMPLE, 8);
                        if (!big)
                            tiff.SetField(TiffTag.SAMPLESPERPIXEL, 1);
                        tiff.SetField(TiffTag.COMPRESSION, Compression.NONE);
                        tiff.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK);
                        tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
                        tiff.SetField(TiffTag.ROWSPERSTRIP, height);
                        if (unit.HasValue)
                            tiff.SetField(TiffTag.RESOLUTIONUNIT, unit.Value);
                        if (micronsPerUnit is double factor)
                        {
                            tiff.SetField(TiffTag.XRESOLUTION, factor / pixelX);
                            tiff.SetField(TiffTag.YRESOLUTION, factor / pixelY);
                        }
                        Require(tiff.WriteEncodedStrip(0, pixels, 0, pixels.Length) == pixels.Length && tiff.WriteDirectory(),
                            "Could not write the ordinary TIFF page.");
                    }
                }

                using (var fixture = Tiff.Open(path, "r") ?? throw new InvalidDataException("Could not reopen the ordinary TIFF fixture."))
                {
                    Require(fixture.GetField(TiffTag.IMAGEDESCRIPTION) == null, "The ordinary TIFF fixture has a description tag.");
                    if (!unit.HasValue)
                        Require(fixture.GetField(TiffTag.RESOLUTIONUNIT) == null, "The fixture unexpectedly declares a resolution unit.");
                }
                Require(!BioImage.isOME(path) && !BioImage.isOMESeries(path) && BioImage.OpenXML(path) == null,
                    "An ordinary TIFF without a description reported OME metadata.");
                using var image = await BioImage.OpenFile(path, 0, false, false, false, 0, 0);
                Require(image.SizeX == width && image.SizeY == height && image.SizeZ == planes && image.SizeC == 1 && image.SizeT == 1 &&
                    image.Resolutions[0].PixelFormat == PixelFormat.Format8bppIndexed && image.Buffers.Count == planes,
                    "Opening the descriptionless TIFF changed its page count, dimensions or pixel format.");
                for (int z = 0; z < planes; z++)
                    Require(image.Buffers[image.GetFrameIndex(z, 0, 0)].Bytes.SequenceEqual(expected[z]),
                        $"Opening the descriptionless TIFF changed plane {z + 1}.");

                if (micronsPerUnit.HasValue)
                    Require(Close(image.PhysicalSizeX, pixelX) && Close(image.PhysicalSizeY, pixelY),
                        $"The {name} TIFF imported as {image.PhysicalSizeX:R} × {image.PhysicalSizeY:R} µm/px, expected {pixelX:R} × {pixelY:R}.");

                string target = Path.Combine(workspace.FullName, name + (big ? ".ome.btf" : ".ome.tif"));
                await CameraExportInterop.SaveOmeTiffAsync(image, target);
                using var saved = big ? OpenBigTiffWithBitMiracle(target) : Tiff.Open(target, "r")
                    ?? throw new InvalidDataException("Could not reopen the exported TIFF.");
                Require(saved.NumberOfDirectories() == planes, "Re-export omitted an ordinary TIFF page.");
                var row = new byte[width];
                for (short z = 0; z < planes; z++)
                {
                    Require(saved.SetDirectory(z), $"The re-export did not contain plane {z + 1}.");
                    for (int y = 0; y < height; y++)
                        Require(saved.ReadScanline(row, y) && row.AsSpan().SequenceEqual(expected[z].AsSpan(y * width, width)),
                            $"The re-export changed plane {z + 1}, row {y + 1}.");
                }

                if (micronsPerUnit.HasValue)
                    await CheckOrdinaryTiffCalibrationExportsAsync(image, target, Path.Combine(workspace.FullName, name), pixelX, pixelY);
            }
            passed = true;
            Console.WriteLine("PASS ordinary TIFF and BigTIFF without descriptions open and re-export every original pixel.");
            Console.WriteLine("PASS inch and centimeter TIFF calibration, including the default inch unit, survives OME-TIFF and OME-Zarr v2/v3 export in microns.");
        }
        finally
        {
            if (passed)
                workspace.Delete(recursive: true);
            else
                Console.WriteLine($"Descriptionless TIFF fixtures retained in {workspace.FullName}.");
        }
    }

    private static async Task CheckOrdinaryTiffCalibrationExportsAsync(BioImage source, string omeTiff, string outputBase,
        double pixelX, double pixelY)
    {
        var root = CameraExportInterop.ReadTiffXml(omeTiff).Root!;
        XNamespace ome = root.Name.Namespace;
        var pixels = root.Element(ome + "Image")!.Element(ome + "Pixels")!;
        Require((string?)pixels.Attribute("PhysicalSizeXUnit") == "µm" && (string?)pixels.Attribute("PhysicalSizeYUnit") == "µm" &&
            Close((double)pixels.Attribute("PhysicalSizeX")!, pixelX) && Close((double)pixels.Attribute("PhysicalSizeY")!, pixelY),
            "OME-TIFF export changed the ordinary TIFF's spatial calibration in microns.");

        string v3 = outputBase + "-v3.ome.zarr";
        string v2 = outputBase + "-v2.ome.zarr";
        await Task.Run(() => Exporter.SaveZarr(source, v3, includeV2: true));
        Program.CopyV2Layout(v3, v2, levelCount: 1);
        foreach (string path in new[] { v3, v2 })
        {
            using var reopened = await BioImage.OpenFile(path, 0, false, false, false, 0, 0);
            var multiscale = ReadMultiscale(reopened.zarrReader.RawAttributes!.Value);
            var axes = multiscale.GetProperty("axes");
            var scale = multiscale.GetProperty("datasets")[0].GetProperty("coordinateTransformations")[0].GetProperty("scale");
            Require(axes[4].GetProperty("unit").GetString() == "micrometer" && axes[3].GetProperty("unit").GetString() == "micrometer" &&
                Close(scale[4].GetDouble(), pixelX) && Close(scale[3].GetDouble(), pixelY) &&
                Close(reopened.PhysicalSizeX, pixelX) && Close(reopened.PhysicalSizeY, pixelY),
                "OME-Zarr export changed the ordinary TIFF's spatial calibration in microns.");
        }
    }

    private static async Task CheckImageJTiffTimingAsync()
    {
        const int width = 32, height = 17, slices = 2, channels = 2, timepoints = 3;
        const double spacing = 1.5, interval = 0.25;
        const string description = "ImageJ=1.54f\nimages=12\nchannels=2\nslices=2\nframes=3\nunit=micron\n" +
            "zunit=nm\nspacing=1500\ntunit=ms\nfinterval=250\n";
        var workspace = Directory.CreateTempSubdirectory("BioGTK-ImageJ-Timing-");
        try
        {
            string path = Path.Combine(workspace.FullName, "imagej.tif");
            using (var tiff = Tiff.Open(path, "wl") ?? throw new InvalidDataException("Could not create the ImageJ TIFF fixture."))
            {
                for (int t = 0; t < timepoints; t++)
                for (int z = 0; z < slices; z++)
                for (int c = 0; c < channels; c++)
                {
                    tiff.SetField(TiffTag.IMAGEWIDTH, width);
                    tiff.SetField(TiffTag.IMAGELENGTH, height);
                    tiff.SetField(TiffTag.BITSPERSAMPLE, 8);
                    tiff.SetField(TiffTag.SAMPLESPERPIXEL, 1);
                    tiff.SetField(TiffTag.COMPRESSION, Compression.NONE);
                    tiff.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK);
                    tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
                    tiff.SetField(TiffTag.ROWSPERSTRIP, height);
                    tiff.SetField(TiffTag.RESOLUTIONUNIT, ResUnit.NONE);
                    tiff.SetField(TiffTag.XRESOLUTION, 5d);
                    tiff.SetField(TiffTag.YRESOLUTION, 4d);
                    if (z == 0 && c == 0 && t == 0)
                        tiff.SetField(TiffTag.IMAGEDESCRIPTION, description);

                    var pixels = new byte[width * height];
                    Array.Fill(pixels, Marker(z, c, t));
                    Require(tiff.WriteEncodedStrip(0, pixels, 0, pixels.Length) == pixels.Length && tiff.WriteDirectory(),
                        "Could not write an ImageJ TIFF plane.");
                }
            }

            using var source = await BioImage.OpenFile(path, 0, false, false, false, 0, 0);
            Require(Close(source.PhysicalSizeZ, spacing) && Close(source.frameInterval, interval),
                $"ImageJ imported Z spacing {source.PhysicalSizeZ:R} µm and frame interval {source.frameInterval:R} s.");
            await CheckImageAsync(source);

            string omeTiff = Path.Combine(workspace.FullName, "imagej.ome.tif");
            await CameraExportInterop.SaveOmeTiffAsync(source, omeTiff, savePlanes: false);
            var root = CameraExportInterop.ReadTiffXml(omeTiff).Root!;
            XNamespace ns = root.Name.Namespace;
            var pixelsElement = root.Element(ns + "Image")!.Element(ns + "Pixels")!;
            Require((string?)pixelsElement.Attribute("PhysicalSizeZUnit") == "µm" &&
                (string?)pixelsElement.Attribute("TimeIncrementUnit") == "s" &&
                (double?)pixelsElement.Attribute("PhysicalSizeZ") is double zSize && Close(zSize, spacing) &&
                (double?)pixelsElement.Attribute("TimeIncrement") is double intervalSeconds && Close(intervalSeconds, interval),
                "OME-TIFF did not preserve the separate ImageJ Z spacing and frame interval.");
            using (var reopened = await BioImage.OpenFile(omeTiff, 0, false, false, false, 0, 0))
                await CheckImageAsync(reopened);

            string v3 = Path.Combine(workspace.FullName, "imagej-v3.ome.zarr");
            string v2 = Path.Combine(workspace.FullName, "imagej-v2.ome.zarr");
            await Task.Run(() => Exporter.SaveZarr(source, v3, includeV2: true));
            Program.CopyV2Layout(v3, v2, levelCount: 1);
            foreach (string output in new[] { v3, v2 })
            {
                using var reopened = await BioImage.OpenFile(output, 0, false, false, false, 0, 0);
                var multiscale = ReadMultiscale(reopened.zarrReader.RawAttributes!.Value);
                var axes = multiscale.GetProperty("axes");
                var scales = multiscale.GetProperty("datasets")[0].GetProperty("coordinateTransformations")[0].GetProperty("scale");
                Require(axes[0].GetProperty("unit").GetString() == "second" && Close(scales[0].GetDouble(), interval) &&
                    axes[2].GetProperty("unit").GetString() == "micrometer" && Close(scales[2].GetDouble(), spacing),
                    "OME-Zarr did not preserve the separate ImageJ Z and T axes.");
                await CheckImageAsync(reopened);
            }
            Console.WriteLine("PASS ImageJ TIFF preserves Z spacing, playback interval, and C/Z/T planes through OME-TIFF and OME-Zarr v2/v3.");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }

        static byte Marker(int z, int c, int t) => (byte)(11 + 3 * c + 17 * z + 41 * t);

        static async Task CheckImageAsync(BioImage image)
        {
            Require(image.SizeX == width && image.SizeY == height && image.SizeZ == slices && image.SizeC == channels &&
                image.SizeT == timepoints && Close(image.PhysicalSizeX, 0.2) && Close(image.PhysicalSizeY, 0.25) &&
                Close(image.PhysicalSizeZ, spacing), "ImageJ dimensions or spatial calibration changed.");
            Require(Close(image.frameInterval, interval), "The image did not retain the frame interval used by BioImager playback.");
            for (int t = 0; t < timepoints; t++)
            for (int z = 0; z < slices; z++)
            for (int c = 0; c < channels; c++)
            {
                var coordinate = new ZCT(z, c, t);
                int frame = image.GetFrameIndex(z, c, t);
                byte[] sample = await image.GetTileBytesRaw(frame, 0, width - 1, height - 1, 1, 1, coordinate);
                Require(sample.Length == 1 && sample[0] == Marker(z, c, t), $"ImageJ data moved at Z={z}, C={c}, T={t}.");
            }
            await PlaybackTimingRegression.CheckAsync(image, interval, interval, interval, elapsedSeconds: null,
                exposureMilliseconds: null, requestedExposureMilliseconds: null, requestedIntervalSeconds: null);
        }
    }

    private static async Task CheckMosaicConversionAsync(BioImage source, string? exports)
    {
        var workspace = exports == null ? Directory.CreateTempSubdirectory("BioGTK-TiffZarrMosaic-") : Directory.CreateDirectory(exports);
        Require(!workspace.EnumerateFileSystemInfos().Any(), "Choose an empty export directory.");
        try
        {
            byte[] original;
            using (var stream = File.OpenRead(source.SourceFile))
                original = SHA256.HashData(stream);
            XDocument ome;
            using (var tiff = Tiff.Open(source.SourceFile, "r") ?? throw new IOException("Unable to read the TIFF mosaic."))
                ome = XDocument.Parse(Encoding.UTF8.GetString(tiff.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0'));
            XNamespace ns = "urn:bioimager:mosaic-fields:1";
            var sourceFields = ome.Descendants(ns + "MosaicFields").Single();
            using var plan = JsonDocument.Parse(sourceFields.Element(ns + "Plan")!.Value);
            using var checksums = ReadChecksums(ome, "PyramidChecksums");
            var sourcePixels = ome.Root!.Element(ome.Root.Name.Namespace + "Image")!.Element(ome.Root.Name.Namespace + "Pixels")!;
            double pixelX = (double)sourcePixels.Attribute("PhysicalSizeX")!;
            double pixelY = (double)sourcePixels.Attribute("PhysicalSizeY")!;

            string v3 = Path.Combine(workspace.FullName, "converted-mosaic-v3.ome.zarr");
            string v2 = Path.Combine(workspace.FullName, "converted-mosaic-v2.ome.zarr");
            await Task.Run(() => Exporter.SaveZarr(source, v3, includeV2: true));
            using var label = ROI.CreateRectangle(new ZCT(0, 0, 0), 12.5 + 2 * pixelX, 23.5 + 2 * pixelY, 8 * pixelX, 8 * pixelY);
            label.Text = "8";
            await Exporter.SaveLabelOverlaysAsync(source, [label], v3);
            Program.CopyV2Layout(v3, v2, source.PyramidNativeLevelCount);
            foreach (string path in new[] { v3, v2 })
            {
                using var reopened = await BioImage.OpenFile(path, 0, false, false, false, 0, 0, 0, 0)
                    ?? throw new InvalidDataException("BioLib could not open the converted mosaic.");
                CheckSpatialTransforms(reopened, (pixelX, pixelY, 1), new Point3D(12.5, 23.5, 45));
                using var labelMetadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "labels", "0",
                    path == v3 ? "zarr.json" : ".zattrs")));
                var labelAttrs = path == v3 ? labelMetadata.RootElement.GetProperty("attributes") : labelMetadata.RootElement;
                var labelMultiscale = ReadMultiscale(labelAttrs);
                var imageMultiscale = ReadMultiscale(reopened.zarrReader.RawAttributes!.Value);
                Require(JsonElement.DeepEquals(labelMultiscale.GetProperty("axes"), imageMultiscale.GetProperty("axes")) &&
                    JsonElement.DeepEquals(labelMultiscale.GetProperty("datasets"), imageMultiscale.GetProperty("datasets")),
                    "The output label pyramid does not use the image's calibrated coordinate transforms.");
                await AcquisitionMetadataCsvRegression.CheckMosaicAsync(reopened);
                var camera = reopened.zarrReader.RawAttributes!.Value.GetProperty("bioimager");
                Require(JsonElement.DeepEquals(camera.GetProperty("mosaicPlan"), plan.RootElement) &&
                    JsonElement.DeepEquals(camera.GetProperty("pyramidChecksums"), checksums.RootElement),
                    "Conversion changed the scan plan or its native pyramid checksums.");
                var log = camera.GetProperty("mosaicFields");
                const string fieldPath = "bioimager/mosaic-fields.jsonl";
                Require(log.GetProperty("path").GetString() == fieldPath && log.GetProperty("count").GetInt32() == 3 &&
                    log.GetProperty("plannedCount").GetInt32() == 4, "Conversion changed the mosaic coverage.");
                string[] records = File.ReadAllLines(Path.Combine(path, fieldPath));
                var fields = sourceFields.Elements(ns + "Field").ToArray();
                Require(records.Length == fields.Length, "The converted mosaic field log is incomplete.");
                foreach (var (line, field) in records.Zip(fields))
                {
                    using var document = JsonDocument.Parse(line);
                    var record = document.RootElement;
                    foreach (string key in new[] { "row", "column", "pixelX", "pixelY", "pixelWidth", "pixelHeight" })
                        Require(record.GetProperty(key).GetInt32() == (int)field.Attribute(key)!, $"Conversion changed field {key}.");
                    Require(record.GetProperty("pixelSha256").GetString() == (string?)field.Attribute("pixelSha256"),
                        "Conversion changed a field checksum.");
                }
                Console.WriteLine($"PASS {Path.GetFileName(path)} retains TIFF field bounds, metadata, scan plan and checksums");
            }
            using var input = File.OpenRead(source.SourceFile);
            Require(original.SequenceEqual(SHA256.HashData(input)), "Conversion modified the source mosaic.");
        }
        finally
        {
            if (exports == null)
                workspace.Delete(recursive: true);
        }
    }

    private static JsonElement ReadMultiscale(JsonElement attributes) =>
        (attributes.TryGetProperty("ome", out var ome) ? ome : attributes).GetProperty("multiscales")[0];

    internal static void CheckSpatialTransforms(BioImage image, (double? X, double? Y, double? Z) pixelSize,
        Point3D origin)
    {
        var metadata = ReadMultiscale(image.zarrReader.RawAttributes!.Value);
        var axes = metadata.GetProperty("axes");
        CheckUnit(axes[2], pixelSize.Z.HasValue);
        CheckUnit(axes[3], pixelSize.Y.HasValue);
        CheckUnit(axes[4], pixelSize.X.HasValue);
        var datasets = metadata.GetProperty("datasets");
        for (int level = 0; level < datasets.GetArrayLength(); level++)
        {
            var resolution = image.Resolutions[level];
            double scaleX = (pixelSize.X ?? 1) * image.Resolutions[0].SizeX / resolution.SizeX;
            double scaleY = (pixelSize.Y ?? 1) * image.Resolutions[0].SizeY / resolution.SizeY;
            double scaleZ = pixelSize.Z ?? 1;
            var transforms = datasets[level].GetProperty("coordinateTransformations");
            Require(transforms.GetArrayLength() == 2 && transforms[0].GetProperty("type").GetString() == "scale" &&
                transforms[1].GetProperty("type").GetString() == "translation",
                "The stage origin must be applied after scaling each pyramid level.");
            var scale = transforms[0].GetProperty("scale");
            var stage = transforms[1].GetProperty("translation");
            Require(Close(scale[2].GetDouble(), scaleZ) && Close(scale[3].GetDouble(), scaleY) && Close(scale[4].GetDouble(), scaleX) &&
                Close(stage[2].GetDouble(), origin.Z) && Close(stage[3].GetDouble(), origin.Y) && Close(stage[4].GetDouble(), origin.X),
                $"Conversion changed the spatial transform at level {level}.");
            Require(Close(resolution.PhysicalSizeX, scaleX) && Close(resolution.PhysicalSizeY, scaleY) &&
                Close(resolution.PhysicalSizeZ, scaleZ) && Close(resolution.StageSizeX, origin.X) &&
                Close(resolution.StageSizeY, origin.Y) && Close(resolution.StageSizeZ, origin.Z),
                $"BioLib read different calibration or stage origin at level {level}.");
        }

        static void CheckUnit(JsonElement axis, bool calibrated) => Require(calibrated
            ? axis.GetProperty("unit").GetString() == "micrometer" : !axis.TryGetProperty("unit", out _),
            "The converted Zarr used an incorrect spatial unit.");
    }

    private static async Task CheckZarrConversionAsync(BioImage source, int samples, int sampleBytes, bool expectMeasuredTiming,
        bool channelSpecific = false, double nominalInterval = 0.13, double? requestedInterval = 0.13)
    {
        var workspace = Directory.CreateTempSubdirectory("BioGTK-TiffZarrConversion-");
        try
        {
            string v3 = Path.Combine(workspace.FullName, "converted.ome.zarr");
            string v2 = Path.Combine(workspace.FullName, "converted-v2.ome.zarr");
            await Task.Run(() => Exporter.SaveZarr(source, v3, includeV2: true));
            Program.CopyV2Layout(v3, v2, Levels);
            foreach (string path in new[] { v3, v2 })
            {
                using var reopened = await BioImage.OpenFile(path, 0, false, false, false, 0, 0, 0, 0)
                    ?? throw new InvalidDataException("BioLib could not open the converted Zarr.");
                Require(reopened.SizeC == source.SizeC && reopened.SizeZ == Slices && reopened.SizeT == Times &&
                    reopened.PyramidNativeLevelCount == Levels &&
                    reopened.Channels.Select(c => c.Name).SequenceEqual(source.Channels.Select(c => c.Name)),
                    "The TIFF conversion changed the channel layout, time points, slices or pyramid depth.");
                if (channelSpecific)
                    CheckSpatialTransforms(reopened, (0.41, null, 2.7), new Point3D(123.25, 0, 0));
                else
                    CheckSpatialTransforms(reopened, (0.41, 0.52, 2.7), new Point3D(123.25, -77.5, 60.3));
                var multiscaleMetadata = ReadMultiscale(reopened.zarrReader.RawAttributes!.Value);
                Require(multiscaleMetadata.GetProperty("axes")[0].GetProperty("unit").GetString() == "second" &&
                    multiscaleMetadata.GetProperty("datasets").EnumerateArray().All(level =>
                        Close(level.GetProperty("coordinateTransformations")[0].GetProperty("scale")[0].GetDouble(), nominalInterval)),
                    "Conversion changed the nominal time scale at a pyramid level.");
                await PlaybackTimingRegression.CheckAsync(reopened, firstZ: expectMeasuredTiming ? 0.696 : nominalInterval,
                    secondZ: expectMeasuredTiming ? (channelSpecific ? 0.872 : 0.772) : nominalInterval,
                    lastInterval: expectMeasuredTiming ? (channelSpecific ? 0.824 : 0.924) : nominalInterval,
                    elapsedSeconds: expectMeasuredTiming ? channelSpecific ? 1.201 : 1.101 : null,
                    exposureMilliseconds: channelSpecific ? 24.125 : 6, requestedExposureMilliseconds: 17.625,
                    requestedIntervalSeconds: requestedInterval,
                    unmeasuredTransition: channelSpecific ? (new ZCT(1, 2, 0), nominalInterval) : null);
                if (channelSpecific || requestedInterval == null)
                    await CheckNominalTimeRoundTripAsync(reopened, nominalInterval,
                        new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), savePlanes: expectMeasuredTiming);
                await AcquisitionMetadataCsvRegression.CheckConvertedMetadataAsync(source, reopened, channelSpecific);
                for (int t = 0; t < Times; t++)
                for (int z = 0; z < Slices; z++)
                for (int channel = 0; channel < source.SizeC; channel++)
                {
                    var coordinate = new ZCT(z, channel, t);
                    var expected = source.GetPlaneMetadata(coordinate);
                    var actual = reopened.GetPlaneMetadata(coordinate);
                    Require(Close(actual?.Delta ?? 0, expected?.Delta ?? 0) &&
                        Close(actual?.Exposure ?? 0, expected?.Exposure ?? 0),
                        $"BioLib read different timing after conversion at T={t}, Z={z}, C={channel}.");
                    var expectedStage = channelSpecific && t == 1 && z == 1 && channel == 1
                        ? new Point3D(171.25, -22.5, 62.75) : expected!.Location;
                    Require(actual != null && Close(actual.Location.X, expectedStage.X) &&
                        Close(actual.Location.Y, expectedStage.Y) && Close(actual.Location.Z, expectedStage.Z),
                        $"BioLib read different measured positions after conversion at T={t}, Z={z}, C={channel}.");
                }
                using var reader = await OmeZarrReader.OpenAsync(path);
                var multiscale = await reader.AsMultiscaleImageAsync();
                var storedLevels = (await multiscale.OpenAllResolutionLevelsAsync()).ToArray();
                Require(storedLevels.Length == Levels, "The TIFF conversion did not write every pyramid level.");
                for (int level = 0; level < Levels; level++)
                {
                    var target = storedLevels[level];
                    var resolution = source.Resolutions[level];
                    Require(target.Shape.SequenceEqual(new long[] { Times, source.SizeC * samples, Slices, resolution.SizeY, resolution.SizeX }),
                        "The TIFF conversion changed a pyramid level's geometry or stored sample count.");
                    int x = resolution.SizeX - 1, y = resolution.SizeY - 1;
                    for (int channel = 0; channel < source.SizeC; channel++)
                    {
                        var coordinate = new AForge.ZCT(1, channel, 2);
                        int frame = source.GetFrameIndex(coordinate.Z, coordinate.C, coordinate.T);
                        byte[] pixel = await source.GetTileBytesRaw(frame, level, x, y, 1, 1, coordinate);
                        for (int sample = 0; sample < samples; sample++)
                        {
                            var actual = await target.ReadTileAsync(x, y, 1, 1, z: coordinate.Z,
                                c: channel * samples + sample, t: coordinate.T);
                            byte[] expected = pixel.AsSpan(sample * sampleBytes, sampleBytes).ToArray();
                            Require(actual?.Data is byte[] stored && stored.SequenceEqual(expected),
                                $"The TIFF conversion changed a pixel at level {level}, channel {channel}, sample {sample}. " +
                                $"Expected {Convert.ToHexString(expected)}, found {Convert.ToHexString(actual?.Data ?? [])}.");
                        }
                    }
                }
            }
            Console.WriteLine($"PASS {Path.GetFileName(source.SourceFile)} conversion to Zarr v2 and v3 retains acquisition start, plane timing, stage positions and pyramid pixels");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    internal static async Task CheckNominalTimeRoundTripAsync(BioImage source, double? nominalSeconds,
        DateTimeOffset? acquisitionStartUtc, bool savePlanes = true, bool checkTiffResave = false)
    {
        var workspace = Directory.CreateTempSubdirectory("BioGTK-NominalTime-");
        try
        {
            string path = Path.Combine(workspace.FullName, "timing.ome.tif");
            await CameraExportInterop.SaveOmeTiffAsync(source, path, savePlanes);
            var image = CheckAcquisitionDate(path, acquisitionStartUtc);
            XNamespace ns = image.Name.Namespace;
            var pixels = image.Element(ns + "Pixels")!;
            var timeIncrement = (double?)pixels.Attribute("TimeIncrement");
            Require(nominalSeconds is double expectedInterval
                ? timeIncrement.HasValue && Close(timeIncrement.Value, expectedInterval) && (string?)pixels.Attribute("TimeIncrementUnit") == "s"
                : !timeIncrement.HasValue,
                $"OME-TIFF stored a nominal interval of {timeIncrement} s, expected {nominalSeconds} s.");
            if (!savePlanes)
                Require(!pixels.Elements(ns + "Plane").Any(), "The export added plane metadata when it was disabled.");
            using var reopened = await BioImage.OpenFile(path, 0, false, false, false, 0, 0, 0, 0)
                ?? throw new InvalidDataException("Could not reopen the saved OME-TIFF timing.");
            if (savePlanes)
                await CameraExportInterop.CheckCameraTimingRoundTripAsync(source, reopened);
            else
            {
                var timing = await PlaybackTimingRegression.ReadTimingAsync(reopened);
                var interval = timing.GetType().GetMethod("GetIntervalSeconds", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!;
                Require(nominalSeconds is double expected &&
                    (double?)interval.Invoke(timing, [new ZCT(0, 0, 0)]) is double delay && Close(delay, expected),
                    "Playback lost the stated nominal interval when plane metadata was disabled.");
            }
            await AcquisitionMetadataCsvRegression.CheckAcquisitionStartAsync(reopened,
                Path.Combine(workspace.FullName, "timing.csv"), acquisitionStartUtc);
            if (checkTiffResave)
            {
                string resaved = Path.Combine(workspace.FullName, "resaved.ome.tif");
                await CameraExportInterop.SaveOmeTiffAsync(reopened, resaved, savePlanes);
                CheckAcquisitionDate(resaved, acquisitionStartUtc);

                string bigTiff = Path.Combine(workspace.FullName, "resaved.ome.btf");
                await CameraExportInterop.SaveOmeTiffAsync(reopened, bigTiff, savePlanes);
                using (var tiff = OpenBigTiffWithBitMiracle(bigTiff))
                {
                    int planes = reopened.SizeZ * reopened.SizeC * reopened.SizeT;
                    Require(tiff.NumberOfDirectories() == planes, "BitMiracle did not find every base plane in the BigTIFF.");
                    for (short plane = 0; plane < planes; plane++)
                    {
                        Require(tiff.SetDirectory(plane), $"BitMiracle could not open BigTIFF plane {plane}.");
                        var reduced = tiff.GetField(TiffTag.SUBIFD)?[1].TolongArray() ?? [];
                        Require(reduced.Length == reopened.PyramidNativeLevelCount - 1,
                            $"BigTIFF plane {plane} lost its reduced-resolution offsets.");
                        for (int level = 0; level < reopened.PyramidNativeLevelCount; level++)
                        {
                            Require(level == 0 || tiff.SetSubDirectory(reduced[level - 1]),
                                $"BitMiracle could not open BigTIFF plane {plane}, level {level}.");
                            var resolution = reopened.Resolutions[level];
                            Require(tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt() == resolution.SizeX &&
                                tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt() == resolution.SizeY && tiff.IsTiled() &&
                                tiff.ReadEncodedTile(0, new byte[tiff.TileSize()], 0, -1) > 0,
                                $"BitMiracle could not read the tiled data for BigTIFF plane {plane}, level {level}.");
                        }
                    }
                }
                using var reopenedBig = await BioImage.OpenFile(bigTiff, 0, false, false, false, 0, 0, 0, 0)
                    ?? throw new InvalidDataException("BioLib could not reopen the saved BigTIFF.");
                Require(reopenedBig.PyramidNativeLevelCount == reopened.PyramidNativeLevelCount,
                    "Reopening BigTIFF changed the native pyramid depth.");
                await CameraExportInterop.CheckReexportedPlanesAsync(reopened, reopenedBig, samples: 1, sampleBytes: 1);
                await AcquisitionMetadataCsvRegression.CheckAcquisitionStartAsync(reopenedBig,
                    Path.Combine(workspace.FullName, "bigtiff.csv"), acquisitionStartUtc);
                Console.WriteLine("PASS BitMiracle read every BigTIFF directory and BioLib preserved all native pixels and the exact UTC start.");
            }
            Console.WriteLine($"PASS {Path.GetFileName(source.SourceFile)} to OME-TIFF preserved playback and acquisition start metadata.");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    internal static Tiff OpenBigTiffWithBitMiracle(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        Require(header[0] == 'I' && header[1] == 'I' && BinaryPrimitives.ReadUInt16LittleEndian(header[2..]) == 43,
            "The test did not produce BigTIFF.");
        return Tiff.Open(path, "r") ?? throw new InvalidDataException("BitMiracle could not open the BigTIFF export.");
    }

    private static XElement CheckAcquisitionDate(string path, DateTimeOffset? expected)
    {
        var root = CameraExportInterop.ReadTiffXml(path).Root!;
        XNamespace ns = root.Name.Namespace;
        var image = root.Element(ns + "Image")!;
        string? value = (string?)image.Element(ns + "AcquisitionDate");
        Require(expected.HasValue
            ? value?.EndsWith('Z') == true && System.Xml.XmlConvert.ToDateTimeOffset(value) == expected.Value
            : value == null,
            $"OME-TIFF stored acquisition start '{value}', expected '{expected:O}'.");
        return image;
    }

    private static async Task CheckPyramidAsync(string path, PixelFormat format, int channels, int samples, int sampleBytes,
        bool expectBigTiff, bool expectMeasuredTiming)
    {
        using (var stream = File.OpenRead(path))
        {
            byte[] header = new byte[4];
            stream.ReadExactly(header);
            Require(header[0] == 'I' && header[1] == 'I' &&
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2)) == (expectBigTiff ? 43 : 42),
                $"The fixture did not use the expected {(expectBigTiff ? "BigTIFF" : "classic TIFF")} header.");
        }

        XDocument metadata;
        using (var tiff = Tiff.Open(path, "r") ?? throw new IOException("Unable to read the TIFF file."))
            metadata = XDocument.Parse(Encoding.UTF8.GetString(tiff.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0'));

        XNamespace ome = metadata.Root!.Name.Namespace;
        var imageElement = metadata.Root.Element(ome + "Image")!;
        var acquisitionDate = (DateTimeOffset?)imageElement.Element(ome + "AcquisitionDate");
        Require(acquisitionDate == new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), "The recorded acquisition start changed.");
        var timing = metadata.Descendants(ome + "MapAnnotation")
            .Single(annotation => (string?)annotation.Attribute("Namespace") == "urn:bioimager:capture-timing:1");
        var requested = timing.Element(ome + "Value")!.Elements(ome + "M")
            .Single(entry => (string?)entry.Attribute("K") == "requestedIntervalSeconds");
        Require((double)requested == 0.13 && imageElement.Elements(ome + "AnnotationRef")
            .Any(reference => (string?)reference.Attribute("ID") == (string?)timing.Attribute("ID")),
            "The requested interval was not saved as image metadata.");
        var pixelsElement = imageElement.Element(ome + "Pixels")!;
        if (expectMeasuredTiming)
        {
            Require(pixelsElement.Attribute("TimeIncrement") == null, "A global interval was assigned to measured plane times.");
        }
        else
        {
            Require((double?)pixelsElement.Attribute("TimeIncrement") == 0.13 &&
                (string?)pixelsElement.Attribute("TimeIncrementUnit") == "s" &&
                pixelsElement.Elements(ome + "Plane").All(plane => plane.Attribute("DeltaT") == null),
                "The requested-only series did not record its global interval, or assigned elapsed times to unmeasured planes.");
        }
        using var baseHashes = ReadChecksums(metadata, "PlaneChecksums");
        using var pyramidHashes = ReadChecksums(metadata, "PyramidChecksums");

        // This is the BioLib entry point used by BioGTK's Open command.
        Require(BioImage.GetSeriesCount(path) == 1, "The file should contain one image series.");
        using var image = await BioImage.OpenFile(path, 0, false, false, false, 0, 0, 0, 0)
            ?? throw new InvalidDataException("BioLib could not open the saved camera image.");
        Require(image.SizeZ == Slices && image.SizeC == channels && image.SizeT == Times, "Z/C/T dimensions changed.");
        Require(image.PyramidNativeLevelCount == Levels && image.Type == BioImage.ImageType.pyramidal,
            $"Expected {Levels} native pyramid levels, found {image.PyramidNativeLevelCount}.");
        Require(image.Channels.Select(c => c.Name).SequenceEqual(Enumerable.Range(1, channels).Select(c => $"Caméra {c}")),
            "Channel names changed.");
        Require(Close(image.Volume.Location.X, 123.25) && Close(image.Volume.Location.Y, -77.5) &&
            Close(image.Volume.Location.Z, 60.3), "The viewer used a different stage origin from the OME stage label.");
        if (Path.GetFileName(path) == "mono16-ms.ome.tif")
        {
            var importedRois = BioImage.OpenOMEROIs(path, 0);
            try
            {
                var viewerPoint = image.Annotations.Single().GetPoint(0);
                var importedPoint = importedRois.Single().GetPoint(0);
                var schema = image.SlideBase.Schema;
                double spacing = schema.Resolutions[0].UnitsPerPixel;
                Require(Close((viewerPoint.X - schema.Extent.MinX) / spacing, 20) &&
                    Close((viewerPoint.Y + schema.Extent.MaxY) / spacing, 30),
                    $"The mixed-unit OME-TIFF point did not appear at image pixel (20, 30). Read ({viewerPoint.X}, {viewerPoint.Y}).");
                Require(Close(importedPoint.X, 123.25 + 20 * 0.41) && Close(importedPoint.Y, -77.5 + 30 * 0.52),
                    $"Standalone ROI import returned incorrect micron coordinates ({importedPoint.X}, {importedPoint.Y}).");
            }
            finally
            {
                foreach (var roi in importedRois)
                    roi.Dispose();
            }
            Console.WriteLine("PASS mixed-unit OME-TIFF point aligns with the image and standalone ROI import uses microns");
        }
        await PlaybackTimingRegression.CheckAsync(image, firstZ: expectMeasuredTiming ? 0.696 : 0.13,
            secondZ: expectMeasuredTiming ? 0.772 : 0.13, lastInterval: expectMeasuredTiming ? 0.924 : 0.13,
            elapsedSeconds: expectMeasuredTiming ? 1.101 : null, exposureMilliseconds: 6,
            requestedExposureMilliseconds: 17.625, requestedIntervalSeconds: 0.13);
        await AcquisitionMetadataCsvRegression.CheckPlanesAsync(image, reverseZ: false, expectMeasuredTiming,
            checkFileSafety: Path.GetFileName(path) == "mono16-ms.ome.tif");
        if (!expectMeasuredTiming || samples == 3)
            await CheckZarrConversionAsync(image, samples, sampleBytes, expectMeasuredTiming);

        for (int t = 0; t < Times; t++)
        for (int z = 0; z < Slices; z++)
        for (int c = 0; c < channels; c++)
        {
            var coordinate = new ZCT(z, c, t);
            int capture = t * Slices + z;
            var plane = image.GetPlaneMetadata(coordinate);
            Require(plane != null && plane.Coordinate.Equals(coordinate), $"Missing plane metadata for Z={z}, C={c}, T={t}.");
            double elapsed = expectMeasuredTiming ? capture * 0.31 + capture * capture * 0.019 : 0;
            double exposure = 0.003 + capture * 0.001;
            Require(Close(plane!.Delta, elapsed) && Close(plane.Exposure, exposure),
                $"Wrong time or exposure at Z={z}, C={c}, T={t}. Read {plane.Delta} s and {plane.Exposure} s.");
            Require(Close(plane.Location.X, 123.25 + capture * 2.5) &&
                Close(plane.Location.Y, -77.5 + capture * 15.5) && Close(plane.Location.Z, 60.3 - z * 2.7),
                $"Wrong stage position at Z={z}, C={c}, T={t}.");
        }

        for (int level = 0; level < Levels; level++)
        {
            var resolution = image.Resolutions[level];
            int width = Width >> level;
            int height = Height >> level;
            Require(resolution.SizeX == width && resolution.SizeY == height && resolution.PixelFormat == format,
                $"Wrong geometry or pixel format at level {level}.");
            Require(Close(resolution.PhysicalSizeX, 0.41 * Width / width) &&
                Close(resolution.PhysicalSizeY, 0.52 * Height / height) && Close(resolution.PhysicalSizeZ, 2.7),
                $"Wrong calibration at level {level}. Read {resolution.PhysicalSizeX}, {resolution.PhysicalSizeY}, {resolution.PhysicalSizeZ} µm.");
            Require(Close(resolution.StageSizeX, 123.25) && Close(resolution.StageSizeY, -77.5) &&
                Close(resolution.StageSizeZ, 60.3), $"Stage origin changed at level {level}.");
            var checksums = (level == 0 ? baseHashes.RootElement : pyramidHashes.RootElement.GetProperty("levels")[level - 1])
                .GetProperty("timepoints");
            var displayedTimes = new HashSet<string>();
            for (int t = 0; t < Times; t++)
            for (int z = 0; z < Slices; z++)
            for (int c = 0; c < channels; c++)
            {
                var coordinate = new ZCT(z, c, t);
                int index = image.GetFrameIndex(z, c, t);
                byte[] raw = await image.GetTileBytesRaw(index, level, 0, 0, width, height, coordinate);
                int pixelBytes = samples * sampleBytes;
                string planeName = $"Z={z}, C={c}, T={t}, level {level}";
                Require(raw.Length == width * height * pixelBytes, $"Wrong byte count for {planeName}.");
                byte[] bgr = samples == 3 ? ToBgr(raw, sampleBytes) : raw;
                string actual = Hash(bgr);
                Require(string.Equals(actual, checksums[t][z * channels + c].GetString(), StringComparison.OrdinalIgnoreCase),
                    $"Pixel checksum changed for {planeName}.");

                using var edge = await image.GetTile(index, level, width - 1, height - 1, 1, 1, coordinate, true);
                Require(edge != null && edge.Bytes.AsSpan().SequenceEqual(raw.AsSpan(raw.Length - pixelBytes)),
                    $"The last pixel changed for {planeName}.");
                if (z == Slices - 1 && c == channels - 1)
                {
                    // This is the color-converted region BioGTK receives for display.
                    byte[] display = await image.SlideBase.Image.TryReadRegionAsync(level, 1, 1, 8, 8, coordinate);
                    Require(display is { Length: 8 * 8 * 4 }, $"Unable to read the display tile for {planeName}.");
                    if (samples == 3)
                    {
                        int offset = (width + 1) * pixelBytes;
                        Require(display[0] == raw[offset + 3 * sampleBytes - 1] &&
                            display[1] == raw[offset + 2 * sampleBytes - 1] &&
                            display[2] == raw[offset + sampleBytes - 1] && display[3] == 255,
                            $"Packed RGB colors changed in the display tile for {planeName}.");
                    }
                    displayedTimes.Add(Hash(display));
                }
            }
            Require(displayedTimes.Count == Times, $"Time points showed identical image data at level {level}.");
        }

        var series = BioImage.OpenOMESeries(path, false, false);
        try
        {
            Require(series.Length == 1 && series[0].PyramidNativeLevelCount == Levels,
                "Open Series listed reduced resolutions as separate images.");
        }
        finally
        {
            foreach (var item in series)
                item?.Dispose();
        }
        var stillReadable = await image.GetTileBytesRaw(0, 1, 0, 0, 1, 1, new ZCT());
        Require(stillReadable.Length == samples * sampleBytes, "Closing a second instance invalidated the first image's reader.");
        Console.WriteLine($"PASS {Path.GetFileName(path)} ({Levels} levels, {Levels * Slices * Times * channels} plane checksums, exposure, timing, stage positions and calibration)");
    }

    internal static JsonDocument ReadChecksums(XDocument metadata, string name) =>
        JsonDocument.Parse(metadata.Descendants().Single(element => element.Name.LocalName == name).Value);

    private static byte[] ToBgr(byte[] rgb, int sampleBytes)
    {
        byte[] bgr = (byte[])rgb.Clone();
        int pixelBytes = sampleBytes * 3;
        for (int pixel = 0; pixel < bgr.Length; pixel += pixelBytes)
        for (int sampleByte = 0; sampleByte < sampleBytes; sampleByte++)
            (bgr[pixel + sampleByte], bgr[pixel + 2 * sampleBytes + sampleByte]) =
                (bgr[pixel + 2 * sampleBytes + sampleByte], bgr[pixel + sampleByte]);
        return bgr;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool Close(double actual, double expected) => Math.Abs(actual - expected) < 1e-6;

    private static void Require(bool expected, string message)
    {
        if (!expected)
            throw new InvalidDataException(message);
    }
}
