extern alias BioGTKExport;

using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BioLib;
using ZarrNET.Core;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;
using Exporter = BioGTKExport::BioLib.Zarr;

namespace BioImager.ZarrExportRegression;

internal static class Program
{
    private const string MosaicFieldsPath = "bioimager/mosaic-fields.jsonl";

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--verify-recovered-time-lapse-fixtures", string recoveryFixtures])
        {
            try
            {
                await CameraExportInterop.CheckRecoveredFixturesAsync(recoveryFixtures);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        if (args is ["--verify-camera-export-fixtures", string exportFixtures, ..])
        {
            try
            {
                string? keepRgb16Exports = args switch
                {
                    [_, _] => null,
                    [_, _, "--keep-rgb16-exports", string output] => Path.GetFullPath(output),
                    _ => throw new ArgumentException("Pass an empty directory after --keep-rgb16-exports.")
                };
                await CameraExportInterop.CheckFixturesAsync(exportFixtures, keepRgb16Exports);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        if (args is ["--verify-shared-zarr-reader", string protectedMosaic])
        {
            try
            {
                await AcquisitionMetadataCsvRegression.CheckSharedReaderAsync(protectedMosaic);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        if (args is ["--verify-remote-mosaic-csv", string localMosaic, string remoteMosaic, ..])
        {
            try
            {
                string? exportDirectory = null;
                if (args is [_, _, _, .., "--keep-exports", string output])
                {
                    exportDirectory = Path.GetFullPath(output);
                    args = args[..^2];
                }
                Require(args.Length <= 7 && Directory.Exists(localMosaic),
                    "Provide a local mosaic directory, its HTTP(S) or S3 URL, and up to four error fixture URLs.");
                await AcquisitionMetadataCsvRegression.CheckRemoteMosaicAsync(localMosaic, remoteMosaic,
                    args.ElementAtOrDefault(3), args.ElementAtOrDefault(4), args.ElementAtOrDefault(5), args.ElementAtOrDefault(6),
                    exportDirectory);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        if (args is ["--verify-tiff-round-trip-fixtures", string tiffDirectory, ..] && Directory.Exists(tiffDirectory))
        {
            try
            {
                string? exports = args switch
                {
                    [_, _] => null,
                    [_, _, "--keep-exports", string tiffExports] => Path.GetFullPath(tiffExports),
                    _ => throw new ArgumentException("Pass an empty directory after --keep-exports.")
                };
                await TiffInterop.CheckFixturesAsync(tiffDirectory, exports);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        if ((args.Length != 1 && args is not [_, "--keep-exports", _]) || !Directory.Exists(args[0]))
        {
            Console.Error.WriteLine("Run ZarrExportRegression <fixture directory> [--keep-exports <empty output directory>], "
                + "--verify-tiff-round-trip-fixtures <fixture directory> [--keep-exports <empty output directory>], or "
                + "--verify-remote-mosaic-csv <local mosaic> <remote mosaic> [<missing log mosaic>] [<slow log mosaic>] [<short log mosaic>] "
                + "[<malformed streaming log mosaic>] [--keep-exports <empty output directory>], "
                + "--verify-shared-zarr-reader <HTTP mosaic with a protected field log>, "
                + "--verify-recovered-time-lapse-fixtures <fixture directory>, "
                + "or --verify-camera-export-fixtures <fixture directory> [--keep-rgb16-exports <empty output directory>].");
            return 2;
        }

        bool retain = args.Length == 3;
        var workspace = retain ? Directory.CreateDirectory(Path.GetFullPath(args[2]))
            : Directory.CreateTempSubdirectory("BioGTK-ZarrExportRegression-");
        try
        {
            Require(!workspace.EnumerateFileSystemInfos().Any(), "Choose an empty export directory.");
            await CheckFixturesAsync(Path.GetFullPath(args[0]), workspace.FullName);
            if (!retain)
                workspace.Delete(recursive: true);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Console.Error.WriteLine($"Exports retained in {workspace.FullName}");
            return 1;
        }
    }

    private static async Task CheckFixturesAsync(string fixtures, string workspace)
    {
        if (Directory.Exists(Path.Combine(fixtures, "camera-exports")))
            await CameraExportInterop.CheckFixturesAsync(fixtures);
        await CheckBackgroundZarrLabelLoadsAsync(workspace);
        await CheckSparseWholeSlideLabelsAsync(workspace);
        await CheckRemoteLabelChunkReadsAsync(workspace);
        await CheckWideLabelOverlaysAsync(workspace);
        var modes = new[]
        {
            (Name: "mono8", Samples: 1, Channels: 3, Dtype: "uint8"),
            (Name: "mono16", Samples: 1, Channels: 3, Dtype: "uint16"),
            (Name: "rgb8", Samples: 3, Channels: 2, Dtype: "uint8"),
            (Name: "rgb16", Samples: 3, Channels: 2, Dtype: "uint16")
        };
        foreach (var mode in modes)
        {
            string source = Path.Combine(fixtures, mode.Name + ".ome.zarr");
            Require(Directory.Exists(source), $"Missing camera fixture {source}");
            using var image = await BioImage.OpenFile(source, 0, false, false, false, 0, 0, 0, 0);
            Require(image?.levels?.Count > 1, $"The fixture at '{source}' needs native pyramid levels.");

            var camera = image.zarrReader.RawAttributes!.Value.GetProperty("bioimager");
            string[] labels = Enumerable.Range(1, mode.Channels).Select(i => $"Caméra {i}").ToArray();
            Require(camera.GetProperty("samplesPerChannel").GetInt32() == mode.Samples &&
                camera.GetProperty("cameraChannelNames").EnumerateArray().Select(value => value.GetString()).SequenceEqual(labels),
                $"Unexpected camera layout in {source}");
            var shape = image.levels[0].Shape;
            Require(shape.SequenceEqual(new long[] { 3, mode.Samples * mode.Channels, 2, 519, 603 }) &&
                image.levels[0].DataType == mode.Dtype, $"Unexpected array dimensions or data type in {source}");
            VerifyStagePositions(image, source, mode.Channels);
            if (mode.Name == "mono8")
            {
                await PlaybackTimingRegression.CheckAsync(image, firstZ: 0.772, secondZ: 0.696, lastInterval: 0.848,
                    elapsedSeconds: 0.696, exposureMilliseconds: 5, requestedExposureMilliseconds: 17.625,
                    requestedIntervalSeconds: 0.13);
                await AcquisitionMetadataCsvRegression.CheckPlanesAsync(image, reverseZ: true, expectMeasuredTiming: true,
                    checkFileSafety: true);
                await Task.Run(() => CheckAtomicExport(image, workspace));
                await CheckLabelVersionsAsync(image, workspace);
            }

            string v3 = Path.Combine(workspace, mode.Name + "-v3.ome.zarr");
            string v2 = Path.Combine(workspace, mode.Name + "-v2.ome.zarr");
            await Task.Run(() => Exporter.SaveZarr(image, v3, includeV2: true));
            CopyV2Layout(v3, v2, image.levels.Count);
            CheckV2ImageBytes(image, v2);
            await CompareExportAsync(image, v3, labels, mode.Samples);
            await CompareExportAsync(image, v2, labels, mode.Samples);
            if (mode.Name == "mono8")
                await CheckZarrPlaybackFallbackAsync(v3);
        }

        string mosaic = Path.Combine(fixtures, "partial-mosaic.ome.zarr");
        using var scan = await BioImage.OpenFile(mosaic, 0, false, false, false, 0, 0, 0, 0);
        Require(scan != null && File.Exists(Path.Combine(mosaic, MosaicFieldsPath)), "The partial mosaic fixture is missing its field record.");
        await AcquisitionMetadataCsvRegression.CheckMosaicAsync(scan);
        await FieldInterop.CheckFixturesAsync(fixtures, scan, ".ome.zarr");
        string mosaicV3 = Path.Combine(workspace, "mosaic-v3.ome.zarr");
        string mosaicV2 = Path.Combine(workspace, "mosaic-v2.ome.zarr");
        await Task.Run(() => Exporter.SaveZarr(scan, mosaicV3, includeV2: true));
        CopyV2Layout(mosaicV3, mosaicV2, scan.levels.Count);
        string[] mosaicChannels = ["Caméra 1", "Caméra 2", "Caméra 3"];
        await CompareExportAsync(scan, mosaicV3, mosaicChannels, 1, mosaic);
        await CompareExportAsync(scan, mosaicV2, mosaicChannels, 1, mosaic);
    }

    private static async Task CheckZarrPlaybackFallbackAsync(string path)
    {
        string metadataPath = Path.Combine(path, "zarr.json");
        string original = File.ReadAllText(metadataPath);
        var metadata = JsonNode.Parse(original)!;
        var attributes = metadata["attributes"]!;
        var camera = attributes["bioimager"]!.AsObject();
        camera["planeElapsedSeconds"]![0]![1] = null;
        camera["planeExposureSeconds"]![0]![1] = null;
        camera["planeExposureSeconds"]![1]![1] = null;
        var multiscale = attributes["ome"]!["multiscales"]![0]!;
        multiscale["axes"]![0]!["unit"] = "millisecond";
        multiscale["axes"]![3]!.AsObject().Remove("unit");
        multiscale["axes"]![4]!["unit"] = "nanometer";
        var datasets = multiscale["datasets"]!.AsArray();
        for (int level = 0; level < datasets.Count; level++)
        {
            var transforms = datasets[level]!["coordinateTransformations"]!.AsArray();
            var scale = transforms.Single(item => item?["type"]?.GetValue<string>() == "scale")!["scale"]!;
            scale[0] = 130 + 20 * level;
            scale[2] = 6;
            scale[3] = 1 + level;
            scale[4] = 400 + 400 * level;
            var origin = transforms.Single(item => item?["type"]?.GetValue<string>() == "translation")!["translation"]!;
            origin[0] = -25 + 5 * level;
            origin[2] = 96 + 4 * level;
            origin[3] = -2 * level;
            origin[4] = -50 + 3 * level;
        }
        multiscale["coordinateTransformations"] = JsonNode.Parse("""
            [{"type":"scale","scale":[2,1,0.5,3,0.25]},{"type":"translation","translation":[100,0,60,-10,500]}]
            """);
        try
        {
            camera["acquisitionStartUtc"] = "2025-01-02T05:34:05.1234567+02:30";
            var acquisitionStart = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1234567);
            await CheckReadoutAsync(17.625, 0.13, expectedFallback: 0.26, nominalSeconds: 0.26, acquisitionStart,
                checkTiffResave: true);
            camera.Remove("requestedExposureMilliseconds");
            camera.Remove("requestedIntervalSeconds");
            await CheckReadoutAsync(null, null, expectedFallback: 0.26, nominalSeconds: 0.26, acquisitionStart, checkCoordinates: true);

            multiscale["axes"]![0]!.AsObject().Remove("unit");
            camera["requestedIntervalSeconds"] = 0.13;
            camera["acquisitionStartUtc"] = "2025-01-02T03:04:05.1234567";
            await CheckReadoutAsync(null, 0.13, expectedFallback: 0.13, nominalSeconds: null, acquisitionStart: null);
            camera.Remove("requestedIntervalSeconds");
            camera.Remove("acquisitionStartUtc");
            await CheckReadoutAsync(null, null, expectedFallback: 1.5, nominalSeconds: null, acquisitionStart: null);
        }
        finally
        {
            File.WriteAllText(metadataPath, original);
        }

        async Task CheckReadoutAsync(double? requestedExposure, double? requestedInterval,
            double expectedFallback, double? nominalSeconds, DateTimeOffset? acquisitionStart,
            bool checkCoordinates = false, bool checkTiffResave = false)
        {
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            using var image = await BioImage.OpenFile(path, 0, false, false, false, 0, 0, 0, 0);
            Require(image != null, "The timing fallback fixture did not reopen.");
            await PlaybackTimingRegression.CheckAsync(image, firstZ: 0.772, secondZ: expectedFallback, lastInterval: 0.848,
                elapsedSeconds: 0.696, exposureMilliseconds: null, requestedExposureMilliseconds: requestedExposure,
                requestedIntervalSeconds: requestedInterval, unmeasuredPlane: new AForge.ZCT(1, 1, 0));
            await TiffInterop.CheckNominalTimeRoundTripAsync(image, nominalSeconds, acquisitionStart, checkTiffResave: checkTiffResave);
            if (checkCoordinates)
                await CheckCoordinatesAfterPyramidChangeAsync(image, Path.GetDirectoryName(path)!);
        }
    }

    private static async Task CheckCoordinatesAfterPyramidChangeAsync(BioImage source, string workspace)
    {
        int levelCount = source.levels.Count - 1;
        Require(levelCount == 2 && source.Resolutions.Count == levelCount + 1,
            "The coordinate fixture needs three native levels.");
        for (int level = 0; level < source.levels.Count; level++)
            CheckReportedCoordinates(source, level, level);

        string groupV2 = Path.Combine(workspace, "group-transforms-v2.ome.zarr");
        CopyV2Layout(source.SourceFile, groupV2, source.levels.Count);
        string attributesPath = Path.Combine(groupV2, ".zattrs");
        var attributes = JsonNode.Parse(File.ReadAllText(attributesPath))!;
        attributes["multiscales"] = JsonNode.Parse(GetOmeAttributes(source.zarrReader.RawAttributes!.Value)
            .GetProperty("multiscales").GetRawText());
        attributes["multiscales"]![0]!["version"] = "0.4";
        File.WriteAllText(attributesPath, attributes.ToJsonString());
        using (var originalV2 = await BioImage.OpenFile(groupV2, 0, false, false, false, 0, 0, 0, 0))
        {
            Require(originalV2 != null && originalV2.PyramidNativeLevelCount == source.levels.Count,
                "The Zarr v2 fixture with group transforms did not reopen.");
            for (int level = 0; level < originalV2.PyramidNativeLevelCount; level++)
                CheckReportedCoordinates(originalV2, level, level);
        }
        using (var inMemory = await BioImage.OpenZarrAsync(source.SourceFile, datasetIndex: 1))
            CheckReportedCoordinates(inMemory, 0, 1);

        string full = Path.Combine(workspace, "full-pyramid-microns.ome.zarr");
        await Task.Run(() => Exporter.SaveZarr(source, full, includeV2: true));
        using (var fullImage = await BioImage.OpenFile(full, 0, false, false, false, 0, 0, 0, 0))
        {
            Require(fullImage != null && fullImage.PyramidNativeLevelCount == source.levels.Count,
                "Micron export changed the number of retained resolutions.");
            for (int level = 0; level < fullImage.PyramidNativeLevelCount; level++)
                CheckReportedCoordinates(fullImage, level, level);
        }
        foreach (string filename in new[] { "zarr.json", ".zattrs" })
        {
            using var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(full, filename)));
            var root = metadata.RootElement;
            var multiscale = GetOmeAttributes(root.TryGetProperty("attributes", out var attrs) ? attrs : root)
                .GetProperty("multiscales")[0];
            Require(multiscale.GetProperty("axes")[4].GetProperty("unit").GetString() == "micrometer",
                "The full-pyramid export did not use microns.");
            Require(Close(multiscale.GetProperty("datasets")[0].GetProperty("coordinateTransformations")[0]
                .GetProperty("scale")[4].GetDouble(), 0.4), "The full-pyramid export changed units without scaling the dataset.");
        }

        var last = source.Resolutions[^1];
        source.Resolutions.RemoveAt(levelCount);
        string v3 = Path.Combine(workspace, "shortened-pyramid-v3.ome.zarr");
        string v2 = Path.Combine(workspace, "shortened-pyramid-v2.ome.zarr");
        try
        {
            await Task.Run(() => Exporter.SaveZarr(source, v3, includeV2: true));
        }
        finally
        {
            source.Resolutions.Add(last);
        }
        CopyV2Layout(v3, v2, levelCount);
        foreach (string path in new[] { v3, v2 })
        {
            using var image = await BioImage.OpenFile(path, 0, false, false, false, 0, 0, 0, 0);
            Require(image != null && image.SizeT == source.SizeT && image.PyramidNativeLevelCount == levelCount,
                "Re-export did not produce the shortened pyramid with the original time points.");
            var multiscale = GetOmeAttributes(image.zarrReader.RawAttributes!.Value).GetProperty("multiscales")[0];
            var axes = multiscale.GetProperty("axes");
            Require(axes[0].GetProperty("unit").GetString() == "millisecond" &&
                axes[2].GetProperty("unit").GetString() == "micrometer" &&
                !axes[3].TryGetProperty("unit", out _) && axes[4].GetProperty("unit").GetString() == "micrometer",
                "Re-export did not use microns on calibrated spatial axes or changed the time or unitless axes.");
            for (int level = 0; level < levelCount; level++)
            {
                CheckReportedCoordinates(image, level, level);
                var transforms = multiscale.GetProperty("datasets")[level].GetProperty("coordinateTransformations");
                double[] expectedScale = [260 + 40 * level, 1, 3, 3 + 3 * level, 0.1 + 0.1 * level];
                double[] expectedOrigin = [50 + 10 * level, 0, 108 + 2 * level, -10 - 6 * level, 0.4875 + 0.00075 * level];
                Require(Matches(transforms[0].GetProperty("scale"), expectedScale) &&
                    Matches(transforms[1].GetProperty("translation"), expectedOrigin),
                    $"Re-export changed the composed time or spatial transforms at pyramid level {level}.");
                var sourceTile = await source.levels[level].ReadTileAsync(15, 9, 3, 3, z: 1, c: 1, t: 1);
                var exportedTile = await image.levels[level].ReadTileAsync(15, 9, 3, 3, z: 1, c: 1, t: 1);
                Require(sourceTile?.Data is byte[] pixels && exportedTile?.Data is byte[] saved && saved.SequenceEqual(pixels),
                    $"Re-export moved the stored pixels relative to the coordinate transform at pyramid level {level}.");
            }
            await PlaybackTimingRegression.CheckAsync(image, firstZ: 0.772, secondZ: 0.26, lastInterval: 0.848,
                elapsedSeconds: 0.696, exposureMilliseconds: null, requestedExposureMilliseconds: null,
                requestedIntervalSeconds: null, unmeasuredPlane: new AForge.ZCT(1, 1, 0));
            Console.WriteLine($"PASS {Path.GetFileName(path)} retains time and spatial calibration, origins, pixels and playback");
        }
        Console.WriteLine("PASS BioLib reports the same stage coordinates from group transforms and flattened exports");

        static bool Matches(JsonElement vector, double[] expected) => vector.GetArrayLength() == expected.Length &&
            vector.EnumerateArray().Select(value => value.GetDouble()).Zip(expected).All(pair => Close(pair.First, pair.Second));
    }

    private static void CheckReportedCoordinates(BioImage image, int level, int originalLevel)
    {
        var resolution = image.Resolutions[level];
        double x = 0.4875 + 0.00075 * originalLevel, y = -10 - 6 * originalLevel, z = 108 + 2 * originalLevel;
        double scaleX = 0.1 + 0.1 * originalLevel, scaleY = 3 + 3 * originalLevel;
        Require(Close(resolution.PhysicalSizeX, scaleX) && resolution.PhysicalSizeY == scaleY && resolution.PhysicalSizeZ == 3 &&
            Close(resolution.StageSizeX, x) && resolution.StageSizeY == y && resolution.StageSizeZ == z,
            $"BioLib reported different calibration or stage origin for {image.SourceFile} at level {level}.");
        var point = image.ToStageSpace(new AForge.PointD(3, 2), level);
        Require(Close(point.X, x + 3 * scaleX) && point.Y == y + 2 * scaleY,
            $"Stage coordinates did not use level {level}'s origin for {image.SourceFile}.");
        if (level == 0)
            Require(Close(image.Volume.Location.X, x) && image.Volume.Location.Y == y && image.Volume.Location.Z == z,
                $"The image volume lost its stage origin for {image.SourceFile}.");
    }

    private static bool Close(double actual, double expected) => Math.Abs(actual - expected) < 1e-8;

    private static void CheckV2ImageBytes(BioImage image, string v2Path)
    {
        var estimate = typeof(Exporter).GetMethod("EstimateV2ImageBytes", BindingFlags.Static | BindingFlags.NonPublic)!;
        var expected = (decimal)estimate.Invoke(null, [image])!;
        decimal actual = Enumerable.Range(0, image.levels.Count)
            .SelectMany(level => Directory.EnumerateFiles(Path.Combine(v2Path, level.ToString()), "*", SearchOption.AllDirectories))
            .Where(file => !Path.GetFileName(file).StartsWith('.'))
            .Sum(file => (decimal)new FileInfo(file).Length);
        Require(expected == actual && actual > 0, $"The v2 image size estimate differed from the written tiles in {v2Path}");
    }

    private static async Task CheckLabelVersionsAsync(BioImage image, string workspace)
    {
        var save = typeof(Exporter).GetMethod("SaveZarr", BindingFlags.Static | BindingFlags.NonPublic)!;
        using var roi = ROI.CreateRectangle(new AForge.ZCT(0, 0, 0), 8, 8, 12, 12);
        roi.Text = "7";
        using var rectangle = ROI.CreateRectangle(new AForge.ZCT(0, 0, 0), 502, 506, 25, 10);
        rectangle.Text = "8";
        AForge.PointD[] endpoints = [new(502, 506), new(518, 514)];
        using var line = new ROI { coord = new AForge.ZCT(0, 0, 0), type = ROI.Type.Line, Points = endpoints.ToList() };
        line.Text = "9";
        line.strokeWidth = 3;
        using var ellipse = ROI.CreateEllipse(new AForge.ZCT(0, 0, 0), 594, 511, 16, 13);
        ellipse.Text = "10";
        double pixelSizeX = image.Resolutions[0].PhysicalSizeX;
        double pixelSizeY = image.Resolutions[0].PhysicalSizeY;
        var maskLocation = new AForge.PointD(image.Volume.Location.X + 510 * pixelSizeX, image.Volume.Location.Y + 510 * pixelSizeY);
        byte[] maskPixels = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 0, 0, 0, 1, 0];
        using var mask = ROI.CreateMask(new AForge.ZCT(1, 2, 1), maskPixels, 4, 4, maskLocation, pixelSizeX, pixelSizeY,
            absolutePosition: true, preserveDimensions: true);
        mask.Text = "11";
        Action<string> writeLabel = path => Exporter.SaveLabelOverlaysAsync(image, [roi, rectangle, line, ellipse, mask], path)
            .GetAwaiter().GetResult();
        string nativeOnly = Path.Combine(workspace, "labeled-v3.ome.zarr");
        string compatible = Path.Combine(workspace, "labeled-compatible.ome.zarr");
        await Task.Run(() =>
        {
            save.Invoke(null, [image, nativeOnly, false, null, writeLabel, CancellationToken.None]);
            save.Invoke(null, [image, compatible, true, null, writeLabel, CancellationToken.None]);
        });
        Require(!Directory.EnumerateFiles(nativeOnly, ".z*", SearchOption.AllDirectories).Any(),
            "The v3-only export wrote v2 metadata for its labels.");
        string v2 = Path.Combine(workspace, "labeled-v2.ome.zarr");
        CopyV2Layout(compatible, v2, image.levels.Count);
        int levelCount = image.levels.Count;
        byte[][] v3Labels = await ReadLabelRegionsAsync(nativeOnly, levelCount);
        byte[][] v2Labels = await ReadLabelRegionsAsync(v2, levelCount);
        for (int level = 0; level < levelCount; level++)
        {
            Require(v3Labels[level].Chunk(2).Any(sample => BinaryPrimitives.ReadInt16LittleEndian(sample) == 7) &&
                v3Labels[level].SequenceEqual(v2Labels[level]), $"The v2 compatibility export changed the stored label pixels at level {level}.");
        }
        await CheckLabelTileEdgesAsync(nativeOnly);
        await CheckLabelTileEdgesAsync(v2);
        await CheckMixedUnitLabelImportAsync(nativeOnly, "zarr.json");
        await CheckMixedUnitLabelImportAsync(v2, ".zattrs");
        Console.WriteLine("PASS v3-only and v2-compatible label pyramids");
    }

    private static async Task CheckMixedUnitLabelImportAsync(string path, string filename)
    {
        string imagePath = Path.Combine(path, filename);
        string labelPath = Path.Combine(path, "labels", "0", filename);
        string originalImage = File.ReadAllText(imagePath);
        string originalLabel = File.ReadAllText(labelPath);
        try
        {
            var before = JsonNode.Parse(originalImage)!;
            var labels = JsonNode.Parse(originalLabel)!;
            var imageMultiscale = ReadMultiscale(before);
            var labelMultiscale = ReadMultiscale(labels);
            ReencodeX(imageMultiscale, "nanometer", 0.001, 1, 0);
            ReencodeX(labelMultiscale, "millimeter", 1000, 2, 0.01);
            File.WriteAllText(imagePath, before.ToJsonString());
            File.WriteAllText(labelPath, labels.ToJsonString());

            using var image = await BioImage.OpenFile(path, 0, false, false, false, 0, 0, 0, 0);
            Require(image != null, "The mixed-unit image did not open.");
            var overlays = await Exporter.LoadLabelOverlaysAsync(image);
            try
            {
                var overlay = overlays.Single(roi => roi.Text == "11");
                var bounds = overlay.BoundingBox;
                var resolution = image.Resolutions[0];
                Require(overlay.coord.Equals(new AForge.ZCT(1, 2, 1)) &&
                    Close(resolution.PhysicalSizeX, 0.41) && Close(resolution.PhysicalSizeY, 0.52) &&
                    Close(overlay.roiMask.PhysicalSizeX, resolution.PhysicalSizeX) &&
                    Close(overlay.roiMask.PhysicalSizeY, resolution.PhysicalSizeY) &&
                    Close(bounds.X, resolution.StageSizeX + 510 * resolution.PhysicalSizeX) &&
                    Close(bounds.Y, resolution.StageSizeY + 510 * resolution.PhysicalSizeY),
                    "The imported label did not align with the image in microns.");
            }
            finally
            {
                foreach (var overlay in overlays)
                    overlay.Dispose();
            }
            Console.WriteLine($"PASS {Path.GetFileName(path)} imports nanometer images and millimeter labels in microns");
        }
        finally
        {
            File.WriteAllText(imagePath, originalImage);
            File.WriteAllText(labelPath, originalLabel);
        }

        static JsonNode ReadMultiscale(JsonNode root)
        {
            var attributes = root["attributes"] ?? root;
            return (attributes["ome"] ?? attributes)["multiscales"]![0]!;
        }

        static void ReencodeX(JsonNode multiscale, string unit, double micronsPerUnit, double groupScale, double groupOrigin)
        {
            multiscale["axes"]![4]!["unit"] = unit;
            foreach (var dataset in multiscale["datasets"]!.AsArray())
            {
                var transforms = dataset!["coordinateTransformations"]!.AsArray();
                var scale = transforms[0]!["scale"]!;
                var translation = transforms[1]!["translation"]!;
                scale[4] = scale[4]!.GetValue<double>() / micronsPerUnit / groupScale;
                translation[4] = (translation[4]!.GetValue<double>() / micronsPerUnit - groupOrigin) / groupScale;
            }
            multiscale["coordinateTransformations"] = JsonSerializer.SerializeToNode(new object[]
            {
                new { type = "scale", scale = new[] { 1, 1, 1, 1, groupScale } },
                new { type = "translation", translation = new[] { 0, 0, 0, 0, groupOrigin } }
            });
        }
    }

    private static async Task CheckLabelTileEdgesAsync(string path)
    {
        using var reader = await OmeZarrReader.OpenAsync(path);
        var root = await reader.AsMultiscaleImageAsync();
        var labels = await root.OpenLabelsAsync();
        var label = await labels.OpenLabelAsync("0");
        var level = await label.OpenResolutionLevelAsync();
        var crossing = await level.ReadTileAsync(500, 500, 30, 19, z: 0, c: 0, t: 0);
        Require(crossing?.Data is { Length: 30 * 19 * sizeof(short) }, $"Unable to read the boundary tile in {path}.");
        byte[] crossingPixels = crossing.Data;
        short At(int x, int y) => BinaryPrimitives.ReadInt16LittleEndian(crossingPixels.AsSpan(((y - 500) * 30 + x - 500) * 2, 2));
        short[] seam = [At(510, 510), At(512, 511), At(514, 512), At(526, 515)];
        Require(seam.SequenceEqual(new short[] { 9, 9, 9, 8 }),
            $"A label stroke or its overlap changed at a tile boundary in {path}. Read {string.Join(", ", seam)}.");
        Require(At(501, 506) == 9 && At(500, 506) == 0 && At(528, 515) == 0, $"Incorrect stroke or fill clipping in {path}.");
        var edge = await level.ReadTileAsync(602, 518, 1, 1, z: 0, c: 0, t: 0);
        Require(edge?.Data is { Length: sizeof(short) } && BinaryPrimitives.ReadInt16LittleEndian(edge.Data) == 10,
            $"The ellipse was lost in the partial edge tile in {path}.");
        var mask = await level.ReadTileAsync(510, 510, 4, 4, z: 1, c: 2, t: 1);
        short[] expected = [11, 0, 0, 0, 11, 0, 0, 0, 11, 0, 11, 0, 0, 0, 11, 0];
        Require(mask?.Data != null && mask.Data.Chunk(2).Select(sample => BinaryPrimitives.ReadInt16LittleEndian(sample)).SequenceEqual(expected),
            $"The mask shifted or changed where it crossed a tile boundary in {path}.");
        var emptyPlane = await level.ReadTileAsync(510, 510, 4, 4, z: 1, c: 2, t: 0);
        Require(emptyPlane?.Data is { Length: 4 * 4 * sizeof(short) } && emptyPlane.Data.All(value => value == 0),
            $"An unannotated time point did not read as background in {path}.");
    }

    private static async Task CheckBackgroundZarrLabelLoadsAsync(string workspace)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(Exporter).Assembly.GetType("BioGTK.ZarrLabelLoadQueue", throwOnError: true)!;
        var posts = Channel.CreateUnbounded<Action>();
        var queue = Activator.CreateInstance(type, Internal | BindingFlags.Public, null, [(Func<Action, Task>)Dispatch], null)!;
        var start = type.GetMethod("Start", Internal)!
            .CreateDelegate<Func<BioImage, string, Func<CancellationToken, Task<List<ROI>>>, Func<List<ROI>, bool>, Task>>(queue);
        var describe = type.GetMethod("DescribeStatus", Internal)!.CreateDelegate<Func<BioImage, long, string>>(queue);
        var getFailure = type.GetMethod("GetFailure", Internal)!.CreateDelegate<Func<BioImage, (string Source, Task Completion)?>>(queue);
        var close = type.GetMethod("Close", Internal)!.CreateDelegate<Action>(queue);
        using var image = new BioImage(Path.Combine(workspace, "pending-labels.ome.zarr"));
        using var otherImage = new BioImage(Path.Combine(workspace, "other-labels.ome.zarr"));
        var firstRead = new TaskCompletionSource<List<ROI>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRead = new TaskCompletionSource<List<ROI>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedRead = new TaskCompletionSource<List<ROI>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closingRead = new TaskCompletionSource<List<ROI>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        int published = 0;
        List<ROI>? labelsInViewer = null;
        try
        {
            long startedBefore = Stopwatch.GetTimestamp();
            var stale = start(image, "first", _ => firstRead.Task, Publish);
            long slowTimestamp = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            Require(describe(image, startedBefore).Length == 0 &&
                describe(image, slowTimestamp) == "Loading Zarr labels…" && describe(otherImage, slowTimestamp).Length == 0,
                "The pending indicator appeared for a fast read or on a different image, or was missing during a slow read.");
            Require(ReferenceEquals(stale, start(image, "first", _ => throw new InvalidOperationException("Duplicate read"), Publish)),
                "The viewer scheduled another read for an already pending source.");
            firstRead.SetResult([new ROI { Text = "stale" }]);
            var stalePost = await posts.Reader.ReadAsync().AsTask().WaitAsync(timeout);

            long replacementStart = Stopwatch.GetTimestamp();
            var readyForSave = start(image, "second", _ => secondRead.Task, Publish);
            Require(stale.IsCanceled, "A new label source did not supersede the pending load.");
            stalePost();
            Require(published == 0 && describe(image, replacementStart).Length == 0,
                "A superseded read replaced the overlays or left its loading indicator on the new read.");
            using (var cancellation = new CancellationTokenSource())
            {
                var canceledSave = readyForSave.WaitAsync(cancellation.Token);
                cancellation.Cancel();
                Require(canceledSave.IsCanceled && !readyForSave.IsCompleted,
                    "Canceling a save also canceled the viewer's shared label load.");
            }

            secondRead.SetResult([new ROI { Text = "ready" }]);
            var readyPost = await posts.Reader.ReadAsync().AsTask().WaitAsync(timeout);
            Require(!readyForSave.IsCompleted && published == 0, "The save barrier completed before labels reached the viewer.");
            readyPost();
            await readyForSave.WaitAsync(timeout);
            Require(published == 1 && labelsInViewer?.Single().Text == "ready",
                "The save barrier lost the labels applied on the viewer thread.");
            Require(describe(image, Stopwatch.GetTimestamp() + Stopwatch.Frequency).Length == 0,
                "The loading indicator stayed visible after labels were applied.");

            var failed = start(image, "failed", _ => failedRead.Task, Publish);
            failedRead.SetCanceled();
            var failurePost = await posts.Reader.ReadAsync().AsTask().WaitAsync(timeout);
            failurePost();
            Require(failed.Exception?.GetBaseException() is IOException { InnerException: OperationCanceledException } &&
                getFailure(image) is { Source: "failed" } failure && ReferenceEquals(failure.Completion, failed) &&
                describe(image, Stopwatch.GetTimestamp()) == "Zarr labels failed to load" &&
                describe(otherImage, Stopwatch.GetTimestamp()).Length == 0 &&
                labelsInViewer?.Single().Text == "ready",
                "A failed label read did not preserve the source, faulted save barrier, and previous overlays for that image.");

            var retry = start(image, getFailure(image)!.Value.Source, _ =>
                Task.FromResult(new List<ROI> { new() { Text = "retried" } }), Publish);
            Require(!ReferenceEquals(failed, retry) && getFailure(image) is null,
                "The retry reused the failed read or left its failure active.");
            var retryPost = await posts.Reader.ReadAsync().AsTask().WaitAsync(timeout);
            retryPost();
            await retry.WaitAsync(timeout);
            Require(labelsInViewer?.Single().Text == "retried" && describe(image, Stopwatch.GetTimestamp()).Length == 0,
                "A successful retry did not publish the new overlays and clear the status.");

            var closing = start(image, "closing", token =>
            {
                closeToken.SetResult(token);
                return closingRead.Task;
            }, Publish);
            var token = await closeToken.Task.WaitAsync(timeout);
            close();
            Require(closing.IsCanceled && token.IsCancellationRequested &&
                describe(image, Stopwatch.GetTimestamp() + Stopwatch.Frequency).Length == 0,
                "Closing the viewer left a label read or its status pending.");
            closingRead.SetResult([new ROI { Text = "closed" }]);
            var closedPost = await posts.Reader.ReadAsync().AsTask().WaitAsync(timeout);
            closedPost();
            Require(published == 2, "A background read published overlays after the viewer closed.");
        }
        finally
        {
            close();
            if (labelsInViewer != null)
                foreach (var label in labelsInViewer)
                    label.Dispose();
        }
        Console.WriteLine("PASS background label loads coalesce, publish before save, and discard stale or closed results");
        Console.WriteLine("PASS label status is image-specific and a failed read can be retried before save");

        Task Dispatch(Action action)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            posts.Writer.TryWrite(() =>
            {
                action();
                completion.SetResult();
            });
            return completion.Task;
        }

        bool Publish(List<ROI> labels)
        {
            published++;
            if (labelsInViewer != null)
                foreach (var label in labelsInViewer)
                    label.Dispose();
            labelsInViewer = labels;
            return true;
        }
    }

    private static async Task CheckWideLabelOverlaysAsync(string workspace)
    {
        const long signedId = long.MinValue + 1;
        const ulong unsignedId = ulong.MaxValue - 2;
        const uint int32Overflow = uint.MaxValue - 5;
        string path = Path.Combine(workspace, "wide-overlay.ome.zarr");
        var axes = new[]
        {
            new { name = "y", type = "space", unit = "micrometer" },
            new { name = "x", type = "space", unit = "micrometer" }
        };
        var scales = Grid(0.5, 0.25, 20, 10);
        object Grid(double pixelY, double pixelX, double originY, double originX) => new[] { new
        {
            axes, datasets = new[] { new
            {
                path = "0", coordinateTransformations = new object[]
                {
                    new { type = "scale", scale = new[] { pixelY, pixelX } },
                    new { type = "translation", translation = new[] { originY, originX } }
                }
            } }
        } };
        string[] names = ["signed", "nested/unsigned", "uint32", "visible-zero", "hidden-zero", "nonzero-fill"];
        Group("", new { ome = new { version = "0.5", multiscales = scales } });
        Group("labels", new { ome = new { version = "0.5", labels = names } });
        AddLabel("signed", "int64", 0, [unchecked((ulong)signedId), 0, 0, 0], Color(signedId, 120));
        AddLabel("nested/unsigned", "uint64", 0, [unsignedId, 0, 0, 0], Color(unsignedId, 140));
        AddLabel("uint32", "uint32", 0, [int32Overflow, 0, 0, 0], Color(int32Overflow, 165));
        AddLabel("visible-zero", "uint16", 0, [9, 0, 9, 0], Color(9, 160), Color(0, 170));
        AddLabel("hidden-zero", "uint16", 0, [9, 0, 9, 0], Color(9, 160), Color(0, 0));
        AddLabel("nonzero-fill", "uint16", 17, [17, 0, 17, 17], Color(17, 150), Color(0, 180));

        using var image = new BioImage(path);
        image.Resolutions.Add(new Resolution(5, 3, AForge.PixelFormat.Format8bppIndexed, 0.25, 0.5, 1, 10, 20, 0));
        image.Volume.Location = new AForge.Point3D(10, 20, 0);
        image.UpdateCoords(1, 1, 1);
        var overlays = await Exporter.LoadLabelOverlaysAsync(image, path);
        try
        {
            var signed = Find("signed", signedId.ToString(CultureInfo.InvariantCulture), 120);
            var unsigned = Find("nested/unsigned", unsignedId.ToString(CultureInfo.InvariantCulture), 140);
            var uint32 = Find("uint32", int32Overflow.ToString(CultureInfo.InvariantCulture), 165);
            Require(new[] { signed, uint32 }.All(roi => roi.roiMask is { Width: 1, Height: 1 } &&
                roi.roiMask.IsSelected(0, 0) && roi.BoundingBox.X == 10 && roi.BoundingBox.Y == 20 &&
                roi.roiMask.PhysicalSizeX == 0.25 && roi.roiMask.PhysicalSizeY == 0.5),
                "A wide label changed ID, pixel, or physical placement.");
            Require(unsigned.roiMask is { Width: 1, Height: 1, PhysicalSizeX: 0.4, PhysicalSizeY: 0.625 } &&
                unsigned.roiMask.IsSelected(0, 0) && Math.Abs(unsigned.BoundingBox.X - 10.125) < 1e-10 &&
                Math.Abs(unsigned.BoundingBox.Y - 20.25) < 1e-10,
                "A nested label did not keep its independent micron grid.");

            var zero = Find("visible-zero", "0", 170);
            Require(zero.roiMask is { Width: 5, Height: 3 } && !zero.roiMask.IsSelected(0, 0) &&
                zero.roiMask.IsSelected(1, 0) && zero.roiMask.IsSelected(4, 2),
                "Visible zero did not include missing zero-filled chunks or changed an explicit nonzero pixel.");
            Require(overlays.All(roi => roi.roiName != "hidden-zero" || roi.Text != "0"), "Transparent zero produced an overlay.");
            var nonzeroFill = Find("nonzero-fill", "17", 150);
            var explicitZero = Find("nonzero-fill", "0", 180);
            Require(nonzeroFill.roiMask.IsSelected(4, 2) && !nonzeroFill.roiMask.IsSelected(1, 0) &&
                explicitZero.roiMask is { Width: 1, Height: 1 } && explicitZero.BoundingBox.X == 10.25,
                "The nonzero fill or explicit zero moved or disappeared.");

            string destination = Path.Combine(workspace, "wide-label-round-trip.ome.zarr");
            Directory.CreateDirectory(destination);
            File.Copy(Path.Combine(path, "zarr.json"), Path.Combine(destination, "zarr.json"));
            File.WriteAllText(Path.Combine(destination, ".zgroup"), "{\"zarr_format\":2}");
            File.WriteAllText(Path.Combine(destination, ".zattrs"), JsonSerializer.Serialize(new { multiscales = scales }));
            await Exporter.SaveLabelOverlaysAsync(image, overlays, destination);
            string v2 = Path.Combine(workspace, "wide-label-round-trip-v2.ome.zarr");
            CopyV2Layout(destination, v2, 0);
            foreach (string layout in new[] { destination, v2 })
            {
                var reopened = await Exporter.LoadLabelOverlaysAsync(image, layout);
                try
                {
                    Require(reopened.Count == overlays.Count, "Wide-label export changed the number of visible masks.");
                    foreach (var originalMask in overlays)
                    {
                        var copy = reopened.Single(roi => roi.roiID == originalMask.roiID);
                        Require(copy.fillColor.Equals(originalMask.fillColor) && copy.coord == originalMask.coord &&
                            copy.BoundingBox.Equals(originalMask.BoundingBox) &&
                            copy.roiMask.PhysicalSizeX == originalMask.roiMask.PhysicalSizeX &&
                            copy.roiMask.PhysicalSizeY == originalMask.roiMask.PhysicalSizeY &&
                            copy.roiMask.GetBytes().SequenceEqual(originalMask.roiMask.GetBytes()),
                            $"{layout} changed the color, grid or pixels of {copy.roiID}.");
                    }
                }
                finally
                {
                    foreach (var roi in reopened)
                        roi.Dispose();
                }
            }

            CheckMetadata("signed", "int64", "<i8", 0);
            CheckMetadata("nested/unsigned", "uint64", "<u8", 0);
            CheckMetadata("uint32", "uint32", "<u4", 0);
            CheckMetadata("visible-zero", "int16", "<i2", 1);

            using var invalid = ROI.CreatePoint(new AForge.ZCT(), 0, 0);
            invalid.Text = "18446744073709551616";
            string catalogue = Path.Combine(destination, "labels", "zarr.json");
            string original = await File.ReadAllTextAsync(catalogue);
            try
            {
                await Exporter.SaveLabelOverlaysAsync(image, [invalid], destination);
                throw new InvalidOperationException("The label writer accepted an ID outside the 64-bit range.");
            }
            catch (InvalidDataException error) when (error.Message.Contains(invalid.Text, StringComparison.Ordinal))
            {
                Require(await File.ReadAllTextAsync(catalogue) == original,
                    "Rejecting an unsupported export modified the original catalogue.");
            }

            string signedChunk = Path.Combine(destination, "labels", "signed", "0", "c", "0", "0", "0", "0", "0");
            byte[] originalChunk = await File.ReadAllBytesAsync(signedChunk);
            using var collision = ROI.CreatePoint(new AForge.ZCT(), 0, 0);
            collision.roiName = "collision";
            collision.roiID = "zarr-label:collision_5";
            collision.Text = "5";
            File.WriteAllText(Path.Combine(destination, "labels", "collision"), "existing file");
            try
            {
                await Exporter.SaveLabelOverlaysAsync(image, [signed, collision], destination);
                throw new InvalidOperationException("The label writer accepted a conflicting destination file.");
            }
            catch (IOException)
            {
                Require(await File.ReadAllTextAsync(catalogue) == original &&
                    (await File.ReadAllBytesAsync(signedChunk)).SequenceEqual(originalChunk) &&
                    !Directory.EnumerateDirectories(destination, ".biogtk-labels-*").Any(),
                    "A failed publication did not restore the previous labels and remove its working directories.");
            }

            string mixed = Path.Combine(workspace, "mixed-wide-label-ids.ome.zarr");
            Directory.CreateDirectory(mixed);
            File.Copy(Path.Combine(path, "zarr.json"), Path.Combine(mixed, "zarr.json"));
            using var wideImage = new BioImage(mixed);
            wideImage.Resolutions.Add(new Resolution(525, 3, AForge.PixelFormat.Format8bppIndexed, 0.25, 0.5, 1, 10, 20, 0));
            wideImage.Volume.Location = image.Volume.Location;
            wideImage.UpdateCoords(1, 1, 1);
            using var negative = ROI.CreatePoint(new AForge.ZCT(), 520, 0);
            negative.Text = signed.Text;
            using var positive = ROI.CreatePoint(new AForge.ZCT(), 520, 0);
            positive.Text = unsigned.Text;
            using var visibleZero = ROI.CreatePoint(new AForge.ZCT(), 521, 0);
            visibleZero.Text = "0";
            await Exporter.SaveLabelOverlaysAsync(wideImage, [negative, positive, visibleZero], mixed);
            var split = await Exporter.LoadLabelOverlaysAsync(wideImage, mixed);
            try
            {
                Require(split.Count == 3 && split.Any(roi => roi.roiName == "0" && roi.Text == signed.Text) &&
                    split.Any(roi => roi.roiName == "0-unsigned" && roi.Text == unsigned.Text) &&
                    split.Single(roi => roi.Text == "0").roiMask is { Width: 1, Height: 1 },
                    "Mixed signed and unsigned IDs were merged or a missing background chunk appeared as a zero overlay.");
            }
            finally
            {
                foreach (var roi in split)
                    roi.Dispose();
            }

            void CheckMetadata(string layer, string expectedType, string expectedV2, long expectedFill)
            {
                using var modern = JsonDocument.Parse(File.ReadAllText(Path.Combine(destination, "labels", layer, "0", "zarr.json")));
                using var compatibility = JsonDocument.Parse(File.ReadAllText(Path.Combine(v2, "labels", layer, "0", ".zarray")));
                Require(modern.RootElement.GetProperty("data_type").GetString() == expectedType &&
                    compatibility.RootElement.GetProperty("dtype").GetString() == expectedV2 &&
                    modern.RootElement.GetProperty("fill_value").GetInt64() == expectedFill &&
                    compatibility.RootElement.GetProperty("fill_value").GetInt64() == expectedFill,
                    $"Label layer '{layer}' has the wrong storage type or fill.");
            }
        }
        finally
        {
            foreach (var overlay in overlays)
                overlay.Dispose();
        }
        Console.WriteLine("PASS wide and visible-zero labels preserve their original layers, colors, pixels and microns in Zarr v2 and v3.");

        ROI Find(string name, string id, byte alpha)
        {
            var roi = overlays.Single(roi => roi.roiName == name && roi.Text == id);
            Require(roi.roiID == $"zarr-label:{name}_{id}" && roi.fillColor.R == 25 && roi.fillColor.A == alpha,
                "The mask's full ID or declared color changed.");
            return roi;
        }

        void Group(string key, object attributes) =>
            Metadata(Path.Combine(key, "zarr.json"), new { zarr_format = 3, node_type = "group", attributes });

        void AddLabel(string name, string type, ulong fill, ulong[] values, params object[] colors)
        {
            string group = Path.Combine("labels", name);
            Group(group, new { ome = new Dictionary<string, object>
            {
                ["version"] = "0.5", ["multiscales"] = name == "nested/unsigned" ? Grid(0.625, 0.4, 20.25, 10.125) : scales,
                ["image-label"] = new { version = "0.5", colors }
            } });
            Metadata(Path.Combine(group, "0", "zarr.json"), new
            {
                zarr_format = 3, node_type = "array", shape = new[] { 3, 5 }, data_type = type,
                chunk_grid = new { name = "regular", configuration = new { chunk_shape = new[] { 2, 2 } } },
                chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
                fill_value = fill, codecs = new[] { new { name = "bytes", configuration = new { endian = "little" } } }
            });
            int width = type.EndsWith("64", StringComparison.Ordinal) ? 8 : type == "uint32" ? 4 : 2;
            var bytes = new byte[values.Length * width];
            for (int i = 0; i < values.Length; i++)
                for (int j = 0; j < width; j++)
                    bytes[i * width + j] = (byte)(values[i] >> (j * 8));
            string chunk = Path.Combine(path, group, "0", "c", "0", "0");
            Directory.CreateDirectory(Path.GetDirectoryName(chunk)!);
            File.WriteAllBytes(chunk, bytes);
        }

        void Metadata(string key, object document)
        {
            string file = Path.Combine(path, key);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(document));
        }

        static object Color(object id, int alpha) => new Dictionary<string, object>
        {
            ["label-value"] = id, ["rgba"] = new[] { 25, 50, 80, alpha }
        };
    }

    private static async Task CheckRemoteLabelChunkReadsAsync(string workspace)
    {
        int[] shape = [7, 3, 5, 3, 3];
        int[] chunkShape = [4, 2, 4, 2, 2];
        var axes = new[]
        {
            new { name = "x", type = "space" }, new { name = "t", type = "time" },
            new { name = "y", type = "space" }, new { name = "z", type = "space" },
            new { name = "c", type = "channel" }
        };
        var multiscales = new[] { new { axes, datasets = new[] { new { path = "0" } } } };
        var responses = new Dictionary<string, byte[]>();
        AddGroup("zarr.json", new { multiscales });
        AddGroup("labels/zarr.json", new { labels = new[] { "0" } });
        AddGroup("labels/0/zarr.json", new Dictionary<string, object>
        {
            ["multiscales"] = multiscales,
            ["image-label"] = new { version = "0.5" }
        });
        const string arrayMetadataKey = "labels/0/0/zarr.json";
        const string chunkPrefix = "labels/0/0/c/";
        var byteCodec = new { name = "bytes", configuration = new { endian = "little" } };
        responses[arrayMetadataKey] = JsonSerializer.SerializeToUtf8Bytes(new
        {
            zarr_format = 3, node_type = "array", shape, data_type = "uint16", fill_value = 0,
            chunk_grid = new { name = "regular", configuration = new { chunk_shape = chunkShape } },
            chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
            codecs = new[] { byteCodec }
        });
        WriteLabel([1, 1, 2, 1, 1], 401);
        WriteLabel([2, 1, 2, 1, 1], 401);
        WriteLabel([6, 2, 4, 2, 2], 617);

        string source = $"https://fixture.invalid/{Guid.NewGuid():N}";
        using var handler = new LabelFixtureHandler(source, responses);
        using var client = new HttpClient(handler, disposeHandler: false);
        client.DefaultRequestHeaders.Add("X-BioTools-Fixture", "label-reader");
        await using var store = new HttpZarrStore(source, client);
        using var image = new BioImage(source);
        image.Resolutions.Add(new Resolution(7, 5, AForge.PixelFormat.Format8bppIndexed, 1, 1, 1, 0, 0, 0));
        image.UpdateCoords(3, 3, 3);
        image.zarrReader = await OmeZarrReader.OpenAsync(store);

        CheckMasks(await Exporter.LoadLabelOverlaysAsync(image, source + "/"));
        Require(handler.ChunkReads.Count == 32 && handler.ChunkReads.Values.All(count => count == 1),
            "The remote scanner requested a missing or populated chunk more than once.");
        var root = await image.zarrReader.AsMultiscaleImageAsync();
        Require(await root.HasLabelsAsync(), "The image's shared reader must remain usable after the label scan.");
        Console.WriteLine("PASS protected HTTP label reads visit each chunk once and preserve mask pixels across Z, C and T");

        string sharded = Path.Combine(workspace, "sharded-label-chunks.ome.zarr");
        var shardIndex = new byte[32 * 2 * sizeof(ulong)];
        Array.Fill(shardIndex, byte.MaxValue);
        using var shard = new MemoryStream();
        foreach (var (key, bytes) in responses)
        {
            if (!key.StartsWith(chunkPrefix, StringComparison.Ordinal))
            {
                WriteShardedFile(key, bytes);
                continue;
            }
            int entry = 0;
            foreach (string coordinate in key[chunkPrefix.Length..].Split('/'))
                entry = entry * 2 + int.Parse(coordinate);
            int offset = entry * 2 * sizeof(ulong);
            BinaryPrimitives.WriteUInt64LittleEndian(shardIndex.AsSpan(offset), (ulong)shard.Position);
            BinaryPrimitives.WriteUInt64LittleEndian(shardIndex.AsSpan(offset + sizeof(ulong)), (ulong)bytes.Length);
            shard.Write(bytes);
        }
        shard.Write(shardIndex);
        WriteShardedFile(chunkPrefix + "0/0/0/0/0", shard.ToArray());
        var shardMetadata = JsonNode.Parse(responses[arrayMetadataKey])!;
        shardMetadata["chunk_grid"]!["configuration"]!["chunk_shape"] =
            JsonSerializer.SerializeToNode(chunkShape.Select(extent => extent * 2));
        shardMetadata["codecs"] = JsonSerializer.SerializeToNode(new[]
        {
            new
            {
                name = "sharding_indexed",
                configuration = new
                {
                    chunk_shape = chunkShape, codecs = new[] { byteCodec },
                    index_codecs = new[] { byteCodec }, index_location = "end"
                }
            }
        });
        WriteShardedFile(arrayMetadataKey, JsonSerializer.SerializeToUtf8Bytes(shardMetadata));
        CheckMasks(await Exporter.LoadLabelOverlaysAsync(image, sharded));
        Console.WriteLine("PASS sharded labels preserve the same padded edge pixels and plane coordinates");

        void WriteShardedFile(string key, byte[] bytes)
        {
            string path = Path.Combine(sharded, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        static void CheckMasks(List<ROI> overlays)
        {
            try
            {
                Require(overlays.Count == 2, "The label store did not load both labels.");
                var first = overlays.Single(roi => roi.Text == "401");
                var edge = overlays.Single(roi => roi.Text == "617");
                Require(first.X == 1 && first.Y == 2 && first.coord == new AForge.ZCT(1, 1, 1) &&
                    first.roiMask is { Width: 2, Height: 1 } && first.roiMask.GetBytes().All(value => value != 0),
                    "The label scanner used incorrect strides for a chunk with more than one Z, C or T plane.");
                Require(edge.X == 6 && edge.Y == 4 && edge.coord == new AForge.ZCT(2, 2, 2) &&
                    edge.roiMask is { Width: 1, Height: 1 } && edge.roiMask.IsSelected(0, 0),
                    "The label scanner lost a pixel in the padded edge chunk.");
            }
            finally
            {
                foreach (var overlay in overlays)
                    overlay.Dispose();
            }
        }

        void AddGroup(string key, object attributes) =>
            responses[key] = JsonSerializer.SerializeToUtf8Bytes(new { zarr_format = 3, node_type = "group", attributes });

        void WriteLabel(int[] coordinate, ushort label)
        {
            string key = "labels/0/0/c";
            int index = 0;
            int chunkElements = 1;
            for (int axis = 0; axis < coordinate.Length; axis++)
            {
                int extent = chunkShape[axis];
                key += "/" + (coordinate[axis] / extent);
                index = index * extent + coordinate[axis] % extent;
                chunkElements *= extent;
            }
            if (!responses.TryGetValue(key, out var bytes))
                responses.Add(key, bytes = new byte[chunkElements * sizeof(ushort)]);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index * sizeof(ushort)), label);
        }
    }

    private sealed class LabelFixtureHandler(string source, IReadOnlyDictionary<string, byte[]> responses) : HttpMessageHandler
    {
        public Dictionary<string, int> ChunkReads { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(request.Headers.TryGetValues("X-BioTools-Fixture", out var headers) && headers.Single() == "label-reader",
                "Reading the protected label store requires the image reader's HTTP client.");
            string key = request.RequestUri!.AbsoluteUri[(source.Length + 1)..];
            if (request.Method == HttpMethod.Get && key.StartsWith("labels/0/0/c/", StringComparison.Ordinal))
                ChunkReads[key] = ChunkReads.GetValueOrDefault(key) + 1;
            var response = responses.TryGetValue(key, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            return Task.FromResult(response);
        }
    }

    private static async Task CheckSparseWholeSlideLabelsAsync(string workspace)
    {
        const int width = 70_001;
        const int height = 70_003;
        string path = Path.Combine(workspace, "sparse-label-slide.ome.zarr");
        Directory.CreateDirectory(path);
        var imageMetadata = new
        {
            multiscales = new[] { new
            {
                axes = new[] { new { name = "t", type = "time" }, new { name = "c", type = "channel" },
                    new { name = "z", type = "space" }, new { name = "y", type = "space" }, new { name = "x", type = "space" } },
                datasets = new[] { new { path = "0" }, new { path = "1" } }
            } }
        };
        File.WriteAllText(Path.Combine(path, "zarr.json"), JsonSerializer.Serialize(new
        {
            zarr_format = 3, node_type = "group", attributes = imageMetadata
        }));
        File.WriteAllText(Path.Combine(path, ".zgroup"), """{"zarr_format":2}""");
        File.WriteAllText(Path.Combine(path, ".zattrs"), JsonSerializer.Serialize(imageMetadata));
        using var image = new BioImage(path);
        image.Resolutions.Add(new Resolution(width, height, AForge.PixelFormat.Format8bppIndexed, 1, 1, 1, 0, 0, 0));
        image.Resolutions.Add(new Resolution(35_001, 35_002, AForge.PixelFormat.Format8bppIndexed, 2, 2, 1, 0, 0, 0));
        image.UpdateCoords(2, 3, 4);
        for (int level = 0; level < 2; level++)
        {
            string directory = Directory.CreateDirectory(Path.Combine(path, level.ToString())).FullName;
            var resolution = image.Resolutions[level];
            File.WriteAllText(Path.Combine(directory, ".zarray"), JsonSerializer.Serialize(new
            {
                zarr_format = 2, shape = new[] { 4, 3, 2, resolution.SizeY, resolution.SizeX },
                chunks = new[] { 1, 1, 1, 512, 512 }, dtype = "|u1", dimension_separator = "/",
                order = "C", fill_value = 0
            }));
            File.WriteAllText(Path.Combine(directory, ".zattrs"), "{}");
        }
        Require((await Exporter.LoadLabelOverlaysAsync(image, path)).Count == 0,
            "An OME-Zarr image without labels should open without an error.");
        string standaloneTiff = Path.Combine(path, "standalone.ome.tif");
        File.WriteAllBytes(standaloneTiff, []);
        Require((await Exporter.LoadLabelOverlaysAsync(image, standaloneTiff)).Count == 0,
            "An ordinary file under a .zarr path should not be opened as a label store.");
        using var label = ROI.CreateRectangle(new AForge.ZCT(1, 2, 3), width - 2, height - 2, 1, 1);
        using var nearLabel = ROI.CreatePoint(label.coord, 20, 30);
        label.Text = "12";
        nearLabel.Text = label.Text;
        await Exporter.SaveLabelOverlaysAsync(image, [label, nearLabel], path);

        string maskPath = Path.Combine(path, "labels", "0");
        string cataloguePath = Path.Combine(path, "labels", "zarr.json");
        string catalogueJson = File.ReadAllText(cataloguePath);
        var catalogue = JsonNode.Parse(catalogueJson)!;
        catalogue["attributes"]!["ome"]!["labels"]!.AsArray().Add("missing");
        File.WriteAllText(cataloguePath, catalogue.ToJsonString());
        try
        {
            var incomplete = await Exporter.LoadLabelOverlaysAsync(image, path);
            foreach (var overlay in incomplete)
                overlay.Dispose();
            throw new InvalidOperationException("The read succeeded even though a declared label group was missing.");
        }
        catch (IOException ex) when (ex.Message.Contains("'missing'", StringComparison.Ordinal))
        {
            // The first label is valid, but the incomplete result must not reach the viewer or an export.
        }
        finally
        {
            File.WriteAllText(cataloguePath, catalogueJson);
        }

        for (int level = 0; level < 2; level++)
            Require(Directory.EnumerateFiles(Path.Combine(maskPath, level.ToString(), "c"), "*", SearchOption.AllDirectories).Count() == 2,
                "The sparse slide should write only the two chunks with foreground pixels at each pyramid level.");
        async Task<short> ReadPixelAsync(int x, int y)
        {
            using var store = new LocalFileSystemStore(maskPath);
            var group = await ZarrGroup.OpenRootAsync(store);
            var level = await group.OpenArrayAsync("0");
            byte[] data = await level.ReadRegionAsync([3, 2, 1, y, x], [4, 3, 2, y + 1, x + 1]);
            return BinaryPrimitives.ReadInt16LittleEndian(data);
        }

        Require(await ReadPixelAsync(width - 1, height - 1) == 12 && await ReadPixelAsync(0, 0) == 0,
            "The sparse slide did not preserve the far-edge label or the background fill.");
        string v2 = Path.Combine(workspace, "sparse-label-slide-v2.ome.zarr");
        CopyV2Layout(path, v2, image.Resolutions.Count);
        string unlisted = Path.Combine(workspace, "sparse-label-slide-unlisted.ome.zarr");
        CopyV2Layout(path, unlisted, image.Resolutions.Count);
        File.Delete(Path.Combine(unlisted, "labels", ".zgroup"));
        File.Delete(Path.Combine(unlisted, "labels", ".zattrs"));
        foreach (string layout in new[] { path, v2, unlisted })
        {
            var overlays = await Exporter.LoadLabelOverlaysAsync(image, layout);
            try
            {
                Require(overlays.Count == 2 && overlays.All(roi => roi.Text == "12" && roi.coord == label.coord),
                    $"Reopening {Path.GetFileName(layout)} lost the sparse label or its plane.");
                var near = overlays.Single(roi => roi.X == 20 && roi.Y == 30);
                var far = overlays.Single(roi => roi.X == width - 2 && roi.Y == height - 2);
                Require(near.roiID == far.roiID && near.roiMask is { Width: 1, Height: 1 } && near.roiMask.IsSelected(0, 0) &&
                    far.roiMask is { Width: 2, Height: 2 } && far.roiMask.GetBytes().All(value => value != 0),
                    "The reopened label did not preserve its foreground pixels as bounded masks.");
                if (layout == path)
                    await Exporter.SaveLabelOverlaysAsync(image, overlays, path);
            }
            finally
            {
                foreach (var overlay in overlays)
                    overlay.Dispose();
            }
        }
        Require(await ReadPixelAsync(20, 30) == 12 && await ReadPixelAsync(width - 1, height - 1) == 12,
            "Resaving the reopened mask fragments changed their common label value or dropped foreground pixels.");
        using var replacement = ROI.CreatePoint(new AForge.ZCT(1, 2, 3), 5, 6);
        replacement.Text = "13";
        replacement.Validate();
        await Exporter.SaveLabelOverlaysAsync(image, [replacement], path);
        Require(await ReadPixelAsync(width - 1, height - 1) == 0, "Replacing the annotation pyramid left a stale label pixel.");
        Require(await ReadPixelAsync(5, 6) == 13, "Replacing the annotation pyramid did not write the new label.");
        Require(!Directory.EnumerateDirectories(Path.Combine(path, "labels"), ".biogtk-labels-*").Any(),
            "Replacing the annotation pyramid left staged data in the store.");
        Console.WriteLine("PASS sparse labels reopen in Zarr v2 and v3 and can be replaced on a 70,001 × 70,003 slide");
        Console.WriteLine("PASS a declared missing label fails the read and the restored catalogue loads again");
    }

    private static async Task<byte[][]> ReadLabelRegionsAsync(string path, int levelCount)
    {
        using var reader = await OmeZarrReader.OpenAsync(path);
        var root = await reader.AsMultiscaleImageAsync();
        var labels = await root.OpenLabelsAsync();
        var label = await labels.OpenLabelAsync("0");
        var regions = new byte[levelCount][];
        for (int index = 0; index < levelCount; index++)
        {
            var level = await label.OpenResolutionLevelAsync(datasetIndex: index);
            var region = await level.ReadTileAsync(0, 0, 32, 32, z: 0, c: 0, t: 0);
            Require(region?.Data?.Length == 32 * 32 * sizeof(short), $"The labeled export has an invalid mask region at level {index} in {path}");
            regions[index] = region.Data;
        }
        return regions;
    }

    private static void CheckAtomicExport(BioImage image, string workspace)
    {
        var export = typeof(Exporter).GetMethod("SaveZarr", BindingFlags.Static | BindingFlags.NonPublic)!;
        const string failure = "Simulated Zarr export failure";
        string failed = Path.Combine(workspace, "interrupted.ome.zarr");
        Action<double> brokenTile = _ => throw new IOException(failure);
        Action<string> brokenAnnotations = staging =>
        {
            Require(!Directory.Exists(failed) && File.Exists(Path.Combine(staging, "zarr.json")) &&
                File.Exists(Path.Combine(staging, ".zgroup")), "Zarr was visible before annotation export completed.");
            throw new IOException(failure);
        };
        foreach (var (tiles, annotations) in new (Action<double>?, Action<string>?)[] { (brokenTile, null), (null, brokenAnnotations) })
        {
            try
            {
                export.Invoke(null, [image, failed, true, tiles, annotations, CancellationToken.None]);
                throw new InvalidDataException("A failed export returned successfully.");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException io && io.Message == failure)
            {
                Require(!Path.Exists(failed) && !Directory.EnumerateDirectories(workspace, ".biogtk-zarr-*").Any(),
                    "A failed export left visible output or temporary data.");
            }
        }

        string collision = Path.Combine(workspace, "collision.ome.zarr");
        string marker = Path.Combine(collision, "keep.txt");
        Action<string> createCollision = _ =>
        {
            Directory.CreateDirectory(collision);
            File.WriteAllText(marker, "existing data");
        };
        try
        {
            export.Invoke(null, [image, collision, false, null, createCollision, CancellationToken.None]);
            throw new InvalidDataException("A concurrent export replaced an existing directory.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException)
        {
            Require(File.ReadAllText(marker) == "existing data" && Directory.GetFileSystemEntries(collision).Length == 1
                && !Directory.EnumerateDirectories(workspace, ".biogtk-zarr-*").Any(),
                "A collision changed an existing dataset or left temporary data.");
        }

        string saved = Path.Combine(workspace, "with-annotations.ome.zarr");
        Action<string> writeAnnotations = staging => File.WriteAllText(Path.Combine(staging, "rois.json"), "[]");
        export.Invoke(null, [image, saved, true, null, writeAnnotations, CancellationToken.None]);
        Require(File.Exists(Path.Combine(saved, "zarr.json")) && File.Exists(Path.Combine(saved, ".zgroup"))
            && File.ReadAllText(Path.Combine(saved, "rois.json")) == "[]",
            "The completed Zarr export did not publish its image data, compatibility data and annotations together.");
        string nativeOnly = Path.Combine(workspace, "native-only.ome.zarr");
        Exporter.SaveZarr(image, nativeOnly);
        Require(File.Exists(Path.Combine(nativeOnly, "zarr.json")) && !File.Exists(Path.Combine(nativeOnly, ".zgroup")),
            "The original Zarr save API did not produce a v3-only dataset.");
        try
        {
            Exporter.SaveZarr(image, saved);
            throw new InvalidDataException("The export overwrote an existing dataset.");
        }
        catch (IOException)
        {
            Require(File.ReadAllText(Path.Combine(saved, "rois.json")) == "[]" && File.Exists(Path.Combine(saved, ".zgroup")),
                "The existing export changed during a conflicting save.");
        }
        Console.WriteLine("PASS atomic export, including write failures, destination collisions and annotations");

        string canceled = Path.Combine(workspace, "canceled.ome.zarr");
        foreach (string phase in new[] { "before writing", "v3 tiles", "v2 tiles", "annotations" })
        {
            using var cancel = new CancellationTokenSource();
            if (phase == "before writing")
                cancel.Cancel();
            Action<double> cancelDuringTiles = percent =>
            {
                if ((phase == "v3 tiles" && percent is > 0 and < 50)
                    || (phase == "v2 tiles" && percent is > 50 and < 100))
                    cancel.Cancel();
            };
            Action<string> cancelDuringAnnotations = staging =>
            {
                if (phase != "annotations")
                    return;
                File.WriteAllText(Path.Combine(staging, "rois.json"), "[]");
                cancel.Cancel();
            };

            try
            {
                if (phase == "before writing")
                    Exporter.SaveZarr(image, canceled, includeV2: true, cancel.Token);
                else
                    export.Invoke(null, [image, canceled, true, cancelDuringTiles, cancelDuringAnnotations, cancel.Token]);
                throw new InvalidDataException($"Cancellation during {phase} completed the export.");
            }
            catch (Exception ex) when (cancel.IsCancellationRequested &&
                (ex is OperationCanceledException || ex is TargetInvocationException { InnerException: OperationCanceledException }))
            {
                Require(!Path.Exists(canceled) && !Directory.EnumerateDirectories(workspace, ".biogtk-zarr-*").Any(),
                    $"Cancellation during {phase} left output or temporary data.");
            }
        }
        Console.WriteLine("PASS canceled exports before writing and during v3 tiles, v2 tiles and annotations");
    }

    internal static async Task CheckRemoteMosaicReexportAsync(BioImage local, BioImage remote, string workspace)
    {
        string v3 = Path.Combine(workspace, "remote-mosaic-v3.ome.zarr");
        string v2 = Path.Combine(workspace, "remote-mosaic-v2.ome.zarr");
        await Task.Run(() => Exporter.SaveZarr(remote, v3, includeV2: true));
        CopyV2Layout(v3, v2, local.levels.Count);
        string[] channels = ["Caméra 1", "Caméra 2", "Caméra 3"];
        await CompareExportAsync(local, v3, channels, 1, local.SourceFile);
        await CompareExportAsync(local, v2, channels, 1, local.SourceFile);
    }

    private static async Task CompareExportAsync(BioImage source, string destination, string[] cameraNames, int samples,
        string? mosaic = null)
    {
        using var reader = await OmeZarrReader.OpenAsync(destination);
        var multiscale = await reader.AsMultiscaleImageAsync();
        var levels = (await multiscale.OpenAllResolutionLevelsAsync()).ToArray();
        Require(levels.Length == source.levels.Count, $"The pyramid depth changed in {destination}");

        JsonElement sourceAttributes = source.zarrReader.RawAttributes!.Value;
        JsonElement savedAttributes = reader.RawAttributes!.Value;
        JsonElement sourceMultiscale = GetOmeAttributes(sourceAttributes).GetProperty("multiscales")[0];
        JsonElement savedMultiscale = GetOmeAttributes(savedAttributes).GetProperty("multiscales")[0];
        CompareFields(sourceMultiscale, savedMultiscale, destination, "axes", "datasets");
        var sourceCamera = sourceAttributes.GetProperty("bioimager");
        var savedCamera = savedAttributes.GetProperty("bioimager");
        CompareFields(sourceCamera, savedCamera, destination, "samplesPerChannel", "cameraChannelNames",
            "acquisitionStartUtc", "pyramidChecksums");
        foreach (string field in new[] { "requestedExposureMilliseconds", "requestedIntervalSeconds" })
        {
            bool hadField = sourceCamera.TryGetProperty(field, out JsonElement expected);
            bool hasField = savedCamera.TryGetProperty(field, out JsonElement actual);
            Require(hadField == hasField && (!hadField || JsonElement.DeepEquals(expected, actual)),
                $"Metadata field '{field}' changed in {destination}");
        }
        if (mosaic != null)
        {
            CompareFields(sourceCamera, savedCamera, destination, "mosaicFields", "mosaicPlan");
            string destinationLog = Path.Combine(destination, MosaicFieldsPath);
            Require(File.Exists(destinationLog) && File.ReadAllBytes(destinationLog)
                .SequenceEqual(File.ReadAllBytes(Path.Combine(mosaic, MosaicFieldsPath))),
                $"The mosaic field record changed in {destination}");
        }
        else
        {
            CompareFields(sourceCamera, savedCamera, destination, "planeElapsedSeconds", "planeExposureSeconds",
                "planeFocusMicrometers", "planeStageXMicrometers", "planeStageYMicrometers", "planeChecksums");
            using var reopened = await BioImage.OpenFile(destination, 0, false, false, false, 0, 0, 0, 0);
            Require(reopened != null, $"BioLib could not open {destination}");
            VerifyStagePositions(reopened, destination, cameraNames.Length);
        }

        string[] components = ["Red", "Green", "Blue"];
        var expectedLabels = samples == 1 ? cameraNames : cameraNames.SelectMany(name =>
            components.Select(component => $"{name} {component}"));
        var savedLabels = GetOmeAttributes(savedAttributes).GetProperty("omero").GetProperty("channels")
            .EnumerateArray().Select(channel => channel.GetProperty("label").GetString());
        Require(savedLabels.SequenceEqual(expectedLabels), $"The display channel labels changed in {destination}");

        int checkedPlanes = 0;
        for (int level = 0; level < levels.Length; level++)
        {
            var original = source.levels[level];
            var exported = levels[level];
            var shape = original.Shape;
            Require(exported.Shape.SequenceEqual(shape) && exported.DataType == original.DataType,
                $"The array shape or data type changed at level {level} in {destination}");
            int width = checked((int)shape[4]);
            int height = checked((int)shape[3]);
            int expectedBytes = checked(width * height * (original.DataType == "uint16" ? 2 : 1));
            for (int t = 0; t < shape[0]; t++)
            for (int z = 0; z < shape[2]; z++)
            for (int c = 0; c < shape[1]; c++)
            {
                var before = await original.ReadTileAsync(0, 0, width, height, z: z, c: c, t: t);
                var after = await exported.ReadTileAsync(0, 0, width, height, z: z, c: c, t: t);
                Require(before?.Data?.Length == expectedBytes && after?.Data?.Length == expectedBytes &&
                    before.Data.AsSpan().SequenceEqual(after.Data),
                    $"Pixels changed at level {level}, Z={z}, C={c}, T={t} in {destination}");
                checkedPlanes++;
            }
        }
        Console.WriteLine($"PASS {Path.GetFileName(destination)} ({checkedPlanes} planes, calibration, acquisition metadata and checksums)");
    }

    private static void VerifyStagePositions(BioImage image, string path, int channels)
    {
        Require(image.SizeZ == 2 && image.SizeT == 3 && image.SizeC == channels, $"BioLib changed the camera axes in {path}");
        for (int t = 0; t < image.SizeT; t++)
        for (int z = 0; z < image.SizeZ; z++)
        for (int c = 0; c < channels; c++)
        {
            int capture = t * image.SizeZ + image.SizeZ - 1 - z;
            var plane = image.GetPlaneMetadata(new AForge.ZCT(z, c, t));
            Require(plane != null && plane.Location.X == 123.25 + capture * 2.5 &&
                plane.Location.Y == -77.5 + capture * 15.5 && plane.Location.Z == 60.3 - (capture % image.SizeZ) * 2.7,
                $"BioLib read the wrong stage position for Z={z}, C={c}, T={t} in {path}");
        }
    }

    private static JsonElement GetOmeAttributes(JsonElement attributes) =>
        attributes.TryGetProperty("ome", out JsonElement ome) ? ome : attributes;

    private static void CompareFields(JsonElement source, JsonElement saved, string destination, params string[] fields)
    {
        foreach (string field in fields)
        {
            Require(source.TryGetProperty(field, out JsonElement expected) &&
                saved.TryGetProperty(field, out JsonElement actual) && JsonElement.DeepEquals(expected, actual),
                $"Metadata field '{field}' changed in {destination}");
        }
    }

    // BioGTK writes v2 compatibility data alongside v3. Isolating v2 ensures the reader cannot select v3.
    internal static void CopyV2Layout(string source, string destination, int levelCount)
    {
        Directory.CreateDirectory(destination);
        foreach (string filename in new[] { ".zgroup", ".zattrs" })
            File.Copy(Path.Combine(source, filename), Path.Combine(destination, filename));
        if (File.Exists(Path.Combine(source, MosaicFieldsPath)))
        {
            string fields = Path.Combine(destination, MosaicFieldsPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fields)!);
            File.Copy(Path.Combine(source, MosaicFieldsPath), fields);
        }
        for (int level = 0; level < levelCount; level++)
        {
            string from = Path.Combine(source, level.ToString());
            string to = Path.Combine(destination, level.ToString());
            Directory.CreateDirectory(to);
            foreach (string filename in new[] { ".zarray", ".zattrs" })
                File.Copy(Path.Combine(from, filename), Path.Combine(to, filename));
            CopyV2Chunks(from, to);
        }
        string sourceLabels = Path.Combine(source, "labels");
        if (File.Exists(Path.Combine(sourceLabels, ".zgroup")))
        {
            string destinationLabels = Path.Combine(destination, "labels");
            using var catalogue = JsonDocument.Parse(File.ReadAllText(Path.Combine(sourceLabels, ".zattrs")));
            string[] layers = catalogue.RootElement.GetProperty("labels").EnumerateArray()
                .Select(label => label.GetString()!).ToArray();
            foreach (string group in new[] { "." }.Concat(layers))
            {
                string from = Path.Combine(sourceLabels, group);
                string to = Path.Combine(destinationLabels, group);
                Directory.CreateDirectory(to);
                foreach (string filename in new[] { ".zgroup", ".zattrs" })
                    File.Copy(Path.Combine(from, filename), Path.Combine(to, filename));
            }
            foreach (string group in layers)
            foreach (string from in Directory.EnumerateDirectories(Path.Combine(sourceLabels, group)))
            {
                if (!File.Exists(Path.Combine(from, ".zarray")))
                    continue;
                string to = Path.Combine(destinationLabels, group, Path.GetFileName(from));
                Directory.CreateDirectory(to);
                File.Copy(Path.Combine(from, ".zarray"), Path.Combine(to, ".zarray"));
                CopyV2Chunks(from, to);
            }
        }

        static void CopyV2Chunks(string from, string to)
        {
            foreach (string time in Directory.EnumerateDirectories(from)
                .Where(path => int.TryParse(Path.GetFileName(path), out _)))
            {
                foreach (string file in Directory.EnumerateFiles(time, "*", SearchOption.AllDirectories))
                {
                    string target = Path.Combine(to, Path.GetRelativePath(from, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target);
                }
            }
        }
    }

    private static void Require([DoesNotReturnIf(false)] bool expected, string message)
    {
        if (!expected)
            throw new InvalidDataException(message);
    }
}
