using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using BioImager;
using RectangleD = AForge.RectangleD;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private static async Task CheckCameraLabelOverlayAsync(string zarr, string tiff)
    {
        string nativeTiff = Path.Combine(Path.GetDirectoryName(tiff)!, "labeled-series-native-mask.ome.tif");
        File.Copy(tiff, nativeTiff);
        XDocument nativeXml;
        using (var file = OpenTiff(nativeTiff))
            nativeXml = ReadOme(file);
        var notes = ReadTiffMaskNotes(nativeXml.Root!);
        var nativeMask = nativeXml.Descendants(Ome + "Mask").Single(mask =>
            notes[(string)mask.Element(Ome + "AnnotationRef")!.Attribute("ID")!]["layer"] == "overview");
        string nativeShape = (string)nativeMask.Attribute("ID")!;
        nativeMask.Element(Ome + "AnnotationRef")!.Remove();
        nativeMask.Parent!.Parent!.SetAttributeValue("Name", "Native mask");
        WriteDescription(nativeTiff, nativeXml);

        foreach (string path in new[] { zarr, tiff, nativeTiff })
        {
            bool isZarr = path == zarr;
            string overview = path == nativeTiff ? "Native mask" : "overview";
            var review = await OpenCameraReviewAsync(path);
            double pixelX, pixelY, originX, originY;
            if (isZarr)
            {
                var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(zarr, "zarr.json")))!;
                var transforms = json["attributes"]!["ome"]!["multiscales"]![0]!["datasets"]![0]!["coordinateTransformations"]!;
                (pixelX, pixelY) = ((double)transforms[0]!["scale"]![4]!, (double)transforms[0]!["scale"]![3]!);
                (originX, originY) = ((double)transforms[1]!["translation"]![4]!, (double)transforms[1]!["translation"]![3]!);
            }
            else
            {
                using var file = OpenTiff(path);
                var xml = ReadOme(file);
                var pixels = xml.Descendants(Ome + "Pixels").Single();
                var stage = xml.Descendants(Ome + "StageLabel").Single();
                (pixelX, pixelY) = ((double)pixels.Attribute("PhysicalSizeX")!, (double)pixels.Attribute("PhysicalSizeY")!);
                (originX, originY) = ((double)stage.Attribute("X")!, (double)stage.Attribute("Y")!);
            }

            // The overlay grid has its own anisotropic spacing and origin. Sample inside an actual label pixel.
            int currentZ = isZarr ? 1 : 0;
            var layers = await ReadCameraLabelLayersAsync(review);
            Require(layers.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(["events", overview]),
                $"Camera Review did not list both label layers in {Path.GetExtension(path)}.");
            var hideEvents = new HashSet<string> { layers["events"] };
            var hideOverview = new HashSet<string> { layers[overview] };
            var hideBoth = new HashSet<string>(layers.Values);
            Color broadcastColor = Color.FromArgb(160, 0, 160);
            const string wideId = "events #18446744073709551608";
            string overviewId = path == nativeTiff ? $"Native mask ({nativeShape})" : "overview #13";
            await CheckPixelAsync(2, 4, currentZ, 0, 1, Color.Black, hideEvents);
            await CheckPixelAsync(4, 2, currentZ, 0, 1, broadcastColor, hideEvents, overviewId);
            await CheckPixelAsync(4, 2, 1 - currentZ, 1, 2, broadcastColor, hideEvents, overviewId);
            await CheckPixelAsync(4, 2, 1 - currentZ, 1, 2, null, null, overviewId, wideId);
            await CheckPixelAsync(4, 2, currentZ, 0, 1, Color.Black, hideOverview);
            await CheckPixelAsync(2, 4, currentZ, 0, 1, Color.FromArgb(7, 22, 37), hideOverview, wideId);
            await CheckPixelAsync(2, 4, currentZ, 0, 1, Color.Black, hideBoth);
            await CheckPixelAsync(4, 2, currentZ, 0, 1, Color.Black, hideBoth);
            await CheckPixelAsync(2, 4, currentZ, 0, 1, Color.FromArgb(7, 22, 37), null, wideId);
            await CheckPixelAsync(2, 4, currentZ, 0, 2, Color.Black);
            await CheckPixelAsync(2, 4, 1 - currentZ, 0, 1, Color.Black);
            await CheckPixelAsync(2, 4, currentZ, 1, 1, Color.Black);
            await CheckPixelAsync(6, 0, currentZ, 1, 0, Color.FromArgb(13, 27, 40), null, "events #0");
            await CheckPixelAsync(55, 55, currentZ, 1, 0, Color.Black);

            // A pixel readout uses the original samples even when its display bitmap is tinted.
            var viewport = CameraPixel(2, 4);
            var region = new Rectangle((int)viewport.X - 1, (int)viewport.Y - 1, 3, 3);
            var (frame, read) = await RenderCameraRegionAsync(review, currentZ, 0, 1, region);
            using (frame)
            {
                var point = new Point((int)viewport.X, (int)viewport.Y);
                var display = new Point(point.X - region.Left, point.Y - region.Top);
                var original = read(point);
                var rawColor = frame.GetPixel(display.X, display.Y);
                var describe = await CompositeCameraLabelsAsync(review, frame, region, currentZ, 0, 1);
                Require(describe?.Invoke(display) == wideId &&
                    frame.GetPixel(display.X, display.Y) != rawColor && read(point) == original,
                    "Displaying Camera Review labels changed the original pixel readout.");
            }
            if (isZarr)
                await CheckPyramidAndUnavailableAsync(review, zarr, pixelX, pixelY, originX, originY, hideEvents);

            async Task CheckPixelAsync(int x, int y, int z, int c, int t, Color? expected, IReadOnlySet<string>? hidden = null,
                params string[] labels)
            {
                var pixel = CameraPixel(x, y);
                var region = new Rectangle((int)pixel.X - 1, (int)pixel.Y - 1, 3, 3);
                using var frame = new Bitmap(24, 24);
                using (var graphics = System.Drawing.Graphics.FromImage(frame))
                    graphics.Clear(Color.Black);
                var describe = await CompositeCameraLabelsAsync(review, frame, region, z, c, t, hidden);
                Require(describe != null, "The camera labels did not render.");
                var target = new Point((int)((pixel.X - region.Left) * 8), (int)((pixel.Y - region.Top) * 8));
                var description = describe!(target);
                Require((description?.Split(", ") ?? []).ToHashSet().SetEquals(labels),
                    $"The {Path.GetExtension(path)} readout at ({x}, {y}, Z={z}, C={c}, T={t}) was '{description}'. Expected {string.Join(", ", labels)}.");
                if (expected is { } exp)
                {
                    var color = frame.GetPixel(target.X, target.Y);
                    Require(Math.Abs(color.R - exp.R) <= 1 && Math.Abs(color.G - exp.G) <= 1 && Math.Abs(color.B - exp.B) <= 1,
                        $"The {Path.GetExtension(path)} overlay has color {color} at ({x}, {y}, Z={z}, C={c}, T={t}). Expected {expected}.");
                }
            }

            (double X, double Y) CameraPixel(int labelX, int labelY) =>
                ((30.75 + (labelX + 0.5) * 0.35 - originX) / pixelX,
                    (25.25 + (labelY + 0.5) * 0.55 - originY) / pixelY);
        }
        Console.WriteLine("PASS Camera Review reads exact and overlapping label IDs, applies layer filters across Z/C/T, and preserves micron placement and raw values.");
    }

    private static async Task CheckPyramidAndUnavailableAsync(object review, string path,
        double pixelX, double pixelY, double originX, double originY, IReadOnlySet<string> hideEvents)
    {
        string layer = Path.Combine(path, "labels", "events");
        string metadata = Path.Combine(layer, "zarr.json");
        string original = await File.ReadAllTextAsync(metadata);
        string overview = Directory.CreateDirectory(Path.Combine(layer, "preview-level")).FullName;
        try
        {
            var group = JsonNode.Parse(original)!;
            var datasets = group["attributes"]!["ome"]!["multiscales"]![0]!["datasets"]!.AsArray();
            var reduced = datasets[0]!.DeepClone();
            reduced["path"] = "preview-level";
            var scale = reduced["coordinateTransformations"]![0]!["scale"]!;
            scale[0] = 0.7;
            scale[4] = 1.1;
            datasets.Add(reduced);
            await File.WriteAllTextAsync(metadata, group.ToJsonString());
            await File.WriteAllBytesAsync(Path.Combine(overview, ".zarray"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                zarr_format = 2, shape = new[] { 4, 3, 2, 2, 3 }, chunks = new[] { 4, 1, 1, 1, 3 },
                dtype = "<i8", fill_value = 1, order = "C", dimension_separator = ".", compressor = (object?)null, filters = (object?)null
            }));
            var chunk = new byte[4 * 3 * sizeof(ulong)];
            for (int i = 0; i < chunk.Length; i += sizeof(ulong))
                BinaryPrimitives.WriteInt64LittleEndian(chunk.AsSpan(i), i is 8 or 16 ? -9 : 1);
            await File.WriteAllBytesAsync(Path.Combine(overview, "0.1.0.1.0"), chunk);

            var region = new Rectangle((int)Math.Round((31.14 - originX) / pixelX - 1.5),
                (int)Math.Round((27.5 - originY) / pixelY - 1.5), 6, 6);
            using var frame = new Bitmap(2, 2);
            using (var graphics = System.Drawing.Graphics.FromImage(frame))
                graphics.Clear(Color.Black);
            var describe = await CompositeCameraLabelsAsync(review, frame, region, 1, 0, 1);
            Require(describe?.Invoke(Point.Empty) == "events #-9" && frame.GetPixel(0, 0).B == 160,
                "A zoomed-out preview did not use the matching native Zarr label pyramid level.");

            datasets[0]!["path"] = "missing-array";
            await File.WriteAllTextAsync(metadata, group.ToJsonString());
            using (var graphics = System.Drawing.Graphics.FromImage(frame))
                graphics.Clear(Color.Black);
            Require(await CompositeCameraLabelsAsync(review, frame, region, 1, 0, 1) == null && frame.GetPixel(0, 0).ToArgb() == Color.Black.ToArgb(),
                "An unreadable label altered the base camera preview.");
            var overviewRegion = new Rectangle((int)((32.325 - originX) / pixelX), (int)((26.625 - originY) / pixelY), 1, 1);
            using var overviewFrame = new Bitmap(8, 8);
            using (var graphics = System.Drawing.Graphics.FromImage(overviewFrame))
                graphics.Clear(Color.Black);
            Require(await CompositeCameraLabelsAsync(review, overviewFrame, overviewRegion, 1, 0, 1, hideEvents) != null &&
                Enumerable.Range(0, 8).Any(y => Enumerable.Range(0, 8).Any(x => overviewFrame.GetPixel(x, y).R == 160)),
                "An unreadable hidden layer prevented a visible layer from rendering.");
        }
        finally
        {
            await File.WriteAllTextAsync(metadata, original);
            Directory.Delete(overview, recursive: true);
        }
    }

    private static async Task<Dictionary<string, string>> ReadCameraLabelLayersAsync(object review)
    {
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraReviewLabelOverlay", throwOnError: true)!;
        var task = (Task)type.GetMethod("ReadLayersAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [review, CancellationToken.None])!;
        await task;
        var layers = (Array)task.GetType().GetProperty("Result")!.GetValue(task)!;
        return layers.Cast<object>().ToDictionary(layer => (string)layer.GetType().GetProperty("Name")!.GetValue(layer)!,
            layer => (string)layer.GetType().GetProperty("Key")!.GetValue(layer)!, StringComparer.Ordinal);
    }

    private static Task<Func<Point, string?>?> CompositeCameraLabelsAsync(object review, Bitmap image, Rectangle region, int z, int c, int t,
        IReadOnlySet<string>? hiddenLayers = null) =>
        CompositeCameraLabelsAsync(review, image, new RectangleD(region.X, region.Y, region.Width, region.Height), z, c, t, hiddenLayers);

    private static async Task<Func<Point, string?>?> CompositeCameraLabelsAsync(object review, Bitmap image, RectangleD region, int z, int c, int t,
        IReadOnlySet<string>? hiddenLayers = null)
    {
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraReviewLabelOverlay", throwOnError: true)!;
        var task = (Task)type.GetMethod("CompositeAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [review, image, region, z, c, t, CancellationToken.None, hiddenLayers])!;
        await task;
        var labels = task.GetType().GetProperty("Result")!.GetValue(task);
        return labels?.GetType().GetMethod("Describe", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Point, string?>>(labels);
    }

    private static async Task CheckTranslatedZarrOverlayAsync(object sourceReview, string path)
    {
        string metadata = Path.Combine(path, "zarr.json");
        var image = JsonNode.Parse(await File.ReadAllTextAsync(metadata))!;
        var multiscale = image["attributes"]!["ome"]!["multiscales"]![0]!;
        var baseline = multiscale["datasets"]![0]!["coordinateTransformations"]!;
        var reduced = multiscale["datasets"]![1]!["coordinateTransformations"]!;
        double baseX = 100, baseY = 0.25 / 3;
        multiscale["axes"]![4]!["unit"] = "nanometer";
        multiscale["axes"]![0]!["unit"] = "millisecond";
        var baseScale = baseline[0]!["scale"]!;
        var reducedScale = reduced[0]!["scale"]!;
        (baseScale[4], baseScale[3]) = (baseX, baseY);
        (reducedScale[4], reducedScale[3]) = (150, 0.5 / 3);
        (baseScale[0], reducedScale[0]) = (125, 125);
        var baseOffset = baseline[1]!["translation"]!;
        var reducedOffset = reduced[1]!["translation"]!;
        (baseOffset[4], baseOffset[3]) = (10000, 20);
        (reducedOffset[4], reducedOffset[3]) = (10000 - 2.125 * baseX, 20 + 3.125 * baseY);
        (baseOffset[0], reducedOffset[0]) = (1500, 1500);
        multiscale["coordinateTransformations"] = JsonNode.Parse("""
            [{"type":"scale","scale":[1,1,1,3,2]}, {"type":"translation","translation":[0,0,0,-4,5000]}]
            """);
        await File.WriteAllTextAsync(metadata, image.ToJsonString());

        string label = Path.Combine(path, "labels", "marker");
        string chunk = Directory.CreateDirectory(Path.Combine(label, "0", "c", "0")).FullName;
        await File.WriteAllTextAsync(Path.Combine(path, "labels", "zarr.json"), """
            {"zarr_format":3,"node_type":"group","attributes":{"ome":{"version":"0.5","labels":["marker"]}}}
            """);
        await File.WriteAllTextAsync(Path.Combine(label, "zarr.json"), """
            {"zarr_format":3,"node_type":"group","attributes":{"ome":{"version":"0.5","multiscales":[
              {"axes":[{"name":"y","type":"space","unit":"micrometer"},{"name":"x","type":"space","unit":"micrometer"}],
               "datasets":[{"path":"0","coordinateTransformations":[{"type":"scale","scale":[0.25,0.2]},
                 {"type":"translation","translation":[56,25]}]}]}],
              "image-label":{"version":"0.5","colors":[{"label-value":11,"rgba":[255,0,0,255]}]}}}}
            """);
        await File.WriteAllTextAsync(Path.Combine(label, "0", "zarr.json"), """
            {"zarr_format":3,"node_type":"array","shape":[12,12],"data_type":"uint8","fill_value":0,
             "dimension_names":["y","x"],"chunk_grid":{"name":"regular","configuration":{"chunk_shape":[12,12]}},
             "chunk_key_encoding":{"name":"default","configuration":{"separator":"/"}},"codecs":[{"name":"bytes"}]}
            """);
        var labels = new byte[12 * 12];
        labels[8 * 12 + 3] = 11;
        await File.WriteAllBytesAsync(Path.Combine(chunk, "0"), labels);

        var review = await OpenCameraReviewAsync(path);
        Require(await MatchCopyResolutionAsync(sourceReview, review, 0) == 0 && await MatchCopyResolutionAsync(sourceReview, review, 1) == null,
            "A translated Zarr reduction was treated as the same sampling grid as the TIFF level.");
        var (frame, bounds) = await RenderCameraReviewWithExtentAsync(review, 0, 0, 0, 150);
        using (frame)
        {
            Require(frame.Size == new Size(150, 128) && Near(bounds.X, -2.125) && Near(bounds.Y, 3.125) &&
                Near(bounds.W, 225) && Near(bounds.H, 256), "The automatic Zarr preview lost the dataset's fractional origin or calibrated extent.");
            var describe = await CompositeCameraLabelsAsync(review, frame, bounds, 0, 0, 0);
            Require(describe?.Invoke(new Point(3, 2)) == "marker #11" && describe.Invoke(new Point(2, 2)) == null &&
                describe.Invoke(new Point(4, 2)) == null && frame.GetPixel(3, 2).ToArgb() == Color.Red.ToArgb(),
                "The translated Zarr label did not align with the preserved image sampling grid.");
        }

        var form = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesPreviewForm", throwOnError: true)!;
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
        var viewport = new Rectangle(11, 17, 150, 128);
        var raster = new Size(301, 257);
        var hitTest = form.GetMethod("PreviewPixelAt", Internal)!;
        Require(hitTest.Invoke(null, [viewport.Location, viewport, bounds, raster]) == null &&
            hitTest.Invoke(null, [new Point(15, 20), viewport, bounds, raster]) is Point { X: 3, Y: 9 },
            "Mosaic field selection did not invert the translated preview grid.");
        var outline = (RectangleF)form.GetMethod("ProjectPreviewRegion", Internal)!.Invoke(null,
            [new Rectangle(3, 8, 2, 2), viewport, bounds])!;
        Require(Near(outline.X, 14.4166667) && Near(outline.Y, 19.4375) && Near(outline.Width, 4d / 3) && Near(outline.Height, 1),
            "Mosaic field outlines did not use the translated preview grid.");
        Console.WriteLine("PASS Zarr labels and mosaic fields align to translated, anisotropic pyramid levels.");

        static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;
    }
}
