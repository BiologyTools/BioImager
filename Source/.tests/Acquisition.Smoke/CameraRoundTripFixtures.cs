using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AForge;
using BioLib;
using BitMiracle.LibTiff.Classic;
using Bitmap = AForge.Bitmap;
using ZCT = AForge.ZCT;

namespace BioImager.Acquisition.Smoke;

internal static class CameraRoundTripFixtures
{
    private const int Width = 603;
    private const int Height = 519;
    private const int Slices = 2;
    private const int Timepoints = 3;
    private const double FocusStep = 2.7;
    private const double RequestedExposureMilliseconds = 17.625;
    private const double MosaicExposureMilliseconds = 50;

    internal static async Task<int> WriteAsync(string directory, bool omeTiff)
    {
        try
        {
            string output = Directory.CreateDirectory(directory).FullName;
            var fixtures = new[]
            {
                (Name: "mono8", Samples: 1, SampleBytes: 1),
                (Name: "mono16", Samples: 1, SampleBytes: 2),
                (Name: "rgb8", Samples: 3, SampleBytes: 1),
                (Name: "rgb16", Samples: 3, SampleBytes: 2)
            };
            string extension = omeTiff ? ".ome.tif" : ".ome.zarr";
            foreach (var fixture in fixtures)
            {
                string path = Path.Combine(output, fixture.Name + extension);
                if (Path.Exists(path))
                    throw new IOException($"The fixture path '{path}' already exists.");
            }
            string mosaic = Path.Combine(output, "partial-mosaic" + extension);
            if (Path.Exists(mosaic))
                throw new IOException($"The fixture path '{mosaic}' already exists.");
            string rgbMosaic = Path.Combine(output, "rgb-field-source" + extension);
            if (Path.Exists(rgbMosaic))
                throw new IOException($"The fixture path '{rgbMosaic}' already exists.");
            string legacyField = Path.Combine(output, "legacy-cropped-field" + extension);
            if (Path.Exists(legacyField))
                throw new IOException($"The fixture path '{legacyField}' already exists.");
            foreach (string fieldName in new[] { "cropped-field", "rgb-field" })
            foreach (string fieldExtension in new[] { ".ome.tif", ".ome.zarr" })
            {
                string path = Path.Combine(output, fieldName + fieldExtension);
                if (Path.Exists(path))
                    throw new IOException($"The fixture path '{path}' already exists.");
            }
            string milliseconds = Path.Combine(output, "mono16-ms.ome.tif");
            if (omeTiff && Path.Exists(milliseconds))
                throw new IOException($"The fixture path '{milliseconds}' already exists.");
            string bigTiff = Path.Combine(output, "mono16-big.ome.tif");
            if (omeTiff && Path.Exists(bigTiff))
                throw new IOException($"The fixture path '{bigTiff}' already exists.");
            string intervalOnly = Path.Combine(output, "mono16-interval.ome.tif");
            if (omeTiff && Path.Exists(intervalOnly))
                throw new IOException($"The fixture path '{intervalOnly}' already exists.");
            string globalInterval = Path.Combine(output, "mono16-global-interval.ome.tif");
            if (omeTiff && Path.Exists(globalInterval))
                throw new IOException($"The fixture path '{globalInterval}' already exists.");
            string channelTiming = Path.Combine(output, "mono16-channel-timing.ome.tif");
            if (omeTiff && Path.Exists(channelTiming))
                throw new IOException($"The fixture path '{channelTiming}' already exists.");

            var app = typeof(BioImager.Microscope).Assembly;
            var seriesType = app.GetType("BioImager.CameraSeries", throwOnError: true)!;
            var interval = TimeSpan.FromSeconds(0.13);
            var series = Activator.CreateInstance(seriesType, Slices, Timepoints, FocusStep, interval, RequestedExposureMilliseconds)!;
            var plane = GetPlaneConstructor(app);
            var save = app.GetType(omeTiff ? "BioImager.CameraTiff" : "BioImager.CameraZarr", throwOnError: true)!
                .GetMethod("SaveSeriesAsync", BindingFlags.Static | BindingFlags.NonPublic)!;

            foreach (var fixture in fixtures)
            {
                string path = Path.Combine(output, fixture.Name + extension);
                Func<int, ValueTask<BioImage?>> capture = index =>
                    ValueTask.FromResult<BioImage?>(CreateFrame(fixture.Name, index, fixture.Samples, fixture.SampleBytes, plane));

                await (Task)save.Invoke(null, [path, series, true, capture, null, CancellationToken.None, null, false, null])!;
                if (!File.Exists(omeTiff ? path : Path.Combine(path, "zarr.json")))
                    throw new IOException($"BioImager did not publish the fixture at '{path}'.");
                Console.WriteLine(path);
            }
            if (omeTiff)
            {
                WriteMixedUnitTiff(Path.Combine(output, "mono16.ome.tif"), milliseconds, app);
                Console.WriteLine(milliseconds);

                // Force BigTIFF from the planned size, then stop after the same complete time points.
                var longSeries = Activator.CreateInstance(seriesType, Slices, 1_000, FocusStep, interval, RequestedExposureMilliseconds)!;
                Func<int, ValueTask<BioImage?>> capture = index => ValueTask.FromResult(
                    index < Slices * Timepoints ? CreateFrame("mono16-big", index, 1, 2, plane) : null);
                await (Task)save.Invoke(null, [bigTiff, longSeries, true, capture, null, CancellationToken.None, null, false, null])!;
                if (!File.Exists(bigTiff))
                    throw new IOException($"BioImager did not publish the fixture at '{bigTiff}'.");
                Console.WriteLine(bigTiff);

                Func<int, ValueTask<BioImage?>> withoutTimestamps = index => ValueTask.FromResult<BioImage?>(
                    CreateFrame("mono16-interval", index, 1, 2, plane, recordElapsedTime: false));
                await (Task)save.Invoke(null, [intervalOnly, series, true, withoutTimestamps, null, CancellationToken.None, null, false, null])!;
                if (!File.Exists(intervalOnly))
                    throw new IOException($"BioImager did not publish the fixture at '{intervalOnly}'.");
                Console.WriteLine(intervalOnly);

                File.Copy(intervalOnly, globalInterval);
                RewriteTiffMetadata(globalInterval, app, metadata =>
                {
                    XNamespace ome = metadata.Root!.Name.Namespace;
                    var timing = metadata.Descendants(ome + "MapAnnotation").Single(item =>
                        (string?)item.Attribute("Namespace") == "urn:bioimager:capture-timing:1");
                    string? id = (string?)timing.Attribute("ID");
                    metadata.Descendants(ome + "AnnotationRef").Where(reference => (string?)reference.Attribute("ID") == id).Remove();
                    timing.Remove();
                    var pixels = metadata.Descendants(ome + "Pixels").Single();
                    pixels.SetAttributeValue("TimeIncrement", 125);
                    pixels.SetAttributeValue("TimeIncrementUnit", "ms");
                });
                Console.WriteLine(globalInterval);

                File.Copy(Path.Combine(output, "mono16.ome.tif"), channelTiming);
                RewriteTiffMetadata(channelTiming, app, metadata =>
                {
                    XNamespace ome = metadata.Root!.Name.Namespace;
                    var image = metadata.Root.Element(ome + "Image")!;
                    image.Element(ome + "AcquisitionDate")!.Value = "2025-01-02T05:34:05+02:30";
                    var stage = image.Element(ome + "StageLabel")!;
                    stage.SetAttributeValue("X", 0.12325);
                    stage.SetAttributeValue("XUnit", "mm");
                    stage.SetAttributeValue("Y", -77500);
                    stage.SetAttributeValue("YUnit", "nm");
                    stage.Attributes("ZUnit").Remove();
                    var pixels = image.Element(ome + "Pixels")!;
                    pixels.SetAttributeValue("PhysicalSizeX", 410000);
                    pixels.SetAttributeValue("PhysicalSizeXUnit", "pm");
                    pixels.Attributes("PhysicalSizeY").Remove();
                    pixels.Attributes("PhysicalSizeYUnit").Remove();
                    pixels.Attributes("PhysicalSizeZUnit").Remove();
                    pixels.SetAttributeValue("TimeIncrement", 250);
                    pixels.SetAttributeValue("TimeIncrementUnit", "ms");
                    var planes = metadata.Descendants(ome + "Plane").Where(plane =>
                        (int?)plane.Attribute("TheT") == 1 && (int?)plane.Attribute("TheZ") == 1);
                    var delayed = planes.Single(plane => (int?)plane.Attribute("TheC") == 1);
                    delayed.SetAttributeValue("DeltaT", 1.201);
                    delayed.SetAttributeValue("ExposureTime", 0.024125);
                    delayed.SetAttributeValue("PositionX", 171.25 / 25.4);
                    delayed.SetAttributeValue("PositionXUnit", "thou");
                    delayed.SetAttributeValue("PositionY", -22.5 / 25_400);
                    delayed.SetAttributeValue("PositionYUnit", "in");
                    delayed.SetAttributeValue("PositionZ", 62_750_000);
                    delayed.SetAttributeValue("PositionZUnit", "pm");
                    var missing = planes.Single(plane => (int?)plane.Attribute("TheC") == 2);
                    foreach (string field in new[] { "DeltaT", "ExposureTime", "PositionY", "PositionZ" })
                    {
                        missing.Attribute(field)?.Remove();
                        missing.Attribute(field + "Unit")?.Remove();
                    }
                    missing.SetAttributeValue("PositionY", -22500);
                    missing.SetAttributeValue("PositionYUnit", "reference frame");
                    missing.SetAttributeValue("PositionZ", 62.75);
                });
                Console.WriteLine(channelTiming);
            }

            using var camera = CreateFrame("partial-mosaic", 0, 1, 2, plane);
            BioImager.MicroscopeSetup.simImage = camera;
            using var finish = new CancellationTokenSource();
            var area = new RectangleD(12.5, 23.5, 245.25, 177.25);
            var takeSlide = typeof(BioImager.Microscope).GetMethod("TakeSlideAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var captureMosaic = (Task<(string Path, int CapturedTiles, int PlannedTiles)?>)takeSlide.Invoke(null,
                [mosaic, area, 0, 45d, true, new StopAfterThreeFields(finish), CancellationToken.None, null, finish.Token,
                    MosaicExposureMilliseconds, null])!;
            var saved = await captureMosaic;
            if (saved != (mosaic, 3, 4))
                throw new IOException("BioImager did not publish the three captured fields of the partial mosaic.");
            Console.WriteLine(mosaic);

            await WriteFieldExportsAsync(mosaic, "cropped-field", column: 1);
            // Mix a flat legacy TIFF with native pyramids in the multi-series OME-TIFF resave.
            await Program.ExportCameraFieldAsync(await Program.OpenCameraReviewAsync(mosaic), legacyField, 0, 1, pyramidal: !omeTiff);
            if (omeTiff)
                RewriteTiffMetadata(legacyField, app, MakeLegacyField);
            else
                EditFieldZarr(legacyField, camera =>
                {
                    camera.Remove("sourceField");
                    camera.Remove("requestedExposureMilliseconds");
                    camera.Remove("planeExposureSecondsByChannel");
                }, multiscale => multiscale["axes"]!.AsArray()[3]!.AsObject().Remove("unit"));
            using (var rgb = CreateFrame("rgb-field-source", 0, 3, 2, plane, sampleStep: 10_000))
            {
                BioImager.MicroscopeSetup.simImage = rgb;
                var rgbScan = (Task<(string Path, int CapturedTiles, int PlannedTiles)?>)takeSlide.Invoke(null,
                    [rgbMosaic, new RectangleD(12.5, 23.5, 95.25, 85.25), 0, 45d, false, null, CancellationToken.None,
                        null, CancellationToken.None, MosaicExposureMilliseconds, null])!;
                if (await rgbScan != (rgbMosaic, 1, 1))
                    throw new IOException("BioImager did not publish the RGB field source.");
                await WriteFieldExportsAsync(rgbMosaic, "rgb-field", column: 0, structuredOnly: true);
            }

            if (!omeTiff)
            {
                string narrowMosaic = Path.Combine(output, "narrow-field-source.ome.zarr");
                string narrowField = Path.Combine(output, "narrow-field.ome.zarr");
                BioImager.MicroscopeSetup.simImage = camera;
                var narrowScan = (Task<(string Path, int CapturedTiles, int PlannedTiles)?>)takeSlide.Invoke(null,
                    [narrowMosaic, new RectangleD(12.5, 23.5, 0.2, 65.25), 0, 45d, false, null, CancellationToken.None,
                        null, CancellationToken.None, MosaicExposureMilliseconds, null])!;
                if (await narrowScan != (narrowMosaic, 1, 1))
                    throw new IOException("BioImager did not publish the narrow field source.");
                await Program.ExportCameraFieldAsync(await Program.OpenCameraReviewAsync(narrowMosaic), narrowField, 0, 0, pyramidal: true);
                EditFieldZarr(narrowField, _ => { }, SetNarrowFieldCalibration);
            }

            await Program.CheckReviewSpatialUnitsAsync(output, omeTiff);
            await WriteCameraExportsAsync(output, extension);
            return 0;

            async Task WriteFieldExportsAsync(string source, string name, int column, bool structuredOnly = false)
            {
                var review = await Program.OpenCameraReviewAsync(source);
                foreach (string fieldExtension in new[] { ".ome.tif", ".ome.zarr" })
                {
                    string path = Path.Combine(output, name + fieldExtension);
                    await Program.ExportCameraFieldAsync(review, path, 0, column, pyramidal: true);
                    if (structuredOnly)
                    {
                        if (fieldExtension == ".ome.tif")
                            RewriteTiffMetadata(path, app, metadata => metadata.Descendants(metadata.Root!.Name.Namespace + "Description").Remove());
                        else
                            EditFieldZarr(path, camera => camera.Remove("fieldProvenance"));
                    }
                    Console.WriteLine(path);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task WriteCameraExportsAsync(string directory, string sourceExtension)
    {
        string destination = Directory.CreateDirectory(Path.Combine(directory, "camera-exports")).FullName;
        string opposite = sourceExtension == ".ome.tif" ? ".ome.zarr" : ".ome.tif";
        var previousCamera = BioImager.MicroscopeSetup.simImage;
        BioImager.MicroscopeSetup.simImage = null!;
        try
        {
            foreach (var (fixture, label) in new[] { ("mono16", "series"), ("partial-mosaic", "mosaic"), ("rgb8", "rgb8"), ("rgb16", "rgb16") })
            {
                var original = await Program.OpenCameraReviewAsync(Path.Combine(directory, fixture + sourceExtension));
                string flat = Path.Combine(destination, label + "-flat" + opposite);
                await Program.ExportSavedCameraImageAsync(original, flat, pyramidal: false);
                var flattened = await Program.OpenCameraReviewAsync(flat);
                string pyramid = Path.Combine(destination, label + "-pyramid" + sourceExtension);
                await Program.ExportSavedCameraImageAsync(flattened, pyramid, pyramidal: true);
                Console.WriteLine(flat);
                Console.WriteLine(pyramid);
            }
        }
        finally
        {
            BioImager.MicroscopeSetup.simImage = previousCamera;
        }
    }

    private static void EditFieldZarr(string path, Action<JsonObject> edit, Action<JsonObject>? editMultiscale = null)
    {
        string metadataPath = Path.Combine(path, "zarr.json");
        var metadata = JsonNode.Parse(File.ReadAllText(metadataPath))!;
        var attributes = metadata["attributes"]!;
        edit(attributes["bioimager"]!.AsObject());
        editMultiscale?.Invoke(attributes["ome"]!["multiscales"]![0]!.AsObject());
        File.WriteAllText(metadataPath, metadata.ToJsonString());
    }

    private static void SetNarrowFieldCalibration(JsonObject multiscale)
    {
        const int xAxis = 4;
        multiscale["axes"]![xAxis]!["unit"] = "nanometer";
        var datasets = multiscale["datasets"]!.AsArray();
        for (int level = 0; level < datasets.Count; level++)
        {
            var transforms = datasets[level]!["coordinateTransformations"]!.AsArray();
            var scale = transforms[0]!["scale"]!.AsArray();
            var translation = transforms[1]!["translation"]!.AsArray();
            scale[xAxis] = scale[xAxis]!.GetValue<double>() * 1000 * (level == 0 ? 1 : 1.25);
            translation[xAxis] = translation[xAxis]!.GetValue<double>() * 1000;
        }
    }

    private static void MakeLegacyField(XDocument metadata)
    {
        XNamespace ome = metadata.Root!.Name.Namespace;
        var annotations = metadata.Descendants(ome + "MapAnnotation").Where(annotation => (string?)annotation.Attribute("Namespace")
            is "urn:bioimager:source-field:1" or "urn:bioimager:capture-exposure:1").ToArray();
        var ids = annotations.Select(annotation => (string?)annotation.Attribute("ID")).ToHashSet();
        metadata.Descendants(ome + "AnnotationRef").Where(reference => ids.Contains((string?)reference.Attribute("ID"))).Remove();
        annotations.Remove();
        metadata.Descendants(ome + "Plane").Remove();
        var pixels = metadata.Descendants(ome + "Pixels").Single();
        pixels.SetAttributeValue("PhysicalSizeX", (double)pixels.Attribute("PhysicalSizeX")! * 1000);
        pixels.SetAttributeValue("PhysicalSizeXUnit", "nm");
        pixels.Attributes("PhysicalSizeY").Remove();
        pixels.Attributes("PhysicalSizeYUnit").Remove();
    }

    internal static BioImage CreateMosaicFrame(int index) =>
        CreateFrame("partial-mosaic", index, 1, 2, GetPlaneConstructor(typeof(BioImager.Microscope).Assembly));

    private static ConstructorInfo GetPlaneConstructor(Assembly app) => app.GetType("BioImager.CameraPlane", throwOnError: true)!
        .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(DateTimeOffset?), typeof(double?)], null)!;

    private static void WriteMixedUnitTiff(string source, string destination, Assembly app)
    {
        File.Copy(source, destination);
        RewriteTiffMetadata(destination, app, metadata =>
        {
            XNamespace ome = metadata.Root!.Name.Namespace;
            var image = metadata.Root.Element(ome + "Image")!;
            var pixels = image.Element(ome + "Pixels")!;
            RewriteUnit(pixels, "PhysicalSizeX", "nm", 1000);
            RewriteUnit(pixels, "PhysicalSizeY", "mm", 0.001);
            pixels.Attribute("PhysicalSizeZUnit")!.Remove();
            var stage = image.Element(ome + "StageLabel")!;
            RewriteUnit(stage, "X", "mm", 0.001);
            RewriteUnit(stage, "Y", "nm", 1000);
            RewriteUnit(stage, "Z", "mm", 0.001);

            foreach (var plane in metadata.Descendants(ome + "Plane"))
            {
                RewriteUnit(plane, "DeltaT", "ms", 1000);
                RewriteUnit(plane, "ExposureTime", "ms", 1000);
                RewriteUnit(plane, "PositionX", "mm", 0.001);
                RewriteUnit(plane, "PositionY", "nm", 1000);
                RewriteUnit(plane, "PositionZ", "nm", 1000);
            }
            pixels.AddAfterSelf(new XElement(ome + "ROIRef", new XAttribute("ID", "ROI:0")));
            metadata.Root.Add(new XElement(ome + "ROI", new XAttribute("ID", "ROI:0"),
                new XElement(ome + "Union", new XElement(ome + "Point", new XAttribute("ID", "Shape:0"),
                    new XAttribute("X", 20), new XAttribute("Y", 30), new XAttribute("FontFamily", "sans-serif")))));
        });

        static void RewriteUnit(XElement element, string field, string unit, double factor)
        {
            element.SetAttributeValue(field, (double)element.Attribute(field)! * factor);
            element.SetAttributeValue(field + "Unit", unit);
        }
    }

    internal static void RewriteTiffMetadata(string path, Assembly app, Action<XDocument> edit)
    {
        XDocument metadata;
        using (var tiff = Tiff.Open(path, "r") ?? throw new IOException("Unable to read the TIFF fixture."))
            metadata = XDocument.Parse(Encoding.UTF8.GetString(tiff.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0'));

        edit(metadata);
        var index = app.GetType("BioImager.CameraTiffPyramidIndex", throwOnError: true)!;
        var description = index.GetMethod("WriteDescription", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(string), typeof(string)], null)!;
        description.Invoke(null, [path, metadata.Root!.ToString(SaveOptions.DisableFormatting)]);
    }

    private sealed class StopAfterThreeFields(CancellationTokenSource finish) : IProgress<int>
    {
        public void Report(int value)
        {
            if (value == 3)
                finish.Cancel();
        }
    }

    private static BioImage CreateFrame(string name, int index, int samples, int sampleBytes, ConstructorInfo planeConstructor,
        bool recordElapsedTime = true, int sampleStep = 29)
    {
        bool rgb = samples == 3;
        int channels = rgb ? 2 : 3;
        PixelFormat format = (samples, sampleBytes) switch
        {
            (1, 1) => PixelFormat.Format8bppIndexed,
            (1, 2) => PixelFormat.Format16bppGrayScale,
            (3, 1) => PixelFormat.Format24bppRgb,
            _ => PixelFormat.Format48bppRgb
        };
        var image = new BioImage(name);
        double elapsed = index * 0.31 + index * index * 0.019;
        var acquired = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero).AddSeconds(elapsed);
        image.UpdateCoords(1, channels, 1, BioImage.Order.CZT);
        image.Resolutions.Add(new Resolution(Width, Height, format, 0.41, 0.52, FocusStep, 0, 0, 0));
        for (int c = 0; c < channels; c++)
        {
            var bytes = new byte[Width * Height * samples * sampleBytes];
            // Odd dimensions and a spatial gradient make rebuilding a level from level zero detectable.
            for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            for (int s = 0; s < samples; s++)
            {
                int offset = ((y * Width + x) * samples + s) * sampleBytes;
                int value = 1000 + index * 7000 + c * 421 + y * 11 + x * 7 + s * sampleStep;
                if (sampleBytes == 1)
                    bytes[offset] = (byte)(value & byte.MaxValue);
                else
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), (ushort)value);
            }

            var coordinate = new ZCT(0, c, 0);
            var bitmap = new Bitmap(Width, Height, format, bytes, coordinate, name);
            var plane = (Plane)planeConstructor.Invoke([acquired, recordElapsedTime ? elapsed : null]);
            plane.Coordinate = coordinate;
            plane.Exposure = 0.003 + index * 0.001;
            plane.Location = new Point3D(123.25 + index * 2.5, -77.5 + index * 15.5, 60.3 - index % Slices * FocusStep);
            bitmap.Plane = plane;
            image.Buffers.Add(bitmap);
            image.Channels.Add(new Channel(c, sampleBytes * 8, samples) { Name = $"Caméra {c + 1}" });
        }
        return image;
    }
}
