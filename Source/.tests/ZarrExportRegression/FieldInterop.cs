extern alias BioGTKExport;

using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AForge;
using BioLib;
using BitMiracle.LibTiff.Classic;
using Exporter = BioGTKExport::BioLib.Zarr;

namespace BioImager.ZarrExportRegression;

internal static class FieldInterop
{
    private sealed record ResaveField(BioImage Image, string Readout, int Samples, double OriginX, bool Legacy = false,
        bool VerifyZarrRoundTrip = false);
    private sealed record AnnotationFixture(BioImage Image, ROI Line, ROI Point, ROI Rectangle, ROI Ellipse, ROI Label, ROI[] Paths);

    internal static async Task CheckFixturesAsync(string directory, BioImage mosaic, string sourceExtension)
    {
        await CheckExportsAsync("cropped-field", mosaic, x: 603, samples: 1, new Point3D(163, 23.5, 45));
        using var rgb = await OpenAsync(Path.Combine(directory, "rgb-field-source" + sourceExtension));
        await CheckExportsAsync("rgb-field", rgb, x: 0, samples: 3, new Point3D(12.5, 23.5, 45));
        using var legacy = await OpenAsync(Path.Combine(directory, "legacy-cropped-field" + sourceExtension));
        const string legacyOrigin = "(X 150.5 µm, Y 0 px)";
        string legacyReadout = $"Mosaic partial-mosaic{sourceExtension} · field 1, 2 · mosaic origin {legacyOrigin}";
        await PlaybackTimingRegression.CheckFieldSourceAsync(legacy, legacyReadout, sourceOnly: true);
        await CheckViewerMeasurementAsync(legacy, legacy.PyramidNativeLevelCount > 1 ? 1 : 0, measuredY: false);
        await CheckLineMeasurementAsync(legacy, measuredY: false);
        await CheckReexportsAsync(legacy, legacyReadout, sourceOnly: true);
        Console.WriteLine($"PASS {sourceExtension} legacy field provenance displays and survives re-export");
        using var monoField = await OpenAsync(Path.Combine(directory, "cropped-field.ome.zarr"));
        using var rgbField = await OpenAsync(Path.Combine(directory, "rgb-field.ome.tif"));
        CheckShapeDrag(rgbField);
        await CheckLineMeasurementAsync(monoField, measuredY: true);
        await CheckLineMeasurementAsync(rgbField, measuredY: true);
        await CheckMaskRoundTripAsync(rgbField);
        var mono = new ResaveField(monoField, $"Mosaic partial-mosaic{sourceExtension} · field 1, 2 · mosaic origin (150.5, 0) µm", 1, 150.5);
        string rgbReadout = $"Mosaic rgb-field-source{sourceExtension} · field 1, 1 · mosaic origin (0, 0) µm";
        await CheckOmeSaveAsync([mono], savePlanes: false);
        await CheckOmeSaveAsync([new(rgbField, rgbReadout, 3, 0), mono, new(legacy, legacyReadout, 1, 150.5, Legacy: true)],
            savePlanes: true, checkAnnotations: true);
        using var rgbZarr = await OpenAsync(Path.Combine(directory, "rgb-field.ome.zarr"));
        await CheckOmeSaveAsync([new(rgbZarr, rgbReadout, 3, 0)], savePlanes: true);
        if (sourceExtension == ".ome.zarr")
        {
            using var narrow = await OpenAsync(Path.Combine(directory, "narrow-field.ome.zarr"));
            Require(narrow.PyramidNativeLevelCount > 1 && narrow.Resolutions.All(level => level.SizeX == 1),
                "The narrow fixture needs a native pyramid whose width remains one pixel.");
            Require(Close(narrow.Resolutions[1].PhysicalSizeX, narrow.Resolutions[0].PhysicalSizeX * 2.5) &&
                Close(narrow.Resolutions[1].PhysicalSizeY, narrow.Resolutions[0].PhysicalSizeY * 2),
                "The narrow fixture needs independently calibrated, mixed-unit axes.");
            await CheckViewerMeasurementAsync(narrow, 0, measuredY: true);
            await CheckViewerMeasurementAsync(narrow, 1, measuredY: true);
            var renderer = new BioGTKExport::BioGTK.SlideRenderer(null!);
            double? baseSample = await renderer.SampleZarrPixelAsync(narrow, new ZCT(0, 0, 0), 0, 10);
            double? reducedSample = await renderer.SampleZarrPixelAsync(narrow, new ZCT(0, 0, 0), 1, 0, 10);
            Require(baseSample == 1110 && reducedSample == 1220,
                "The viewer sampled a different raster than its displayed Zarr level.");
            await CheckOmeSaveAsync([new(narrow, "Mosaic narrow-field-source.ome.zarr · field 1, 1 · mosaic origin (0, 0) µm", 1, 0,
                VerifyZarrRoundTrip: true)], savePlanes: true);
        }
        Console.WriteLine($"PASS {sourceExtension} source-field OME-TIFF saves retain micron offsets, channels, native pyramid pixels and requested plane metadata");

        async Task CheckExportsAsync(string name, BioImage source, int x, int samples, Point3D stage)
        {
            var root = source.Resolutions[0];
            int width = root.SizeX - x;
            int height = Math.Min(519, root.SizeY);
            Require(width is > 256 and < 603 && height > 256,
                "The field fixture needs an edge crop wide and tall enough for a pyramid.");
            foreach (string extension in new[] { ".ome.tif", ".ome.zarr" })
            {
                string path = Path.Combine(directory, name + extension);
                bool zarr = extension == ".ome.zarr";
                using var field = await OpenAsync(path);
                Require(field.IsZarrSource == zarr && field.SizeZ == 1 && field.SizeT == 1 &&
                    field.SizeC == source.SizeC && field.Channels.Select(c => c.Name).SequenceEqual(source.Channels.Select(c => c.Name)),
                    $"Opening {name + extension} changed its channel or plane layout.");
                Require(Close(field.Volume.Location.X, stage.X) && Close(field.Volume.Location.Y, stage.Y) &&
                    Close(field.Volume.Location.Z, stage.Z), $"Opening {name + extension} changed its calibrated stage origin.");
                int levels = 1;
                for (int w = width, h = height; Math.Max(w, h) > 256 && (zarr || Math.Min(w, h) > 1);)
                {
                    if (zarr)
                        (w, h) = (1 + (w - 1) / 2, 1 + (h - 1) / 2);
                    else
                        (w, h) = (w / 2, h / 2);
                    levels++;
                }
                Require(field.PyramidNativeLevelCount == levels, $"Opening {name + extension} did not expose every stored pyramid level.");
                for (int c = 0; c < field.SizeC; c++)
                {
                    var coordinate = new ZCT(0, c, 0);
                    var plane = field.GetPlaneMetadata(coordinate);
                    Require(plane != null && Close(plane.Exposure, 0.05) && Close(plane.Location.X, stage.X) &&
                        Close(plane.Location.Y, stage.Y) && Close(plane.Location.Z, stage.Z),
                        $"Opening {name + extension} changed the exposure or measured stage position for channel {c}.");
                    int w = width, h = height;
                    // Camera Zarr tiles use AForge's BGR layout. Bio-Formats supplies RGB TIFF tiles.
                    byte[] expected = FixturePixels(w, h, samples, c, bgr: zarr);
                    for (int level = 0; level < levels; level++)
                    {
                        var resolution = field.Resolutions[level];
                        double factorX = zarr ? Math.Pow(2, level) : (double)width / w;
                        double factorY = zarr ? Math.Pow(2, level) : (double)height / h;
                        Require(resolution.SizeX == w && resolution.SizeY == h &&
                            resolution.PixelFormat == (samples == 1 ? PixelFormat.Format16bppGrayScale : PixelFormat.Format48bppRgb) &&
                            Close(resolution.PhysicalSizeX, root.PhysicalSizeX * factorX) &&
                            Close(resolution.PhysicalSizeY, root.PhysicalSizeY * factorY) &&
                            Close(resolution.StageSizeX, stage.X) && Close(resolution.StageSizeY, stage.Y) && Close(resolution.StageSizeZ, stage.Z),
                            $"Opening {name + extension} changed pixel geometry or micron calibration at level {level}.");
                        int frame = field.GetFrameIndex(0, c, 0);
                        var raw = await field.GetTileBytesRaw(frame, level, 0, 0, w, h, coordinate);
                        Require(raw.SequenceEqual(expected), $"Opening {name + extension} changed pixels at level {level}, channel {c}.");

                        byte[] display = await field.SlideBase.Image.TryReadRegionAsync(level, 2, 2, 5, 5, coordinate);
                        Require(display is { Length: 100 }, $"BioGTK could not display a tile at level {level} for {name + extension}.");
                        if (samples == 3)
                        {
                            int offset = (2 * w + 2) * 6;
                            byte blue = expected[offset + (zarr ? 1 : 5)];
                            byte green = expected[offset + 3];
                            byte red = expected[offset + (zarr ? 5 : 1)];
                            Require(display[0] == blue && display[1] == green && display[2] == red && display[3] == 255,
                                $"BioGTK displayed different RGB samples at level {level} for {name + extension}. " +
                                $"Expected BGRA ({blue}, {green}, {red}, 255), read ({display[0]}, {display[1]}, {display[2]}, {display[3]}).");
                        }
                        if (level + 1 < levels)
                            (expected, w, h) = Reduce(expected, w, h, samples, zarr);
                    }
                }
                await AcquisitionMetadataCsvRegression.CheckFieldAsync(field, stage);
                string origin = x == 0 ? "(0, 0) µm" : "(150.5, 0) µm";
                string readout = $"Mosaic {Path.GetFileName(source.SourceFile)} · field 1, {(x == 0 ? 1 : 2)} · mosaic origin {origin}";
                await PlaybackTimingRegression.CheckFieldSourceAsync(field, readout);
                if (samples == 1)
                    await CheckReexportsAsync(field, readout, sourceOnly: false);
                Console.WriteLine($"PASS {name + extension} from {sourceExtension} opens with calibrated native levels, channels, pixels and field metadata");
            }
        }
    }

    private static async Task CheckReexportsAsync(BioImage field, string readout, bool sourceOnly)
    {
        var work = Directory.CreateTempSubdirectory("BioGTK-FieldSource-");
        try
        {
            string v3 = Path.Combine(work.FullName, "field-v3.ome.zarr");
            string v2 = Path.Combine(work.FullName, "field-v2.ome.zarr");
            await Task.Run(() => Exporter.SaveZarr(field, v3, includeV2: true));
            Program.CopyV2Layout(v3, v2, field.PyramidNativeLevelCount);
            foreach (string path in new[] { v3, v2 })
            {
                using var reexport = await OpenAsync(path);
                var camera = reexport.zarrReader.RawAttributes!.Value.GetProperty("bioimager");
                Require(camera.TryGetProperty("sourceField", out _), "BioGTK re-export lost the structured source field.");
                await PlaybackTimingRegression.CheckFieldSourceAsync(reexport, readout, sourceOnly);
            }
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private static async Task CheckOmeSaveAsync(ResaveField[] sources, bool savePlanes, bool checkAnnotations = false)
    {
        var tabs = typeof(Exporter).Assembly.GetType("BioGTK.TabsView", throwOnError: true)!;
        var prepare = tabs.GetMethod("GetOmeExportImageAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var release = tabs.GetMethod("ReleaseTemporaryExportImage", BindingFlags.Static | BindingFlags.NonPublic)!;
        var preserve = tabs.GetMethod("PreserveSourceAnnotations", BindingFlags.Static | BindingFlags.NonPublic)!;
        var prepared = new List<(BioImage Image, bool IsTemporary)>();
        var added = new List<AnnotationFixture>();
        var work = Directory.CreateTempSubdirectory("BioGTK-FieldOME-");
        try
        {
            string path = Path.Combine(work.FullName, "saved-fields.ome.tif");
            foreach (var source in sources)
            {
                if (checkAnnotations)
                {
                    var line = new ROI { type = ROI.Type.Line, coord = new ZCT(0, 0, 0), Text = $"test line {added.Count}",
                        roiID = "ROI:test-field", id = "Shape:test-line" };
                    line.AddPoint(AnnotationWorldPoint(source.Image, LineStart));
                    line.AddPoint(AnnotationWorldPoint(source.Image, LineEnd));
                    var anchor = AnnotationWorldPoint(source.Image, PointAnchor);
                    var point = ROI.CreatePoint(new ZCT(0, source.Image.SizeC - 1, 0), anchor.X, anchor.Y);
                    Require(point.GetPointCount() == 1 && point.Copy().GetPointCount() == 1 &&
                        point.Copy(point.coord).GetPointCount() == 1, "Creating or copying a point added an extra vertex.");
                    point.roiID = line.roiID;
                    point.id = "Shape:test-point";
                    point.Text = $"test point {added.Count}";
                    var bounds = AnnotationWorldBounds(source.Image, RectanglePixels);
                    var rectangle = ROI.CreateRectangle(point.coord, bounds.X, bounds.Y, bounds.W, bounds.H);
                    rectangle.roiID = line.roiID;
                    rectangle.id = "Shape:test-rectangle";
                    rectangle.Text = $"test rectangle {added.Count}";
                    var ellipseBounds = AnnotationWorldBounds(source.Image, EllipsePixels);
                    var ellipse = ROI.CreateEllipse(point.coord, ellipseBounds.X, ellipseBounds.Y, ellipseBounds.W, ellipseBounds.H);
                    ellipse.roiID = line.roiID;
                    ellipse.id = "Shape:test-ellipse";
                    ellipse.Text = $"test ellipse {added.Count}";
                    ROI[] paths = PathPixels.Select(path => new ROI
                    {
                        type = path.Key,
                        coord = point.coord,
                        closed = path.Key != ROI.Type.Polyline,
                        roiID = line.roiID,
                        id = $"Shape:test-{path.Key}",
                        Text = $"test {path.Key} {added.Count}",
                        Points = path.Value.Select(pixel => AnnotationWorldPoint(source.Image, pixel)).ToList()
                    }).ToArray();
                    var label = new ROI
                    {
                        type = ROI.Type.Label,
                        coord = point.coord,
                        roiID = line.roiID,
                        id = "Shape:test-label",
                        Points = [AnnotationWorldPoint(source.Image, LabelAnchor)],
                        Text = $"Champ μ{added.Count} & repère",
                        fontSize = 17.5f
                    };
                    source.Image.Annotations.AddRange([line, point, rectangle, ellipse, label, .. paths]);
                    added.Add(new(source.Image, line, point, rectangle, ellipse, label, paths));
                }
                var entry = await (Task<(BioImage Image, bool IsTemporary)>)prepare.Invoke(null, [source.Image, CancellationToken.None])!;
                prepared.Add(entry);
                if (source.Image.IsZarrSource)
                    Require(entry.IsTemporary && entry.Image.Buffers.Count == 0,
                        "Preparing a Zarr field for OME-TIFF loaded its planes into memory.");
                preserve.Invoke(null, [source.Image, entry.Image, true, null]);
            }
            await Task.Run(() => BioImage.SaveOMESeries(prepared.Select(entry => entry.Image).ToArray(), path, savePlanes));
            using var tiff = Tiff.Open(path, "r") ?? throw new InvalidDataException("The BioGTK save did not produce a readable TIFF.");
            var metadata = XDocument.Parse(Encoding.UTF8.GetString(tiff.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0'));
            XNamespace ome = metadata.Root!.Name.Namespace;
            var images = metadata.Root.Elements(ome + "Image").ToArray();
            Require(images.Length == sources.Length, "The OME-TIFF save changed the number of images.");
            short directory = 0;
            for (int series = 0; series < sources.Length; series++)
            {
                var fixture = sources[series];
                var source = fixture.Image;
                var root = source.Resolutions[0];
                bool expectTiled = source.IsZarrSource || (source.isPyramidal && (long)root.SizeX * root.SizeY > 256 * 256);
                using var saved = await OpenAsync(path, series);
                if (checkAnnotations)
                {
                    var roiId = (string)images[series].Elements(ome + "ROIRef").Single().Attribute("ID")!;
                    var union = metadata.Root.Elements(ome + "ROI").Single(roi => (string?)roi.Attribute("ID") == roiId).Element(ome + "Union")!;
                    var shape = union.Element(ome + "Line")!;
                    Require(union.Elements().Count() == 5 + PathPixels.Count,
                        $"OME-TIFF series {series} lost annotations from its ROI group.");
                    Require((string?)shape.Attribute("Text") == added[series].Line.Text &&
                        Close((double)shape.Attribute("X1")!, LineStart.X) && Close((double)shape.Attribute("Y1")!, LineStart.Y) &&
                        Close((double)shape.Attribute("X2")!, LineEnd.X) && Close((double)shape.Attribute("Y2")!, LineEnd.Y),
                        $"OME-TIFF series {series} stored incorrect line pixels.");
                    var point = union.Element(ome + "Point")!;
                    Require(Close((double)point.Attribute("X")!, PointAnchor.X) &&
                        Close((double)point.Attribute("Y")!, PointAnchor.Y) &&
                        (int)point.Attribute("TheC")! == added[series].Point.coord.C,
                        $"OME-TIFF series {series} stored the wrong point pixel or channel.");
                    await CheckReopenedLineAsync(saved, added[series].Line, measuredY: !fixture.Legacy);
                    CheckReopenedPoint(saved, added[series].Point);
                    var label = union.Element(ome + "Label")!;
                    var originalLabel = added[series].Label;
                    Require(Close((double)label.Attribute("X")!, LabelAnchor.X) &&
                        Close((double)label.Attribute("Y")!, LabelAnchor.Y) &&
                        (string?)label.Attribute("Text") == originalLabel.Text &&
                        (int)label.Attribute("TheC")! == originalLabel.coord.C &&
                        (int?)label.Attribute("FontSize") == 18 && (string?)label.Attribute("FontSizeUnit") == "pixel",
                        $"OME-TIFF series {series} stored the wrong label anchor, text, plane or rounded font size.");
                    CheckReopenedAnchor(saved, originalLabel, LabelAnchor, expectedFontSize: 18);
                    var rectangle = union.Element(ome + "Rectangle")!;
                    var pixels = new RectangleD((double)rectangle.Attribute("X")!, (double)rectangle.Attribute("Y")!,
                        (double)rectangle.Attribute("Width")!, (double)rectangle.Attribute("Height")!);
                    Require(SameBounds(pixels, RectanglePixels) && (int)rectangle.Attribute("TheC")! == added[series].Rectangle.coord.C,
                        $"OME-TIFF series {series} stored incorrect rectangle bounds or channel. Read {pixels}.");
                    CheckReopenedBounds(saved, added[series].Rectangle, RectanglePixels);
                    var ellipse = union.Element(ome + "Ellipse")!;
                    double radiusX = (double)ellipse.Attribute("RadiusX")!;
                    double radiusY = (double)ellipse.Attribute("RadiusY")!;
                    double centerX = (double)ellipse.Attribute("X")!;
                    double centerY = (double)ellipse.Attribute("Y")!;
                    Require(Close(centerX, EllipsePixels.X + EllipsePixels.W / 2) &&
                        Close(centerY, EllipsePixels.Y + EllipsePixels.H / 2) &&
                        Close(radiusX, EllipsePixels.W / 2) && Close(radiusY, EllipsePixels.H / 2) &&
                        (int)ellipse.Attribute("TheC")! == added[series].Ellipse.coord.C,
                        $"OME-TIFF series {series} stored an incorrect ellipse or channel. Read center ({centerX}, {centerY}) and radii ({radiusX}, {radiusY}).");
                    CheckReopenedBounds(saved, added[series].Ellipse, EllipsePixels);
                    foreach (var original in added[series].Paths)
                    {
                        string omeType = original.type == ROI.Type.Polyline ? "Polyline" : "Polygon";
                        var pathElement = union.Elements(ome + omeType).Single(element => (string?)element.Attribute("Text") == original.Text);
                        var vertices = original.stringToPoints((string)pathElement.Attribute("Points")!);
                        Require(SamePoints(vertices, PathPixels[original.type]) && (int)pathElement.Attribute("TheC")! == original.coord.C,
                            $"OME-TIFF series {series} stored incorrect {original.type} vertices or plane.");
                        CheckReopenedPath(saved, original);
                    }
                }
                Require(saved.Resolutions[0].SizeX == root.SizeX && saved.Resolutions[0].SizeY == root.SizeY &&
                    saved.Resolutions[0].PixelFormat == root.PixelFormat && saved.SizeC == source.SizeC &&
                    saved.Channels.Select(ch => ch.Name).SequenceEqual(source.Channels.Select(ch => ch.Name)),
                    $"OME-TIFF save changed the dimensions, bit depth or channel layout of series {series}.");
                bool measuredY = !fixture.Legacy;
                Require(Close(saved.Resolutions[0].PhysicalSizeX, root.PhysicalSizeX) &&
                    (!measuredY || Close(saved.Resolutions[0].PhysicalSizeY, root.PhysicalSizeY)),
                    "OME-TIFF save changed the spatial calibration.");
                Require((images[series].Element(ome + "Pixels")!.Attribute("PhysicalSizeY") != null) == measuredY,
                    "OME-TIFF save added or lost the base Y calibration.");
                Require(saved.PyramidNativeLevelCount == source.PyramidNativeLevelCount,
                    $"OME-TIFF save changed the number of native levels in series {series}.");
                var ids = images[series].Elements(ome + "AnnotationRef").Select(reference => (string?)reference.Attribute("ID"));
                var annotation = metadata.Descendants(ome + "MapAnnotation").Single(item =>
                    (string?)item.Attribute("Namespace") == "urn:bioimager:source-field:1" && ids.Contains((string?)item.Attribute("ID")));
                var offsets = annotation.Descendants(ome + "M").ToDictionary(entry => (string)entry.Attribute("K")!, entry => entry.Value);
                Require(Close(double.Parse(offsets["originXMicrometers"], CultureInfo.InvariantCulture), fixture.OriginX),
                    "OME-TIFF save lost the structured micron offset.");
                Require(measuredY == offsets.TryGetValue("originYMicrometers", out string? y) &&
                    (!measuredY || double.Parse(y!, CultureInfo.InvariantCulture) == 0), "OME-TIFF save changed Y calibration availability.");
                for (int level = 1; level < source.PyramidNativeLevelCount; level++)
                {
                    var originalSize = source.Resolutions[level];
                    var savedSize = saved.Resolutions[level];
                    Require(Close(savedSize.PhysicalSizeX, originalSize.PhysicalSizeX) &&
                        (!measuredY || Close(savedSize.PhysicalSizeY, originalSize.PhysicalSizeY)),
                        $"OME-TIFF save changed level {level} calibration in series {series}.");
                    if (source.IsZarrSource)
                    {
                        Require(double.Parse(offsets[$"pyramid:{level}:physicalSizeXMicrometers"], CultureInfo.InvariantCulture) == originalSize.PhysicalSizeX &&
                            measuredY == offsets.ContainsKey($"pyramid:{level}:physicalSizeYMicrometers") &&
                            (!measuredY || double.Parse(offsets[$"pyramid:{level}:physicalSizeYMicrometers"], CultureInfo.InvariantCulture) == originalSize.PhysicalSizeY),
                            $"OME-TIFF save did not record exact micron spacing at level {level} in series {series}.");
                    }
                }
                if (!savePlanes)
                {
                    Require(!images[series].Element(ome + "Pixels")!.Elements(ome + "Plane").Any(),
                        "OME-TIFF save included measured plane metadata when it was disabled.");
                    await PlaybackTimingRegression.CheckFieldSourceAsync(saved, fixture.Readout + " · Requested exposure 50 ms", sourceOnly: true);
                }
                else
                    await PlaybackTimingRegression.CheckFieldSourceAsync(saved, fixture.Readout, fixture.Legacy);
                for (int channel = 0; channel < saved.SizeC; channel++)
                {
                    var coordinate = new ZCT(0, channel, 0);
                    if (savePlanes && !fixture.Legacy)
                    {
                        var original = source.GetPlaneMetadata(coordinate);
                        var plane = saved.GetPlaneMetadata(coordinate);
                        Require(original != null && plane != null && Close(plane.Exposure, original.Exposure) &&
                            Close(plane.Location.X, original.Location.X) && Close(plane.Location.Y, original.Location.Y) &&
                            Close(plane.Location.Z, original.Location.Z), "OME-TIFF save changed exposure or measured stage position.");
                    }
                    Require(tiff.SetDirectory(directory++), "OME-TIFF save omitted a channel page.");
                    long[] reducedOffsets = tiff.GetField(TiffTag.SUBIFD)?[1].TolongArray() ?? [];
                    Require(reducedOffsets.Length == source.PyramidNativeLevelCount - 1,
                        $"OME-TIFF save attached the wrong reduced levels in series {series}, channel {channel}.");
                    int width = root.SizeX, height = root.SizeY;
                    byte[] expected = FixturePixels(width, height, fixture.Samples, channel, bgr: false);
                    for (int level = 0; level < saved.PyramidNativeLevelCount; level++)
                    {
                        if (level > 0)
                        {
                            (expected, width, height) = Reduce(expected, width, height, fixture.Samples, nearest: source.IsZarrSource);
                            Require(tiff.SetSubDirectory(reducedOffsets[level - 1]), "OME-TIFF save wrote an invalid reduced-level pointer.");
                            Require(tiff.GetField(TiffTag.SUBFILETYPE)[0].ToInt() == (int)FileType.REDUCEDIMAGE,
                                "OME-TIFF save failed to mark a reduced-resolution page.");
                        }
                        Require(tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt() == width && tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt() == height &&
                            saved.Resolutions[level].SizeX == width && saved.Resolutions[level].SizeY == height,
                            $"OME-TIFF save changed level {level} dimensions in series {series}.");
                        Require(tiff.IsTiled() == expectTiled,
                            $"OME-TIFF save used the wrong storage layout for {Path.GetFileName(source.SourceFile)} at level {level}.");
                        if (expectTiled)
                            Require(tiff.IsTiled() && tiff.GetField(TiffTag.TILEWIDTH)[0].ToInt() <= 256 &&
                                tiff.GetField(TiffTag.TILELENGTH)[0].ToInt() <= 256,
                                "OME-TIFF save did not use bounded tiles for a source field.");
                        CheckTiffPlane(tiff, expected, width, height, fixture.Samples * sizeof(ushort),
                            $"{Path.GetFileName(source.SourceFile)} series {series}, channel {channel}, level {level}");
                    }
                }
                if (fixture.VerifyZarrRoundTrip)
                {
                    await CheckViewerMeasurementAsync(saved, 1, measuredY: true);
                    await CheckCalibrationAfterZarrReexportAsync(saved, source, work.FullName);
                }
            }
            Require(tiff.NumberOfDirectories() == directory, "OME-TIFF save produced unexpected planes.");
            if (checkAnnotations)
            {
                await CheckZarrAnnotationSaveAsync(added[0], work.FullName);
                Console.WriteLine("PASS OME-TIFF and Zarr v2/v3 preserve text labels, ordered path vertices, shape bounds and line measurements");
            }
            if (prepared.Count == 1 && prepared[0].IsTemporary && !savePlanes)
            {
                byte[] original = File.ReadAllBytes(path);
                var image = prepared[0].Image;
                var resolution = image.Resolutions[0];
                try
                {
                    var changed = resolution;
                    changed.SizeX++;
                    image.Resolutions[0] = changed;
                    await Task.Run(() => BioImage.SaveOMESeries([image], path, savePlanes));
                    throw new InvalidOperationException("The OME-TIFF writer accepted stale Zarr source dimensions.");
                }
                catch (InvalidDataException ex) when (ex.Message.Contains("Zarr level 0 dimensions", StringComparison.Ordinal))
                {
                    Require(File.ReadAllBytes(path).SequenceEqual(original) && !work.EnumerateDirectories().Any(),
                        "A failed camera-field save replaced the destination or left a staged TIFF behind.");
                }
                finally
                {
                    image.Resolutions[0] = resolution;
                }
            }
        }
        finally
        {
            foreach (var (image, line, point, rectangle, ellipse, label, paths) in added)
            {
                image.Annotations.Remove(line);
                image.Annotations.Remove(point);
                image.Annotations.Remove(rectangle);
                image.Annotations.Remove(ellipse);
                image.Annotations.Remove(label);
                foreach (var path in paths)
                    image.Annotations.Remove(path);
            }
            foreach (var entry in prepared.Where(entry => entry.IsTemporary))
                release.Invoke(null, [entry.Image]);
            work.Delete(recursive: true);
        }
    }

    private static void CheckTiffPlane(Tiff tiff, byte[] expected, int width, int height, int bytesPerPixel, string description)
    {
        int rowBytes = width * bytesPerPixel;
        if (!tiff.IsTiled())
        {
            var scanline = new byte[rowBytes];
            for (int row = 0; row < height; row++)
            {
                Require(tiff.ReadScanline(scanline, row), $"Unable to read TIFF row {row} in {description}.");
                CheckPixels(scanline, expected.AsSpan(row * rowBytes, rowBytes), 0, row);
            }
            return;
        }

        int tileWidth = tiff.GetField(TiffTag.TILEWIDTH)[0].ToInt();
        int tileHeight = tiff.GetField(TiffTag.TILELENGTH)[0].ToInt();
        var tile = new byte[tiff.TileSize()];
        for (int y = 0; y < height; y += tileHeight)
        for (int x = 0; x < width; x += tileWidth)
        {
            int tileIndex = tiff.ComputeTile(x, y, 0, 0);
            Require(tiff.ReadEncodedTile(tileIndex, tile, 0, tile.Length) == tile.Length,
                $"Unable to read TIFF tile ({x}, {y}) in {description}.");
            int columns = Math.Min(tileWidth, width - x) * bytesPerPixel;
            for (int row = 0; row < Math.Min(tileHeight, height - y); row++)
                CheckPixels(tile.AsSpan(row * tileWidth * bytesPerPixel, columns),
                    expected.AsSpan((y + row) * rowBytes + x * bytesPerPixel, columns), x, y + row);
        }

        void CheckPixels(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expectedPixels, int x, int y)
        {
            if (actual.SequenceEqual(expectedPixels))
                return;
            int count = Math.Min(12, actual.Length);
            throw new InvalidDataException($"OME-TIFF save changed pixels at ({x}, {y}) in {description}. " +
                $"Expected {Convert.ToHexString(expectedPixels[..count])}, read {Convert.ToHexString(actual[..count])}.");
        }
    }

    private static readonly PointD LineStart = new(12.25, 24.5);
    private static readonly PointD LineEnd = new(53.75, 61.125);
    private static readonly PointD PointAnchor = new(47.25, 73.875);
    private static readonly PointD LabelAnchor = new(70.125, 29.375);
    private static readonly RectangleD RectanglePixels = new(31.125, 22.75, 58.5, 37.875);
    private static readonly RectangleD EllipsePixels = new(80.25, 45.125, 41.75, 24.5);
    private static readonly Dictionary<ROI.Type, PointD[]> PathPixels = new()
    {
        [ROI.Type.Polygon] = [new(14.25, 24.75), new(17.5, 65.125), new(74.875, 61), new(60.125, 32.125)],
        [ROI.Type.Polyline] = [new(56.75, 11.25), new(15.125, 61.5), new(45.75, 44), new(85.125, 20.25)],
        [ROI.Type.Freeform] = Enumerable.Range(0, 101).Select(index =>
        {
            double angle = index * (2 * Math.PI / 101);
            return new PointD(48.25 + 20 * Math.Cos(angle), 50.75 + 18 * Math.Sin(angle));
        }).ToArray()
    };

    private static bool SamePoints(IReadOnlyList<PointD> a, IReadOnlyList<PointD> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => Close(pair.First.X, pair.Second.X) && Close(pair.First.Y, pair.Second.Y));

    private static RectangleD AnnotationWorldBounds(BioImage image, RectangleD pixels)
    {
        var start = AnnotationWorldPoint(image, new PointD(pixels.X, pixels.Y));
        var end = AnnotationWorldPoint(image, new PointD(pixels.X + pixels.W, pixels.Y + pixels.H));
        return new RectangleD(start.X, start.Y, end.X - start.X, end.Y - start.Y);
    }

    private static bool SameBounds(RectangleD a, RectangleD b) =>
        Close(a.X, b.X) && Close(a.Y, b.Y) && Close(a.W, b.W) && Close(a.H, b.H);

    private static void CheckShapeDrag(BioImage image)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var dragType = typeof(Exporter).Assembly.GetType("BioGTK.Tools", throwOnError: true)!
            .GetNestedType("ShapeDrag", BindingFlags.NonPublic)!;
        var anchor = new PointD(50.5, 60.25);
        (PointD Pointer, RectangleD Bounds)[] moves =
        [
            (new(20.25, 25.5), new(20.25, 25.5, 30.25, 34.75)),
            (new(20.25, 25.5), new(20.25, 25.5, 30.25, 34.75)),
            (new(29, 87), new(29, 60.25, 21.5, 26.75)),
            (new(90, 10), new(50.5, 10, 39.5, 50.25)),
            (new(70.75, 99.5), new(50.5, 60.25, 20.25, 39.25))
        ];
        var coordinate = image.Coordinate;
        var untouchedBounds = new RectangleD(1, 2, 3, 4);
        foreach (var type in new[] { ROI.Type.Rectangle, ROI.Type.Ellipse })
        {
            var selected = new ROI { type = type, coord = coordinate, BoundingBox = untouchedBounds, Selected = true };
            var shape = new ROI { type = type, coord = coordinate, BoundingBox = new RectangleD(anchor.X, anchor.Y, 0, 0) };
            var drag = Activator.CreateInstance(dragType, Internal | BindingFlags.Public, null, [shape, anchor], null)!;
            var update = dragType.GetMethod("Update", Internal)!.CreateDelegate<Func<BioImage?, PointD, bool>>(drag);
            image.Annotations.AddRange([selected, shape]);
            try
            {
                foreach (var (pointer, bounds) in moves)
                {
                    Require(update(image, pointer) && SameBounds(shape.BoundingBox, bounds),
                        $"A {type} drag moved its original corner at pointer ({pointer.X}, {pointer.Y}).");
                    var corners = shape.GetPoints();
                    Require(corners.Length == 4 &&
                        Close(corners.Min(p => p.X), bounds.X) && Close(corners.Max(p => p.X), bounds.X + bounds.W) &&
                        Close(corners.Min(p => p.Y), bounds.Y) && Close(corners.Max(p => p.Y), bounds.Y + bounds.H),
                        $"The {type} drag left stale corner points.");
                }
                Require(SameBounds(selected.BoundingBox, untouchedBounds), $"Drawing a {type} changed a selected annotation.");

                image.Coordinate = new ZCT(coordinate.Z, coordinate.C, coordinate.T + 1);
                Require(!update(image, anchor) && !update(null, anchor) && SameBounds(shape.BoundingBox, moves[^1].Bounds),
                    $"A {type} drag changed after switching away from its plane or image.");
                image.Coordinate = coordinate;
                image.Annotations.Remove(shape);
                Require(!update(image, anchor), $"A {type} drag continued after the annotation was removed.");
            }
            finally
            {
                image.Coordinate = coordinate;
                image.Annotations.Remove(shape);
                image.Annotations.Remove(selected);
            }
        }
        Console.WriteLine("PASS rectangle and ellipse drags retain their first corner through direction changes");
    }

    private static PointD AnnotationWorldPoint(BioImage image, PointD pixel)
    {
        var schema = image.SlideBase?.Schema;
        var root = image.Resolutions[0];
        double x = schema?.Extent.MinX ?? image.Volume.Location.X;
        double y = schema == null ? image.Volume.Location.Y : -schema.Extent.MaxY;
        double scaleX = schema?.Resolutions[0].UnitsPerPixel ?? root.PhysicalSizeX;
        double scaleY = schema?.Resolutions[0].UnitsPerPixel ?? root.PhysicalSizeY;
        return new PointD(x + pixel.X * scaleX, y + pixel.Y * scaleY);
    }

    private static async Task CheckReopenedLineAsync(BioImage image, ROI original, bool measuredY = true)
    {
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
        var line = image.Annotations.Single(roi => roi.type == ROI.Type.Line);
        var start = AnnotationWorldPoint(image, LineStart);
        var end = AnnotationWorldPoint(image, LineEnd);
        Require(line.Text == original.Text && line.coord.Equals(original.coord) && line.GetPointCount() == 2 &&
            Close(line.GetPoint(0).X, start.X) && Close(line.GetPoint(0).Y, start.Y) &&
            Close(line.GetPoint(1).X, end.X) && Close(line.GetPoint(1).Y, end.Y),
            $"Reopening {Path.GetFileName(image.SourceFile)} changed the line's endpoints or plane.");

        var gtk = typeof(Exporter).Assembly;
        var schema = image.SlideBase?.Schema;
        var timing = await PlaybackTimingRegression.ReadTimingAsync(image);
        var grid = gtk.GetType("BioGTK.ViewerSpatialCalibration", throwOnError: true)!
            .GetMethod("ForDisplay", Internal)!.Invoke(null, [image, schema, schema?.Resolutions[0].UnitsPerPixel ?? 1, timing]);
        var describe = gtk.GetType("BioGTK.ImageView", throwOnError: true)!.GetMethod("DescribeSelectedLine", Internal)!;
        image.Coordinate = line.coord;
        line.Selected = true;
        var resolution = image.Resolutions[0];
        double dx = (LineEnd.X - LineStart.X) * resolution.PhysicalSizeX;
        double dy = LineEnd.Y - LineStart.Y;
        string expected = measuredY
            ? FormattableString.Invariant($"Line length {double.Hypot(dx, dy * resolution.PhysicalSizeY):G6} µm")
            : FormattableString.Invariant($"Line ΔX {dx:G6} µm, ΔY {dy:G6} px");
        string actual = (string)describe.Invoke(null, [image, schema, grid, timing])!;
        Require(actual == expected, $"Reopened line measurement was '{actual}', expected '{expected}'.");
    }

    private static void CheckReopenedPoint(BioImage image, ROI original) => CheckReopenedAnchor(image, original, PointAnchor);

    private static void CheckReopenedAnchor(BioImage image, ROI original, PointD pixel, float? expectedFontSize = null)
    {
        var expected = AnnotationWorldPoint(image, pixel);
        var annotation = image.Annotations.Single(roi => roi.type == original.type);
        Require(annotation.Text == original.Text && annotation.coord.Equals(original.coord) &&
            Close(annotation.fontSize, expectedFontSize ?? original.fontSize) && annotation.GetPointCount() == 1 &&
            Close(annotation.Point.X, expected.X) && Close(annotation.Point.Y, expected.Y) &&
            Close(annotation.X, expected.X) && Close(annotation.Y, expected.Y),
            $"Reopening {Path.GetFileName(image.SourceFile)} changed the {original.type} anchor, text, font size or plane. " +
            $"Read {annotation.GetPointCount()} point(s), anchor ({annotation.Point.X}, {annotation.Point.Y}), " +
            $"text '{annotation.Text}' and font size {annotation.fontSize}.");
    }

    private static void CheckReopenedBounds(BioImage image, ROI original, RectangleD pixels)
    {
        var expected = AnnotationWorldBounds(image, pixels);
        var shape = image.Annotations.Single(roi => roi.type == original.type);
        var corners = shape.GetPoints();
        Require(shape.Text == original.Text && shape.coord.Equals(original.coord) &&
            SameBounds(shape.BoundingBox, expected) && corners.Length == 4 &&
            Close(corners.Min(p => p.X), expected.X) && Close(corners.Max(p => p.X), expected.X + expected.W) &&
            Close(corners.Min(p => p.Y), expected.Y) && Close(corners.Max(p => p.Y), expected.Y + expected.H),
            $"Reopening {Path.GetFileName(image.SourceFile)} changed the {original.type} bounds, corners or plane.");
    }

    private static void CheckReopenedPath(BioImage image, ROI original)
    {
        var path = image.Annotations.Single(roi => roi.Text == original.Text);
        var expected = PathPixels[original.type].Select(pixel => AnnotationWorldPoint(image, pixel)).ToArray();
        Require(path.type == original.type && path.closed == original.closed && path.coord.Equals(original.coord) &&
            SamePoints(path.Points, expected),
            $"Reopening {Path.GetFileName(image.SourceFile)} changed the {original.type} vertices, closure or plane.");
    }

    private static async Task CheckZarrAnnotationSaveAsync(AnnotationFixture fixture, string directory)
    {
        var (image, line, point, rectangle, ellipse, label, paths) = fixture;
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
        var write = typeof(Exporter).GetMethod("WriteROIs", Internal)!;
        var save = typeof(Exporter).GetMethod("SaveZarr", Internal)!;
        var load = typeof(Exporter).Assembly.GetType("BioGTK.TabsView", throwOnError: true)!.GetMethod("TryLoadZarrROIs", Internal)!;
        string v3 = Path.Combine(directory, "annotations-v3.ome.zarr");
        string v2 = Path.Combine(directory, "annotations-v2.ome.zarr");
        Action<string> writeAnnotations = staging => write.Invoke(null, [image, staging, CancellationToken.None]);
        await Task.Run(() => save.Invoke(null, [image, v3, true, null, writeAnnotations, CancellationToken.None]));
        Program.CopyV2Layout(v3, v2, image.PyramidNativeLevelCount);
        var metadata = JsonNode.Parse(File.ReadAllText(Path.Combine(v3, "rois.json")))!.AsArray();
        var pointMetadata = metadata.Single(roi => (string?)roi?["Type"] == "Point")!.AsObject();
        var pixel = pointMetadata["PointPixels"]!.AsArray();
        Require(pixel.Count == 2 && Close((double)pixel[0]!, PointAnchor.X) && Close((double)pixel[1]!, PointAnchor.Y),
            "The Zarr sidecar stored the wrong point pixel.");
        var labelMetadata = metadata.Single(roi => (string?)roi?["Type"] == "Label")!.AsObject();
        var labelPixel = labelMetadata["LabelPixels"]!.AsArray();
        Require(labelPixel.Count == 2 && Close((double)labelPixel[0]!, LabelAnchor.X) && Close((double)labelPixel[1]!, LabelAnchor.Y),
            "The Zarr sidecar stored the wrong label pixel.");
        string legacyLabelPoint = (string)labelMetadata["Points"]!;
        labelMetadata["Points"] = "0,0";
        var rectangleMetadata = CheckPixelBounds("Rectangle", RectanglePixels);
        var ellipseMetadata = CheckPixelBounds("Ellipse", EllipsePixels);
        var legacyPathPoints = new List<(JsonObject Shape, string Points)>();
        foreach (var original in paths)
        {
            var shape = metadata.Single(roi => (string?)roi?["Text"] == original.Text)!.AsObject();
            var vertices = shape["PathPixels"]!.AsArray();
            var expected = PathPixels[original.type];
            Require(vertices.Count == expected.Length * 2 && expected.Select((vertex, index) =>
                Close((double)vertices[2 * index]!, vertex.X) && Close((double)vertices[2 * index + 1]!, vertex.Y)).All(matches => matches),
                $"The Zarr sidecar stored the wrong {original.type} vertices.");
            legacyPathPoints.Add((shape, (string)shape["Points"]!));
            shape["Points"] = "0,0";
        }
        string v2Sidecar = Path.Combine(v2, "rois.json");
        double legacyRectangleX = (double)rectangleMetadata["X"]!;
        double legacyEllipseWidth = (double)ellipseMetadata["W"]!;
        rectangleMetadata["X"] = legacyRectangleX + 128;
        ellipseMetadata["W"] = legacyEllipseWidth + 32;
        File.WriteAllText(v2Sidecar, metadata.ToJsonString());
        foreach (string path in new[] { v3, v2 })
        {
            using var reopened = await OpenAsync(path);
            load.Invoke(null, [reopened]);
            await CheckReopenedLineAsync(reopened, line);
            CheckReopenedPoint(reopened, point);
            CheckReopenedAnchor(reopened, label, LabelAnchor);
            CheckReopenedBounds(reopened, rectangle, RectanglePixels);
            CheckReopenedBounds(reopened, ellipse, EllipsePixels);
            foreach (var original in paths)
                CheckReopenedPath(reopened, original);
        }

        pointMetadata.Remove("PointPixels");
        labelMetadata.Remove("LabelPixels");
        labelMetadata["Points"] = legacyLabelPoint;
        rectangleMetadata.Remove("RectanglePixels");
        ellipseMetadata.Remove("EllipsePixels");
        foreach (var (shape, points) in legacyPathPoints)
        {
            shape.Remove("PathPixels");
            shape["Points"] = points;
        }
        rectangleMetadata["X"] = legacyRectangleX;
        ellipseMetadata["W"] = legacyEllipseWidth;
        File.WriteAllText(v2Sidecar, metadata.ToJsonString());
        using var legacy = await OpenAsync(v2);
        load.Invoke(null, [legacy]);
        CheckReopenedPoint(legacy, point);
        CheckReopenedAnchor(legacy, label, LabelAnchor);
        CheckReopenedBounds(legacy, rectangle, RectanglePixels);
        CheckReopenedBounds(legacy, ellipse, EllipsePixels);
        foreach (var original in paths)
            CheckReopenedPath(legacy, original);

        JsonObject CheckPixelBounds(string type, RectangleD expected)
        {
            var shape = metadata.Single(roi => (string?)roi?["Type"] == type)!.AsObject();
            var bounds = shape[$"{type}Pixels"]!.AsArray();
            Require(bounds.Count == 4 &&
                SameBounds(new RectangleD((double)bounds[0]!, (double)bounds[1]!, (double)bounds[2]!, (double)bounds[3]!), expected),
                $"The Zarr sidecar stored the wrong {type} bounds.");
            return shape;
        }
    }

    private static async Task CheckMaskRoundTripAsync(BioImage source)
    {
        const int MaskWidth = 5, MaskHeight = 3;
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
        byte[] foreground = [255, 0, 255, 0, 0, 0, 255, 0, 0, 255, 0, 255, 0, 0, 255];
        byte[] packed = [0xA2, 0x52];
        var plane = new ZCT(0, source.SizeC - 1, 0);
        var nativeBounds = new RectangleD(13, 24, MaskWidth, MaskHeight);
        const int MaskScaleX = 2, MaskScaleY = 3;
        var scaledBounds = new RectangleD(81.25, 16.25, MaskWidth * MaskScaleX, MaskHeight * MaskScaleY);
        var rasterizedBounds = new RectangleD(81, 16, scaledBounds.W, scaledBounds.H);
        using var nativeMask = MakeMask("11", nativeBounds);
        using var scaledMask = MakeMask("22", scaledBounds);
        var work = Directory.CreateTempSubdirectory("BioGTK-MaskRoundTrip-");
        source.Annotations.AddRange([nativeMask, scaledMask]);
        try
        {
            string tiffPath = Path.Combine(work.FullName, "masks.ome.tif");
            await Task.Run(() => BioImage.SaveOMESeries([source], tiffPath, true));
            using (var tiff = Tiff.Open(tiffPath, "r") ?? throw new InvalidDataException("Could not read the exported TIFF mask fixture."))
            {
                string xml = Encoding.UTF8.GetString(tiff.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0');
                var metadata = XDocument.Parse(xml);
                XNamespace ome = metadata.Root!.Name.Namespace;
                Require(metadata.Descendants(ome + "Mask").Count() == 2, "The TIFF writer left out a mask.");
                foreach (var mask in metadata.Descendants(ome + "Mask"))
                {
                    bool scaled = (string?)mask.Attribute("Text") == scaledMask.Text;
                    var expected = scaled ? scaledBounds : nativeBounds;
                    var payload = mask.Element(ome + "BinData")!;
                    var transform = mask.Element(ome + "Transform");
                    Require(Close((double)mask.Attribute("X")!, expected.X) && Close((double)mask.Attribute("Y")!, expected.Y) &&
                        (double?)mask.Attribute("Width") == MaskWidth && (double?)mask.Attribute("Height") == MaskHeight &&
                        (int?)mask.Attribute("TheC") == plane.C && Convert.FromBase64String(payload.Value).SequenceEqual(packed) &&
                        (int?)payload.Attribute("Length") == payload.Value.Length,
                        "The OME-TIFF mask did not store full-resolution pixel geometry and a packed binary raster.");
                    if (scaled)
                        Require(transform != null && Close((double)transform.Attribute("A00")!, MaskScaleX) &&
                            Close((double)transform.Attribute("A11")!, MaskScaleY), "The scaled TIFF mask lost its axis scaling.");
                }
            }
            using (var reopened = await OpenAsync(tiffPath))
            {
                CheckMask(reopened, reopened.Annotations.Single(roi => roi.Text == "11"), nativeBounds);
                CheckMask(reopened, reopened.Annotations.Single(roi => roi.Text == "22"), scaledBounds);
            }

            var write = typeof(Exporter).GetMethod("WriteROIs", Internal)!;
            var save = typeof(Exporter).GetMethod("SaveZarr", Internal)!;
            var load = typeof(Exporter).Assembly.GetType("BioGTK.TabsView", throwOnError: true)!.GetMethod("TryLoadZarrROIs", Internal)!;
            string v3 = Path.Combine(work.FullName, "mask-v3.ome.zarr");
            string v2 = Path.Combine(work.FullName, "mask-v2.ome.zarr");
            Action<string> writeAnnotations = staging =>
            {
                write.Invoke(null, [source, staging, CancellationToken.None]);
                Exporter.SaveLabelOverlaysAsync(source, [nativeMask, scaledMask], staging).GetAwaiter().GetResult();
            };
            await Task.Run(() => save.Invoke(null, [source, v3, true, null, writeAnnotations, CancellationToken.None]));
            Program.CopyV2Layout(v3, v2, source.PyramidNativeLevelCount);
            var sidecar = Path.Combine(v3, "rois.json");
            Require(!JsonNode.Parse(File.ReadAllText(sidecar))!.AsArray().Any(roi => (string?)roi?["Type"] == "Mask"),
                "The Zarr sidecar duplicated a mask without its pixels.");
            File.WriteAllText(Path.Combine(v2, "rois.json"), """[{"Type":"Mask","Text":"11"}]""");
            foreach (string path in new[] { v3, v2 })
            {
                using var reopened = await OpenAsync(path);
                load.Invoke(null, [reopened]);
                Require(!reopened.Annotations.Any(roi => roi.type == ROI.Type.Mask),
                    "Zarr reopened a placeholder mask without pixel data.");
                var masks = await Exporter.LoadLabelOverlaysAsync(reopened);
                try
                {
                    CheckMask(reopened, masks.Single(roi => roi.Text == "11"), nativeBounds);
                    CheckMask(reopened, masks.Single(roi => roi.Text == "22"), rasterizedBounds, MaskScaleX, MaskScaleY);
                }
                finally
                {
                    foreach (var mask in masks)
                        mask.Dispose();
                }
            }
            Console.WriteLine("PASS native and scaled mask alignment, bit packing and hit-testing in OME-TIFF and Zarr v2/v3");
        }
        finally
        {
            source.Annotations.Remove(nativeMask);
            source.Annotations.Remove(scaledMask);
            work.Delete(recursive: true);
        }

        ROI MakeMask(string name, RectangleD pixels)
        {
            var root = source.Resolutions[0];
            var origin = new PointD(source.Volume.Location.X + pixels.X * root.PhysicalSizeX,
                source.Volume.Location.Y + pixels.Y * root.PhysicalSizeY);
            var roi = ROI.CreateMask(plane, foreground, MaskWidth, MaskHeight, origin,
                pixels.W / MaskWidth * root.PhysicalSizeX, pixels.H / MaskHeight * root.PhysicalSizeY,
                preserveDimensions: true);
            roi.Text = name;
            return roi;
        }

        void CheckMask(BioImage image, ROI roi, RectangleD pixels, int expandX = 1, int expandY = 1)
        {
            var root = image.Resolutions[0];
            int width = MaskWidth * expandX, height = MaskHeight * expandY;
            Require(roi.coord == plane && roi.roiMask != null && roi.roiMask.Width == width && roi.roiMask.Height == height &&
                Close(roi.X, image.Volume.Location.X + pixels.X * root.PhysicalSizeX) &&
                Close(roi.Y, image.Volume.Location.Y + pixels.Y * root.PhysicalSizeY) &&
                Close(roi.W, pixels.W * root.PhysicalSizeX) && Close(roi.H, pixels.H * root.PhysicalSizeY),
                $"Reopening {Path.GetFileName(image.SourceFile)} changed the mask plane, dimensions or calibrated placement.");
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    Require(roi.roiMask.IsSelected(x, y) == (foreground[y / expandY * MaskWidth + x / expandX] != 0),
                        $"Reopening {Path.GetFileName(image.SourceFile)} changed mask pixel ({x}, {y}).");
            var gtk = typeof(Exporter).Assembly;
            var display = gtk.GetType("BioGTK.ViewerSpatialCalibration", throwOnError: true)!.GetMethod("MaskDisplayBounds", Internal)!;
            var hitTest = gtk.GetType("BioGTK.Tools", throwOnError: true)!.GetMethod("HitTestMask", Internal)!;
            var start = AnnotationWorldPoint(image, new PointD(pixels.X, pixels.Y));
            var end = AnnotationWorldPoint(image, new PointD(pixels.X + pixels.W, pixels.Y + pixels.H));
            var expected = new RectangleD(start.X, start.Y, end.X - start.X, end.Y - start.Y);
            Require(SameBounds((RectangleD)display.Invoke(null, [image, roi])!, expected),
                "The display mask did not align with the underlying image pixels.");
            double cellW = expected.W / MaskWidth, cellH = expected.H / MaskHeight;
            var on = new PointD(start.X + cellW * 0.5, start.Y + cellH * 0.5);
            var off = new PointD(start.X + cellW * 1.5, start.Y + cellH * 0.5);
            Require((bool)hitTest.Invoke(null, [roi, on, image])! && !(bool)hitTest.Invoke(null, [roi, off, image])!,
                "Mask hit-testing did not follow the displayed raster.");
        }
    }

    private static async Task CheckViewerMeasurementAsync(BioImage image, int level, bool measuredY)
    {
        const BindingFlags Internal = BindingFlags.NonPublic;
        var type = typeof(Exporter).Assembly.GetType("BioGTK.ViewerSpatialCalibration", throwOnError: true)!;
        var timing = await PlaybackTimingRegression.ReadTimingAsync(image);
        var schema = image.SlideBase?.Schema;
        var levelResolution = image.Resolutions[level];
        double zoom = schema?.Resolutions[level].UnitsPerPixel ?? 1;
        var grid = type.GetMethod("ForDisplay", BindingFlags.Static | Internal)!.Invoke(null, [image, schema, zoom, timing]);
        Require(grid != null && (int)type.GetProperty("Level")!.GetValue(grid)! == level,
            $"The viewer selected the wrong measurement level for {Path.GetFileName(image.SourceFile)}.");

        var point = new PointD(0.25, 10.5);
        double gridX = schema == null ? image.Resolutions[0].PhysicalSizeX : zoom;
        double gridY = schema == null ? image.Resolutions[0].PhysicalSizeY : zoom;
        double originX = schema?.Extent.MinX ?? image.Volume.Location.X;
        double originY = schema == null ? image.Volume.Location.Y : -schema.Extent.MaxY;
        var world = new PointD(originX + point.X * gridX, originY + point.Y * gridY);
        var cursor = type.GetMethod("CursorPixel", BindingFlags.Instance | Internal)!;
        Require(cursor.Invoke(grid, [world]) is PointD pixel && Close(pixel.X, point.X) && Close(pixel.Y, point.Y),
            "The viewer did not locate the cursor in the displayed raster.");
        Require(cursor.Invoke(grid, [new PointD(originX - gridX, world.Y)]) == null &&
            cursor.Invoke(grid, [new PointD(schema?.Extent.MaxX ?? originX + levelResolution.SizeX * gridX, world.Y)]) == null,
            "The viewer reported measurements outside the visible raster.");

        string expectedX = FormattableString.Invariant($"{point.X * levelResolution.PhysicalSizeX:G6} µm");
        string expectedY = measuredY ? FormattableString.Invariant($"{point.Y * levelResolution.PhysicalSizeY:G6} µm") : "10.5 px";
        string position = (string)type.GetMethod("DescribePosition", BindingFlags.Instance | Internal)!.Invoke(grid, [point])!;
        Require(position == $"Image X {expectedX}, Y {expectedY}", $"Unexpected viewer cursor units in '{position}'.");

        string expectedPitch = measuredY
            ? FormattableString.Invariant($"Pixel size X {levelResolution.PhysicalSizeX:G6}, Y {levelResolution.PhysicalSizeY:G6} µm/px")
            : FormattableString.Invariant($"Pixel size X {levelResolution.PhysicalSizeX:G6} µm/px");
        string pitch = (string)type.GetMethod("DescribePixelSize", BindingFlags.Instance | Internal)!.Invoke(grid, null)!;
        Require(pitch == expectedPitch, $"Unexpected viewer pixel spacing in '{pitch}'.");
    }

    private static async Task CheckLineMeasurementAsync(BioImage image, bool measuredY)
    {
        const BindingFlags Internal = BindingFlags.NonPublic;
        var gtk = typeof(Exporter).Assembly;
        var gridType = gtk.GetType("BioGTK.ViewerSpatialCalibration", throwOnError: true)!;
        var view = gtk.GetType("BioGTK.ImageView", throwOnError: true)!;
        var createGrid = gridType.GetMethod("ForDisplay", BindingFlags.Static | Internal)!;
        var describe = view.GetMethod("DescribeSelectedLine", BindingFlags.Static | Internal)!;
        var hitTest = gtk.GetType("BioGTK.Tools", throwOnError: true)!
            .GetMethod("HitTestLine", BindingFlags.Static | Internal)!;
        var timing = await PlaybackTimingRegression.ReadTimingAsync(image);
        var schema = image.SlideBase?.Schema;
        var root = image.Resolutions[0];
        double gridX = schema?.Resolutions[0].UnitsPerPixel ?? root.PhysicalSizeX;
        double gridY = schema?.Resolutions[0].UnitsPerPixel ?? root.PhysicalSizeY;
        var start = new PointD(12 * gridX, 15 * gridY);
        var end = new PointD(15 * gridX, 19 * gridY);
        var line = NewLine(image.Coordinate);
        var otherPlane = NewLine(new ZCT(image.Coordinate.Z, image.Coordinate.C, image.Coordinate.T + 1));
        var secondLine = NewLine(image.Coordinate);
        var zooms = schema == null ? [1d] : schema.Resolutions.Values.Select(resolution => resolution.UnitsPerPixel).ToArray();
        image.Annotations.Add(line);
        image.Annotations.Add(otherPlane);
        image.Annotations.Add(secondLine);
        secondLine.Selected = false;
        try
        {
            string expected = measuredY
                ? FormattableString.Invariant($"Line length {double.Hypot(3 * root.PhysicalSizeX, 4 * root.PhysicalSizeY):G6} µm")
                : FormattableString.Invariant($"Line ΔX {3 * root.PhysicalSizeX:G6} µm, ΔY 4 px");
            foreach (double zoom in zooms)
                Require(Describe(zoom) == expected, "The selected line changed length or units with zoom.");

            if (!measuredY)
            {
                line.UpdatePoint(new PointD(end.X, start.Y), 1);
                Require(Describe(zooms[0]) == FormattableString.Invariant($"Line length {3 * root.PhysicalSizeX:G6} µm"),
                    "A horizontal line lost the calibration of the axis it spans.");
                line.UpdatePoint(new PointD(start.X, end.Y), 1);
                Require(Describe(zooms[0]) == "Line length 4 px", "An uncalibrated vertical line was labeled in microns.");
            }

            secondLine.Selected = true;
            Require(Describe(zooms[0]).Length == 0, "The viewer reported an ambiguous measurement for two selected lines.");
            line.Selected = secondLine.Selected = false;
            Require(Describe(zooms[0]).Length == 0, "A selected line from a different plane leaked into the readout.");
        }
        finally
        {
            image.Annotations.Remove(line);
            image.Annotations.Remove(otherPlane);
            image.Annotations.Remove(secondLine);
        }

        var unitless = Activator.CreateInstance(gridType, [0, 40, 40, new PointD(0, 0), 1d, 1d, 40d, 40d, null, null]);
        string pixelLength = (string)gridType.GetMethod("DescribeLineLength", BindingFlags.Instance | Internal)!
            .Invoke(unitless, [new PointD(0, 0), new PointD(3, 4)])!;
        Require(pixelLength == "Line length 5 px", "An uncalibrated diagonal did not use pixel distance.");
        Require((bool)hitTest.Invoke(null, [new PointD(5, 1), new PointD(0, 0), new PointD(10, 0), 2d])! &&
            (bool)hitTest.Invoke(null, [new PointD(1, 5), new PointD(0, 0), new PointD(0, 10), 2d])! &&
            !(bool)hitTest.Invoke(null, [new PointD(5, 0), new PointD(0, 0), new PointD(10, 10), 2d])!,
            "The Move tool did not select lines by their screen-space stroke.");

        ROI NewLine(ZCT coordinate)
        {
            var roi = new ROI { type = ROI.Type.Line, coord = coordinate, Selected = true };
            roi.AddPoint(start);
            roi.AddPoint(end);
            return roi;
        }

        string Describe(double zoom)
        {
            var grid = createGrid.Invoke(null, [image, schema, zoom, timing]);
            return (string)describe.Invoke(null, [image, schema, grid, timing])!;
        }
    }

    private static async Task CheckCalibrationAfterZarrReexportAsync(BioImage tiff, BioImage original, string directory)
    {
        string v3 = Path.Combine(directory, "calibration-v3.ome.zarr");
        string v2 = Path.Combine(directory, "calibration-v2.ome.zarr");
        await Task.Run(() => Exporter.SaveZarr(tiff, v3, includeV2: true));
        Program.CopyV2Layout(v3, v2, original.PyramidNativeLevelCount);
        foreach (var path in new[] { v3, v2 })
        {
            using var saved = await OpenAsync(path);
            Require(saved.PyramidNativeLevelCount == original.PyramidNativeLevelCount,
                "Re-exporting the calibrated TIFF to Zarr changed the number of native levels.");
            for (int level = 0; level < original.PyramidNativeLevelCount; level++)
            {
                var resolution = original.Resolutions[level];
                var (x, y) = (resolution.PhysicalSizeX, resolution.PhysicalSizeY);
                Require(saved.Resolutions[level].PhysicalSizeX == x && saved.Resolutions[level].PhysicalSizeY == y &&
                    saved.levels[level].EffectiveAxes.Where(axis => axis.Name is "x" or "y").All(axis => axis.Unit == "micrometer"),
                    $"Re-exporting to {Path.GetFileName(path)} changed the micron calibration at level {level}.");
                for (int channel = 0; channel < original.SizeC; channel++)
                {
                    var coordinate = new ZCT(0, channel, 0);
                    byte[] expected = await original.GetTileBytesRaw(original.GetFrameIndex(0, channel, 0), level,
                        0, 0, resolution.SizeX, resolution.SizeY, coordinate);
                    byte[] actual = await saved.GetTileBytesRaw(saved.GetFrameIndex(0, channel, 0), level,
                        0, 0, resolution.SizeX, resolution.SizeY, coordinate);
                    Require(actual.AsSpan().SequenceEqual(expected),
                        $"Re-exporting to {Path.GetFileName(path)} changed channel {channel} pixels at level {level}.");
                }
            }
        }
    }

    private static async Task<BioImage> OpenAsync(string path, int series = 0) =>
        await BioImage.OpenFile(path, series, false, false, false, 0, 0, 0, 0)
        ?? throw new InvalidDataException($"BioLib could not open {path}.");

    private static byte[] FixturePixels(int width, int height, int samples, int channel, bool bgr)
    {
        byte[] pixels = new byte[width * height * samples * sizeof(ushort)];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        for (int s = 0; s < samples; s++)
        {
            int captureSample = bgr ? s : samples - 1 - s;
            ushort value = (ushort)(1000 + channel * 421 + y * 11 + x * 7 + captureSample * 10_000);
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(((y * width + x) * samples + s) * 2), value);
        }
        return pixels;
    }

    private static (byte[] Pixels, int Width, int Height) Reduce(byte[] pixels, int width, int height, int samples, bool nearest)
    {
        int nextWidth = (width + (nearest ? 1 : 0)) / 2;
        int nextHeight = (height + (nearest ? 1 : 0)) / 2;
        byte[] reduced = new byte[nextWidth * nextHeight * samples * sizeof(ushort)];
        for (int y = 0; y < nextHeight; y++)
        for (int x = 0; x < nextWidth; x++)
        for (int s = 0; s < samples; s++)
        {
            int value = Sample(2 * x, 2 * y, s);
            if (!nearest)
                value = (value + Sample(2 * x + 1, 2 * y, s) + Sample(2 * x, 2 * y + 1, s) + Sample(2 * x + 1, 2 * y + 1, s) + 2) / 4;
            BinaryPrimitives.WriteUInt16LittleEndian(reduced.AsSpan(((y * nextWidth + x) * samples + s) * 2), (ushort)value);
        }
        return (reduced, nextWidth, nextHeight);

        ushort Sample(int x, int y, int s) => BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan(((y * width + x) * samples + s) * 2));
    }

    private static bool Close(double expected, double actual) => Math.Abs(expected - actual) < 1e-6;

    private static void Require(bool expected, string message)
    {
        if (!expected)
            throw new InvalidDataException(message);
    }
}
