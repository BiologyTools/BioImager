extern alias BioGTKExport;

using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AForge;
using BioLib;
using BitMiracle.LibTiff.Classic;
using Exporter = BioGTKExport::BioLib.Zarr;

namespace BioImager.ZarrExportRegression;

internal static class CameraExportInterop
{
    internal static async Task CheckRecoveredFixturesAsync(string directory)
    {
        var failures = new List<Exception>();
        foreach (var (name, check) in new (string Name, Func<string, Task> Check)[]
        {
            ("recovered.ome.tif", CheckRecoveredTiffAsync), ("recovered.ome.zarr", CheckRecoveredZarrAsync)
        })
        {
            string path = Path.Combine(directory, name);
            try { await check(path); }
            catch (Exception ex) { failures.Add(new InvalidDataException($"{name} failed its BioGTK import check. {ex.Message}", ex)); }
            foreach (bool saveZarr in new[] { true, false })
            {
                try { await CheckRecoveredReexportAsync(path, saveZarr); }
                catch (Exception ex)
                {
                    failures.Add(new InvalidDataException($"{name} failed its BioGTK export check to {(saveZarr ? "OME-Zarr" : "OME-TIFF")}. {ex.Message}", ex));
                }
            }
        }
        if (failures.Count > 0)
            throw new AggregateException("Recovered time-lapse interoperability checks failed.", failures);
        await OmeTiffCancellationRegression.CheckAsync(directory);
    }

    private static async Task CheckRecoveredReexportAsync(string path, bool saveZarr)
    {
        using var source = await OpenAsync(path);
        var scratch = Directory.CreateTempSubdirectory("BioGTK-RecoveryExport-");
        try
        {
            string target = Path.Combine(scratch.FullName, saveZarr ? "export.ome.zarr" : "export.ome.tif");
            if (saveZarr)
                await Task.Run(() => Exporter.SaveZarr(source, target, includeV2: true));
            else
                await SaveOmeTiffAsync(source, target);
            using var copy = await OpenAsync(target);
            await CheckReexportedPlanesAsync(source, copy, samples: 1, sampleBytes: 2);
            if (saveZarr)
            {
                using var v3 = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(target, "zarr.json")));
                using var v2 = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(target, ".zattrs")));
                RequireRecoveryCounts(v3.RootElement.GetProperty("attributes"));
                RequireRecoveryCounts(v2.RootElement);
                string v2Path = await CheckV2PyramidCalibrationAsync(source, target);
                if (source.IsZarrSource)
                    await CheckUncalibratedPyramidAxisAsync(v2Path);
            }
            else
            {
                var ome = ReadTiffXml(target);
                var image = ome.Root!.Element(ome.Root.Name.Namespace + "Image")!;
                RequireTiffRecovery(ome, image);
                CheckTiffCaptureSettings(ome, image, exposure: null, interval: 0.03);
                if (source.IsZarrSource)
                {
                    string roundTrip = Path.Combine(scratch.FullName, "round-trip.ome.zarr");
                    await Task.Run(() => Exporter.SaveZarr(copy, roundTrip, includeV2: true));
                    using var reopened = await OpenAsync(roundTrip);
                    await CheckReexportedPlanesAsync(source, reopened, samples: 1, sampleBytes: 2);
                    await CheckV2PyramidCalibrationAsync(source, roundTrip);
                }
            }
            await CheckCameraTimingRoundTripAsync(source, copy);
            Console.WriteLine($"PASS {Path.GetFileName(path)} re-export to {(saveZarr ? "OME-Zarr v3/v2" : "OME-TIFF")} kept its recovery counts, capture timing, micron calibration, and native pyramid planes.");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static async Task<string> CheckV2PyramidCalibrationAsync(BioImage source, string zarrPath)
    {
        string v2Path = Path.Combine(Path.GetDirectoryName(zarrPath)!, "v2.ome.zarr");
        Program.CopyV2Layout(zarrPath, v2Path, source.PyramidNativeLevelCount);
        using var legacy = await OpenAsync(v2Path);
        CheckPyramidCalibration(source, legacy);
        return v2Path;
    }

    private static async Task CheckUncalibratedPyramidAxisAsync(string v2Path)
    {
        string attributesPath = Path.Combine(v2Path, ".zattrs");
        var attributes = JsonNode.Parse(await File.ReadAllTextAsync(attributesPath))!;
        var axes = (attributes["ome"] ?? attributes)["multiscales"]![0]!["axes"]!.AsArray();
        var y = axes.OfType<JsonObject>().Single(axis => (string?)axis["name"] == "y");
        Require(y.Remove("unit"), "The test Zarr pyramid needs a calibrated Y axis before removing its unit.");
        await File.WriteAllTextAsync(attributesPath, attributes.ToJsonString());

        using var source = await OpenAsync(v2Path);
        string target = Path.Combine(Path.GetDirectoryName(v2Path)!, "without-y-unit.ome.tif");
        await SaveOmeTiffAsync(source, target);
        var ome = ReadTiffXml(target);
        XNamespace ns = ome.Root!.Name.Namespace;
        var image = ome.Root.Element(ns + "Image")!;
        Require(image.Element(ns + "Pixels")!.Attribute("PhysicalSizeY") == null &&
            !ome.Descendants(ns + "M").Any(entry => ((string?)entry.Attribute("K"))?.EndsWith(":physicalSizeYMicrometers", StringComparison.Ordinal) == true),
            "OME-TIFF assigned microns to a Y axis with no calibration unit.");

        using var copy = await OpenAsync(target);
        var timing = await PlaybackTimingRegression.ReadTimingAsync(copy);
        var calibration = typeof(Exporter).Assembly.GetType("BioGTK.ViewerSpatialCalibration", throwOnError: true)!
            .GetMethod("ForLevel", BindingFlags.Static | BindingFlags.NonPublic)!;
        for (int level = 0; level < source.PyramidNativeLevelCount; level++)
        {
            var spacing = calibration.Invoke(null, [copy, copy.SlideBase!.Schema, level, timing]);
            Require(spacing != null && Close((double?)spacing.GetType().GetProperty("MicronsX")!.GetValue(spacing) ?? double.NaN,
                source.Resolutions[level].PhysicalSizeX) && spacing.GetType().GetProperty("MicronsY")!.GetValue(spacing) == null,
                $"BioGTK reported an incorrect metric axis at level {level} after OME-TIFF export.");
        }
        Console.WriteLine("PASS OME-TIFF export kept calibrated X spacing and left the uncalibrated Y axis in pixels at both levels.");
    }

    internal static async Task SaveOmeTiffAsync(BioImage source, string target, bool savePlanes = true)
    {
        var tabs = typeof(Exporter).Assembly.GetType("BioGTK.TabsView", throwOnError: true)!;
        var prepare = tabs.GetMethod("GetOmeExportImageAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var (image, temporary) = await (Task<(BioImage Image, bool IsTemporary)>)prepare.Invoke(null, [source, CancellationToken.None])!;
        try
        {
            if (source.IsZarrSource)
                Require(temporary && image.Buffers.Count == 0 && image.PyramidNativeLevelCount == source.PyramidNativeLevelCount,
                    "OME-TIFF preparation loaded source planes or changed the native pyramid depth.");
            await Task.Run(() => BioImage.SaveOMESeries([image], target, savePlanes));
            if (source.IsZarrSource || (source.isPyramidal && (long)source.SizeX * source.SizeY > 256 * 256))
                CheckBoundedTiffTiles(target, source.SourceFile);
        }
        finally
        {
            if (temporary)
                tabs.GetMethod("ReleaseTemporaryExportImage", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [image]);
        }
    }

    private static void CheckBoundedTiffTiles(string path, string source)
    {
        using var tiff = Tiff.Open(path, "r") ?? throw new InvalidDataException("BitMiracle could not open the tiled OME-TIFF export.");
        Require(tiff.IsTiled() && tiff.GetField(TiffTag.TILEWIDTH)[0].ToInt() is > 0 and <= 256 &&
            tiff.GetField(TiffTag.TILELENGTH)[0].ToInt() is > 0 and <= 256,
            $"OME-TIFF export did not use bounded tiles for {Path.GetFileName(source)}.");
    }

    internal static async Task CheckReexportedPlanesAsync(BioImage source, BioImage copy, int samples, int sampleBytes)
    {
        Require(Shape(source) == Shape(copy) && Names(source) == Names(copy),
            $"Re-export changed the saved dimensions or channels: {Shape(copy)} [{Names(copy)}].");
        CheckPyramidCalibration(source, copy);
        for (int level = 0; level < copy.PyramidNativeLevelCount; level++)
        {
            for (int t = 0; t < copy.SizeT; t++)
            for (int z = 0; z < copy.SizeZ; z++)
            for (int c = 0; c < copy.SizeC; c++)
            {
                var plane = new ZCT(z, c, t);
                byte[] original = await ReadPlaneAsync(source, level, plane, samples, sampleBytes);
                byte[] pixels = await ReadPlaneAsync(copy, level, plane, samples, sampleBytes);
                Require(original.AsSpan().SequenceEqual(pixels), $"Re-export changed the plane at level {level}, Z={z}, C={c}, T={t}.");
            }
        }
    }

    private static void CheckPyramidCalibration(BioImage source, BioImage copy)
    {
        Require(copy.PyramidNativeLevelCount == source.PyramidNativeLevelCount,
            $"Re-export changed the number of native pyramid levels to {copy.PyramidNativeLevelCount}.");
        for (int level = 0; level < copy.PyramidNativeLevelCount; level++)
        {
            var original = source.Resolutions[level];
            var exported = copy.Resolutions[level];
            Require(original.SizeX == exported.SizeX && original.SizeY == exported.SizeY,
                $"Re-export changed the geometry of native level {level}.");
            Require(Close(exported.PhysicalSizeX, original.PhysicalSizeX) &&
                Close(exported.PhysicalSizeY, original.PhysicalSizeY) && Close(exported.PhysicalSizeZ, original.PhysicalSizeZ),
                $"Re-export changed native level {level} from {original.PhysicalSizeX}, {original.PhysicalSizeY}, " +
                $"{original.PhysicalSizeZ} µm to {exported.PhysicalSizeX}, {exported.PhysicalSizeY}, {exported.PhysicalSizeZ} µm.");
        }
    }

    internal static async Task CheckCameraTimingRoundTripAsync(BioImage source, BioImage copy)
    {
        Require(Shape(source) == Shape(copy), "The OME export changed the playback dimensions.");
        var sourceTiming = await PlaybackTimingRegression.ReadTimingAsync(source);
        var copyTiming = await PlaybackTimingRegression.ReadTimingAsync(copy);
        var describe = sourceTiming.GetType().GetMethod("DescribePlaneTiming", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var interval = sourceTiming.GetType().GetMethod("GetIntervalSeconds", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int t = 0; t < copy.SizeT; t++)
        for (int z = 0; z < copy.SizeZ; z++)
        for (int c = 0; c < copy.SizeC; c++)
        {
            var plane = new ZCT(z, c, t);
            string expected = (string)describe.Invoke(sourceTiming, [plane])!;
            string actual = (string)describe.Invoke(copyTiming, [plane])!;
            double? sourceInterval = (double?)interval.Invoke(sourceTiming, [plane]);
            double? copyInterval = (double?)interval.Invoke(copyTiming, [plane]);
            Require(actual == expected && (sourceInterval == copyInterval ||
                (sourceInterval.HasValue && copyInterval.HasValue && Close(sourceInterval.Value, copyInterval.Value))),
                $"Re-export changed capture timing at Z={z}, C={c}, T={t}. Expected '{expected}' with delay {sourceInterval}, " +
                $"got '{actual}' with delay {copyInterval}.");
        }
    }

    private static void CheckTiffCaptureSettings(XDocument ome, XElement image, double? exposure, double? interval)
    {
        XNamespace ns = image.Name.Namespace;
        var linked = image.Elements(ns + "AnnotationRef").Select(reference => (string?)reference.Attribute("ID")).ToHashSet();
        CheckSetting("capture-exposure", "requestedExposureMilliseconds", exposure);
        CheckSetting("capture-timing", "requestedIntervalSeconds", interval);

        void CheckSetting(string kind, string key, double? expected)
        {
            var annotation = ome.Descendants(ns + "MapAnnotation").SingleOrDefault(item =>
                (string?)item.Attribute("Namespace") == $"urn:bioimager:{kind}:1" && linked.Contains((string?)item.Attribute("ID")));
            var entry = annotation?.Descendants(ns + "M").SingleOrDefault(item => (string?)item.Attribute("K") == key);
            Require(expected.HasValue ? entry != null && Close((double)entry, expected.Value) : annotation == null,
                $"The saved OME-TIFF changed the linked {key} value. Expected {expected}, got {entry?.Value}.");
        }
    }

    internal static XDocument ReadTiffXml(string path)
    {
        using var tiff = Tiff.Open(path, "r") ?? throw new IOException($"Could not open {path}.");
        return XDocument.Parse(Encoding.UTF8.GetString(tiff.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0'));
    }

    private static XElement RequireTiffRecovery(XDocument ome, XElement image)
    {
        XNamespace ns = image.Name.Namespace;
        var recovery = ome.Descendants(ns + "MapAnnotation").Single(item =>
            (string?)item.Attribute("Namespace") == "urn:bioimager:time-lapse-recovery:1");
        var values = recovery.Descendants(ns + "M").ToDictionary(item => (string)item.Attribute("K")!, item => (int)item);
        Require(values["plannedTimePoints"] == 5 && values["recoveredTimePoints"] == 2 &&
            image.Elements(ns + "AnnotationRef").Any(reference => (string?)reference.Attribute("ID") == (string?)recovery.Attribute("ID")),
            "The recovered TIFF lost its linked recovery counts.");
        return recovery;
    }

    private static void RequireRecoveryCounts(JsonElement root)
    {
        var counts = root.GetProperty("bioimager").GetProperty("timeLapseRecovery");
        Require(counts.GetProperty("plannedTimePoints").GetInt32() == 5 && counts.GetProperty("recoveredTimePoints").GetInt32() == 2,
            "The recovered Zarr lost its recovery counts.");
    }

    private static async Task CheckRecoveredTiffAsync(string tiffPath)
    {
        var ome = ReadTiffXml(tiffPath);
        XNamespace ns = ome.Root!.Name.Namespace;
        var image = ome.Root.Element(ns + "Image")!;
        var recovery = RequireTiffRecovery(ome, image);
        var elapsed = image.Element(ns + "Pixels")!.Elements(ns + "Plane").ToDictionary(plane =>
            new ZCT((int)plane.Attribute("TheZ")!, (int)plane.Attribute("TheC")!, (int)plane.Attribute("TheT")!),
            plane => (double)plane.Attribute("DeltaT")!);
        using var baseHashes = TiffInterop.ReadChecksums(ome, "PlaneChecksums");
        using var pyramidHashes = TiffInterop.ReadChecksums(ome, "PyramidChecksums");
        await CheckRecoveredImageAsync(tiffPath, baseHashes.RootElement, pyramidHashes.RootElement, coordinate => elapsed[coordinate]);

        var link = image.Elements(ns + "AnnotationRef").Single(item => (string?)item.Attribute("ID") == (string?)recovery.Attribute("ID"));
        link.Remove();
        Require(InvokeRecoveryReader("ReadTiffRecovery", ome.Root!, image, 2) == null,
            "BioGTK read recovery counts from an unlinked TIFF annotation.");
        image.Add(link);
        recovery.Descendants(ns + "M").Single(item => (string?)item.Attribute("K") == "recoveredTimePoints").Value = "3";
        Require(InvokeRecoveryReader("ReadTiffRecovery", ome.Root!, image, 2) == null,
            "BioGTK showed TIFF recovery counts that disagree with the saved time axis.");
    }

    private static async Task CheckRecoveredZarrAsync(string zarrPath)
    {
        using var root = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(zarrPath, "zarr.json")));
        var attributes = root.RootElement.GetProperty("attributes");
        RequireRecoveryCounts(attributes);
        var camera = attributes.GetProperty("bioimager");
        await CheckRecoveredImageAsync(zarrPath, camera.GetProperty("planeChecksums"), camera.GetProperty("pyramidChecksums"),
            coordinate => camera.TryGetProperty("planeElapsedSecondsByChannel", out var byChannel)
                ? byChannel[coordinate.T][coordinate.Z][coordinate.C].GetDouble()
                : camera.GetProperty("planeElapsedSeconds")[coordinate.T][coordinate.Z].GetDouble());

        using var malformed = JsonDocument.Parse("""
            {"timeLapseRecovery":{"plannedTimePoints":5,"recoveredTimePoints":"2"}}
            """);
        using var mismatched = JsonDocument.Parse("""
            {"timeLapseRecovery":{"plannedTimePoints":5,"recoveredTimePoints":3}}
            """);
        Require(InvokeRecoveryReader("ReadZarrRecovery", malformed.RootElement, 2) == null &&
            InvokeRecoveryReader("ReadZarrRecovery", mismatched.RootElement, 2) == null,
            "BioGTK accepted malformed or mismatched Zarr recovery counts.");
    }

    private static object? InvokeRecoveryReader(string name, params object[] arguments) => typeof(Exporter).Assembly
        .GetType("BioGTK.ImagePlaybackTiming", throwOnError: true)!.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, arguments);

    private static async Task CheckRecoveredImageAsync(string path, JsonElement baseHashes, JsonElement pyramidHashes,
        Func<ZCT, double> readElapsed)
    {
        using var image = await OpenAsync(path);
        string name = Path.GetFileName(path);
        Require(image.SizeX == 301 && image.SizeY == 257 && image.SizeZ == 3 && image.SizeC == 2 && image.SizeT == 2 &&
            image.Channels.Select(c => c.Name).SequenceEqual(["Caméra 1", "Caméra 2"]),
            $"BioGTK opened {name} with unexpected camera dimensions or channels: {Shape(image)} [{Names(image)}].");
        Require(image.isPyramidal && image.PyramidNativeLevelCount == 2 && image.Resolutions.Count == 2,
            $"Expected 2 pyramid levels in {name}. BioGTK reported {image.PyramidNativeLevelCount} native levels, " +
            $"{image.Resolutions.Count} viewer levels, and pyramidal mode {image.isPyramidal}.");
        bool zarr = image.IsZarrSource;
        var timing = await PlaybackTimingRegression.ReadTimingAsync(image);
        var gtk = typeof(Exporter).Assembly;
        var calibration = gtk.GetType("BioGTK.ViewerSpatialCalibration", throwOnError: true)!
            .GetMethod("ForLevel", BindingFlags.Static | BindingFlags.NonPublic)!;
        var playbackDelay = gtk.GetType("BioGTK.ImageView", throwOnError: true)!
            .GetMethod("GetTimePlaybackIntervalSeconds", BindingFlags.Static | BindingFlags.NonPublic)!;
        var interval = timing.GetType().GetMethod("GetIntervalSeconds", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var describe = timing.GetType().GetMethod("DescribePlaneTiming", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var schema = image.SlideBase?.Schema;
        for (int level = 0; level < 2; level++)
        {
            var resolution = image.Resolutions[level];
            int width = level == 0 ? 301 : zarr ? 151 : 150, height = level == 0 ? 257 : zarr ? 129 : 128;
            Require(resolution.SizeX == width && resolution.SizeY == height && resolution.PixelFormat == PixelFormat.Format16bppGrayScale &&
                Close(resolution.PhysicalSizeZ, 2.5), $"{name} lost the expected raster geometry or Z calibration at level {level}.");
            double dx = 0.5 * (zarr ? 1 << level : 301.0 / width), dy = 0.4 * (zarr ? 1 << level : 257.0 / height);
            var spatial = calibration.Invoke(null, [image, schema, level, timing]);
            Require(spatial != null && Close((double?)spatial.GetType().GetProperty("MicronsX")!.GetValue(spatial) ?? double.NaN, dx) &&
                Close((double?)spatial.GetType().GetProperty("MicronsY")!.GetValue(spatial) ?? double.NaN, dy),
                $"BioGTK lost independent X/Y calibration in microns for {name} level {level}.");
            var hashes = (level == 0 ? baseHashes : pyramidHashes.GetProperty("levels")[level - 1]).GetProperty("timepoints");
            for (int t = 0; t < image.SizeT; t++)
            for (int z = 0; z < image.SizeZ; z++)
            for (int c = 0; c < image.SizeC; c++)
            {
                var plane = new ZCT(z, c, t);
                byte[] pixels = await ReadPlaneAsync(image, level, plane, samples: 1, sampleBytes: 2);
                Require(string.Equals(hashes[t][z * image.SizeC + c].GetString(), Convert.ToHexString(SHA256.HashData(pixels)),
                    StringComparison.OrdinalIgnoreCase), $"BioGTK changed the recovered pixels in {name} at Z={z}, C={c}, T={t}, level {level}.");
                if (z == 0 && c == image.SizeC - 1)
                    await CheckDisplayTileAsync(image, level, plane, pixels, width, samples: 1, sampleBytes: 2);
            }
        }
        for (int z = 0; z < image.SizeZ; z++)
        for (int c = 0; c < image.SizeC; c++)
        {
            var first = new ZCT(z, c, 0);
            var last = new ZCT(z, c, 1);
            double elapsed = readElapsed(last), measured = elapsed - readElapsed(first);
            Require(measured > 0 && Close((double)playbackDelay.Invoke(null, [timing, first, 1, 1500])!, measured) &&
                Close((double)playbackDelay.Invoke(null, [timing, last, 1, 1500])!, measured) &&
                interval.Invoke(timing, [last]) == null,
                $"BioGTK used the wrong recovered playback interval for {name} at Z={z}, C={c}.");
            var status = (string)describe.Invoke(timing, [last])!;
            Require(status.Contains($"Elapsed {elapsed:G6} s", StringComparison.Ordinal) &&
                status.Contains($"Requested interval {0.03:G6} s", StringComparison.Ordinal),
                $"BioGTK lost the measured and requested camera timing for {name}.");
            Require(status.Contains("Recovered 2 of 5 planned time points", StringComparison.Ordinal),
                $"BioGTK omitted the recovery counts in the readout for {name}.");
        }
        Console.WriteLine($"PASS {name} in BioGTK with 24 verified native planes, micron calibration, measured playback timing, and recovery counts in the readout.");
    }

    internal static async Task CheckFixturesAsync(string directory, string? keepRgb16Exports = null)
    {
        string tiff = Path.Combine(directory, "mono16.ome.tif");
        string zarr = Path.Combine(directory, "mono16.ome.zarr");
        Require(File.Exists(tiff) != Directory.Exists(zarr), "Choose a fixture directory produced by one camera writer.");
        string sourceExtension = File.Exists(tiff) ? ".ome.tif" : ".ome.zarr";
        string flatExtension = sourceExtension == ".ome.tif" ? ".ome.zarr" : ".ome.tif";
        string exports = Path.Combine(directory, "camera-exports");
        Require(Directory.Exists(exports), "Generate Camera Review exports with the current acquisition fixture writer.");
        if (keepRgb16Exports != null)
        {
            Require(File.Exists(tiff), "Use TIFF fixtures to retain the direct RGB16 camera pyramid conversions.");
            Require(!Directory.CreateDirectory(keepRgb16Exports).EnumerateFileSystemInfos().Any(),
                "Choose an empty directory for the converted RGB16 fixtures.");
        }

        foreach (var (fixture, label, format) in new[]
        {
            ("mono16", "series", PixelFormat.Format16bppGrayScale),
            ("partial-mosaic", "mosaic", PixelFormat.Format16bppGrayScale),
            ("rgb8", "rgb8", PixelFormat.Format24bppRgb),
            ("rgb16", "rgb16", PixelFormat.Format48bppRgb)
        })
        {
            bool mosaic = label == "mosaic";
            using var original = await OpenAsync(Path.Combine(directory, fixture + sourceExtension));
            using var flat = await OpenAsync(Path.Combine(exports, label + "-flat" + flatExtension));
            using var pyramid = await OpenAsync(Path.Combine(exports, label + "-pyramid" + sourceExtension));
            await CheckCopyAsync(original, flat, format, mosaic, pyramidal: false, reverseCaptureZ: flat.IsZarrSource);
            await CheckCopyAsync(original, pyramid, format, mosaic, pyramidal: true, reverseCaptureZ: pyramid.IsZarrSource);
            if (!mosaic)
            {
                await CheckCameraTiffReexportAsync(original, format);
                if (!flat.IsZarrSource)
                {
                    await CheckCameraTiffReexportAsync(flat, format);
                    if (label == "series")
                        await CheckCameraTiffReexportAsync(flat, format, bigTiff: true);
                }
                await CheckZarrReexportAsync(flat.IsZarrSource ? pyramid : flat, format);
                if (!original.IsZarrSource)
                    await CheckZarrReexportAsync(original, format, fixture == "rgb16" ? keepRgb16Exports : null);
            }
        }
    }

    private static async Task CheckCameraTiffReexportAsync(BioImage source, PixelFormat format, bool bigTiff = false)
    {
        var workspace = Directory.CreateTempSubdirectory("BioGTK-CameraTiffExport-");
        try
        {
            string path = Path.Combine(workspace.FullName, bigTiff ? "export.ome.btf" : "export.ome.tif");
            await SaveOmeTiffAsync(source, path);
            if (bigTiff)
            {
                using var tiff = TiffInterop.OpenBigTiffWithBitMiracle(path);
                Require(!tiff.IsTiled() && tiff.GetField(TiffTag.ROWSPERSTRIP)[0].ToInt() > 0 &&
                    tiff.ReadEncodedStrip(0, new byte[tiff.StripSize()], 0, -1) > 0,
                    "BitMiracle did not read an encoded strip in the flat BigTIFF.");
                Console.WriteLine("PASS BitMiracle opened the flat BigTIFF and read its pixel strips.");
            }
            var ome = ReadTiffXml(path);
            CheckTiffCaptureSettings(ome, ome.Root!.Element(ome.Root.Name.Namespace + "Image")!, 17.625, 0.13);
            using var reopened = await OpenAsync(path);
            int samples = format is PixelFormat.Format24bppRgb or PixelFormat.Format48bppRgb ? 3 : 1;
            int sampleBytes = format is PixelFormat.Format16bppGrayScale or PixelFormat.Format48bppRgb ? 2 : 1;
            await CheckReexportedPlanesAsync(source, reopened, samples, sampleBytes);
            await CheckCameraTimingRoundTripAsync(source, reopened);
            Console.WriteLine($"PASS {Path.GetFileName(source.SourceFile)} re-export to OME-TIFF kept capture settings, measured playback timing, and native pyramid planes.");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static async Task CheckZarrReexportAsync(BioImage tiff, PixelFormat format, string? keepExports = null)
    {
        var workspace = keepExports == null ? Directory.CreateTempSubdirectory("BioGTK-TiffZarr-")
            : Directory.CreateDirectory(keepExports);
        try
        {
            string name = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(tiff.SourceFile));
            string v3 = Path.Combine(workspace.FullName, name + "-v3.ome.zarr");
            string v2 = Path.Combine(workspace.FullName, name + "-v2.ome.zarr");
            await Task.Run(() => Exporter.SaveZarr(tiff, v3, includeV2: true));
            Program.CopyV2Layout(v3, v2, tiff.Resolutions.Count);
            var root = tiff.Resolutions[0];
            XDocument ome;
            using (var source = Tiff.Open(tiff.SourceFile, "r") ?? throw new IOException("Unable to read the TIFF checksum annotations."))
                ome = XDocument.Parse(Encoding.UTF8.GetString(source.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0'));
            using var sourcePlanes = TiffInterop.ReadChecksums(ome, "PlaneChecksums");
            using var sourcePyramid = tiff.isPyramidal ? TiffInterop.ReadChecksums(ome, "PyramidChecksums") : null;
            foreach (string path in new[] { v3, v2 })
            {
                using var reopened = await OpenAsync(path);
                var camera = reopened.zarrReader.RawAttributes!.Value.GetProperty("bioimager");
                Require(camera.TryGetProperty("planeChecksums", out var planes) && JsonElement.DeepEquals(planes, sourcePlanes.RootElement),
                    $"{path} lost the TIFF's full-resolution checksums.");
                if (sourcePyramid != null)
                    Require(camera.TryGetProperty("pyramidChecksums", out var pyramid) && JsonElement.DeepEquals(pyramid, sourcePyramid.RootElement),
                        $"{path} lost the TIFF's native pyramid checksums.");
                else
                    Require(!camera.TryGetProperty("pyramidChecksums", out _), $"{path} contains checksums for missing reduced levels.");
                TiffInterop.CheckSpatialTransforms(reopened, (root.PhysicalSizeX, root.PhysicalSizeY, root.PhysicalSizeZ),
                    new Point3D(root.StageSizeX, root.StageSizeY, root.StageSizeZ));
                // BioGTK preserves the native TIFF levels and Z order when writing Zarr.
                await CheckCopyAsync(tiff, reopened, format, mosaic: false, pyramidal: tiff.isPyramidal,
                    reverseCaptureZ: false, preserveNativeLevels: true);
            }
            if (!tiff.isPyramidal && format == PixelFormat.Format24bppRgb)
                await CheckEditedTiffReexportAsync(tiff, Path.Combine(workspace.FullName, name + "-edited.ome.zarr"));
        }
        finally
        {
            if (keepExports == null)
                workspace.Delete(recursive: true);
        }
    }

    private static async Task CheckEditedTiffReexportAsync(BioImage tiff, string path)
    {
        var plane = new ZCT(0, 0, 0);
        byte[] pixels = tiff.Buffers[tiff.GetFrameIndex(plane.Z, plane.C, plane.T)].Bytes;
        byte original = pixels[0];
        try
        {
            pixels[0] ^= 1;
            await Task.Run(() => Exporter.SaveZarr(tiff, path));
            using var reopened = await OpenAsync(path);
            var camera = reopened.zarrReader.RawAttributes!.Value.GetProperty("bioimager");
            Require(!camera.TryGetProperty("planeChecksums", out _), "BioGTK attached stale TIFF checksums to edited pixels.");
            var copied = await ReadPlaneAsync(reopened, 0, plane, samples: 3, sampleBytes: 1);
            Require(copied.AsSpan().SequenceEqual(pixels), "BioGTK exported the original TIFF pixels after an edit.");

            string omeTiff = Path.ChangeExtension(path, ".tif");
            await SaveOmeTiffAsync(tiff, omeTiff);
            using var reopenedTiff = await OpenAsync(omeTiff);
            var copiedTiff = await ReadPlaneAsync(reopenedTiff, 0, plane, samples: 3, sampleBytes: 1);
            Require(copiedTiff.AsSpan().SequenceEqual(pixels), "BioGTK’s OME-TIFF export discarded an edited camera plane.");
        }
        finally
        {
            pixels[0] = original;
        }
    }

    private static async Task CheckCopyAsync(BioImage original, BioImage copy, PixelFormat format, bool mosaic, bool pyramidal,
        bool reverseCaptureZ, bool preserveNativeLevels = false)
    {
        const int expectedPyramidDepth = 3;
        int levels = pyramidal ? expectedPyramidDepth : 1;
        string name = Path.GetFileName(copy.SourceFile);
        var full = original.Resolutions[0];
        int samples = format == PixelFormat.Format16bppGrayScale ? 1 : 3;
        int sampleBytes = format == PixelFormat.Format24bppRgb ? 1 : 2;
        Require(copy.SizeX == original.SizeX && copy.SizeY == original.SizeY && copy.SizeZ == original.SizeZ
            && copy.SizeT == original.SizeT && copy.SizeC == original.SizeC
            && copy.Channels.Select(c => c.Name).SequenceEqual(original.Channels.Select(c => c.Name)),
            $"{name} opened as {Shape(copy)} [{Names(copy)}]. Expected {Shape(original)} [{Names(original)}].");
        int nativeLevels = copy.IsZarrSource ? copy.PyramidNativeLevelCount : Math.Max(1, copy.PyramidNativeLevelCount);
        Require(nativeLevels == levels && copy.Resolutions.Count == levels
            && copy.isPyramidal == (pyramidal || copy.IsZarrSource),
            $"{name} opened with the wrong number of native resolutions or in the wrong viewer mode.");

        if (mosaic)
            await AcquisitionMetadataCsvRegression.CheckMosaicAsync(copy);
        else
        {
            await AcquisitionMetadataCsvRegression.CheckPlanesAsync(copy, reverseZ: reverseCaptureZ,
                expectMeasuredTiming: true, checkFileSafety: false);
            await PlaybackTimingRegression.CheckAsync(copy, firstZ: reverseCaptureZ ? 0.772 : 0.696,
                secondZ: reverseCaptureZ ? 0.696 : 0.772, lastInterval: reverseCaptureZ ? 0.848 : 0.924,
                elapsedSeconds: reverseCaptureZ ? 0.696 : 1.101, exposureMilliseconds: reverseCaptureZ ? 5 : 6,
                requestedExposureMilliseconds: 17.625, requestedIntervalSeconds: 0.13);
        }

        object? timing = mosaic && copy.IsZarrSource ? null : await PlaybackTimingRegression.ReadTimingAsync(copy);
        var viewerCalibration = typeof(Exporter).Assembly.GetType("BioGTK.ViewerSpatialCalibration", throwOnError: true)!
            .GetMethod("ForLevel", BindingFlags.Static | BindingFlags.NonPublic)!;
        var schema = copy.SlideBase?.Schema;
        Require(mosaic || (Close(full.PhysicalSizeX, 0.41) && Close(full.PhysicalSizeY, 0.52)),
            "The original camera fixture opened with incorrect micron calibration.");
        for (int level = 0; level < levels; level++)
        {
            var resolution = copy.Resolutions[level];
            int factor = 1 << level;
            var native = preserveNativeLevels ? original.Resolutions[level] : full;
            int width = preserveNativeLevels ? native.SizeX
                : copy.IsZarrSource ? (full.SizeX + factor - 1) / factor : full.SizeX / factor;
            int height = preserveNativeLevels ? native.SizeY
                : copy.IsZarrSource ? (full.SizeY + factor - 1) / factor : full.SizeY / factor;
            Require(resolution.SizeX == width && resolution.SizeY == height && resolution.PixelFormat == format,
                $"{name} has unexpected raster dimensions or sample type at level {level}.");
            double dx = preserveNativeLevels ? native.PhysicalSizeX
                : full.PhysicalSizeX * (copy.IsZarrSource ? factor : (double)full.SizeX / width);
            double dy = preserveNativeLevels ? native.PhysicalSizeY
                : full.PhysicalSizeY * (copy.IsZarrSource ? factor : (double)full.SizeY / height);
            Require(Close(resolution.PhysicalSizeX, dx) && Close(resolution.PhysicalSizeY, dy)
                && (mosaic || Close(resolution.PhysicalSizeZ, 2.7)), $"{name} lost its micron calibration at level {level}.");

            var calibration = viewerCalibration.Invoke(null, [copy, schema, level, timing]);
            Require(calibration != null
                && Close((double?)calibration.GetType().GetProperty("MicronsX")!.GetValue(calibration) ?? double.NaN, dx)
                && Close((double?)calibration.GetType().GetProperty("MicronsY")!.GetValue(calibration) ?? double.NaN, dy),
                $"BioGTK could not display the independent X/Y calibration for {name} level {level}.");
        }

        bool reverseZ = original.IsZarrSource != reverseCaptureZ;
        var camera = preserveNativeLevels ? copy.zarrReader.RawAttributes!.Value.GetProperty("bioimager") : default;
        for (int t = 0; t < copy.SizeT; t++)
        for (int z = 0; z < copy.SizeZ; z++)
        for (int c = 0; c < copy.SizeC; c++)
        {
            int sourceZ = reverseZ ? copy.SizeZ - z - 1 : z;
            byte[] baseline = await ReadPlaneAsync(original, 0, new ZCT(sourceZ, c, t), samples, sampleBytes);
            var coordinate = new ZCT(z, c, t);
            byte[] actual = await ReadPlaneAsync(copy, 0, coordinate, samples, sampleBytes);
            if (!actual.AsSpan().SequenceEqual(baseline))
            {
                int firstByte = 0;
                while (actual[firstByte] == baseline[firstByte])
                    firstByte++;
                int pixelOffset = firstByte / (samples * sampleBytes) * samples * sampleBytes;
                string read = Convert.ToHexString(actual.AsSpan(pixelOffset, samples * sampleBytes));
                string wanted = Convert.ToHexString(baseline.AsSpan(pixelOffset, samples * sampleBytes));
                throw new InvalidDataException($"{name} changed pixel {pixelOffset / (samples * sampleBytes)} at T={t}, Z={z}, C={c}. Expected {wanted}, read {read}.");
            }
            if (!mosaic)
            {
                int capture = t * copy.SizeZ + (reverseCaptureZ ? copy.SizeZ - z - 1 : z);
                int mask = sampleBytes == 1 ? byte.MaxValue : ushort.MaxValue;
                for (int sample = 0; sample < samples; sample++)
                {
                    int marker = (1000 + capture * 7000 + c * 421 + sample * 29) & mask;
                    Require(ReadSample(actual, sample, sampleBytes) == marker,
                        $"{name} imported a different sample {sample} at T={t}, Z={z}, C={c}.");
                }
            }

            byte[] expected = baseline;
            int width = full.SizeX, height = full.SizeY;
            for (int level = 0; level < levels; level++)
            {
                if (level > 0)
                {
                    expected = preserveNativeLevels
                        ? await ReadPlaneAsync(original, level, new ZCT(sourceZ, c, t), samples, sampleBytes)
                        : Reduce(expected, width, height, samples, sampleBytes, copy.IsZarrSource);
                    actual = await ReadPlaneAsync(copy, level, coordinate, samples, sampleBytes);
                    Require(actual.SequenceEqual(expected), $"{name} changed level {level} at T={t}, Z={z}, C={c}.");
                }
                var resolution = copy.Resolutions[level];
                width = resolution.SizeX;
                height = resolution.SizeY;
                if (preserveNativeLevels)
                {
                    var hashes = level == 0 ? camera.GetProperty("planeChecksums")
                        : camera.GetProperty("pyramidChecksums").GetProperty("levels")[level - 1];
                    string? savedHash = hashes.GetProperty("timepoints")[t][z * copy.SizeC + c].GetString();
                    Require(string.Equals(savedHash, Convert.ToHexString(SHA256.HashData(actual)), StringComparison.OrdinalIgnoreCase),
                        $"{name} failed its saved pixel checksum at T={t}, Z={z}, C={c}, level {level}.");
                }
                if (t == copy.SizeT - 1 && z == 0 && c == copy.SizeC - 1)
                {
                    if (copy.isPyramidal)
                        await CheckDisplayTileAsync(copy, level, coordinate, expected, width, samples, sampleBytes);
                    else if (samples == 3)
                        CheckDisplayPlane(copy, coordinate, expected, width, sampleBytes);
                }
            }
        }

        Console.WriteLine($"PASS {name} imports with {levels} resolutions, original planes and calibrated BioGTK readouts");
    }

    private static async Task<BioImage> OpenAsync(string path)
    {
        Require(Path.Exists(path), $"Missing camera export fixture {path}.");
        return await BioImage.OpenFile(path, 0, false, false, false, 0, 0, 0, 0)
            ?? throw new InvalidDataException($"BioLib could not open {path}.");
    }

    private static async Task<byte[]> ReadPlaneAsync(BioImage image, int level, ZCT plane, int samples, int sampleBytes)
    {
        var size = image.Resolutions[level];
        int frame = image.GetFrameIndex(plane.Z, plane.C, plane.T);
        byte[] raw = await image.GetTileBytesRaw(frame, level, 0, 0, size.SizeX, size.SizeY, plane);
        Require(raw?.Length == size.SizeX * size.SizeY * samples * sampleBytes,
            $"BioLib did not return a complete plane from {image.SourceFile} at level {level}.");
        // Zarr and flat 8-bit TIFF buffers use BGR. Bio-Formats supplies RGB for the other TIFF reads.
        if (samples == 3 && !image.IsZarrSource && (image.isPyramidal || sampleBytes == 2))
            for (int pixel = 0; pixel < raw!.Length; pixel += 3 * sampleBytes)
                for (int b = 0; b < sampleBytes; b++)
                    (raw[pixel + b], raw[pixel + 2 * sampleBytes + b]) = (raw[pixel + 2 * sampleBytes + b], raw[pixel + b]);
        return raw!;
    }

    private static async Task CheckDisplayTileAsync(BioImage image, int level, ZCT plane, byte[] expected,
        int width, int samples, int sampleBytes)
    {
        const int offset = 1;
        const int size = 16;
        var display = await image.SlideBase.Image.TryReadRegionAsync(level, offset, offset, size, size, plane);
        Require(display is { Length: size * size * 4 }, $"BioGTK could not read a display tile from {image.SourceFile}.");
        if (samples == 3)
            CheckBgra(display, expected, width, sampleBytes, offset, size, size, $"{image.SourceFile} at level {level}");
    }

    private static void CheckDisplayPlane(BioImage image, ZCT plane, byte[] expected, int width, int sampleBytes)
    {
        int frame = image.GetFrameIndex(plane.Z, plane.C, plane.T);
        var buffer = image.Buffers[frame];
        using var raw = buffer.GetImageRGBA(buffer.LittleEndian);
        CheckBgra(raw.Bytes, expected, width, sampleBytes, 0, width, 16, $"{image.SourceFile} in Raw mode");

        var fullRange = new IntRange(0, sampleBytes == 1 ? byte.MaxValue : ushort.MaxValue);
        using var filtered = image.GetFiltered(plane, fullRange, fullRange, fullRange);
        using var filteredDisplay = filtered.GetImageRGBA(filtered.LittleEndian);
        CheckBgra(filteredDisplay.Bytes, expected, width, sampleBytes, 0, width, 16, $"{image.SourceFile} in Filtered mode");
    }

    private static void CheckBgra(byte[] display, byte[] expected, int sourceWidth, int sampleBytes,
        int offset, int width, int height, string context)
    {
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int source = ((y + offset) * sourceWidth + x + offset) * 3 * sampleBytes;
            int destination = (y * width + x) * 4;
            Require(display[destination] == expected[source + sampleBytes - 1]
                && display[destination + 1] == expected[source + 2 * sampleBytes - 1]
                && display[destination + 2] == expected[source + 3 * sampleBytes - 1]
                && display[destination + 3] == 255,
                $"BioGTK displayed different RGB samples from {context}, pixel ({x}, {y}).");
        }
    }

    private static byte[] Reduce(byte[] pixels, int width, int height, int samples, int sampleBytes, bool nearest)
    {
        int columns = nearest ? (width + 1) / 2 : width / 2;
        int rows = nearest ? (height + 1) / 2 : height / 2;
        byte[] reduced = new byte[columns * rows * samples * sampleBytes];
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < columns; x++)
        for (int s = 0; s < samples; s++)
        {
            int top = (2 * y * width + 2 * x) * samples + s;
            int sample = Read(top);
            if (!nearest)
                sample = (sample + Read(top + samples) + Read(top + width * samples)
                    + Read(top + (width + 1) * samples) + 2) / 4;
            int destination = ((y * columns + x) * samples + s) * sampleBytes;
            if (sampleBytes == 1)
                reduced[destination] = (byte)sample;
            else
                BinaryPrimitives.WriteUInt16LittleEndian(reduced.AsSpan(destination), (ushort)sample);
        }
        return reduced;

        int Read(int sample) => ReadSample(pixels, sample, sampleBytes);
    }

    private static int ReadSample(byte[] pixels, int sample, int sampleBytes) =>
        sampleBytes == 1 ? pixels[sample] : BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan(sample * 2));

    private static bool Close(double expected, double observed) => Math.Abs(expected - observed) < 1e-8;

    private static string Shape(BioImage image) => $"{image.SizeX} × {image.SizeY}, Z/C/T {image.SizeZ}/{image.SizeC}/{image.SizeT}";
    private static string Names(BioImage image) => string.Join(", ", image.Channels.Select(channel => channel.Name));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
