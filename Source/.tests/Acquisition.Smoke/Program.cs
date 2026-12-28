using System.Buffers.Binary;
using System.Configuration;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AForge;
using BioImager;
using BioLib;
using BitMiracle.LibTiff.Classic;
using Microsoft.VisualBasic.FileIO;
using ZarrNET.Core;
using Bitmap = AForge.Bitmap;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;
using ZCT = AForge.ZCT;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private const int CameraWidth = 301;
    private const int CameraHeight = 257;
    private const int PlaneCount = 3;
    private const int Channels = 2;
    private static readonly XNamespace Ome = "http://www.openmicroscopy.org/Schemas/OME/2016-06";

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--stage-crashed-time-lapse", string crashDirectory, "tiff" or "zarr", "capture" or "indexing" or "publishing"])
            return await StageTimeLapseForCrashAsync(crashDirectory, args[2] == "zarr", args[3]);

        if (args is ["--stage-crashed-stack", string stackDirectory, "tiff" or "zarr", "capture" or "indexing" or "publishing" or "single"])
            return await StageStackForCrashAsync(stackDirectory, args[2] == "zarr", args[3]);

        if (args is ["--stage-crashed-pending-stack", string pendingDirectory, "tiff" or "zarr",
            "first" or "capture" or "indexing" or "separating" or "publishing"])
            return await StagePendingStackForCrashAsync(pendingDirectory, args[2] == "zarr", args[3]);

        if (args is ["--stage-crashed-mosaic", string mosaicCrashDirectory, "tiff" or "zarr", "capture" or "pyramid"])
            return await StageMosaicForCrashAsync(mosaicCrashDirectory, args[2] == "zarr", args[3] == "pyramid");

        if (args is ["--stage-crashed-annotated-mosaic", string annotatedCrashDirectory, string partialMosaic, "tiff" or "zarr"])
            return await StageAnnotatedMosaicForCrashAsync(annotatedCrashDirectory, partialMosaic, args[3] == "zarr");

        if (args is ["--verify-mosaic-recovery"])
        {
            ConfigureSimulation();
            BioImage.Initialize(string.Empty);
            var recovery = Directory.CreateTempSubdirectory("BioImager-Mosaic-Recovery-");
            await CheckCrashedMosaicsAsync(recovery.FullName);
            await CheckCrashedMosaicAnnotationsAsync(recovery.FullName);
            recovery.Delete(recursive: true);
            return 0;
        }

        if (args is ["--verify-stack-recovery"])
        {
            ConfigureSimulation();
            BioImage.Initialize(string.Empty);
            var recovery = Directory.CreateTempSubdirectory("BioImager-Stack-Recovery-");
            await CheckCrashedStacksAsync(recovery.FullName);
            recovery.Delete(recursive: true);
            return 0;
        }

        if (args is ["--verify-pending-stack-recovery"])
        {
            ConfigureSimulation();
            BioImage.Initialize(string.Empty);
            var recovery = Directory.CreateTempSubdirectory("BioImager-Pending-Stack-Recovery-");
            await CheckCrashedPendingStacksAsync(recovery.FullName);
            recovery.Delete(recursive: true);
            return 0;
        }

        if (args is ["--verify-handled-stack-recovery"])
        {
            ConfigureSimulation();
            BioImage.Initialize(string.Empty);
            var recovery = Directory.CreateTempSubdirectory("BioImager-Handled-Stack-Recovery-");
            await CheckInterruptedTimeLapsesAsync(recovery.FullName);
            await CheckUnexpectedTimeLapseFramesAsync(recovery.FullName);
            await CheckInterruptedFocusTimeLapsesAsync(recovery.FullName);
            recovery.Delete(recursive: true);
            return 0;
        }

        if (args is ["--verify-series-roi-notes"])
        {
            ConfigureSimulation();
            BioImage.Initialize(string.Empty);
            var fixtures = Directory.CreateTempSubdirectory("BioImager-Series-Roi-Notes-");
            await CheckSeriesRoiNotesAsync(fixtures.FullName);
            fixtures.Delete(recursive: true);
            return 0;
        }

        if (args is ["--verify-time-range-export"])
        {
            ConfigureSimulation();
            BioImage.Initialize(string.Empty);
            var fixtures = Directory.CreateTempSubdirectory("BioImager-Time-Range-Export-");
            try { await CheckTimeLapsesAsync(fixtures.FullName); }
            finally { fixtures.Delete(recursive: true); }
            return 0;
        }

        if (args is ["--write-recovered-time-lapse-fixtures", string recoveryDirectory])
            return await WriteRecoveredTimeLapseFixturesAsync(recoveryDirectory);

        if (args is ["--write-zarr-round-trip-fixtures", string outputDirectory])
        {
            ConfigureSimulation();
            return await CameraRoundTripFixtures.WriteAsync(outputDirectory, omeTiff: false);
        }

        if (args is ["--write-tiff-round-trip-fixtures", string tiffDirectory])
        {
            ConfigureSimulation();
            return await CameraRoundTripFixtures.WriteAsync(tiffDirectory, omeTiff: true);
        }

        if (args is ["--verify-zarr-round-trip-mosaic", string mosaicPath])
        {
            ConfigureSimulation();
            await CheckReexportedMosaicResumeAsync(Path.GetFullPath(mosaicPath));
            return 0;
        }

        if (args is ["--verify-zarr-round-trip-series", string seriesPath])
        {
            ConfigureSimulation();
            await CheckReexportedSeriesDamageAsync(Path.GetFullPath(seriesPath));
            return 0;
        }

        if (args is ["--verify-camera-zarr-v3-copy", string legacyPath])
        {
            await CheckCameraZarrV3CopyAsync(Path.GetFullPath(legacyPath));
            return 0;
        }

        if (args is ["--verify-tiff-plane-mappings", string tiffPath])
        {
            var scratch = Directory.CreateTempSubdirectory("BioImager-TiffPlaneMapping-");
            try { await CheckMappedTiffReviewAsync(Path.GetFullPath(tiffPath), scratch.FullName); }
            finally { scratch.Delete(recursive: true); }
            return 0;
        }

        if (args is ["--verify-big-endian-bigtiff"])
        {
            var scratch = Directory.CreateTempSubdirectory("BioImager-BigEndianBigTiff-");
            try { await CheckBigEndianBigTiffAsync(scratch.FullName); }
            finally { scratch.Delete(recursive: true); }
            return 0;
        }

        if (args.Length != 0)
        {
            Console.Error.WriteLine("Run Acquisition.Smoke [--write-zarr-round-trip-fixtures <output directory>] "
                + "or [--write-tiff-round-trip-fixtures <output directory>] or [--verify-zarr-round-trip-mosaic <OME-Zarr path>] "
                + "or [--verify-zarr-round-trip-series <converted rgb16.ome.zarr fixture>] "
                + "or [--write-recovered-time-lapse-fixtures <output directory>] "
                + "or [--verify-camera-zarr-v3-copy <legacy OME-Zarr path>] "
                + "or [--verify-tiff-plane-mappings <camera OME-TIFF path>] or [--verify-big-endian-bigtiff] "
                + "or [--verify-mosaic-recovery], [--verify-stack-recovery], [--verify-pending-stack-recovery], "
                + "[--verify-handled-stack-recovery] or [--verify-series-roi-notes].");
            return 2;
        }

        var workspace = Directory.CreateTempSubdirectory("BioImager-Acquisition-");
        try
        {
            ConfigureSimulation();
            BioImage.Initialize(string.Empty);
            CheckStorageEstimates(workspace.FullName);
            CheckSlideStorageEstimates();
            await CheckCaptureStagingAsync(workspace.FullName);
            CheckCameraCapturePreferences();
            await CheckCaptureShortcutsAsync(workspace.FullName);
            await CheckTiffStacksAsync(workspace.FullName);
            await CheckBigTiffStackAsync(workspace.FullName);
            await CheckBigEndianBigTiffAsync(workspace.FullName);
            await CheckStreamedTiffPyramidsAsync(workspace.FullName);
            await CheckZarrStackAsync(workspace.FullName);
            await CheckPartialZStacksAsync(workspace.FullName);
            await CheckCrashedStacksAsync(workspace.FullName);
            await CheckTimeLapsesAsync(workspace.FullName);
            await CheckSeriesRoiNotesAsync(workspace.FullName);
            await CheckCrashedTimeLapsesAsync(workspace.FullName);
            await CheckCrashedPendingStacksAsync(workspace.FullName);
            await CheckTimeLapseWriteFailuresAsync(workspace.FullName);
            await CheckStoppedTimeLapsesAsync(workspace.FullName);
            await CheckSeriesFinalizationAsync(workspace.FullName);
            await CheckInterruptedTimeLapsesAsync(workspace.FullName);
            await CheckUnexpectedTimeLapseFramesAsync(workspace.FullName);
            await CheckInterruptedFocusTimeLapsesAsync(workspace.FullName);
            await CheckRgbAcquisitionAsync(workspace.FullName);
            await CheckRegionScansAsync(workspace.FullName);
            await CheckInterruptedSlideScansAsync(workspace.FullName);
            await CheckUnexpectedSlideScanFramesAsync(workspace.FullName);
            await CheckStoppedSlideScansAsync(workspace.FullName);
            await CheckResumedSlideScansAsync(workspace.FullName);
            await CheckCrashedMosaicsAsync(workspace.FullName);
            await CheckCrashedMosaicAnnotationsAsync(workspace.FullName);
            await CheckMosaicTiffPyramidAsync(workspace.FullName);
            await CheckMosaicFieldExportAsync(workspace.FullName);
            await CheckCancellationAsync(workspace.FullName);
            workspace.Delete(recursive: true);
            Console.WriteLine("Acquisition smoke checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Console.Error.WriteLine($"Scan outputs retained in {workspace.FullName}");
            return 1;
        }
    }

    private static void CheckSlideStorageEstimates()
    {
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        var objectives = Microscope.Objectives;
        Microscope.Objectives = new Objectives(2);
        try
        {
            for (int i = 0; i < 2; i++)
            {
                Microscope.Objectives.List[i].ViewWidth = CameraWidth * (i + 1) * 0.5;
                Microscope.Objectives.List[i].ViewHeight = CameraHeight * (i + 1) * 0.4;
            }
            const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
            var microscope = typeof(Microscope);
            var frameSize = microscope.GetMethod("ReadCameraFrameSize", Internal)!.Invoke(null, null)
                ?? throw new InvalidOperationException("The simulated camera did not report dimensions.");
            var getPlan = microscope.GetMethod("GetSlideScanPlan", Internal)!;
            var estimate = microscope.Assembly.GetType("BioImager.CameraStorageEstimate", throwOnError: true)!
                .GetMethod("ForSlideScans", Internal)!;
            var region = new RectangleD(0, 0, 175.25, 121.1);
            object first = getPlan.Invoke(null, [region, 0])!;
            object second = getPlan.Invoke(null, [region, 1])!;
            var plans = Array.CreateInstance(first.GetType(), 2);
            plans.SetValue(first, 0);
            plans.SetValue(second, 1);

            const decimal baseTiles = 512 * 512 * 2 * Channels;
            const decimal smallerTiff = 256 * 256 * 2 * Channels;
            const decimal smallerZarr = 176 * 152 * 2 * Channels;
            Check(omeZarr: true, pyramidal: false, baseTiles + smallerZarr, baseTiles + smallerZarr);
            Check(omeZarr: true, pyramidal: true, baseTiles + 2 * smallerZarr, baseTiles + 2 * smallerZarr);
            Check(omeZarr: false, pyramidal: false, baseTiles + smallerTiff, 2 * baseTiles);
            Check(omeZarr: false, pyramidal: true, baseTiles + 2 * smallerTiff, 2 * baseTiles + smallerTiff);
            plans.SetValue(second, 0);
            plans.SetValue(first, 1);
            Check(omeZarr: false, pyramidal: true, baseTiles + 2 * smallerTiff, 2 * smallerTiff + 2 * baseTiles);
            Console.WriteLine("Slide scan estimates accounted for cropped fields, padded tiles and chunks, pyramids, and sequential scratch space.");

            void Check(bool omeZarr, bool pyramidal, decimal output, decimal peak)
            {
                var actual = ((decimal Output, decimal Peak))estimate.Invoke(null, [frameSize, plans, omeZarr, pyramidal])!;
                Require(actual == (output, peak), $"Wrong slide storage estimate for Zarr={omeZarr}, pyramid={pyramidal}.");
            }
        }
        finally
        {
            Microscope.Objectives = objectives;
        }
    }

    private static ApplicationSettingsBase GetApplicationSettings()
    {
        var settingsType = typeof(Microscope).Assembly.GetType("BioImager.Properties.Settings", throwOnError: true)!;
        return (ApplicationSettingsBase)settingsType.GetProperty(
            "Default", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;
    }

    private static void ConfigureSimulation()
    {
        var settings = GetApplicationSettings();
        settings["SimulateCamera"] = true;
        settings["PMicroscope"] = false;
        settings["PycroManager"] = false;
        settings["LibPath"] = "";
        settings["ImageName"] = "Capture";

        Microscope.Stage = new Stage();
        Microscope.Focus = new Focus();
        Microscope.Objectives = new Objectives(1);
        var objective = Microscope.Objectives.List[0];
        objective.ViewWidth = CameraWidth * 0.5;
        objective.ViewHeight = CameraHeight * 0.4;
        Microscope.viewSize = new PointD(objective.ViewWidth, objective.ViewHeight);
    }

    private static void CheckStorageEstimates(string output)
    {
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraStorageEstimate", throwOnError: true)!;
        var frameSize = typeof(Microscope).GetMethod("ReadCameraFrameSize", Internal)!.Invoke(null, null)
            ?? throw new InvalidOperationException("The simulated camera did not report dimensions.");
        var estimate = type.GetMethod("ForSeries", Internal)!;
        const long frames = 12;
        decimal bytesPerPixelAcrossFrames = 2L * Channels * frames;
        decimal baseBytes = CameraWidth * CameraHeight * bytesPerPixelAcrossFrames;
        const decimal paddedBasePixels = 512 * 512;

        Require(Estimate(frameSize, false, false) == baseBytes
            && Estimate(frameSize, false, true) == (paddedBasePixels + 256 * 256) * bytesPerPixelAcrossFrames,
            "The TIFF series estimate did not match the scanline and tiled writers.");
        Require(Estimate(frameSize, true, false) == paddedBasePixels * bytesPerPixelAcrossFrames
            && Estimate(frameSize, true, true) == (paddedBasePixels + 151 * 129) * bytesPerPixelAcrossFrames,
            "The Zarr series estimate did not match the base and reduced chunk sizes.");

        var small = Activator.CreateInstance(frameSize.GetType(), [199, 157, 2 * Channels])!;
        foreach (bool omeZarr in new[] { false, true })
            Require(Estimate(small, omeZarr, true) == 199 * 157 * bytesPerPixelAcrossFrames,
                "A one-level series was padded even though it fits in one Zarr chunk or uses TIFF strips.");

        string destination = Path.Combine(output, "destination not created", "capture");
        var space = (ulong?)type.GetMethod("AvailableBytes", Internal)!.Invoke(null, [destination]);
        Require(space > 0 && !Directory.Exists(destination), "The estimator did not read disk space without creating folders.");
        Require(type.GetMethod("AvailableBytes", Internal)!.Invoke(null, [""]) == null,
            "The estimator reported a drive before the destination was selected.");
        Console.WriteLine("Acquisition estimates used the camera layout, pyramid levels, tile and chunk padding, and destination space.");

        decimal Estimate(object size, bool omeZarr, bool pyramidal) =>
            (decimal)estimate.Invoke(null, [size, frames, omeZarr, pyramidal])!;
    }

    private static async Task CheckCaptureStagingAsync(string output)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, "series-staging")).FullName;
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
        var assembly = typeof(Microscope).Assembly;
        var seriesType = assembly.GetType("BioImager.CameraSeries", throwOnError: true)!;
        object series = Activator.CreateInstance(seriesType, [1, 1, 0d, TimeSpan.Zero, null])!;
        object grid = Activator.CreateInstance(assembly.GetType("BioImager.CameraScanGrid", throwOnError: true)!, [1, 1])!;
        object plan = typeof(Microscope).GetMethod("CreateMosaicPlan", Internal)!
            .Invoke(null, [grid, new PointD(12, 24), new PointD(100, 100), 0, 40d, false])!;
        foreach (bool zarr in new[] { false, true })
        {
            string extension = zarr ? ".ome.zarr" : ".ome.tif";
            var writer = assembly.GetType(zarr ? "BioImager.CameraZarr" : "BioImager.CameraTiff", throwOnError: true)!;
            var saveSeries = writer.GetMethod("SaveSeriesAsync", Internal)!;
            var saveMosaic = writer.GetMethod("SaveMosaicAsync", Internal)!;
            string existing = Path.Combine(directory, "existing" + extension);
            File.WriteAllText(existing, "existing capture");
            string stopped = Path.Combine(directory, "empty" + extension);
            int captures = 0;
            Func<int, ValueTask<BioImage?>> capture = _ =>
            {
                captures++;
                var scratch = Directory.EnumerateDirectories(directory, ".bioimager-*").Single();
                Require(zarr ? !Directory.EnumerateFileSystemEntries(scratch).Any() : File.Exists(Path.Combine(scratch, "base.tif")),
                    "The writer requested a frame before preparing its staging output.");
                return ValueTask.FromResult<BioImage?>(null);
            };

            await RejectAsync(existing, SaveAsync);
            await RejectAsync(Path.Combine(existing, "unwritable" + extension), SaveAsync);
            await RejectAsync(existing, path => (Task)saveMosaic.Invoke(null, zarr
                ? [path, plan, false, capture, null, CancellationToken.None, 0, null, null, null, false, null]
                : [path, plan, capture, null, CancellationToken.None, null, 0, null, null, false])!);
            Require(captures == 0 && File.ReadAllText(existing) == "existing capture",
                "A blocked destination requested a frame or modified the existing capture.");
            await SaveAsync(stopped);
            Require(captures == 1 && !Path.Exists(stopped) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                "A stopped capture published an empty dataset or left staging files.");

            Task SaveAsync(string path) => (Task)saveSeries.Invoke(null,
                [path, series, false, capture, null, CancellationToken.None, null, false, null])!;

            static async Task RejectAsync(string path, Func<string, Task> save)
            {
                try
                {
                    await save(path);
                }
                catch (IOException)
                {
                    return;
                }
                throw new InvalidDataException("The writer accepted a blocked camera destination.");
            }
        }
        Console.WriteLine("PASS both camera writers prepare staging before requesting frames and preserve existing outputs");
    }

    private static void CheckCameraCapturePreferences()
    {
        const string format = "CaptureAsOmeZarr";
        const string pyramid = "CapturePyramidal";
        var settings = GetApplicationSettings();
        var previous = (settings[format], settings[pyramid]);
        var readFormat = typeof(StageTool).GetMethod("GetShortcutFormat", BindingFlags.Static | BindingFlags.NonPublic)!;
        try
        {
            foreach (var choice in new[] { (false, false), (false, true), (true, false), (true, true) })
            {
                (settings[format], settings[pyramid]) = choice;
                var actual = ((bool, bool))readFormat.Invoke(null, null)!;
                Require(actual == choice, "A camera shortcut did not use both saved output settings.");
            }
        }
        finally
        {
            (settings[format], settings[pyramid]) = previous;
        }
        Console.WriteLine("PASS camera capture shortcuts use per-user format and pyramid preferences");
    }

    private static async Task CheckCaptureShortcutsAsync(string output)
    {
        string directory = Path.Combine(output, "stack-shortcut");
        string snapshotDirectory = Path.Combine(output, "shortcut-snapshots");
        using var camera = CreateMonoCamera();
        var previousCamera = MicroscopeSetup.simImage;
        MicroscopeSetup.simImage = camera;
        var settings = GetApplicationSettings();
        object previousFolder = settings["ImagingPath"];
        object previousLastCapture = settings["LastCameraCapturePath"];
        var reviewableCapture = typeof(StageTool).GetMethod("GetReviewableSavedCapture", BindingFlags.Static | BindingFlags.NonPublic)!;
        settings["ImagingPath"] = directory;
        bool hadFolderRecording = Automation.Properties.Remove("GetFolder", out var previousFolderRecording);
        Automation.Properties["GetFolder"] = new Automation.Recording();
        var takeStack = typeof(Microscope).GetMethod("TakeImageStack", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(double), typeof(double), typeof(double), typeof(string), typeof(bool)], null)!;
        var context = new TrackingSynchronizationContext();
        BioImage? stack = null;
        try
        {
            stack = (BioImage?)InvokeOnCallingContext(takeStack, [10d, 5d, 2.5d, null, false])
                ?? throw new InvalidDataException("The stack API did not return its saved TIFF.");
            Require(context.PostCount == 0, "The synchronous stack shortcut required a continuation on its calling context.");
            Require(File.Exists(stack.SourceFile) && Images.images.Contains(stack),
                "The stack shortcut did not reopen and register its saved TIFF.");
            Require(Path.GetDirectoryName(stack.SourceFile) == directory,
                "The stack shortcut did not save to the configured imaging folder.");
            Require(stack.SizeX == CameraWidth && stack.SizeY == CameraHeight && stack.SizeZ == PlaneCount &&
                stack.SizeC == Channels && stack.SizeT == 1 && stack.PhysicalSizeZ == 2.5,
                "The shortcut's reopened stack has incorrect dimensions or focus spacing.");
            for (int c = 0; c < Channels; c++)
                for (int z = 0; z < PlaneCount; z++)
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(stack.Buffers[stack.GetFrameIndex(z, c, 0)].Bytes) == FocusMarker(0, c),
                        "A reopened shortcut slice contains incorrect camera pixels.");
            Require(await VerifySavedSeriesAsync(stack.SourceFile) == (PlaneCount * Channels, 0, null),
                "The shortcut's saved TIFF does not have valid checksums for every plane.");
            Require(!Directory.EnumerateDirectories(directory, ".bioimager-*").Any(), "The shortcut left a staged TIFF behind.");
            Console.WriteLine("PASS the synchronous camera stack API streams a TIFF and reopens its calibrated stack");

            string path = stack.SourceFile;
            settings["LastCameraCapturePath"] = path;
            Require((string?)reviewableCapture.Invoke(null, null) == path, "Stage Tool did not find the saved camera TIFF.");
            settings["LastCameraCapturePath"] = Path.Combine(directory, "missing.ome.tif");
            Require(reviewableCapture.Invoke(null, null) == null, "Stage Tool tried to review an unavailable capture.");
            Images.RemoveImage(stack);
            stack = null;
            const long autoOpenLimit = 256L * 1024 * 1024;
            var present = typeof(StageTool).GetMethod("PresentSavedShortcut", BindingFlags.Static | BindingFlags.NonPublic)!;
            present.Invoke(null, [null, path, autoOpenLimit + 1, null]);
            Require(Images.images.All(image => image.SourceFile != path),
                "The large-stack shortcut loaded all the camera planes into the image list.");
            using var preview = ReadTiffReview(path, PlaneCount - 1, Channels - 1, 0, 1024, out string details);
            Require(preview.GetPixel(0, 0).R == (FocusMarker(0, Channels - 1) >> 8) && details.Contains("Focus 5 µm"),
                "Camera Review could not read the shortcut's saved pixels and focus position.");

            present.Invoke(null, [null, path, autoOpenLimit, null]);
            stack = Images.images.SingleOrDefault(image => image.SourceFile == path);
            Require(stack != null && stack.SizeZ == PlaneCount,
                "The shortcut did not open an image tab for a stack within the automatic open limit.");
            Console.WriteLine("PASS shortcut review uses file-backed TIFF reads above the automatic open limit");

            var saveStack = typeof(Microscope).GetMethod("SaveImageStackSynchronously",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            settings["ImagingPath"] = snapshotDirectory;
            foreach (var (zarr, pyramidal) in new[] { (false, true), (true, false), (true, true) })
            {
                var saved = ((string Path, long UncompressedBytes, int CapturedSlices)?)InvokeOnCallingContext(saveStack,
                    [10d, 5d, 2.5d, directory, pyramidal, zarr])
                    ?? throw new InvalidDataException("The stack shortcut did not save its selected format.");
                Require(context.PostCount == 0, "A shortcut writer needed to post back to the blocked calling context.");
                Require(saved.CapturedSlices == PlaneCount && (zarr ? Directory.Exists(saved.Path) : File.Exists(saved.Path)),
                    "The shortcut wrote the wrong format or number of slices.");
                Require(Path.GetDirectoryName(saved.Path) == directory,
                    "The preferred folder displaced an explicit acquisition destination.");
                Require(await VerifySavedSeriesAsync(saved.Path) == (PlaneCount * Channels, 0, null) &&
                    await VerifySavedPyramidAsync(saved.Path) == (pyramidal ? PlaneCount * Channels : 0, 0, null),
                    "The shortcut did not write the selected resolutions with valid checksums.");
                if (zarr)
                {
                    present.Invoke(null, [null, saved.Path, saved.UncompressedBytes, null]);
                    Require(Images.images.All(image => image.SourceFile != saved.Path),
                        "A Zarr shortcut was passed to the TIFF stack opener.");
                    var review = await OpenCameraReviewAsync(saved.Path);
                    using var frame = await RenderCameraReviewAsync(review, 0, Channels - 1, 0, 1024);
                    Require(frame.GetPixel(0, 0).R == (FocusMarker(0, Channels - 1) >> 8),
                        "Camera Review could not read the shortcut's saved Zarr pixels.");
                }
            }
            Console.WriteLine("PASS synchronous shortcuts save their selected OME-TIFF or OME-Zarr pyramid layout");

            var takeSnapshot = typeof(Microscope).GetMethod("TakeImageZarrSynchronously",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            double exposure = Microscope.GetCameraExposureMilliseconds();
            foreach (bool pyramidal in new[] { false, true })
            {
                var beforeCapture = DateTimeOffset.UtcNow;
                string snapshot = (string?)InvokeOnCallingContext(takeSnapshot, [null, pyramidal])
                    ?? throw new InvalidDataException("The single-image shortcut did not save its Zarr dataset.");
                Require(context.PostCount == 0 && Directory.Exists(snapshot),
                    "The snapshot did not finish on the synchronous command path.");
                Require(Path.GetDirectoryName(snapshot) == snapshotDirectory,
                    "The snapshot shortcut missed a changed imaging folder.");
                settings["LastCameraCapturePath"] = snapshot;
                Require((string?)reviewableCapture.Invoke(null, null) == snapshot, "Stage Tool did not find the saved camera Zarr directory.");
                await CheckAcquisitionStartAsync(snapshot, beforeCapture, DateTimeOffset.UtcNow);
                Require(await VerifySavedSeriesAsync(snapshot) == (Channels, 0, null) &&
                    await VerifySavedPyramidAsync(snapshot) == (pyramidal ? Channels : 0, 0, null),
                    "The shortcut snapshot did not preserve the camera channels or selected resolutions.");
                present.Invoke(null, [null, snapshot, null, null]);
                Require(Images.images.All(image => image.SourceFile != snapshot),
                    "The snapshot was opened through the TIFF viewer instead of being available for Camera Review.");
                var review = await OpenCameraReviewAsync(snapshot);
                using var frame = await RenderCameraReviewAsync(review, 0, Channels - 1, 0, 1024);
                Require(frame.GetPixel(0, 0).R == (FocusMarker(0, Channels - 1) >> 8) &&
                    DescribeReviewPlane(review, 0, Channels - 1, 0).Contains($"Exposure {exposure:G6} ms"),
                    "The shortcut snapshot lost its camera pixels or recorded exposure.");
            }
            Require(!Directory.EnumerateDirectories(directory, ".bioimager-*").Any() &&
                !Directory.EnumerateDirectories(snapshotDirectory, ".bioimager-*").Any(), "Shortcut saving left staged image data.");
            Console.WriteLine("PASS single-image OME-Zarr shortcuts preserve the selected pyramid and measured exposure");
            Console.WriteLine("PASS camera shortcuts follow the current imaging folder and honor explicit destinations");
            Console.WriteLine("PASS Stage Tool locates remembered TIFF and Zarr captures and checks that they are available");
        }
        finally
        {
            if (stack != null)
                Images.RemoveImage(stack);
            MicroscopeSetup.simImage = previousCamera;
            settings["ImagingPath"] = previousFolder;
            settings["LastCameraCapturePath"] = previousLastCapture;
            Automation.Properties.Remove("GetFolder");
            if (hadFolderRecording)
                Automation.Properties["GetFolder"] = previousFolderRecording!;
        }

        object? InvokeOnCallingContext(MethodInfo method, object?[] arguments)
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                return method.Invoke(null, arguments);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }
    }

    private sealed class TrackingSynchronizationContext : SynchronizationContext
    {
        private int posts;

        public int PostCount => Volatile.Read(ref posts);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Interlocked.Increment(ref posts);
            base.Post(callback, state);
        }
    }

    private static async Task CheckTiffStacksAsync(string output)
    {
        object? flatStack = null;
        foreach (bool pyramidal in new[] { false, true })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, pyramidal ? "tiff-pyramid" : "tiff")).FullName;
            using var camera = CreateMonoCamera();
            MicroscopeSetup.simImage = camera;
            long previousLength = 0;
            DateTimeOffset firstSaved = default;
            var beforeStack = DateTimeOffset.UtcNow;
            var scan = await Microscope.TakeImageStackTiffAsync(10, 5, 2.5, directory, pyramidal,
                progress: new InlineProgress<int>(completed =>
                {
                    if (completed == 1)
                        firstSaved = DateTimeOffset.UtcNow;
                    Require(!Directory.EnumerateFiles(directory, "*.ome.tif").Any(), "An unfinished stack was published.");
                    string scratch = Directory.EnumerateDirectories(directory, ".bioimager-*").Single();
                    long length = new FileInfo(Path.Combine(scratch, "base.tif")).Length;
                    Require(length > previousLength, "The TIFF did not grow between camera frames.");
                    previousLength = length;
                    SetFocusMarker(camera, completed);
                })) ?? throw new InvalidOperationException("The simulated TIFF stack was not saved.");

            await CheckAcquisitionStartAsync(scan.Path, beforeStack, firstSaved);
            Require(scan.UncompressedBytes == CameraWidth * CameraHeight * 2L * Channels * PlaneCount,
                "The TIFF memory estimate is incorrect.");
            using var tiff = OpenTiff(scan.Path);
            Require(tiff.NumberOfDirectories() == PlaneCount * Channels, "Wrong number of TIFF pages.");
            var pixels = ReadOme(tiff).Descendants(Ome + "Pixels").Single();
            Require((int)pixels.Attribute("SizeZ")! == PlaneCount && (int)pixels.Attribute("SizeC")! == Channels,
                "TIFF Z/C dimensions changed.");
            Require(new[] { "PhysicalSizeXUnit", "PhysicalSizeYUnit", "PhysicalSizeZUnit" }
                .All(unit => (string?)pixels.Attribute(unit) == "µm"), "TIFF pixel spacing must be in microns.");
            Require((double)pixels.Attribute("PhysicalSizeZ")! == 2.5, "TIFF Z spacing changed.");
            var planes = pixels.Elements(Ome + "Plane").ToArray();
            Require(planes.All(plane => new[] { "PositionXUnit", "PositionYUnit", "PositionZUnit" }
                .All(unit => (string?)plane.Attribute(unit) == "µm")), "TIFF stage positions must be in microns.");
            Require(planes.Select(p => (double)p.Attribute("PositionZ")!)
                .SequenceEqual(new double[] { 10, 10, 7.5, 7.5, 5, 5 }), "TIFF focus positions changed.");

            for (short page = 0; page < PlaneCount * Channels; page++)
            {
                Require(tiff.SetDirectory(page), $"Could not select TIFF page {page}.");
                ushort marker = BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(tiff, 0, 0));
                Require(marker == FocusMarker(page / Channels, page % Channels), $"Wrong sample at TIFF page {page}.");
            }
            if (pyramidal)
                CheckTiffPyramid(scan.Path, new Size(CameraWidth, CameraHeight));
            CheckTiffPyramidCalibration(scan.Path, (0.5, 0.4, 2.5), pyramidal ? [new Size(150, 128)] : []);
            using var reviewed = ReadTiffReview(scan.Path, 2, 1, 0, 1024, out string details);
            Require(reviewed.Size == new Size(CameraWidth, CameraHeight), "The TIFF review changed full-size preview dimensions.");
            int expected = FocusMarker(2, 1) >> 8;
            Require(reviewed.GetPixel(0, 0).R == expected && details.Contains("Focus 5 µm") && details.Contains("Elapsed "),
                "The TIFF review did not show the requested Z slice, channel and capture time.");
            Require(await VerifySavedSeriesAsync(scan.Path) == (PlaneCount * Channels, 0, null),
                "Saved TIFF stack checksums did not match the full-resolution planes.");
            Require(await VerifySavedPyramidAsync(scan.Path) == (pyramidal ? PlaneCount * Channels : 0, 0, null),
                "Saved TIFF stack checksums did not match the reduced planes.");
            using (var image = await BioImage.OpenFile(scan.Path, 0, false, false, false, 0, 0, 256, 256))
            {
                CheckViewerCursor(image, 0, 0.5, 0.4);
                if (pyramidal)
                    CheckViewerCursor(image, 1, 1, 0.8);
            }
            Require(!Directory.EnumerateDirectories(directory, ".bioimager-*").Any(), "TIFF retained scratch data.");
            const decimal baseTilePixels = 512 * 512;
            decimal expectedTiff = (pyramidal ? baseTilePixels + 256 * 256 : CameraWidth * CameraHeight) * 2 * Channels * PlaneCount;
            decimal expectedZarr = (baseTilePixels + (pyramidal ? 150 * 128 : 0)) * 2 * Channels * PlaneCount;
            var stackReview = await OpenCameraReviewAsync(scan.Path);
            var stackStorage = await EstimateImageExportStorageAsync(stackReview);
            Require(stackStorage == ((expectedTiff, expectedTiff), (expectedZarr, expectedZarr)),
                "The saved stack estimate did not account for both formats' geometry, all slices and both channels.");
            string zarrCopy = Path.Combine(directory, "copied-stack.ome.zarr");
            await CheckSavedSeriesCopyAsync(scan.Path, zarrCopy);
            string layout = pyramidal ? "flat-copy" : "pyramid-copy";
            await CheckSavedSeriesCopyAsync(scan.Path, Path.Combine(directory, layout + ".ome.tif"), pyramidal: !pyramidal);
            await CheckSavedSeriesCopyAsync(scan.Path, Path.Combine(directory, layout + ".ome.zarr"), pyramidal: !pyramidal);
            if (pyramidal)
            {
                await CheckSavedSeriesCopyAsync(zarrCopy, Path.Combine(directory, "preserved-stack.ome.tif"),
                    preservePyramid: true);
                await CheckSavedSeriesCopyAsync(zarrCopy, Path.Combine(directory, "preserved-stack.ome.zarr"),
                    preservePyramid: true);
                Require(await MatchCopyResolutionAsync(stackReview, flatStack!, 1) == null
                    && await MatchCopyResolutionAsync(stackReview, flatStack!, 0) == 0,
                    "Camera Review reused a missing pyramid level or lost the full-resolution selection.");
                await CheckSeriesCopyFailureAsync(scan.Path, directory);
            }
            else
                flatStack = stackReview;
        }

        string snapshotDirectory = Directory.CreateDirectory(Path.Combine(output, "snapshot-pyramid")).FullName;
        using var snapshotCamera = CreateMonoCamera();
        MicroscopeSetup.simImage = snapshotCamera;
        var takeSnapshot = typeof(Microscope).GetMethod("TakeImage", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(bool), typeof(bool), typeof(string), typeof(bool)], null)!;
        var beforeSnapshot = DateTimeOffset.UtcNow;
        using var snapshot = (BioImage)takeSnapshot.Invoke(null, [true, false, snapshotDirectory, true])!;
        string snapshotPath = Directory.EnumerateFiles(snapshotDirectory, "*.ome.tif").Single();
        using (var snapshotTiff = OpenTiff(snapshotPath))
        {
            Require(snapshotTiff.NumberOfDirectories() == Channels, "Snapshot reductions entered the main TIFF page chain.");
            for (short c = 0; c < Channels; c++)
            {
                Require(snapshotTiff.SetDirectory(c) && snapshotTiff.IsTiled()
                    && BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(snapshotTiff, 0, 0)) == MonoSample(0, 0, c),
                    "The pyramidal snapshot changed a full-resolution channel.");
                var subIfds = snapshotTiff.GetField(TiffTag.SUBIFD);
                Require(subIfds is { Length: 2 } && subIfds[0].ToInt() == 1
                    && snapshotTiff.SetSubDirectory(subIfds[1].TolongArray()[0])
                    && snapshotTiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt() == CameraWidth / 2
                    && snapshotTiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt() == CameraHeight / 2
                    && BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(snapshotTiff, 0, 0)) == MonoSample(0, 0, c) + 2,
                    "The snapshot reduction changed the expected dimensions or the rounded 2×2 mean.");
            }
        }
        await CheckAcquisitionStartAsync(snapshotPath, beforeSnapshot, DateTimeOffset.UtcNow);
        Require(await VerifySavedSeriesAsync(snapshotPath) == (Channels, 0, null)
            && await VerifySavedPyramidAsync(snapshotPath) == (Channels, 0, null), "The direct TIFF snapshot pyramid did not verify.");
        string snapshotCopy = Path.Combine(snapshotDirectory, "rebuilt-snapshot.ome.tif");
        await RebuildSavedPyramidAsync(snapshotPath, snapshotCopy);
        using (var original = OpenTiff(snapshotPath))
        using (var rebuilt = OpenTiff(snapshotCopy))
            Require(XNode.DeepEquals(ReadOme(original), ReadOme(rebuilt)), "A rebuilt TIFF snapshot changed its reduction samples or metadata.");
        beforeSnapshot = DateTimeOffset.UtcNow;
        string zarrSnapshot = await Microscope.TakeImageZarrAsync(snapshotDirectory, pyramidal: true)
            ?? throw new InvalidOperationException("The Zarr snapshot was not saved.");
        await CheckAcquisitionStartAsync(zarrSnapshot, beforeSnapshot, DateTimeOffset.UtcNow);
        Console.WriteLine("TIFF stacks preserved pixels, page order, focus calibration, and pyramid levels.");
    }

    private static async Task CheckStreamedTiffPyramidsAsync(string output)
    {
        const int width = 1025, height = 513;
        using var camera = new BioImage("streamed-pyramid.ome.tif");
        camera.UpdateCoords(1, 1, 1, BioImage.Order.CZT);
        camera.Resolutions.Add(new Resolution(width, height, PixelFormat.Format16bppGrayScale, 1, 1, 1, 0, 0, 0));
        camera.Buffers.Add(new Bitmap(width, height, PixelFormat.Format16bppGrayScale,
            new byte[width * height * 2], new ZCT(), "pyramid test"));
        MicroscopeSetup.simImage = camera;

        foreach (bool big in new[] { false, true })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, big ? "streamed-bigtiff" : "streamed-classic")).FullName;
            using var finish = new CancellationTokenSource();
            FillCamera(0);
            var capture = await Microscope.TakeTimeLapseAsync(big ? 10_000 : 2, TimeSpan.FromMilliseconds(10), finish.Token,
                outputDirectory: directory, pyramidal: true, progress: new InlineProgress<int>(completed =>
                {
                    Require(!Directory.EnumerateFiles(directory, "*.ome.tif").Any(), "An unfinished pyramid was published.");
                    string scratch = Directory.EnumerateDirectories(directory, ".bioimager-*").Single();
                    var stagedFiles = Directory.EnumerateFiles(scratch).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
                    Require(stagedFiles.SetEquals(["base.tif", "camera-timepoints.jsonl"]) &&
                        new FileInfo(Path.Combine(scratch, "camera-timepoints.jsonl")).Length < 16 * 1024,
                        "The pyramid staged a second pixel store or an oversized checkpoint journal.");
                    if (completed == 2)
                        finish.Cancel();
                    else
                        FillCamera(completed);
                })) ?? throw new InvalidOperationException("The streamed pyramid was not saved.");

            using (var stream = File.OpenRead(capture.Path))
            {
                var header = new byte[4];
                stream.ReadExactly(header);
                Require(BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2)) == (big ? 43 : 42),
                    "The streamed pyramid used the wrong TIFF container.");
            }
            using var tiff = OpenTiff(capture.Path);
            var pixels = ReadOme(tiff).Descendants(Ome + "Pixels").Single();
            Require(tiff.NumberOfDirectories() == 2 && (int)pixels.Attribute("SizeT")! == 2,
                "The reduced levels entered the main TIFF page chain or changed SizeT.");
            CheckTiffPyramidCalibration(capture.Path, ((double)pixels.Attribute("PhysicalSizeX")!,
                (double)pixels.Attribute("PhysicalSizeY")!, null), new Size(512, 256), new Size(256, 128));
            for (short page = 0; page < 2; page++)
            {
                Require(tiff.SetDirectory(page), "A streamed camera page is missing.");
                ushort fullPixel = BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(tiff, 0, 0));
                Require(fullPixel == page * 10_000, "Pyramid creation changed a full-resolution pixel.");
                ushort corner = BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(tiff, 1024, 512));
                Require(corner == page * 10_000 + 4096, "The tiled pyramid lost the last camera row or column.");
                var entry = tiff.GetField(TiffTag.SUBIFD);
                Require(entry is { Length: 2 } && entry[0].ToInt() == 2, "A streamed page lost its reductions.");
                var offsets = entry![1].TolongArray();
                for (int level = 1; level <= offsets.Length; level++)
                {
                    Require(tiff.SetSubDirectory(offsets[level - 1]) &&
                        tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt() == width >> level &&
                        tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt() == height >> level &&
                        tiff.GetField(TiffTag.SUBFILETYPE)[0].ToInt() == (int)FileType.REDUCEDIMAGE,
                        "A streamed SubIFD has the wrong geometry or type.");
                    ushort reducedPixel = BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(tiff, 0, 0));
                    Require(reducedPixel == page * 10_000 + 3 * ((1 << level) - 1),
                        "The mean reduction returned the wrong sample or a different time point.");
                }
            }

            using var nativeStream = File.OpenRead(capture.Path);
            using var nativeLevel = NetVips.Image.NewFromStream(nativeStream,
                kwargs: new NetVips.VOption { { "page", 1 }, { "subifd", 1 } });
            Require(nativeLevel.Width == 256 && nativeLevel.Height == 128 && nativeLevel.Getpoint(0, 0)[0] == 10_009,
                "The independent TIFF reader could not locate the second time point's lowest pyramid level.");
            Require(await VerifySavedPyramidAsync(capture.Path) == (4, 0, null),
                "The streamed pyramid did not verify both levels of both time points.");
            if (big)
                await CheckDamagedTiffPyramidAsync(capture.Path, directory);
        }

        string canceled = Directory.CreateDirectory(Path.Combine(output, "discarded-pyramid")).FullName;
        using var discard = new CancellationTokenSource();
        try
        {
            await Microscope.TakeTimeLapseAsync(2, TimeSpan.FromMinutes(1), outputDirectory: canceled, pyramidal: true,
                progress: new InlineProgress<int>(_ => discard.Cancel()), cancellationToken: discard.Token);
            throw new Exception("A pyramid was published after cancellation.");
        }
        catch (OperationCanceledException) when (discard.IsCancellationRequested)
        {
            Require(!Directory.EnumerateFileSystemEntries(canceled).Any(), "Discarding a pyramid left staged or published data.");
        }
        Console.WriteLine("Classic and BigTIFF streamed multi-level pyramids and retained independent per-frame SubIFDs.");

        void FillCamera(int time)
        {
            var pixels = camera.Buffers[0].Bytes;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan((y * width + x) * 2),
                    (ushort)(time * 10_000 + x * 2 + y * 4));
        }
    }

    private static async Task CheckZarrStackAsync(string output)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, "zarr")).FullName;
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        string? path = await Microscope.TakeImageStackZarrAsync(10, 5, 2.5, directory, pyramidal: true,
            progress: new InlineProgress<int>(completed =>
            {
                Require(!Directory.EnumerateDirectories(directory, "*.ome.zarr").Any(), "An unfinished Zarr was published.");
                string scratch = Directory.EnumerateDirectories(directory, ".bioimager-*").Single();
                string chunk = Path.Combine(scratch, "0", "c", "0", "0", (PlaneCount - completed).ToString(), "0", "0");
                Require(File.Exists(chunk), "A camera frame was not written before advancing focus.");
                SetFocusMarker(camera, completed);
            }));
        await using var reader = await OmeZarrReader.OpenAsync(path ?? throw new InvalidOperationException("Zarr capture was not saved."));
        var levels = await reader.AsMultiscaleImage().OpenAllResolutionLevelsAsync();
        Require(levels.Count == 2 && levels[0].Shape.SequenceEqual(new long[] { 1, Channels, PlaneCount, CameraHeight, CameraWidth }),
            "Wrong Zarr stack shape or number of levels.");

        foreach (var level in levels)
        {
            for (int z = 0; z < PlaneCount; z++)
            {
                for (int c = 0; c < Channels; c++)
                {
                    var pixel = await level.ReadTileAsync(0, 0, 1, 1, z: z, c: c);
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(pixel!.Data) == FocusMarker(PlaneCount - 1 - z, c),
                        $"Wrong Zarr sample at Z{z}, C{c}.");
                }
            }
        }
        using var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "zarr.json")));
        var multiscale = metadata.RootElement.GetProperty("attributes").GetProperty("ome").GetProperty("multiscales")[0];
        Require(multiscale.GetProperty("axes").EnumerateArray().Where(axis => axis.GetProperty("type").GetString() == "space")
            .Select(axis => axis.GetProperty("unit").GetString()).SequenceEqual(new[] { "micrometer", "micrometer", "micrometer" }),
            "Zarr spatial axes must be in microns.");
        var transform = multiscale.GetProperty("datasets")[0].GetProperty("coordinateTransformations");
        Require(transform[0].GetProperty("scale")[2].GetDouble() == 2.5
            && transform[1].GetProperty("translation")[2].GetDouble() == 5, "Wrong Zarr focus transform.");
        var series = await OpenCameraReviewAsync(path);
        using var frame = await RenderCameraReviewAsync(series, 0, 1, 0, 1024);
        Require(frame.GetPixel(0, 0).R == (FocusMarker(2, 1) >> 8)
            && frame.GetPixel(CameraWidth - 1, CameraHeight - 1).R == (MonoSample(CameraWidth - 1, CameraHeight - 1, 1) >> 8),
            "The Zarr review returned the wrong pixels across tile boundaries.");
        Require(await VerifySavedSeriesAsync(path) == (PlaneCount * Channels, 0, null),
            "Saved Zarr stack checksums did not follow the stored Z order.");
        using (var image = await BioImage.OpenURL(path, new ZCT(0, 0, 0), 0, 0, 256, 256))
        {
            CheckViewerCursor(image, 0, 0.5, 0.4);
            CheckViewerCursor(image, 1, 1, 0.8);
            await CheckViewerZarrPreviewAsync(image);
        }
        string copy = Path.Combine(directory, "copied-stack.ome.tif");
        await CheckSavedSeriesCopyAsync(path, copy);
        string metadataFile = Path.Combine(path, "zarr.json");
        string savedMetadata = File.ReadAllText(metadataFile);
        var changed = JsonNode.Parse(savedMetadata)!;
        var sampling = changed["attributes"]!["ome"]!["multiscales"]![0]!["datasets"]![1]!
            ["coordinateTransformations"]![0]!["scale"]!.AsArray();
        sampling[4] = sampling[4]!.GetValue<double>() * 1.25;
        try
        {
            File.WriteAllText(metadataFile, changed.ToJsonString());
            Require(await MatchCopyResolutionAsync(await OpenCameraReviewAsync(path), await OpenCameraReviewAsync(copy), 1) == null,
                "Camera Review reused a pyramid level with different sampling despite unchanged raster dimensions.");
        }
        finally
        {
            File.WriteAllText(metadataFile, savedMetadata);
        }
        Console.WriteLine("OME-Zarr streamed each frame and preserved Z/C pixels and calibration at both levels.");
    }

    private static async Task CheckPartialZStacksAsync(string output)
    {
        const int plannedSlices = 5;
        const double exposureMilliseconds = 17.25;
        using var camera = CreateMonoCamera();
        using var incompatible = CreateMonoCamera();
        ReplacePlane(incompatible, 1, CameraWidth - 1, PixelFormat.Format16bppGrayScale, 2);
        var previousCamera = MicroscopeSetup.simImage;
        double previousExposure = Microscope.GetCameraExposureMilliseconds();
        var takeStack = typeof(Microscope).GetMethod("TakeImageStackAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousStage = Microscope.Stage.GetPosition(false);
        bool hadFocusRecording = Automation.Properties.Remove("SetFocus", out var originalFocusRecording);
        try
        {
            foreach (bool zarr in new[] { false, true })
            foreach (bool pyramidal in new[] { false, true })
            foreach (string failure in new[] { "read", "layout", "focus" })
            {
                int slices = failure == "read" ? 2 : 4;
                string directory = Directory.CreateDirectory(Path.Combine(output,
                    $"interrupted-z-stack-{zarr}-{pyramidal}-{failure}")).FullName;
                MicroscopeSetup.simImage = camera;
                SetFocusMarker(camera, 0);
                SetCameraStageMarker(0);
                Microscope.SetCameraExposureMilliseconds(exposureMilliseconds);
                try
                {
                    await CaptureAsync(zarr, pyramidal, directory, new InlineProgress<int>(completed =>
                    {
                        SetFocusMarker(camera, completed);
                        SetCameraStageMarker(completed);
                        if (completed != slices)
                            return;
                        if (failure == "focus")
                            Automation.Properties["SetFocus"] = new Automation.Recording();
                        else
                            MicroscopeSetup.simImage = failure == "layout" ? incompatible : null!;
                    }));
                    throw new Exception($"The {failure} interruption did not report the saved Z-stack.");
                }
                catch (CameraStackInterruptedException ex)
                {
                    Require(ex.CapturedSlices == slices && ex.PlannedSlices == plannedSlices && ex.FailedZSlice == slices + 1
                        && ex.RequestedFocusMicrometers == (failure == "focus" ? 10 - slices * 2.5 : (double?)null)
                        && ex.UncompressedBytes == CameraWidth * CameraHeight * 2L * Channels * slices
                        && (failure == "layout" ? ex.InnerException is InvalidDataException : ex.InnerException is InvalidOperationException),
                        $"A {failure} interruption reported the wrong captured slices.");
                    Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([ex.FilePath]),
                        "A Z-stack interruption left staging data or failed to publish the captured slices.");
                    await CheckCapturedZStackAsync(ex.FilePath, zarr, pyramidal, slices, exposureMilliseconds / 1000);
                }
                finally
                {
                    Automation.Properties.Remove("SetFocus");
                }
            }

            foreach (bool zarr in new[] { false, true })
            foreach (bool pyramidal in new[] { false, true })
            {
                string directory = Directory.CreateDirectory(Path.Combine(output, $"stopped-z-stack-{zarr}-{pyramidal}")).FullName;
                using var finish = new CancellationTokenSource();
                MicroscopeSetup.simImage = camera;
                SetFocusMarker(camera, 0);
                SetCameraStageMarker(0);
                int slices = pyramidal ? 4 : 1;
                double lower = pyramidal ? 0 : -3_500_000_000;
                double stackExposure = exposureMilliseconds + (zarr ? 2 : 1) + (pyramidal ? 0.125 : 0);
                const string prefix = "Focus stack ";
                var updates = new List<int>();
                int exposureReadbacks = 0;
                Action<double, double> exposureApplied = (requested, applied) =>
                {
                    Require(Directory.EnumerateDirectories(directory, ".bioimager-*").Count() == 1 &&
                        requested == stackExposure && applied == stackExposure,
                        "A Z-stack changed exposure before its staging destination was ready.");
                    exposureReadbacks++;
                };
                var progress = new InlineProgress<int>(completed =>
                {
                    updates.Add(completed);
                    SetFocusMarker(camera, completed);
                    SetCameraStageMarker(completed);
                    if (completed == slices)
                        finish.Cancel();
                });
                var capture = (Task<(string Path, long UncompressedBytes, int CapturedSlices)?>)takeStack.Invoke(null,
                    [10d, lower, 2.5d, finish.Token, zarr, directory, pyramidal, progress,
                        CancellationToken.None, null, stackExposure, prefix, exposureApplied])!;
                var saved = await capture ?? throw new Exception("Stop and save did not publish the captured Z-stack.");
                Require(Path.GetFileName(saved.Path).StartsWith(prefix, StringComparison.Ordinal),
                    "Stop and save did not use the requested Z-stack filename prefix.");
                var savedReview = await OpenCameraReviewAsync(saved.Path);
                Require(DescribeReviewPlane(savedReview, 0, 0, 0).Contains($"Requested exposure {stackExposure:G6} ms"),
                    "The stopped Z-stack did not preserve its requested exposure.");
                Require(exposureReadbacks == 1 && updates.SequenceEqual(Enumerable.Range(1, slices)) && saved.CapturedSlices == slices
                    && saved.UncompressedBytes == CameraWidth * CameraHeight * 2L * Channels * slices
                    && Microscope.Focus.GetFocus() == 10 - (slices - 1) * 2.5
                    && Directory.EnumerateFileSystemEntries(directory).SequenceEqual([saved.Path]),
                    "Stopping a stack captured an extra slice, moved focus, or saved the wrong depth.");
                await CheckCapturedZStackAsync(saved.Path, zarr, pyramidal, slices, stackExposure / 1000);
                using var preview = zarr
                    ? await BioImage.OpenURL(saved.Path, new ZCT(slices - 1, 0, 0), 0, 0, 256, 256)
                    : await BioImage.OpenFile(saved.Path, 0, false, false, false, 0, 0, 256, 256);
                Require(preview?.SizeZ == slices && preview.SizeT == 1 && preview.SizeC == Channels,
                    "The app's image reader did not reopen the saved Z-stack.");

                var emptyCapture = (Task<(string Path, long UncompressedBytes, int CapturedSlices)?>)takeStack.Invoke(null,
                    [30d, 20d, 2.5d, finish.Token, zarr, directory, pyramidal, null,
                        CancellationToken.None, null, stackExposure + 1, prefix, null])!;
                var empty = await emptyCapture;
                Require(empty == null && Microscope.Focus.GetFocus() == 10 - (slices - 1) * 2.5
                    && Microscope.GetCameraExposureMilliseconds() == stackExposure
                    && Directory.EnumerateFileSystemEntries(directory).SequenceEqual([saved.Path]),
                    "Stopping before capture changed exposure, moved focus, or published an empty Z-stack.");

                using var stopAndCancel = new CancellationTokenSource();
                using var discard = new CancellationTokenSource();
                try
                {
                    await Microscope.TakeImageStackAsync(10, 0, 2.5, stopAndCancel.Token, zarr, directory, pyramidal,
                        new InlineProgress<int>(_ =>
                        {
                            stopAndCancel.Cancel();
                            discard.Cancel();
                        }), discard.Token);
                    throw new Exception("A stopped Z-stack ignored a concurrent discard request.");
                }
                catch (OperationCanceledException) when (discard.IsCancellationRequested)
                {
                    Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([saved.Path]),
                        "Discarding a stopped Z-stack removed the prior stack or published another output.");
                }
            }

            foreach (bool zarr in new[] { false, true })
            {
                string empty = Directory.CreateDirectory(Path.Combine(output, $"no-z-stack-{zarr}")).FullName;
                MicroscopeSetup.simImage = null!;
                try
                {
                    await CaptureAsync(zarr, true, empty, null);
                    throw new Exception("A failed first slice went unreported.");
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("Select a simulated camera image"))
                {
                    Require(!Directory.EnumerateFileSystemEntries(empty).Any(), "An empty Z-stack was published.");
                }

                string discarded = Directory.CreateDirectory(Path.Combine(output, $"discarded-z-stack-{zarr}")).FullName;
                MicroscopeSetup.simImage = camera;
                using var cancel = new CancellationTokenSource();
                try
                {
                    await CaptureAsync(zarr, true, discarded, new InlineProgress<int>(count =>
                    {
                        if (count == 2)
                            cancel.Cancel();
                    }), cancel.Token);
                    throw new Exception("Discarding a Z-stack went unreported.");
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    Require(!Directory.EnumerateFileSystemEntries(discarded).Any(), "Discarding published a partial Z-stack.");
                }
            }
        }
        finally
        {
            MicroscopeSetup.simImage = previousCamera;
            Microscope.SetCameraExposureMilliseconds(previousExposure);
            Microscope.Stage.SetPosition(previousStage.X, previousStage.Y);
            if (hadFocusRecording)
                Automation.Properties["SetFocus"] = originalFocusRecording!;
        }
        Console.WriteLine("Interrupted Z-stacks retained captured TIFF and Zarr slices, exposure, focus, and pyramid checksums.");
        Console.WriteLine("Stop and save preserved captured TIFF and Zarr slices, including stacks with very large planned depths.");

        static async Task CaptureAsync(bool zarr, bool pyramidal, string directory, IProgress<int>? progress,
            CancellationToken cancellationToken = default)
        {
            if (zarr)
                await Microscope.TakeImageStackZarrAsync(10, 0, 2.5, directory, pyramidal, progress, cancellationToken);
            else
                await Microscope.TakeImageStackTiffAsync(10, 0, 2.5, directory, pyramidal, progress, cancellationToken);
        }

        static async Task CheckCapturedZStackAsync(string path, bool zarr, bool pyramidal, int slices, double exposureSeconds)
        {
            if (zarr)
            {
                await using var reader = await OmeZarrReader.OpenAsync(path);
                var levels = await reader.AsMultiscaleImage().OpenAllResolutionLevelsAsync();
                Require(levels.Count == (pyramidal ? 2 : 1)
                    && levels.All(level => level.Shape[0] == 1 && level.Shape[1] == Channels && level.Shape[2] == slices),
                    "The partial Zarr retained uncaptured slices or an incorrect pyramid extent.");
                using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "zarr.json")));
                var attributes = document.RootElement.GetProperty("attributes");
                var metadata = attributes.GetProperty("bioimager");
                var focuses = metadata.GetProperty("planeFocusMicrometers")[0];
                var exposures = metadata.GetProperty("planeExposureSeconds")[0];
                var stageX = metadata.GetProperty("planeStageXMicrometers")[0];
                var stageY = metadata.GetProperty("planeStageYMicrometers")[0];
                var elapsed = metadata.GetProperty("planeElapsedSeconds")[0].EnumerateArray().Select(value => value.GetDouble()).ToArray();
                Require(focuses.GetArrayLength() == slices && exposures.GetArrayLength() == slices && elapsed.Length == slices,
                    "The partial Zarr metadata included uncaptured slices.");
                Require(elapsed[^1] == 0 && elapsed.Zip(elapsed.Skip(1)).All(pair => pair.First > pair.Second),
                    "The partial Zarr capture times did not follow its reversed Z order.");
                var datasets = attributes.GetProperty("ome").GetProperty("multiscales")[0].GetProperty("datasets");
                Require(datasets.EnumerateArray().All(dataset =>
                    dataset.GetProperty("coordinateTransformations")[0].GetProperty("scale")[0].GetDouble() == 1 &&
                    dataset.GetProperty("coordinateTransformations")[0].GetProperty("scale")[2].GetDouble() == 2.5 &&
                    dataset.GetProperty("coordinateTransformations")[1].GetProperty("translation")[2].GetDouble() == 10 - (slices - 1) * 2.5),
                    "The partial Zarr Z origin did not match the lowest captured focus.");
                for (int z = 0; z < slices; z++)
                {
                    int captureIndex = slices - 1 - z;
                    var stage = CameraStageMarker(captureIndex);
                    Require(focuses[z].GetDouble() == 10 - captureIndex * 2.5 &&
                        exposures[z].GetDouble() == exposureSeconds && stageX[z].GetDouble() == stage.X && stageY[z].GetDouble() == stage.Y,
                        "The Zarr stage and exposure metadata did not follow the compacted Z axis.");
                    foreach (var level in levels)
                    for (int c = 0; c < Channels; c++)
                    {
                        var pixel = await level.ReadTileAsync(0, 0, 1, 1, z: z, c: c);
                        Require(BinaryPrimitives.ReadUInt16LittleEndian(pixel!.Data) == FocusMarker(captureIndex, c),
                            "A Zarr slice or reduced level moved to the wrong Z coordinate.");
                    }
                }
            }
            else
            {
                using var tiff = OpenTiff(path);
                var pixels = ReadOme(tiff).Descendants(Ome + "Pixels").Single();
                var planes = pixels.Elements(Ome + "Plane").ToArray();
                var elapsed = planes.Select(plane => (double)plane.Attribute("DeltaT")!).Chunk(Channels).ToArray();
                Require(elapsed[0][0] == 0 && elapsed.All(slice => slice.All(seconds => seconds == slice[0])) &&
                    elapsed.Zip(elapsed.Skip(1)).All(pair => pair.First[0] < pair.Second[0]) &&
                    planes.All(plane => (string?)plane.Attribute("DeltaTUnit") == "s"),
                    "The partial TIFF capture times did not follow the saved slices and channels.");
                Require(tiff.NumberOfDirectories() == slices * Channels && (int)pixels.Attribute("SizeZ")! == slices
                    && (int)pixels.Attribute("SizeT")! == 1
                    && (double?)pixels.Attribute("PhysicalSizeZ") == 2.5
                    && planes.Length == slices * Channels, "The partial TIFF retained uncaptured slices or incorrect Z spacing.");
                for (short page = 0; page < planes.Length; page++)
                {
                    int z = page / Channels, c = page % Channels;
                    var stage = CameraStageMarker(z);
                    Require((int)planes[page].Attribute("TheZ")! == z &&
                        (double)planes[page].Attribute("PositionZ")! == 10 - z * 2.5 &&
                        (double)planes[page].Attribute("PositionX")! == stage.X && (double)planes[page].Attribute("PositionY")! == stage.Y &&
                        (double)planes[page].Attribute("ExposureTime")! == exposureSeconds,
                        "TIFF stage or exposure metadata changed during recovery.");
                    Require(tiff.SetDirectory(page) &&
                        BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(tiff, 0, 0)) == FocusMarker(z, c),
                        "TIFF slice order or pixels changed during recovery.");
                }
            }
            Require(await VerifySavedSeriesAsync(path) == (slices * Channels, 0, null)
                && await VerifySavedPyramidAsync(path) == (pyramidal ? slices * Channels : 0, 0, null),
                "The partial stack failed verification of its captured slices or pyramid.");
            var review = await OpenCameraReviewAsync(path);
            Require(DescribeReviewPlane(review, zarr ? slices - 1 : 0, 0, 0).Contains("Elapsed 0 s", StringComparison.Ordinal),
                "The review did not show the start time on the first captured slice.");
        }
    }

    private static async Task CheckRgbAcquisitionAsync(string output)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, "rgb")).FullName;
        using var camera = new BioImage("color.ome.tif");
        camera.UpdateCoords(1, 1, 1, BioImage.Order.CZT);
        camera.Resolutions.Add(new Resolution(3, 2, PixelFormat.Format32bppArgb, 0.2, 0.3, 1, 0, 0, 0));
        byte[] source = Enumerable.Range(0, 6).SelectMany(p => new byte[] { (byte)(11 + p), 54, 220, 255 }).ToArray();
        camera.Buffers.Add(new Bitmap(3, 2, PixelFormat.Format32bppArgb, source, new ZCT(), "color"));
        MicroscopeSetup.simImage = camera;

        string zarrPath = await Microscope.TakeImageZarrAsync(directory) ?? throw new InvalidOperationException("RGB Zarr was not saved.");
        await using (var zarr = await OmeZarrReader.OpenAsync(zarrPath))
        {
            var level = await zarr.AsMultiscaleImage().OpenResolutionLevelAsync(0);
            Require(level.Shape.SequenceEqual(new long[] { 1, 3, 1, 2, 3 }), "Wrong RGB OME-Zarr shape.");
            int[] rgb = [220, 54, 11];
            for (int c = 0; c < rgb.Length; c++)
            {
                var sample = await level.ReadTileAsync(0, 0, 1, 1, c: c);
                Require(sample!.Data[0] == rgb[c], "OME-Zarr changed the RGB channel order.");
            }
        }
        var zarrReview = await OpenCameraReviewAsync(zarrPath);
        using var zarrFrame = await RenderCameraReviewAsync(zarrReview, 0, 0, 0, 1024);
        var zarrPixel = zarrFrame.GetPixel(0, 0);
        Require(zarrPixel.R == 220 && zarrPixel.G == 54 && zarrPixel.B == 11, "The Zarr review changed packed RGB colors.");

        var tiffStack = await Microscope.TakeImageStackTiffAsync(5, 2.5, 2.5, directory)
            ?? throw new InvalidOperationException("RGB TIFF was not saved.");
        using var tiff = OpenTiff(tiffStack.Path);
        Require(tiff.NumberOfDirectories() == 2 && tiff.GetField(TiffTag.SAMPLESPERPIXEL)[0].ToInt() == 3,
            "TIFF did not retain packed RGB.");
        Require(ReadTiffSegment(tiff, 0, 0).Take(6).SequenceEqual(new byte[] { 220, 54, 11, 220, 54, 12 }),
            "TIFF changed the RGB samples.");
        using var reviewed = ReadTiffReview(tiffStack.Path, 1, 0, 0, 1024, out _);
        var pixel = reviewed.GetPixel(0, 0);
        Require(pixel.R == 220 && pixel.G == 54 && pixel.B == 11, "The TIFF review changed packed RGB colors.");
        Require(await VerifySavedSeriesAsync(tiffStack.Path) == (2, 0, null)
            && await VerifySavedSeriesAsync(zarrPath) == (1, 0, null),
            "Packed RGB captures could not be verified as one logical channel.");
        Require(await EstimateImageExportStorageAsync(zarrReview) == ((18m, 18m), (18m, 18m)),
            "The saved RGB image estimate did not account for all three packed samples.");
        await CheckSavedSeriesCopyAsync(tiffStack.Path, Path.Combine(directory, "copied-rgb-stack.ome.zarr"));
        await CheckSavedSeriesCopyAsync(zarrPath, Path.Combine(directory, "copied-rgb-image.ome.tif"));
        var tiffReview = await OpenCameraReviewAsync(tiffStack.Path);
        foreach (var review in new[] { tiffReview, zarrReview })
        {
            var (image, readPixel) = await RenderCameraRegionAsync(review, 0, 0, 0, new Rectangle(1, 0, 2, 2));
            using var crop = image;
            Require(crop.Width == 2 && crop.Height == 2
                && crop.GetPixel(0, 0) == System.Drawing.Color.FromArgb(220, 54, 12)
                && crop.GetPixel(1, 1) == System.Drawing.Color.FromArgb(220, 54, 16)
                && readPixel(new Point(1, 0)) == (220, 54, 12)
                && readPixel(new Point(2, 1)) == (220, 54, 16),
                "Full-resolution review changed the RGB samples or the crop origin.");
        }
        using var rgbField = new BioImage("color-pyramid.ome.tif");
        rgbField.UpdateCoords(1, 1, 1, BioImage.Order.CZT);
        rgbField.Resolutions.Add(new Resolution(CameraWidth, CameraHeight, PixelFormat.Format32bppArgb, 1, 1, 1, 0, 0, 0));
        byte[] colorField = new byte[CameraWidth * CameraHeight * 4];
        for (int i = 0; i < colorField.Length; i += 4)
        {
            colorField[i] = 11;
            colorField[i + 1] = 54;
            colorField[i + 2] = 220;
            colorField[i + 3] = 255;
        }
        rgbField.Buffers.Add(new Bitmap(CameraWidth, CameraHeight, PixelFormat.Format32bppArgb, colorField, new ZCT(), "color"));
        MicroscopeSetup.simImage = rgbField;
        var rgbPyramid = await Microscope.TakeImageStackTiffAsync(5, 2.5, 2.5, directory, pyramidal: true)
            ?? throw new InvalidOperationException("The RGB TIFF pyramid was not saved.");
        using var colorTiff = OpenTiff(rgbPyramid.Path);
        var offset = colorTiff.GetField(TiffTag.SUBIFD)[1].TolongArray()[0];
        Require(colorTiff.SetSubDirectory(offset)
            && ReadTiffSegment(colorTiff, 0, 0).Take(3).SequenceEqual(new byte[] { 220, 54, 11 }),
            "The streamed TIFF reduction changed the RGB channel order.");
        await CheckRgb16MosaicSamplesAsync(directory);
        Console.WriteLine("RGB captures preserved channel order in both formats.");
    }

    private static async Task CheckRgb16MosaicSamplesAsync(string directory)
    {
        const ushort red = 58033, green = 20466, blue = 505;
        using var camera = new BioImage("color16.ome.tif");
        camera.UpdateCoords(1, 1, 1, BioImage.Order.CZT);
        camera.Resolutions.Add(new Resolution(3, 2, PixelFormat.Format48bppRgb, 1, 1, 1, 0, 0, 0));
        byte[] source = new byte[3 * 2 * 6];
        for (int i = 0; i < 6; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(i * 6), (ushort)(blue + i));
            BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(i * 6 + 2), (ushort)(green + i));
            BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(i * 6 + 4), (ushort)(red + i));
        }
        camera.Buffers.Add(new Bitmap(3, 2, PixelFormat.Format48bppRgb, source, new ZCT(), "color16"));
        MicroscopeSetup.simImage = camera;
        var objective = Microscope.Objectives.List[0];
        var area = new RectangleD(0, 0, objective.ViewWidth, objective.ViewHeight);
        foreach (string name in new[] { "color16-mosaic.ome.tif", "color16-mosaic.ome.zarr" })
        {
            string path = Path.Combine(directory, name);
            await Microscope.TakeSlideAsync(path, area, 0, 0);
            var review = await OpenCameraReviewAsync(path);
            var (image, readPixel) = await RenderCameraRegionAsync(review, 0, 0, 0, new Rectangle(1, 0, 2, 2));
            using var crop = image;
            Require(readPixel(new Point(1, 0)) == (red + 1, green + 1, blue + 1)
                && readPixel(new Point(2, 1)) == (red + 5, green + 5, blue + 5),
                $"The original 16-bit RGB sample values changed in {name}.");
            string exported = Path.Combine(directory, name + "-field.ome.tif");
            var rgbEstimate = await EstimateFieldExportAsync(review, exported, 0, 0, pyramidal: false);
            Require(rgbEstimate.Fields == 1 && rgbEstimate.PixelBytes == 3 * 2 * 3 * sizeof(ushort),
                "The uncompressed field estimate lost a packed 16-bit RGB sample.");
            await ExportCameraFieldAsync(review, exported, 0, 0);
            Require(await VerifySavedSeriesAsync(exported) == (1, 0, null), "The exported RGB field did not verify as one plane.");
            using var fieldTiff = OpenTiff(exported);
            var pixels = ReadOme(fieldTiff).Descendants(Ome + "Pixels").Single();
            Require(fieldTiff.NumberOfDirectories() == 1 && (int)pixels.Attribute("SizeC")! == 3
                && (int)pixels.Element(Ome + "Channel")!.Attribute("SamplesPerPixel")! == 3,
                "The field export changed the packed RGB layout.");
            var bytes = new byte[fieldTiff.ScanlineSize()];
            Require(fieldTiff.ReadScanline(bytes, 0) && fieldTiff.ReadScanline(bytes, 1),
                "The exported RGB scanlines could not be decoded.");
            Require(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12)) == red + 5
                && BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(14)) == green + 5
                && BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(16)) == blue + 5,
                "The field export changed 16-bit RGB samples.");

            string exportedZarr = Path.Combine(directory, name + "-field.ome.zarr");
            await ExportCameraFieldAsync(review, exportedZarr, 0, 0);
            Require(await VerifySavedSeriesAsync(exportedZarr) == (1, 0, null), "The RGB Zarr export failed its checksum.");
            var (zarrImage, readZarrPixel) = await RenderCameraRegionAsync(await OpenCameraReviewAsync(exportedZarr), 0, 0, 0,
                new Rectangle(1, 0, 2, 2));
            using (zarrImage)
                Require(readZarrPixel(new Point(2, 1)) == (red + 5, green + 5, blue + 5), "The Zarr field export changed RGB sample order.");

            // The first saved field contains only one of the two native camera rows in this scan.
            string partial = Path.Combine(directory, "partial-" + name);
            string completed = Path.Combine(directory, "resumed-" + name);
            var clipped = new RectangleD(0, 0, objective.ViewWidth * 2.7, objective.ViewHeight / 2);
            using var finish = new CancellationTokenSource();
            var stopped = await Microscope.TakeSlideAsync(partial, clipped, 0, 0, false,
                new InlineProgress<int>(_ => finish.Cancel()), default, null, finish.Token);
            bool zarr = name.EndsWith(".ome.zarr", StringComparison.Ordinal);
            var packedStorage = await EstimateResumeStorageAsync(partial, zarr);
            const decimal rgbPixels = 9 * 6;
            const decimal rgbTiffTile = 256 * 256 * 6;
            Require(packedStorage == (zarr ? (rgbPixels, rgbPixels) : (rgbTiffTile, rgbTiffTile + rgbPixels)),
                "Resume storage did not use all three saved 16-bit samples and the full cropped output area.");
            var resumed = await Microscope.ResumeSlideScanAsync(partial, completed);
            Require(stopped == (partial, 1, 3) && resumed == (completed, 3, 3), "Could not resume a cropped packed RGB scan.");
            Require(await VerifySavedScanAsync(completed) == (3, 0, null), "Standalone verification failed on packed RGB samples.");
            var reopened = await OpenCameraReviewAsync(completed);
            var (resumedImage, resumedPixel) = await RenderCameraRegionAsync(reopened, 0, 0, 0, new Rectangle(0, 0, 9, 1));
            using (resumedImage)
            {
                Require(resumedImage.Size == new Size(9, 1) && resumedPixel(new Point(2, 0)) == (red + 2, green + 2, blue + 2)
                    && resumedPixel(new Point(8, 0)) == (red + 2, green + 2, blue + 2),
                    "Resume changed the captured RGB samples, channel order or cropped scan height.");
            }
        }
    }

    private static async Task CheckTimeLapsesAsync(string output)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, "time-lapse")).FullName;
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        const double initialExposure = 12.5;
        Require(Microscope.SetCameraExposureMilliseconds(initialExposure) == initialExposure
            && Microscope.GetCameraExposureMilliseconds() == initialExposure
            && ReadResumeExposure() == initialExposure, "Camera exposure did not round-trip.");
        var takeTimeLapse = typeof(Microscope).GetMethod("TakeTimeLapseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        TimeSpan interval = TimeSpan.FromMilliseconds(25);
        foreach (bool zarr in new[] { false, true })
        {
            SetFocusMarker(camera, 0);
            SetCameraStageMarker(0);
            const string prefix = "Time series µ ";
            string existingAcquisition = Path.Combine(directory, prefix + Microscope.ImageCount + (zarr ? ".ome.zarr" : ".ome.tif"));
            string sentinel = zarr ? Path.Combine(Directory.CreateDirectory(existingAcquisition).FullName, "sentinel") : existingAcquisition;
            File.WriteAllText(sentinel, "existing acquisition");
            var beforeLapse = DateTimeOffset.UtcNow;
            DateTimeOffset firstSaved = default;
            double milliseconds = zarr ? 27.125 : 17.625;
            var progress = new InlineProgress<int>(completed =>
            {
                Require(ReadResumeExposure() == null, "The resume exposure read tried to use a camera during capture.");
                if (completed == 1)
                    firstSaved = DateTimeOffset.UtcNow;
                SetFocusMarker(camera, completed);
                SetCameraStageMarker(completed);
            });
            var captureTask = (Task<(string Path, long UncompressedBytes, int CapturedTimePoints)?>)takeTimeLapse.Invoke(null,
                [3, interval, CancellationToken.None, zarr, directory, true, (10d, 5d, 5d), progress,
                    CancellationToken.None, null, null, milliseconds, prefix, null])!;
            var acquisition = await captureTask
                ?? throw new InvalidOperationException("The time-lapse was not saved.");
            Require(acquisition.CapturedTimePoints == 3, "The completed capture returned the wrong time-point count.");
            Require(Path.GetFileName(acquisition.Path).StartsWith(prefix, StringComparison.Ordinal)
                && acquisition.Path != existingAcquisition && File.ReadAllText(sentinel) == "existing acquisition",
                "A time-lapse did not use its requested prefix or overwrote an existing acquisition.");
            File.Delete(sentinel);
            if (zarr)
                Directory.Delete(existingAcquisition);
            Require(ReadResumeExposure() == milliseconds, "The requested time-lapse exposure did not reach the camera.");
            await CheckAcquisitionStartAsync(acquisition.Path, beforeLapse, firstSaved);
            double elapsedAtStart, elapsedAtNext;
            if (zarr)
            {
                await using var reader = await OmeZarrReader.OpenAsync(acquisition.Path);
                var levels = await reader.AsMultiscaleImage().OpenAllResolutionLevelsAsync();
                Require(levels.Count == 2 && levels[0].Shape.SequenceEqual(new long[] { 3, Channels, 2, CameraHeight, CameraWidth }),
                    "Wrong Zarr time-lapse dimensions.");
                for (int t = 0; t < 3; t++)
                for (int z = 0; z < 2; z++)
                {
                    var sample = await levels[0].ReadTileAsync(0, 0, 1, 1, z: z, c: 1, t: t);
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(sample!.Data) == FocusMarker(t * 2 + 1 - z, 1),
                        "Zarr time-lapse plane order changed.");
                }
                using var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(acquisition.Path, "zarr.json")));
                var attrs = metadata.RootElement.GetProperty("attributes");
                var multiscales = attrs.GetProperty("ome").GetProperty("multiscales")[0];
                var scale = multiscales.GetProperty("datasets")[0].GetProperty("coordinateTransformations")[0].GetProperty("scale");
                Require(multiscales.GetProperty("axes")[0].GetProperty("unit").GetString() == "second"
                    && scale[0].GetDouble() == interval.TotalSeconds, "Wrong Zarr time scale.");
                var firstStage = CameraStageMarker(0);
                Require(multiscales.GetProperty("datasets").EnumerateArray().All(dataset =>
                {
                    var translation = dataset.GetProperty("coordinateTransformations")[1].GetProperty("translation");
                    return translation[3].GetDouble() == firstStage.Y && translation[4].GetDouble() == firstStage.X;
                }), "Recording moving-stage positions changed the Zarr pyramid origin.");
                var capture = attrs.GetProperty("bioimager");
                var times = capture.GetProperty("planeElapsedSeconds");
                Require(times[0][1].GetDouble() == 0 && times[0][0].GetDouble() >= 0
                    && times[1][1].GetDouble() >= interval.TotalSeconds
                    && times[2][1].GetDouble() - times[1][1].GetDouble() >= interval.TotalSeconds,
                    "Zarr did not preserve the measured time-point starts in ascending Z order.");
                Require(capture.GetProperty("planeExposureSeconds")[2][1].GetDouble() == milliseconds / 1000,
                    "Zarr did not record the applied exposure in seconds.");
                elapsedAtStart = times[0][0].GetDouble();
                elapsedAtNext = times[1][0].GetDouble();
            }
            else
            {
                using var tiff = OpenTiff(acquisition.Path);
                var pixels = ReadOme(tiff).Descendants(Ome + "Pixels").Single();
                Require(tiff.NumberOfDirectories() == 12 && (int)pixels.Attribute("SizeT")! == 3
                    && (int)pixels.Attribute("SizeZ")! == 2, "Wrong TIFF time-lapse dimensions.");
                var planes = pixels.Elements(Ome + "Plane").ToArray();
                var times = new double[3];
                for (short page = 0; page < planes.Length; page++)
                {
                    int t = page / 4, z = page / 2 % 2, c = page % 2;
                    var plane = planes[page];
                    Require((int)plane.Attribute("TheT")! == t && (int)plane.Attribute("TheZ")! == z
                        && (int)plane.Attribute("TheC")! == c, "Wrong TIFF CZT coordinates.");
                    if (z == 0 && c == 0)
                        times[t] = (double)plane.Attribute("DeltaT")!;
                    Require((string?)plane.Attribute("DeltaTUnit") == "s"
                        && (string?)plane.Attribute("ExposureTimeUnit") == "s"
                        && (double)plane.Attribute("ExposureTime")! == milliseconds / 1000,
                        "TIFF did not record elapsed time and exposure in seconds.");
                    Require(tiff.SetDirectory(page), $"Could not select TIFF time-lapse page {page}.");
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(tiff, 0, 0)) == FocusMarker(t * 2 + z, c),
                        "TIFF time-lapse plane order changed.");
                }
                Require(times[0] == 0 && times[1] >= interval.TotalSeconds && times[2] - times[1] >= interval.TotalSeconds,
                    "TIFF did not preserve the measured time-point starts.");
                elapsedAtStart = (double)planes[3].Attribute("DeltaT")!;
                elapsedAtNext = (double)planes[7].Attribute("DeltaT")!;
                CheckTiffPyramid(acquisition.Path, new Size(CameraWidth, CameraHeight));
                using var reviewed = ReadTiffReview(acquisition.Path, 1, 1, 2, 1024, out string details);
                Require(reviewed.GetPixel(0, 0).R == (FocusMarker(5, 1) >> 8)
                    && details.Contains("Elapsed ") && details.Contains($"Exposure {milliseconds:G6} ms"),
                    "The TIFF review did not select the final time point or display its timing.");
                using var compact = ReadTiffReview(acquisition.Path, 1, 1, 2, 64, out _);
                Require(compact.Width == 64 && compact.Height is >= 54 and <= 55,
                    "The TIFF review did not bound the pyramid preview while retaining its aspect ratio.");
            }

            int finalZ = zarr ? 0 : 1;
            var review = await OpenCameraReviewAsync(acquisition.Path);
            Require(DescribeReviewPlane(review, finalZ, 1, 2).Contains($"Requested exposure {milliseconds:G6} ms"),
                "The time-lapse did not preserve its requested exposure.");
            string metadataPath = Path.Combine(directory, zarr ? "time-lapse-zarr-metadata.csv" : "time-lapse-tiff-metadata.csv");
            var metadataProgress = new List<(long Rows, long Total, bool Publishing)>();
            await ExportCameraMetadataAsync(review, metadataPath, reportProgress: update =>
            {
                Require(!File.Exists(metadataPath), "The metadata CSV became visible before the writer finished.");
                metadataProgress.Add(update);
            });
            var metadataRows = ReadAcquisitionMetadata(metadataPath);
            CheckMetadataProgress(metadataProgress, 3 * 2 * Channels);
            bool metadataMatches = metadataRows.Select((row, i) =>
            {
                int t = i / (2 * Channels), z = i / Channels % 2, c = i % Channels;
                var stage = CameraStageMarker(t * 2 + (zarr ? 1 - z : z));
                return row[0] == Path.GetFileName(acquisition.Path)
                    && int.Parse(row[1], CultureInfo.InvariantCulture) == t + 1
                    && int.Parse(row[2], CultureInfo.InvariantCulture) == z + 1
                    && int.Parse(row[3], CultureInfo.InvariantCulture) == c + 1
                    && row[4] == $"Caméra {c + 1}" && row[5] == "" && row[6] == "" && row[8] == ""
                    && double.Parse(row[10], CultureInfo.InvariantCulture) == milliseconds
                    && double.Parse(row[11], CultureInfo.InvariantCulture) == (zarr ? 5 + z * 5 : 10 - z * 5)
                    && double.Parse(row[12], CultureInfo.InvariantCulture) == stage.X
                    && double.Parse(row[13], CultureInfo.InvariantCulture) == stage.Y
                    && double.Parse(row[14], CultureInfo.InvariantCulture) == milliseconds
                    && double.Parse(row[15], CultureInfo.InvariantCulture) == interval.TotalSeconds;
            }).All(matches => matches);
            var acquisitionStart = ReadStoredAcquisitionStart(acquisition.Path);
            Require(metadataRows.Count == 3 * 2 * Channels && metadataMatches
                && metadataRows.All(row => DateTimeOffset.Parse(row[7], CultureInfo.InvariantCulture) == acquisitionStart)
                && double.Parse(metadataRows[finalZ * Channels][9], CultureInfo.InvariantCulture) == elapsedAtStart
                && double.Parse(metadataRows[(2 + finalZ) * Channels][9], CultureInfo.InvariantCulture) == elapsedAtNext,
                "The time-lapse metadata CSV did not retain the stored plane order, timing, stage position or exposure.");
            var lastStage = CameraStageMarker(5);
            Require(DescribeReviewPlane(review, finalZ, 1, 2).Contains($"Stage X {lastStage.X:G6}, Y {lastStage.Y:G6} µm"),
                "The camera review did not show the selected plane's measured stage position.");
            const decimal samplesPerPlaneSet = 2 * Channels * 3 * 2;
            const decimal tiffStorage = (512 * 512 + 256 * 256) * samplesPerPlaneSet;
            decimal zarrStorage = (512 * 512 + (zarr ? 151 * 129 : 150 * 128)) * samplesPerPlaneSet;
            Require(await EstimateImageExportStorageAsync(review) == ((tiffStorage, tiffStorage), (zarrStorage, zarrStorage)),
                "The time-lapse export estimate omitted slices, time points, channels or reduced levels.");
            await CheckSavedSeriesCopyAsync(acquisition.Path, Path.Combine(directory,
                zarr ? "copied-zarr-time-lapse.ome.tif" : "copied-tiff-time-lapse.ome.zarr"));
            await CheckTimeRangeCopyAsync(review, acquisition.Path, Path.Combine(directory,
                zarr ? "selected-zarr-time-lapse.ome.tif" : "selected-tiff-time-lapse.ome.zarr"));
            if (zarr)
                await CheckTimeRangeCopyAsync(review, acquisition.Path,
                    Path.Combine(directory, "selected-native-zarr-time-lapse.ome.zarr"));

            var csv = await File.ReadAllBytesAsync(metadataPath);
            try
            {
                await ExportCameraMetadataAsync(review, metadataPath);
                throw new Exception("A metadata export overwrote an existing CSV.");
            }
            catch (IOException ex) when (ex.Message.Contains("already exists", StringComparison.Ordinal))
            {
                var existing = await File.ReadAllBytesAsync(metadataPath);
                Require(csv.SequenceEqual(existing), "The existing CSV changed during export.");
            }
            using (var discard = new CancellationTokenSource())
            {
                discard.Cancel();
                string canceledMetadata = Path.Combine(directory, $"canceled-metadata-{zarr}.csv");
                try
                {
                    await ExportCameraMetadataAsync(review, canceledMetadata, discard.Token);
                    throw new Exception("A canceled metadata export wrote a CSV.");
                }
                catch (OperationCanceledException) when (discard.IsCancellationRequested)
                {
                    Require(!File.Exists(canceledMetadata) && !Directory.EnumerateFiles(directory, ".bioimager-metadata-*").Any(),
                        "A canceled metadata export left an output or staging file.");
                }
            }
            foreach (bool cancelAtPublication in new[] { false, true })
            {
                using var discard = new CancellationTokenSource();
                string destination = Path.Combine(directory, $"canceled-metadata-{zarr}-{cancelAtPublication}.csv");
                var canceledUpdates = new List<(long Rows, long Total, bool Publishing)>();
                try
                {
                    await ExportCameraMetadataAsync(review, destination, discard.Token, update =>
                    {
                        canceledUpdates.Add(update);
                        if (cancelAtPublication ? update.Publishing : update.Rows == 1)
                            discard.Cancel();
                    });
                    throw new Exception("A metadata export published a CSV after cancellation.");
                }
                catch (OperationCanceledException) when (discard.IsCancellationRequested)
                {
                    Require(!File.Exists(destination) && !Directory.EnumerateFiles(directory, ".bioimager-metadata-*").Any(),
                        "Canceling metadata export after writing began left a CSV or staging file.");
                    if (cancelAtPublication)
                        CheckMetadataProgress(canceledUpdates, metadataRows.Count);
                    else
                        Require(canceledUpdates.SequenceEqual(new (long, long, bool)[]
                            { (0, metadataRows.Count, false), (1, metadataRows.Count, false) }),
                            "Canceling metadata export after the first row reported any later rows.");
                }
            }
            using var frame = await RenderCameraReviewAsync(review, finalZ, 1, 2, 1024);
            Require(frame.GetPixel(0, 0).R == (FocusMarker(5, 1) >> 8)
                && DescribeReviewPlane(review, finalZ, 1, 2).Contains($"Exposure {milliseconds:G6} ms"),
                "Camera review did not show the selected final time point and its exposure.");
            double measured = PlaybackDelay(review, finalZ, 1, 0, 1, fallbackSeconds: 1);
            Require(measured == elapsedAtNext - elapsedAtStart
                && PlaybackDelay(review, finalZ, 1, 0, 10, fallbackSeconds: 1) == measured / 10,
                "Camera playback did not use the measured interval for the selected Z slice.");
            if (zarr)
                await CheckNominalZarrTimingAsync(acquisition.Path, interval);
            else
            {
                await CheckNominalTiffTimingAsync(acquisition.Path, directory, interval);
                await CheckMappedTiffReviewAsync(acquisition.Path, directory);
            }

            using var preview = (zarr
                ? await BioImage.OpenURL(acquisition.Path, new ZCT(1, 0, 0), 0, 0, 256, 256)
                : await BioImage.OpenFile(acquisition.Path, 0, false, false, false, 0, 0, 256, 256))
                ?? throw new InvalidOperationException("The app's image reader did not reopen the time-lapse.");
            Require(preview.SizeT == 3 && preview.SizeZ == 2 && preview.SizeC == Channels,
                "The app's image reader did not reopen the full time-lapse.");
            using var tile = await preview.GetTile(preview.GetFrameIndex(finalZ, 1, 2), 0, 0, 0, 2, 2,
                new ZCT(finalZ, 1, 2), returnRaw: true);
            ushort expected = FocusMarker(5, 1);
            bool matches = tile?.PixelFormat switch
            {
                PixelFormat.Format16bppGrayScale => BinaryPrimitives.ReadUInt16LittleEndian(tile.Bytes) == expected,
                PixelFormat.Format32bppArgb when !zarr => Math.Abs(tile.Bytes[0] - expected * 255.0 / ushort.MaxValue) < 1,
                _ => false
            };
            Require(matches, "The app's image reader returned the wrong sample for the final time point.");
            await CheckTimeLapseChecksumsAsync(acquisition.Path, directory, zarr);
            if (zarr)
                await CheckSeriesLabelExportsAsync(acquisition.Path, directory);
        }

        using var cancellation = new CancellationTokenSource();
        string canceled = Directory.CreateDirectory(Path.Combine(output, "canceled-time-lapse")).FullName;
        try
        {
            await Microscope.TakeTimeLapseAsync(2, TimeSpan.FromMinutes(1), outputDirectory: canceled,
                progress: new InlineProgress<int>(_ =>
                {
                    try
                    {
                        Microscope.SetCameraExposureMilliseconds(20);
                        throw new Exception("Camera exposure changed during a time-lapse.");
                    }
                    catch (InvalidOperationException)
                    {
                        cancellation.CancelAfter(TimeSpan.FromMilliseconds(50));
                    }
                }),
                cancellationToken: cancellation.Token);
            throw new Exception("A waiting time-lapse ignored cancellation.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Require(!Directory.EnumerateFileSystemEntries(canceled).Any(), "Canceled time-lapse retained output.");
        }
        Require(Microscope.SetCameraExposureMilliseconds(initialExposure) == initialExposure,
            "A canceled time-lapse left the camera locked.");
        Console.WriteLine("TIFF and Zarr time-lapses retained Z/C/T order, elapsed time, and camera exposure.");
    }

    private static async Task CheckStoppedTimeLapsesAsync(string output)
    {
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        var takeTimeLapse = typeof(Microscope).GetMethod("TakeTimeLapseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;

        foreach (bool zarr in new[] { false, true })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, zarr ? "stopped-zarr" : "stopped-tiff")).FullName;
            using var finish = new CancellationTokenSource();
            SetFocusMarker(camera, 0);
            int captured = 0;
            var slices = new InlineProgress<int>(completed =>
            {
                captured = completed;
                SetFocusMarker(camera, completed);
                if (completed == 4)
                    finish.Cancel();
            });
            var stopTask = (Task<(string Path, long UncompressedBytes, int CapturedTimePoints)?>)takeTimeLapse.Invoke(null,
                [12, TimeSpan.FromMilliseconds(30), finish.Token, zarr, directory, true, (10d, 5d, 2.5d), slices,
                    CancellationToken.None, null, null, null, null, null])!;
            var saved = await stopTask ?? throw new InvalidOperationException("The stopped Z-stack time-lapse was not saved.");
            Require(captured == 6 && saved.CapturedTimePoints == 2,
                "Stopping did not finish and report the current time point or captured an extra time point.");
            Require(saved.UncompressedBytes == CameraWidth * CameraHeight * 2L * Channels * captured,
                "The stopped time-lapse returned the planned size instead of the captured size.");
            await CheckStoppedOutputAsync(saved.Path, zarr, PlaneCount, 2, pyramidal: true);
            await CheckSavedSeriesCopyAsync(saved.Path, Path.Combine(directory, zarr ? "copied-stopped.ome.tif" : "copied-stopped.ome.zarr"));
            var review = await OpenCameraReviewAsync(saved.Path);
            using (var frame = await RenderCameraReviewAsync(review, zarr ? 0 : PlaneCount - 1, 1, 1, 1024))
                Require(frame.GetPixel(0, 0).R == (FocusMarker(5, 1) >> 8), "The current Z-stack lost its final frame when stopped.");

            using var stopDuringWait = new CancellationTokenSource();
            var countdown = new List<TimeSpan>();
            var wait = new InlineProgress<(int Timepoint, TimeSpan Remaining)>(status =>
            {
                Require(status.Timepoint == 2 && status.Remaining > TimeSpan.Zero,
                    "The countdown showed the wrong time point or continued after the stop request.");
                countdown.Add(status.Remaining);
                if (countdown.Count == 2)
                    stopDuringWait.Cancel();
            });
            var progress = new InlineProgress<int>(completed =>
                Require(completed == 1, "The camera started another exposure after the stop request."));
            var waitTask = (Task<(string Path, long UncompressedBytes, int CapturedTimePoints)?>)takeTimeLapse.Invoke(null,
                [int.MaxValue, TimeSpan.FromMinutes(1), stopDuringWait.Token, zarr, directory, false,
                    null, progress, CancellationToken.None, null, wait, null, null, null])!;
            var waiting = await waitTask.WaitAsync(TimeSpan.FromSeconds(10))
                ?? throw new InvalidOperationException("The waiting time-lapse was not saved.");
            Require(countdown.Count == 2 && countdown[1] < countdown[0] && countdown[0] <= TimeSpan.FromMinutes(1),
                "The next time point countdown did not follow the remaining acquisition interval.");
            Require(waiting.CapturedTimePoints == 1 && waiting.UncompressedBytes == CameraWidth * CameraHeight * 2L * Channels,
                "Stopping while waiting did not report the count and size of the single captured time point.");
            await CheckStoppedOutputAsync(waiting.Path, zarr, 1, 1, pyramidal: false);
            await CheckSavedSeriesCopyAsync(waiting.Path, Path.Combine(directory,
                zarr ? "copied-one-timepoint.ome.tif" : "copied-one-timepoint.ome.zarr"));
            var stoppedReview = await OpenCameraReviewAsync(waiting.Path);
            Require(DescribeReviewPlane(stoppedReview, 0, 0, 0).Contains("Requested interval 60 s", StringComparison.Ordinal),
                "Stopping after one time point discarded the requested interval.");
            string stoppedCsv = Path.Combine(directory, zarr ? "stopped-zarr-metadata.csv" : "stopped-tiff-metadata.csv");
            await ExportCameraMetadataAsync(stoppedReview, stoppedCsv);
            var stoppedRows = ReadAcquisitionMetadata(stoppedCsv);
            Require(stoppedRows.Count == Channels && stoppedRows.All(row => row[1] == "1" && row[15] == "60"),
                "The stopped time-lapse CSV discarded the requested interval or added uncaptured time points.");
            if (!zarr)
            {
                using var stoppedTiff = OpenTiff(waiting.Path);
                Require(ReadOme(stoppedTiff).Descendants(Ome + "Pixels").Single().Attribute("TimeIncrement") == null,
                    "A single time point was assigned a global playback interval.");
            }

            using var cancelDuringWait = new CancellationTokenSource();
            string canceledWait = Directory.CreateDirectory(Path.Combine(directory, "canceled-wait")).FullName;
            var cancelWait = new InlineProgress<(int Timepoint, TimeSpan Remaining)>(status =>
            {
                Require(status.Timepoint == 2 && status.Remaining > TimeSpan.Zero, "Cancellation started outside the wait.");
                cancelDuringWait.Cancel();
            });
            try
            {
                await ((Task)takeTimeLapse.Invoke(null,
                    [2, TimeSpan.FromMinutes(1), CancellationToken.None, zarr, canceledWait, false,
                        null, progress, cancelDuringWait.Token, null, cancelWait, null, null, null])!).WaitAsync(TimeSpan.FromSeconds(10));
                throw new Exception("Discarding during the countdown returned a saved time-lapse.");
            }
            catch (OperationCanceledException) when (cancelDuringWait.IsCancellationRequested)
            {
                Require(!Directory.EnumerateFileSystemEntries(canceledWait).Any(), "Discarding during the countdown left output.");
            }

            string canceled = Directory.CreateDirectory(Path.Combine(directory, "canceled")).FullName;
            var empty = await Microscope.TakeTimeLapseAsync(2, TimeSpan.FromMinutes(1), stopDuringWait.Token, zarr, canceled);
            Require(empty == null && !Directory.EnumerateFileSystemEntries(canceled).Any(), "Stopping before capture produced an empty file.");
            using var stopAndCancel = new CancellationTokenSource();
            using var discard = new CancellationTokenSource();
            try
            {
                await Microscope.TakeTimeLapseAsync(2, TimeSpan.FromMinutes(1), stopAndCancel.Token, zarr, canceled,
                    progress: new InlineProgress<int>(_ =>
                    {
                        stopAndCancel.Cancel();
                        discard.Cancel();
                    }), cancellationToken: discard.Token);
                throw new Exception("Stop and save overrode a concurrent discard request.");
            }
            catch (OperationCanceledException) when (discard.IsCancellationRequested)
            {
                Require(!Directory.EnumerateFileSystemEntries(canceled).Any(), "Discarding a stopped acquisition left output.");
            }
            Require(!Directory.EnumerateDirectories(directory, ".bioimager-*").Any(), "A stopped time-lapse retained staging data.");
        }
        Console.WriteLine("TIFF and Zarr time-lapses reported the next time point, and stop and discard interrupted the countdown.");
    }

    private static async Task CheckSeriesFinalizationAsync(string output)
    {
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
        var takeStack = typeof(Microscope).GetMethod("TakeImageStackAsync", Internal)!;
        var takeTimeLapse = typeof(Microscope).GetMethod("TakeTimeLapseAsync", Internal)!;
        foreach (bool zarr in new[] { false, true })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, $"series-finalization-{zarr}")).FullName;
            string format = zarr ? "OME-Zarr" : "OME-TIFF";
            long pixelsPerSlice = (zarr ? 151L * 129 : 150L * 128) * Channels;
            void VerifyProgress(
                List<(string Message, long Completed, long? Total)> updates, long expectedPixels)
            {
                var checksums = updates.Where(update => update.Message.StartsWith("Recording pyramid checksums", StringComparison.Ordinal)).ToArray();
                Require(updates.First().Message.StartsWith($"Preparing {format}") &&
                    updates.Last().Message.StartsWith($"Publishing {format}") &&
                    checksums.Length >= 2 && checksums.All(update => update.Total == expectedPixels) &&
                    checksums[0].Completed == 0 && checksums[^1].Completed == expectedPixels &&
                    checksums.Select(update => update.Completed).SequenceEqual(checksums.Select(update => update.Completed).Order()),
                    "The finalization phases did not reflect the saved pyramid's captured extent.");
            }

            var updates = new List<(string Message, long Completed, long? Total)>();
            using var finish = new CancellationTokenSource();
            var progress = new InlineProgress<(string Message, long Completed, long? Total)>(updates.Add);
            var stop = new InlineProgress<int>(captured =>
            {
                if (captured == 2)
                    finish.Cancel();
            });
            var stackTask = (Task<(string Path, long UncompressedBytes, int CapturedSlices)?>)takeStack.Invoke(null,
                [10d, 0d, 2.5d, finish.Token, zarr, directory, true, stop, CancellationToken.None, progress, null, null, null])!;
            var stack = await stackTask ?? throw new Exception("The stopped Z-stack did not finish saving.");
            VerifyProgress(updates, pixelsPerSlice * 2);

            updates.Clear();
            var countdown = new List<TimeSpan>();
            var waiting = new InlineProgress<(int Timepoint, TimeSpan Remaining)>(status =>
            {
                Require(status.Timepoint == 2, "The countdown reported a time point outside the scheduled wait.");
                countdown.Add(status.Remaining);
            });
            var capture = new InlineProgress<int>(completed =>
            {
                if (completed == 2)
                    Require(countdown.Count >= 2 && countdown[0] > TimeSpan.Zero && countdown[^1] == TimeSpan.Zero,
                        "The countdown did not reach the scheduled capture.");
            });
            var lapseTask = (Task<(string Path, long UncompressedBytes, int CapturedTimePoints)?>)takeTimeLapse.Invoke(null,
                [2, TimeSpan.FromSeconds(3), CancellationToken.None, zarr, directory, true, null,
                    capture, CancellationToken.None, progress, waiting, null, null, null])!;
            var lapse = await lapseTask ?? throw new Exception("The time-lapse did not finish saving.");
            VerifyProgress(updates, pixelsPerSlice * 2);

            using var discard = new CancellationTokenSource();
            var cancelChecksums = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
            {
                if (update.Total.HasValue && update.Completed > 0)
                    discard.Cancel();
            });
            try
            {
                await (Task)takeStack.Invoke(null,
                    [5d, 5d, 2.5d, CancellationToken.None, zarr, directory, true, null, discard.Token, cancelChecksums, null, null, null])!;
                throw new Exception("A cancellation during checksum recording still published a stack.");
            }
            catch (OperationCanceledException) when (discard.IsCancellationRequested)
            {
                Require(Directory.EnumerateFileSystemEntries(directory).ToHashSet().SetEquals([stack.Path, lapse.Path]),
                    "Canceling finalization left a partial output or removed an earlier capture.");
            }
        }
        Console.WriteLine("TIFF and Zarr reported finalization work for captured Z-stacks and time-lapses and honored cancellation.");
    }

    private static async Task CheckStoppedOutputAsync(string path, bool zarr, int depth, int timepoints, bool pyramidal)
    {
        var verified = await VerifySavedSeriesAsync(path);
        Require(verified == (depth * timepoints * Channels, 0, null),
            $"The saved checksum table did not match the completed time points in {path}: {verified}");
        Require(await VerifySavedPyramidAsync(path) == (pyramidal ? depth * timepoints * Channels : 0, 0, null),
            "The saved pyramid checksum table did not match the completed time points.");
        if (zarr)
        {
            Require(!File.Exists(Path.Combine(path, "camera-timepoints.jsonl")), "The published Zarr kept its staging journal.");
            await using var reader = await OmeZarrReader.OpenAsync(path);
            var levels = await reader.AsMultiscaleImage().OpenAllResolutionLevelsAsync();
            Require(levels.Count == (pyramidal ? 2 : 1)
                && levels.All(level => level.Shape[0] == timepoints && level.Shape[2] == depth),
                "A Zarr resolution level retained the planned time axis.");
            for (int level = 0; level < levels.Count; level++)
            {
                var times = Directory.EnumerateDirectories(Path.Combine(path, level.ToString(), "c"))
                    .Select(directory => Path.GetFileName(directory));
                Require(times.Order().SequenceEqual(Enumerable.Range(0, timepoints).Select(t => t.ToString())),
                    "A stopped Zarr contains unexpected time-point chunks.");
            }
            using var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "zarr.json")));
            var timings = metadata.RootElement.GetProperty("attributes").GetProperty("bioimager");
            foreach (string field in new[] { "planeElapsedSeconds", "planeExposureSeconds", "planeFocusMicrometers" })
                Require(timings.GetProperty(field).GetArrayLength() == timepoints, "Stopped Zarr metadata contains planned time points.");
        }
        else
        {
            using var tiff = OpenTiff(path);
            var pixels = ReadOme(tiff).Descendants(Ome + "Pixels").Single();
            int pages = timepoints * depth * Channels;
            Require(tiff.NumberOfDirectories() == pages && (int)pixels.Attribute("SizeT")! == timepoints
                && (int)pixels.Attribute("SizeZ")! == depth && pixels.Elements(Ome + "Plane").Count() == pages
                && (int)pixels.Element(Ome + "TiffData")!.Attribute("PlaneCount")! == pages,
                "TIFF metadata or page count retained uncaptured time points.");
            if (pyramidal)
                CheckTiffPyramid(path, new Size(CameraWidth, CameraHeight));
        }
    }

    private static async Task CheckInterruptedTimeLapsesAsync(string output)
    {
        using var camera = CreateMonoCamera();
        foreach (bool zarr in new[] { false, true })
        {
            foreach (bool pyramidal in new[] { false, true })
            {
                string directory = Directory.CreateDirectory(Path.Combine(output, $"interrupted-{zarr}-{pyramidal}")).FullName;
                MicroscopeSetup.simImage = camera;
                SetFocusMarker(camera, 0);
                int captured = 0;
                try
                {
                    await Microscope.TakeTimeLapseAsync(pyramidal ? 10_000 : 5, TimeSpan.FromMilliseconds(10),
                        zarr, directory, pyramidal, zStack: (10, 5, 2.5), progress: new InlineProgress<int>(completed =>
                        {
                            captured = completed;
                            SetFocusMarker(camera, completed);
                            if (completed == 7)
                                MicroscopeSetup.simImage = null!;
                        }));
                    throw new Exception("A camera read failure ended without reporting the interrupted time-lapse.");
                }
                catch (CameraTimeLapseInterruptedException ex)
                {
                    Require(captured == 7 && ex.CompletedTimePoints == 2 && ex.FailedTimePoint == 3 && ex.FailedZSlice == 2
                        && ex.InnerException is InvalidOperationException
                        && ex.RequestedFocusMicrometers == null
                        && ex.UncompressedBytes == CameraWidth * CameraHeight * 2L * Channels * 6,
                        "The interruption did not distinguish completed time points from the incomplete stack.");
                    await CheckHandledPendingStackAsync(ex, directory, zarr, pyramidal);
                    await CheckStoppedOutputAsync(ex.FilePath, zarr, PlaneCount, 2, pyramidal);
                    var review = await OpenCameraReviewAsync(ex.FilePath);
                    using var frame = await RenderCameraReviewAsync(review, zarr ? 0 : PlaneCount - 1, 1, 1, 1024);
                    Require(frame.GetPixel(0, 0).R == (FocusMarker(5, 1) >> 8),
                        "The recovered time-lapse did not retain the last plane of the last complete time point.");
                }
            }

            string empty = Directory.CreateDirectory(Path.Combine(output, $"interrupted-first-timepoint-{zarr}")).FullName;
            MicroscopeSetup.simImage = camera;
            SetFocusMarker(camera, 0);
            try
            {
                await Microscope.TakeTimeLapseAsync(5, TimeSpan.FromMilliseconds(10), zarr, empty,
                    zStack: (10, 5, 2.5), progress: new InlineProgress<int>(_ => MicroscopeSetup.simImage = null!));
                throw new Exception("An interruption in the first time point ended without reporting the camera error.");
            }
            catch (CameraTimeLapseInterruptedException ex)
            {
                Require(ex.CompletedTimePoints == 0 && ex.InnerException is InvalidOperationException error &&
                    error.Message.Contains("Select a simulated camera image"), "The first time point lost the original camera error.");
                await CheckHandledPendingStackAsync(ex, empty, zarr, pyramidal: false);
            }

            string singlePlane = Directory.CreateDirectory(Path.Combine(output, $"interrupted-single-plane-{zarr}")).FullName;
            MicroscopeSetup.simImage = camera;
            try
            {
                await Microscope.TakeTimeLapseAsync(5, TimeSpan.FromMilliseconds(10), zarr, singlePlane,
                    progress: new InlineProgress<int>(_ => MicroscopeSetup.simImage = null!));
                throw new Exception("A failed second exposure was not reported.");
            }
            catch (CameraTimeLapseInterruptedException ex)
            {
                Require(ex.CompletedTimePoints == 1 && ex.FailedTimePoint == 2 && ex.FailedZSlice == 1 &&
                    ex.PendingSlices == 0 && ex.PendingStackStagingPath == null &&
                    Directory.EnumerateFileSystemEntries(singlePlane).SequenceEqual([ex.FilePath]),
                    "Single-plane recovery reported the wrong time point.");
                await CheckStoppedOutputAsync(ex.FilePath, zarr, 1, 1, pyramidal: false);
            }
        }
        MicroscopeSetup.simImage = camera;
        Console.WriteLine("PASS Camera read failures published complete time points and kept partial Z-stacks recoverable in flat and pyramidal TIFF and Zarr.");
    }

    private static async Task CheckUnexpectedTimeLapseFramesAsync(string output)
    {
        using var camera = CreateMonoCamera();
        using var unevenChannels = CreateMonoCamera();
        ReplacePlane(unevenChannels, 1, CameraWidth - 1, PixelFormat.Format16bppGrayScale, 2);
        using var differentSize = CreateMonoCamera();
        using var differentFormat = CreateMonoCamera();
        for (int c = 0; c < Channels; c++)
        {
            ReplacePlane(differentSize, c, CameraWidth - 1, PixelFormat.Format16bppGrayScale, 2);
            ReplacePlane(differentFormat, c, CameraWidth, PixelFormat.Format8bppIndexed, 1);
        }
        using var fewerChannels = CreateMonoCamera();
        fewerChannels.UpdateCoords(1, 1, 1, BioImage.Order.CZT);

        var changes = new[]
        {
            (Name: "channel-size", Frame: unevenChannels, Error: "channel 2"),
            (Name: "frame-size", Frame: differentSize, Error: "frame size"),
            (Name: "pixel-format", Frame: differentFormat, Error: "pixel format"),
            (Name: "channel-count", Frame: fewerChannels, Error: "channel count")
        };
        var previousCamera = MicroscopeSetup.simImage;
        try
        {
            foreach (bool zarr in new[] { false, true })
            foreach (bool pyramidal in new[] { false, true })
            foreach (var change in changes)
            {
                string directory = Directory.CreateDirectory(Path.Combine(output,
                    $"time-lapse-frame-{change.Name}-{zarr}-{pyramidal}")).FullName;
                MicroscopeSetup.simImage = camera;
                SetFocusMarker(camera, 0);
                int captured = 0;
                try
                {
                    await Microscope.TakeTimeLapseAsync(5, TimeSpan.FromMilliseconds(10), zarr, directory,
                        pyramidal, zStack: (10, 5, 2.5), progress: new InlineProgress<int>(completed =>
                        {
                            captured = completed;
                            SetFocusMarker(camera, completed);
                            if (completed == 7)
                                MicroscopeSetup.simImage = change.Frame;
                        }));
                    throw new Exception($"The {change.Name} interruption did not report the saved time-lapse.");
                }
                catch (CameraTimeLapseInterruptedException ex)
                {
                    Require(captured == 7 && ex.CompletedTimePoints == 2 && ex.FailedTimePoint == 3 && ex.FailedZSlice == 2
                        && ex.InnerException is InvalidDataException && ex.Message.Contains(change.Error)
                        && ex.UncompressedBytes == CameraWidth * CameraHeight * 2L * Channels * 6,
                        $"The {change.Name} interruption reported the wrong frame or time point.");
                    await CheckHandledPendingStackAsync(ex, directory, zarr, pyramidal);
                    await CheckStoppedOutputAsync(ex.FilePath, zarr, PlaneCount, 2, pyramidal);
                    var review = await OpenCameraReviewAsync(ex.FilePath);
                    using var frame = await RenderCameraReviewAsync(review, zarr ? 0 : PlaneCount - 1, 1, 1, 1024);
                    Require(frame.GetPixel(0, 0).R == (FocusMarker(5, 1) >> 8),
                        $"The last complete Z-stack changed during the {change.Name} interruption.");
                }
            }

            foreach (bool zarr in new[] { false, true })
            {
                string directory = Directory.CreateDirectory(Path.Combine(output, $"first-stack-frame-change-{zarr}")).FullName;
                MicroscopeSetup.simImage = camera;
                SetFocusMarker(camera, 0);
                try
                {
                    await Microscope.TakeTimeLapseAsync(5, TimeSpan.FromMilliseconds(10), zarr, directory,
                        pyramidal: true, zStack: (10, 5, 2.5),
                        progress: new InlineProgress<int>(_ => MicroscopeSetup.simImage = unevenChannels));
                    throw new Exception("A frame change during the first Z-stack did not report the error.");
                }
                catch (CameraTimeLapseInterruptedException ex)
                {
                    Require(ex.CompletedTimePoints == 0 && ex.InnerException is InvalidDataException error &&
                        error.Message.Contains("channel 2"), "The first Z-stack lost the invalid-frame error.");
                    await CheckHandledPendingStackAsync(ex, directory, zarr, pyramidal: true);
                }
            }
        }
        finally
        {
            MicroscopeSetup.simImage = previousCamera;
        }
        Console.WriteLine("Unexpected camera dimensions, pixel formats and channel counts preserved complete TIFF and Zarr time points.");
    }

    private static void ReplacePlane(BioImage image, int c, int width, PixelFormat format, int bytesPerPixel)
    {
        image.Buffers[c].Dispose();
        image.Buffers[c] = new Bitmap(width, CameraHeight, format, new byte[width * CameraHeight * bytesPerPixel],
            new ZCT(0, c, 0), "changed camera frame");
    }

    private static async Task CheckInterruptedFocusTimeLapsesAsync(string output)
    {
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        bool hadFocusRecording = Automation.Properties.Remove("SetFocus", out var originalFocusRecording);
        try
        {
            foreach (bool zarr in new[] { false, true })
            {
                foreach (int interruptAfter in new[] { 1, 7 })
                {
                    string directory = Directory.CreateDirectory(Path.Combine(output, $"focus-failure-{zarr}-{interruptAfter}")).FullName;
                    SetFocusMarker(camera, 0);
                    int captured = 0;
                    try
                    {
                        await Microscope.TakeTimeLapseAsync(5, TimeSpan.FromMilliseconds(10), zarr, directory,
                            pyramidal: true, zStack: (10, 5, 2.5), progress: new InlineProgress<int>(completed =>
                            {
                                captured = completed;
                                SetFocusMarker(camera, completed);
                                if (completed == interruptAfter)
                                {
                                    // An empty focus recording fails before any external window or device can be accessed.
                                    Automation.Properties["SetFocus"] = new Automation.Recording();
                                }
                            }));
                        throw new Exception("A focus failure ended without reporting the interrupted time-lapse.");
                    }
                    catch (CameraTimeLapseInterruptedException ex)
                    {
                        int completed = interruptAfter / PlaneCount;
                        Require(captured == interruptAfter && ex.CompletedTimePoints == completed &&
                            ex.FailedTimePoint == completed + 1 && ex.FailedZSlice == 2 && ex.RequestedFocusMicrometers == 7.5 &&
                            ex.InnerException is InvalidOperationException error && error.StackTrace?.Contains("BioImager.Automation.Recording.Set") == true &&
                            ex.Message.Contains("focus move") &&
                            ex.UncompressedBytes == CameraWidth * CameraHeight * 2L * Channels * completed * PlaneCount,
                            "The recovered focus failure did not report the Z target and the completed time points.");
                        await CheckHandledPendingStackAsync(ex, directory, zarr, pyramidal: true);
                        if (ex.SavedTimeLapsePath is string saved)
                        {
                            await CheckStoppedOutputAsync(saved, zarr, PlaneCount, completed, pyramidal: true);
                            var review = await OpenCameraReviewAsync(saved);
                            using var frame = await RenderCameraReviewAsync(review, zarr ? 0 : PlaneCount - 1, 1, 1, 1024);
                            Require(frame.GetPixel(0, 0).R == (FocusMarker(5, 1) >> 8),
                                "The last complete Z-stack changed during focus failure recovery.");
                        }
                    }
                    finally
                    {
                        Automation.Properties.Remove("SetFocus");
                    }
                }
            }
        }
        finally
        {
            if (hadFocusRecording)
                Automation.Properties["SetFocus"] = originalFocusRecording!;
        }
        Console.WriteLine("PASS Failed focus moves kept pending TIFF and Zarr slices and reported the requested position in microns.");
    }

    private static void VerifyMosaicStaging(string directory, bool zarr)
    {
        string scratch = Directory.EnumerateDirectories(directory, ".bioimager-*").Single();
        string stagedCapture = scratch;
        if (!zarr)
        {
            Require(File.Exists(Path.Combine(scratch, "mosaic.tif")), "The TIFF destination was not ready before changing exposure.");
            stagedCapture = Path.Combine(scratch, "capture.ome.zarr");
        }
        Require(File.Exists(Path.Combine(scratch, "camera-mosaic.lock")), "The interrupted-scan lock was not ready before exposure.");
        Require(File.Exists(Path.Combine(stagedCapture, "bioimager", "mosaic-fields.jsonl")),
            "The field log was not ready before changing exposure.");
    }

    private static async Task CheckRegionScansAsync(string output)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, "region")).FullName;
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        const double tiffExposure = 17.25;
        const double zarrExposure = 27.625;
        var exposureReadbacks = new List<(double Requested, double Applied)>();
        Microscope.SetCameraExposureMilliseconds(12.5);
        var takeSlide = typeof(Microscope).GetMethod("TakeSlideAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var region = new RectangleD(12.5, 23.5, 175.25, 121.1);
        var raster = new Size(351, 303);
        ushort corner = MonoSample((raster.Width - 1) % CameraWidth, (raster.Height - 1) % CameraHeight, 0);
        string tiffPath = Path.Combine(directory, "region.ome.tif");
        var visits = new List<PointD>();
        await CaptureWithExposureAsync(tiffPath, tiffExposure, new InlineProgress<int>(_ =>
        {
            Require(exposureReadbacks.SequenceEqual([(tiffExposure, tiffExposure)]), "The scan reported its exposure after capturing a field.");
            visits.Add(Microscope.Stage.GetPosition(false));
        }));
        Require(Microscope.GetCameraExposureMilliseconds() == tiffExposure, "The TIFF scan did not apply its requested exposure.");
        PointD[] expectedVisits = [new(12.5, 23.5), new(163, 23.5), new(163, 126.3), new(12.5, 126.3)];
        Require(visits.Count == expectedVisits.Length
            && visits.Zip(expectedVisits).All(pair => Math.Abs(pair.First.X - pair.Second.X) < 1e-8
                && Math.Abs(pair.First.Y - pair.Second.Y) < 1e-8), "Slide stage movement was not serpentine.");
        using (var tiff = OpenTiff(tiffPath))
        {
            Require(tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt() == raster.Width
                && tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt() == raster.Height, "TIFF retained uncovered field margins.");
            var ome = ReadOme(tiff);
            var label = ome.Descendants(Ome + "StageLabel").Single();
            Require((double)label.Attribute("X")! == region.X && (double)label.Attribute("Y")! == region.Y
                && (double)label.Attribute("Z")! == 45, "TIFF stage origin or focus changed.");
            XNamespace mosaic = "urn:bioimager:mosaic-fields:1";
            var annotation = ome.Descendants(Ome + "XMLAnnotation").Single(node => (string?)node.Attribute("Namespace") == mosaic.NamespaceName);
            Require(ome.Descendants(Ome + "Image").Single().Elements(Ome + "AnnotationRef").Any(reference =>
                (string?)reference.Attribute("ID") == (string?)annotation.Attribute("ID")),
                "The TIFF field annotation is missing its image reference.");
            var fields = annotation.Descendants(mosaic + "Field").ToArray();
            Require(fields.Length == expectedVisits.Length, "TIFF did not retain all mosaic fields.");
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                CheckField(i, fieldName => (int)field.Attribute(fieldName)!, fieldName => (double)field.Attribute(fieldName)!);
                var exposures = field.Elements(mosaic + "Exposure").ToArray();
                Require(exposures.Select(exposure => (int)exposure.Attribute("channel")!).SequenceEqual(Enumerable.Range(0, Channels))
                    && exposures.All(exposure => (double)exposure.Attribute("seconds")! == tiffExposure / 1000)
                    && (double?)field.Attribute("requestedExposureMilliseconds") == tiffExposure,
                    "The TIFF field lost its measured or requested exposure.");
            }
            byte[] tile = ReadTiffSegment(tiff, raster.Width - 1, raster.Height - 1);
            int tileWidth = tiff.GetField(TiffTag.TILEWIDTH)[0].ToInt();
            int tileHeight = tiff.GetField(TiffTag.TILELENGTH)[0].ToInt();
            int offset = ((raster.Height - 1) % tileHeight * tileWidth + (raster.Width - 1) % tileWidth) * 2;
            Require(BinaryPrimitives.ReadUInt16LittleEndian(tile.AsSpan(offset)) == corner, "Wrong sample at the cropped TIFF corner.");
        }
        CheckTiffPyramid(tiffPath, raster);
        CheckTiffPyramidCalibration(tiffPath, (0.5, 0.4, null), new Size(175, 151));

        string zarrPath = Path.Combine(directory, "region.ome.zarr");
        await CaptureWithExposureAsync(zarrPath, zarrExposure);
        Require(Microscope.GetCameraExposureMilliseconds() == zarrExposure, "The Zarr scan did not apply its requested exposure.");
        using (var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(zarrPath, "zarr.json"))))
        {
            var descriptor = metadata.RootElement.GetProperty("attributes").GetProperty("bioimager").GetProperty("mosaicFields");
            string[] lines = File.ReadAllLines(Path.Combine(zarrPath, descriptor.GetProperty("path").GetString()!));
            Require(lines.Length == expectedVisits.Length && lines.Length == descriptor.GetProperty("count").GetInt32(),
                "OME-Zarr did not retain all mosaic fields.");
            for (int i = 0; i < lines.Length; i++)
            {
                using var record = JsonDocument.Parse(lines[i]);
                var field = record.RootElement;
                CheckField(i, name => field.GetProperty(name).GetInt32(), name => field.GetProperty(name).GetDouble());
                var exposures = field.GetProperty("exposureSeconds").EnumerateArray().Select(value => value.GetDouble());
                Require(exposures.SequenceEqual(Enumerable.Repeat(zarrExposure / 1000, Channels))
                    && field.GetProperty("requestedExposureMilliseconds").GetDouble() == zarrExposure,
                    "The Zarr field lost its measured or requested exposure.");
            }
        }
        await using (var zarr = await OmeZarrReader.OpenAsync(zarrPath))
        {
            var level = await zarr.AsMultiscaleImage().OpenResolutionLevelAsync(0);
            Require(level.Shape.SequenceEqual(new long[] { 1, Channels, 1, raster.Height, raster.Width }),
                "Zarr retained uncovered field margins.");
            var pixel = await level.ReadTileAsync(raster.Width - 1, raster.Height - 1, 1, 1);
            Require(BinaryPrimitives.ReadUInt16LittleEndian(pixel!.Data) == corner, "Wrong sample at the cropped Zarr corner.");
        }
        await CheckMosaicReviewAsync(tiffPath, zarrPath, raster);

        byte[] original = File.ReadAllBytes(tiffPath);
        try
        {
            await CaptureWithExposureAsync(tiffPath, 30);
            throw new InvalidOperationException("An existing TIFF was overwritten.");
        }
        catch (IOException)
        {
            Require(original.SequenceEqual(File.ReadAllBytes(tiffPath)), "The existing TIFF changed.");
            Require(Microscope.GetCameraExposureMilliseconds() == zarrExposure,
                "Rejecting a conflicting output changed the camera exposure.");
        }
        Require(exposureReadbacks.SequenceEqual([(tiffExposure, tiffExposure), (zarrExposure, zarrExposure)]),
            "The slide scans did not report requested and applied exposure once per scan.");

        Task CaptureWithExposureAsync(string path, double milliseconds, IProgress<int>? progress = null)
        {
            Action<double, double> reportExposure = (requested, applied) =>
            {
                VerifyMosaicStaging(directory, path.EndsWith(".ome.zarr", StringComparison.Ordinal));
                exposureReadbacks.Add((requested, applied));
            };
            return (Task)takeSlide.Invoke(null, [path, region, 0, 45d, true, progress, CancellationToken.None,
                null, CancellationToken.None, milliseconds, reportExposure])!;
        }
        Console.WriteLine("Slide scans staged output before exposure and preserved the serpentine order, field metadata, and existing captures.");

        void CheckField(int index, Func<string, int> integer, Func<string, double> number)
        {
            int row = index / 2;
            int column = row == 0 ? index : 3 - index;
            Require(integer("row") == row && integer("column") == column
                && integer("pixelX") == column * CameraWidth && integer("pixelY") == row * CameraHeight
                && integer("pixelWidth") == (column == 0 ? CameraWidth : raster.Width - CameraWidth)
                && integer("pixelHeight") == (row == 0 ? CameraHeight : raster.Height - CameraHeight),
                "Saved field coordinates did not match its cropped mosaic footprint.");
            Require(Math.Abs(number("stageXMicrometers") - expectedVisits[index].X) < 1e-8
                && Math.Abs(number("stageYMicrometers") - expectedVisits[index].Y) < 1e-8
                && number("stageZMicrometers") == 45, "Saved field coordinates did not match the measured position.");
        }
    }

    private static async Task CheckInterruptedSlideScansAsync(string output)
    {
        using var camera = CreateMonoCamera();
        var area = new RectangleD(12.5, 23.5, 350.25, 250.5);
        var raster = new Size(701, 627);
        (int Row, int Column)[] capturedFields = [(0, 0), (0, 1), (0, 2), (1, 2)];
        foreach (bool zarr in new[] { false, true })
        {
            string extension = zarr ? ".ome.zarr" : ".ome.tif";
            foreach (int failAfter in new[] { 1, 4 })
            {
                string directory = Directory.CreateDirectory(Path.Combine(output, $"partial-slide-{zarr}-{failAfter}")).FullName;
                string path = Path.Combine(directory, "scan" + extension);
                MicroscopeSetup.simImage = camera;
                SetFocusMarker(camera, 0);
                try
                {
                    await Microscope.TakeSlideAsync(path, area, 0, 45, pyramidal: failAfter == 4,
                        progress: new InlineProgress<int>(captured =>
                        {
                            SetFocusMarker(camera, captured);
                            if (captured == failAfter)
                                MicroscopeSetup.simImage = null!;
                        }));
                    throw new Exception("A slide scan with a failed acquisition finished without reporting an interruption.");
                }
                catch (CameraSlideScanInterruptedException ex)
                {
                    Require(ex.FilePath == path && ex.CapturedTiles == failAfter && ex.PlannedTiles == 9
                        && ex.FailedRow == (failAfter == 1 ? 1 : 2) && ex.FailedColumn == 2
                        && ex.InnerException is InvalidOperationException,
                        "The failed slide scan did not report the saved crop and interrupted field.");
                    Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([path]),
                        "The partial scan retained staging files or did not publish its output.");
                }

                if (zarr)
                {
                    using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "zarr.json")));
                    var fields = document.RootElement.GetProperty("attributes").GetProperty("bioimager").GetProperty("mosaicFields");
                    Require(fields.GetProperty("count").GetInt32() == failAfter && fields.GetProperty("plannedCount").GetInt32() == 9,
                        "The recovered Zarr does not distinguish acquired fields from the planned grid.");
                    string[] log = File.ReadAllLines(Path.Combine(path, fields.GetProperty("path").GetString()!));
                    Require(log.Select(record =>
                    {
                        using var tile = JsonDocument.Parse(record);
                        return (tile.RootElement.GetProperty("row").GetInt32(), tile.RootElement.GetProperty("column").GetInt32());
                    }).SequenceEqual(capturedFields.Take(failAfter)), "The Zarr field log listed missing cells as measured.");
                }
                else
                {
                    using var tiff = OpenTiff(path);
                    var ome = ReadOme(tiff);
                    XNamespace mosaic = "urn:bioimager:mosaic-fields:1";
                    var fields = ome.Descendants(mosaic + "MosaicFields").Single();
                    Require((int)fields.Attribute("capturedCount")! == failAfter && (int)fields.Attribute("plannedCount")! == 9
                        && fields.Elements(mosaic + "Field").Select(tile => ((int)tile.Attribute("row")!, (int)tile.Attribute("column")!))
                            .SequenceEqual(capturedFields.Take(failAfter))
                        && ome.Descendants(Ome + "Description").Single().Value.Contains($"{failAfter} of 9 fields acquired"),
                        "The recovered TIFF does not record the partial scan coverage.");
                    if (failAfter == 4)
                        CheckTiffPyramid(path, raster);
                }

                var review = await OpenCameraReviewAsync(path);
                const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
                var layout = review.GetType().GetProperty("Mosaic", Internal)!.GetValue(review)!;
                Require((int)layout.GetType().GetProperty("CapturedFields", Internal)!.GetValue(layout)! == failAfter
                    && (long)layout.GetType().GetProperty("PlannedFields", Internal)!.GetValue(layout)! == 9,
                    "Camera review reports the wrong scan coverage.");
                Rectangle[] expectedHatch = failAfter == 1
                    ? [new(CameraWidth, 0, raster.Width - CameraWidth, CameraHeight), new(0, CameraHeight, raster.Width, raster.Height - CameraHeight)]
                    : [new(0, CameraHeight, 2 * CameraWidth, CameraHeight), new(0, 2 * CameraHeight, raster.Width, raster.Height - 2 * CameraHeight)];
                var uncovered = (IReadOnlyList<Rectangle>)layout.GetType().GetProperty("UncapturedAreas", Internal)!.GetValue(layout)!;
                Require(uncovered.SequenceEqual(expectedHatch), "Review coverage did not match the incomplete serpentine scan.");
                var (lastRow, lastColumn) = capturedFields[failAfter - 1];
                var lastPixel = new Point(lastColumn * CameraWidth, lastRow * CameraHeight);
                var (measured, measuredPixel) = await RenderCameraRegionAsync(review, 0, 1, 0, new Rectangle(lastPixel, new Size(1, 1)));
                using (measured)
                    Require(measuredPixel(lastPixel).First == FocusMarker(failAfter - 1, 1), "An acquired field lost its camera sample.");
                Point missing = new(raster.Width - 1, raster.Height - 1);
                var (blank, blankPixel) = await RenderCameraRegionAsync(review, 0, 1, 0, new Rectangle(missing, new Size(1, 1)));
                using (blank)
                    Require(blankPixel(missing).First == 0, "The missing area was filled with camera measurements.");
            }

            string empty = Path.Combine(output, $"missing-first-field-{zarr}" + extension);
            MicroscopeSetup.simImage = null!;
            try
            {
                await Microscope.TakeSlideAsync(empty, area, 0, 45);
                throw new Exception("The failure to capture the first field went unreported.");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Select a simulated camera image"))
            {
                Require(!File.Exists(empty) && !Directory.Exists(empty), "A scan with zero captured fields was published.");
            }

            string discarded = Path.Combine(output, $"discarded-partial-slide-{zarr}" + extension);
            MicroscopeSetup.simImage = camera;
            using var cancel = new CancellationTokenSource();
            try
            {
                await Microscope.TakeSlideAsync(discarded, area, 0, 45,
                    progress: new InlineProgress<int>(_ => cancel.Cancel()), cancellationToken: cancel.Token);
                throw new Exception("Discarding a slide scan did not stop acquisition.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Require(!File.Exists(discarded) && !Directory.Exists(discarded), "Discarding the scan published its completed fields.");
            }
        }
        Console.WriteLine("Interrupted slide scans preserved measured fields and labeled uncaptured coverage in TIFF and Zarr.");
    }

    private static async Task CheckUnexpectedSlideScanFramesAsync(string output)
    {
        using var camera = CreateMonoCamera();
        using var unevenChannels = CreateMonoCamera();
        ReplacePlane(unevenChannels, 1, CameraWidth - 1, PixelFormat.Format16bppGrayScale, 2);
        using var differentSize = CreateMonoCamera();
        for (int c = 0; c < Channels; c++)
            ReplacePlane(differentSize, c, CameraWidth - 1, PixelFormat.Format16bppGrayScale, 2);

        var area = new RectangleD(12.5, 23.5, 350.25, 250.5);
        var cases = new[]
        {
            (Frame: unevenChannels, Pyramidal: true, Error: "channel 2"),
            (Frame: differentSize, Pyramidal: false, Error: "frame size")
        };
        var previousCamera = MicroscopeSetup.simImage;
        try
        {
            foreach (bool zarr in new[] { false, true })
            foreach (var test in cases)
            {
                string directory = Directory.CreateDirectory(Path.Combine(output,
                    $"slide-frame-layout-{zarr}-{test.Pyramidal}")).FullName;
                string extension = zarr ? ".ome.zarr" : ".ome.tif";
                string partial = Path.Combine(directory, "partial" + extension);
                MicroscopeSetup.simImage = camera;
                SetFocusMarker(camera, 0);
                int captured = 0;
                try
                {
                    await Microscope.TakeSlideAsync(partial, area, 0, 45, test.Pyramidal,
                        new InlineProgress<int>(count =>
                        {
                            captured = count;
                            SetFocusMarker(camera, count);
                            if (count == 4)
                                MicroscopeSetup.simImage = test.Frame;
                        }));
                    throw new Exception("A slide scan with a frame layout change did not report an interruption.");
                }
                catch (CameraSlideScanInterruptedException ex)
                {
                    Require(ex.FilePath == partial && captured == 4 && ex.CapturedTiles == 4 && ex.PlannedTiles == 9
                        && ex.FailedRow == 2 && ex.FailedColumn == 2
                        && ex.InnerException is InvalidDataException && ex.Message.Contains(test.Error),
                        "A frame layout change reported the wrong saved or failed field.");
                }

                int pyramidPlanes = test.Pyramidal ? 2 * Channels : 0;
                Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([partial])
                    && await VerifySavedScanAsync(partial) == (4, 0, null)
                    && await VerifySavedPyramidAsync(partial) == (pyramidPlanes, 0, null),
                    "The interrupted mosaic lost fields, checksum data, or clean staging.");

                MicroscopeSetup.simImage = camera;
                SetFocusMarker(camera, 4);
                string full = Path.Combine(directory, "resumed" + extension);
                var result = await Microscope.ResumeSlideScanAsync(partial, full,
                    new InlineProgress<int>(count => SetFocusMarker(camera, count)));
                Require(result == (full, 9, 9) && await VerifySavedScanAsync(full) == (9, 0, null)
                    && await VerifySavedPyramidAsync(full) == (pyramidPlanes, 0, null)
                    && await VerifySavedScanAsync(partial) == (4, 0, null),
                    "Resuming a layout interruption changed the partial scan or failed to capture its missing fields.");

                var review = await OpenCameraReviewAsync(full);
                var oldPixel = new Point(2 * CameraWidth, CameraHeight);
                var newPixel = new Point(CameraWidth, CameraHeight);
                var (oldImage, readOld) = await RenderCameraRegionAsync(review, 0, 1, 0, new Rectangle(oldPixel, new Size(1, 1)));
                using (oldImage)
                    Require(readOld(oldPixel).First == FocusMarker(3, 1), "Resume changed a field captured before the layout interruption.");
                var (newImage, readNew) = await RenderCameraRegionAsync(review, 0, 1, 0, new Rectangle(newPixel, new Size(1, 1)));
                using (newImage)
                    Require(readNew(newPixel).First == FocusMarker(4, 1), "Resume did not recapture the interrupted field.");
            }
        }
        finally
        {
            MicroscopeSetup.simImage = previousCamera;
        }
        Console.WriteLine("Slide scan frame layout changes preserved verified TIFF and Zarr fields and supported resuming the interrupted scan.");
    }

    private static async Task CheckStoppedSlideScansAsync(string output)
    {
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        var area = new RectangleD(12.5, 23.5, 350.25, 250.5);
        foreach (bool zarr in new[] { false, true })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, $"stop-slide-{zarr}")).FullName;
            string extension = zarr ? ".ome.zarr" : ".ome.tif";
            string path = Path.Combine(directory, "scan" + extension);
            using var finish = new CancellationTokenSource();
            var updates = new List<int>();
            SetFocusMarker(camera, 0);
            var saved = await Microscope.TakeSlideAsync(path, area, 0, 45, true, new InlineProgress<int>(captured =>
            {
                updates.Add(captured);
                SetFocusMarker(camera, captured);
                if (captured == 4)
                    finish.Cancel();
            }), default, null, finish.Token);
            Require(saved == (path, 4, 9) && updates.SequenceEqual([1, 2, 3, 4])
                && Directory.EnumerateFileSystemEntries(directory).SequenceEqual([path]),
                "Stop and save did not publish exactly the four acquired fields.");
            var review = await OpenCameraReviewAsync(path);
            var lastSample = new Point(2 * CameraWidth, CameraHeight);
            var (field, read) = await RenderCameraRegionAsync(review, 0, 1, 0, new Rectangle(lastSample, new Size(1, 1)));
            using (field)
                Require(read(lastSample).First == FocusMarker(3, 1), "The last completed field was lost during Stop and save.");

            string empty = Path.Combine(directory, "never-started" + extension);
            var initial = Microscope.Stage.GetPosition(false);
            var beforeFirst = await Microscope.TakeSlideAsync(empty, area, 0, 45, true, null, default, null, finish.Token);
            var final = Microscope.Stage.GetPosition(false);
            Require(beforeFirst == null && !File.Exists(empty) && !Directory.Exists(empty)
                && initial.X == final.X && initial.Y == final.Y,
                "A slide scan stopped before the first field still moved the stage or published an output.");

            string discarded = Path.Combine(directory, "discarded" + extension);
            using var stopAndCancel = new CancellationTokenSource();
            using var discard = new CancellationTokenSource();
            var cancelFinalization = new InlineProgress<CameraTiffMosaicProgress>(status =>
            {
                if (status.Phase == CameraTiffMosaicPhase.WritingMosaic)
                    discard.Cancel();
            });
            try
            {
                await Microscope.TakeSlideAsync(discarded, area, 0, 45, true, new InlineProgress<int>(_ =>
                {
                    stopAndCancel.Cancel();
                    if (zarr)
                        discard.Cancel();
                }), discard.Token, cancelFinalization, stopAndCancel.Token);
                throw new Exception("A stopped slide scan ignored a concurrent discard request.");
            }
            catch (OperationCanceledException) when (discard.IsCancellationRequested)
            {
                Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual([path]),
                    "Discarding a stopped slide scan removed the prior scan or published another output.");
            }

            using var finishGrid = new CancellationTokenSource();
            const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
            var takeGrid = typeof(Microscope).GetMethod("TakeTileMosaicAsync", Internal)!;
            var grid = await (Task<(string Path, int CapturedTiles, int PlannedTiles)?>)takeGrid.Invoke(null,
                [3, 2, directory, zarr, true, new InlineProgress<int>(_ => finishGrid.Cancel()), CancellationToken.None, null, finishGrid.Token])!;
            Require(grid is { CapturedTiles: 1, PlannedTiles: 6 } mosaic && mosaic.Path.EndsWith(extension, StringComparison.Ordinal)
                && (zarr ? Directory.Exists(mosaic.Path) : File.Exists(mosaic.Path)),
                "Stage Tool's tile scan did not save its acquired field on Stop and save.");
        }
        Console.WriteLine("Stop and save preserved completed slide and tile fields in TIFF and Zarr. Discard retained only prior scans.");
    }

    private static async Task CheckCameraZarrV3CopyAsync(string source)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        bool rewrite = File.Exists(Path.Combine(source, "zarr.json"));
        var review = await OpenCameraReviewAsync(source);
        var canConvert = review.GetType().GetProperty("CanConvertToV3", Internal)!;
        var canRewrite = review.GetType().GetProperty("CanRewriteV3", Internal)!;
        Require((bool)canConvert.GetValue(review)! == !rewrite && (bool)canRewrite.GetValue(review)! == rewrite,
            "Camera Review did not offer the correct save-copy command for the source.");
        var conversionType = review.GetType().Assembly.GetType("BioImager.CameraZarrConversion", throwOnError: true)!;
        var save = conversionType.GetMethod("SaveCopyAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var estimate = conversionType.GetMethod("EstimateBytesAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        decimal? bytes = await (Task<decimal?>)estimate.Invoke(null, [review, CancellationToken.None])!;
        Require(bytes is > 0, "Camera Review could not estimate the legacy Zarr copy.");
        var workspace = Directory.CreateTempSubdirectory("BioImager-CameraZarrConversion-");
        try
        {
            string[] original = Snapshot(source);
            string path = Path.Combine(workspace.FullName, "converted.ome.zarr");
            var updates = new List<(string Message, long Completed, long? Total)>();
            await SaveAsync(path, new InlineProgress<(string Message, long Completed, long? Total)>(updates.Add));
            long actualBytes = Directory.EnumerateFiles(path, "*", System.IO.SearchOption.AllDirectories)
                .Sum(file => new FileInfo(file).Length);
            Require(bytes == actualBytes, "The estimate disagreed with the copied Zarr file lengths.");
            int levels = 1 + (int)review.GetType().GetProperty("ReducedLevels", Internal)!.GetValue(review)!;
            for (int level = 1; level <= levels; level++)
            {
                var reports = updates.Where(update => update.Message.StartsWith($"Copying resolution level {level} of {levels} ·",
                    StringComparison.Ordinal)).ToArray();
                Require(reports.Length > 0 && reports[0].Completed == 0 && reports[0].Total.HasValue
                    && reports[^1].Completed == reports[^1].Total,
                    $"Camera Review did not report progress from start to finish for resolution level {level}.");
            }
            var copy = await OpenCameraReviewAsync(path);
            Require(!(bool)canConvert.GetValue(copy)!, "Camera Review offered to convert the Zarr v3 copy.");

            var sourceMetadata = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(source, rewrite ? "zarr.json" : ".zattrs")))!.AsObject();
            var sourceAttributes = rewrite ? sourceMetadata["attributes"]!.AsObject() : sourceMetadata;
            var sourceOme = rewrite ? sourceAttributes["ome"]!.AsObject() : sourceAttributes;
            var copyAttributes = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(path, "zarr.json")))!
                ["attributes"]!.AsObject();
            var ome = copyAttributes["ome"]!;
            var sourcePyramid = sourceOme["multiscales"]![0]!.AsObject();
            if (!rewrite)
                sourcePyramid.Remove("version");
            Require((string?)ome["version"] == "0.5" && JsonNode.DeepEquals(sourcePyramid, ome["multiscales"]![0])
                && JsonNode.DeepEquals(sourceOme["omero"], ome["omero"])
                && JsonNode.DeepEquals(sourceAttributes["bioimager"], copyAttributes["bioimager"]),
                "The converted copy lost pyramid calibration, channel display settings, or acquisition metadata.");

            string? fieldKey = (string?)sourceAttributes["bioimager"]?["mosaicFields"]?["path"];
            var sourceVerification = fieldKey == null ? await VerifySavedSeriesAsync(source) : await VerifySavedScanAsync(source);
            var copiedVerification = fieldKey == null ? await VerifySavedSeriesAsync(path) : await VerifySavedScanAsync(path);
            Require(sourceVerification.Checked > 0 && sourceVerification.Failed == 0 && sourceVerification == copiedVerification,
                "The converted acquisition did not verify its full-resolution pixels.");
            var sourcePyramidVerification = await VerifySavedPyramidAsync(source);
            Require(sourcePyramidVerification.Failed == 0 && sourcePyramidVerification == await VerifySavedPyramidAsync(path),
                "The converted acquisition did not verify its reduced-resolution pixels.");
            if (fieldKey != null)
            {
                var originalLog = await File.ReadAllBytesAsync(Path.Combine(source, fieldKey));
                var copiedLog = await File.ReadAllBytesAsync(Path.Combine(path, fieldKey));
                Require(originalLog.SequenceEqual(copiedLog) && HasPartialSlideScan(review) == HasPartialSlideScan(copy),
                    "The converted copy lost the original field records or scan coverage.");
            }

            string compressed = Path.Combine(workspace.FullName, "compressed.ome.zarr");
            await SaveAsync(compressed, compression: ZarrCompression.BloscLz4);
            await CheckCopiedRoisAsync(source, path, compressed);
            long compressedBytes = Directory.EnumerateFiles(compressed, "*", System.IO.SearchOption.AllDirectories)
                .Sum(file => new FileInfo(file).Length);
            Require(compressedBytes < actualBytes, "The compressed camera fixture did not use less space than the uncompressed copy.");
            var compressedAttributes = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(compressed, "zarr.json")))!
                ["attributes"]!;
            Require(JsonNode.DeepEquals(copyAttributes, compressedAttributes),
                "Compression changed the calibration, channel display settings, or acquisition metadata.");
            var compressedVerification = fieldKey == null ? await VerifySavedSeriesAsync(compressed) : await VerifySavedScanAsync(compressed);
            Require(compressedVerification == copiedVerification && sourcePyramidVerification == await VerifySavedPyramidAsync(compressed),
                "The compressed copy did not verify its full pyramid.");
            if (fieldKey != null)
            {
                byte[] originalLog = await File.ReadAllBytesAsync(Path.Combine(source, fieldKey));
                byte[] compressedLog = await File.ReadAllBytesAsync(Path.Combine(compressed, fieldKey));
                Require(originalLog.SequenceEqual(compressedLog), "The compressed copy changed the field log.");
            }

            try
            {
                await SaveAsync(path);
                throw new Exception("Conversion overwrote an existing destination.");
            }
            catch (IOException ex) when (ex.Message.Contains("already exists", StringComparison.Ordinal))
            {
            }

            string canceled = Path.Combine(workspace.FullName, "canceled.ome.zarr");
            using var cancellation = new CancellationTokenSource();
            try
            {
                await SaveAsync(canceled, new InlineProgress<(string Message, long Completed, long? Total)>(status =>
                {
                    if (status.Message.StartsWith("Saving the converted copy", StringComparison.Ordinal))
                        cancellation.Cancel();
                }), cancellation.Token, ZarrCompression.BloscLz4);
                throw new Exception("Canceled conversion published a copy.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            Require(!Path.Exists(canceled) && !Directory.EnumerateFileSystemEntries(workspace.FullName, ".bioimager-*").Any()
                && original.SequenceEqual(Snapshot(source)),
                "Conversion left staged data or changed the source.");
            string kind = fieldKey == null ? "camera series" : "mosaic";
            Console.WriteLine($"PASS Camera Review {(rewrite ? "rewrote" : "converted")} the {kind}, preserved calibration and pixels, and canceled safely. "
                + $"{actualBytes:N0} bytes uncompressed, {compressedBytes:N0} bytes with Blosc LZ4.");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }

        Task SaveAsync(string path, IProgress<(string Message, long Completed, long? Total)>? progress = null,
            CancellationToken ct = default, ZarrCompression compression = ZarrCompression.None) =>
            (Task)save.Invoke(null, [review, path, progress, ct, compression])!;
    }

    private static async Task CheckCopiedRoisAsync(string source, params string[] copies)
    {
        string sourceFile = Path.Combine(source, BioLib.Zarr.RoiFileName);
        if (!File.Exists(sourceFile))
        {
            Require(copies.All(copy => !File.Exists(Path.Combine(copy, BioLib.Zarr.RoiFileName))),
                "The copy created an annotation sidecar for an image with no saved ROIs.");
            return;
        }

        byte[] expected = await File.ReadAllBytesAsync(sourceFile);
        string sourceRois = ReadRois(source);
        foreach (string copy in copies)
        {
            byte[] written = await File.ReadAllBytesAsync(Path.Combine(copy, BioLib.Zarr.RoiFileName));
            Require(written.AsSpan().SequenceEqual(expected) && ReadRois(copy) == sourceRois,
                "The Zarr copy changed the editable ROI sidecar, geometry, styling, or plane assignments.");
        }
        Console.WriteLine("PASS copied Zarr datasets retained their editable ROIs and reopened them without changes.");

        static string ReadRois(string path)
        {
            var rois = BioLib.Zarr.LoadROIs(path);
            try
            {
                return JsonSerializer.Serialize(rois.Select(roi => new
                {
                    roi.roiID, roi.roiName, roi.type, roi.id, roi.shapeIndex, roi.Text, roi.serie,
                    roi.coord.Z, roi.coord.C, roi.coord.T, roi.X, roi.Y, roi.W, roi.H,
                    Points = roi.GetPoints().Select(point => new { point.X, point.Y }),
                    Stroke = new { roi.strokeColor.A, roi.strokeColor.R, roi.strokeColor.G, roi.strokeColor.B },
                    Fill = new { roi.fillColor.A, roi.fillColor.R, roi.fillColor.G, roi.fillColor.B },
                    roi.strokeWidth, roi.fontSize
                }));
            }
            finally
            {
                foreach (var roi in rois)
                    roi.Dispose();
            }
        }
    }

    private static async Task CheckReexportedMosaicResumeAsync(string mosaic)
    {
        Require(await VerifySavedScanAsync(mosaic) == (3, 0, null),
            "The re-exported scan did not verify its three captured fields.");
        var (checkedPlanes, failedPlanes, _) = await VerifySavedPyramidAsync(mosaic);
        Require(checkedPlanes > 0 && failedPlanes == 0, "The re-exported scan's pyramid did not verify.");
        var estimate = await EstimateResumeStorageAsync(mosaic, zarr: true);
        Require(estimate.OutputBytes > 0, "The re-exported scan did not retain a usable resume plan.");

        string[] sourceFiles = Snapshot(mosaic);
        var sourceReview = await OpenCameraReviewAsync(mosaic);
        (int Row, int Column)[] capturedFields = [(0, 0), (0, 1), (1, 1)];
        var originalFields = capturedFields.Select(cell =>
            JsonSerializer.SerializeToNode(ReadMosaicField(sourceReview, cell.Row, cell.Column))).ToArray();
        DateTimeOffset acquisitionStart = ReadStoredAcquisitionStart(mosaic);
        using var camera = CameraRoundTripFixtures.CreateMosaicFrame(3);
        MicroscopeSetup.simImage = camera;
        Microscope.SetCameraExposureMilliseconds(28.5);

        var workspace = Directory.CreateTempSubdirectory("BioImager-RoundTripResume-");
        try
        {
            string metadataCsv = Path.Combine(workspace.FullName, "partial.csv");
            var metadataProgress = new List<(long Rows, long Total, bool Publishing)>();
            await ExportCameraMetadataAsync(sourceReview, metadataCsv, reportProgress: metadataProgress.Add);
            Require(ReadAcquisitionMetadata(metadataCsv).Count == 9, "The partial mosaic CSV included rows for an uncaptured field.");
            CheckMetadataProgress(metadataProgress, 9);
            File.Delete(metadataCsv);

            foreach (string extension in new[] { ".ome.zarr", ".ome.tif" })
            {
                string output = Path.Combine(workspace.FullName, "completed" + extension);
                Microscope.Stage.SetPosition(6.5, 7.25);
                Microscope.Focus.SetFocus(30);
                var positions = new List<(int Captured, double X, double Y, double Focus)>();
                var result = await Microscope.ResumeSlideScanAsync(mosaic, output, new InlineProgress<int>(captured =>
                {
                    var stage = Microscope.Stage.GetPosition(false);
                    positions.Add((captured, stage.X, stage.Y, Microscope.GetFocus()));
                }));
                Require(result == (output, 4, 4) && positions.Select(position => position.Captured).SequenceEqual([1, 2, 3, 4]),
                    "Resume did not complete the four-field mosaic.");
                Require(positions.Take(3).All(position => (position.X, position.Y, position.Focus) == (6.5, 7.25, 30)) &&
                    positions[3].X == 12.5 && Math.Abs(positions[3].Y - 126.3) < 1e-8 && positions[3].Focus == 45,
                    "Resume moved while copying an original field or missed the final field's position or focus.");
                var resumedReview = await OpenCameraReviewAsync(output);
                var copiedFields = capturedFields.Select(cell =>
                    JsonSerializer.SerializeToNode(ReadMosaicField(resumedReview, cell.Row, cell.Column)));
                Require(originalFields.Zip(copiedFields).All(pair => JsonNode.DeepEquals(pair.First, pair.Second)),
                    "Resume changed the three original field records.");
                var newField = ReadMosaicField(resumedReview, 1, 0);
                var exposures = (double?[])newField.GetType().GetProperty("ExposureSeconds")!.GetValue(newField)!;
                Require(exposures.Length == 3 && exposures.All(value => value == 0.0285),
                    "Resume did not record the simulated exposure on the missing field.");
                Require(await VerifySavedScanAsync(output) == (4, 0, null) &&
                    await VerifySavedPyramidAsync(output) == (checkedPlanes, 0, null) &&
                    ReadStoredAcquisitionStart(output) == acquisitionStart,
                    "The completed mosaic did not preserve the acquisition start or pass field and pyramid verification.");
                if (extension == ".ome.zarr")
                    await CheckCopiedRoisAsync(mosaic, output);
                else
                    await CheckMosaicTiffRoisAsync(mosaic, output);
                Console.WriteLine($"PASS resumed {Path.GetFileName(mosaic)} to {Path.GetFileName(output)} by acquiring one field and copying three verified fields");
            }
            if (File.Exists(Path.Combine(mosaic, BioLib.Zarr.RoiFileName)))
            {
                string flat = Path.Combine(workspace.FullName, "partial-flat.ome.tif");
                await ExportSavedCameraImageAsync(sourceReview, flat, null, CancellationToken.None, pyramidal: false);
                Require(await VerifySavedScanAsync(flat) == (3, 0, null) && await VerifySavedPyramidAsync(flat) == (0, 0, null),
                    "The exported flat OME-TIFF lost its partial scan data.");
                await CheckMosaicTiffRoisAsync(mosaic, flat);
                string restored = Path.Combine(workspace.FullName, "restored.ome.zarr");
                Require(await Microscope.ResumeSlideScanAsync(flat, restored) == (restored, 4, 4) &&
                    await VerifySavedScanAsync(restored) == (4, 0, null),
                    "The partial OME-TIFF could not be resumed to OME-Zarr.");
                await CheckCopiedRoisAsync(mosaic, restored);
                File.Delete(flat);
                Directory.Delete(restored, recursive: true);
            }
            await CheckEditedTiffMosaicRoisAsync(sourceReview, workspace.FullName);
            Require(sourceFiles.SequenceEqual(Snapshot(mosaic)) && workspace.EnumerateFileSystemInfos().Count() == 2,
                "Resume modified the re-exported input or left staged files behind.");
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static async Task CheckEditedTiffMosaicRoisAsync(object source, string workspace)
    {
        string directory = Directory.CreateDirectory(Path.Combine(workspace, "native-rois")).FullName;
        try
        {
            string partial = Path.Combine(directory, "partial.ome.tif");
            await ExportSavedCameraImageAsync(source, partial, null, CancellationToken.None, pyramidal: true);
            XDocument document;
            using (var tiff = Tiff.Open(partial, "r")!)
                document = ReadOme(tiff);

            var root = document.Root!;
            var image = root.Element(Ome + "Image")!;
            var stage = image.Element(Ome + "StageLabel")!;
            var pixels = image.Element(Ome + "Pixels")!;
            var structures = root.Element(Ome + "StructuredAnnotations")!;
            var line = root.Descendants(Ome + "Line").FirstOrDefault();
            if (line == null)
            {
                line = new XElement(Ome + "Line", new XAttribute("ID", "Shape:NativeLine"));
                AddRegion("ROI:NativeLine", line);
            }
            bool originalMeasurement = (string?)line.Attribute("Text") == "Line in µm";
            line.SetAttributeValue("Text", "Moved in TIFF µm");
            line.SetAttributeValue("X1", 31.5);
            line.SetAttributeValue("Y1", 23.75);
            line.SetAttributeValue("X2", 53.0);
            line.SetAttributeValue("Y2", 40.0);
            line.SetAttributeValue("TheC", 2);
            line.SetAttributeValue("StrokeColor", 0x346ab0ff);
            foreach (var region in root.Elements(Ome + "ROI").ToArray())
            {
                var union = region.Element(Ome + "Union")!;
                union.Elements().Where(shape => shape != line).Remove();
                if (!union.HasElements)
                {
                    image.Elements(Ome + "ROIRef").Where(reference => (string?)reference.Attribute("ID") ==
                        (string?)region.Attribute("ID")).Remove();
                    region.Remove();
                }
            }
            var rectangle = new XElement(Ome + "Rectangle", new XAttribute("ID", "Shape:Added"),
                new XAttribute("Text", "Added and sheared"), new XAttribute("X", 13), new XAttribute("Y", 9),
                new XAttribute("Width", 7), new XAttribute("Height", 5),
                new XElement(Ome + "Transform", new XAttribute("A00", 1), new XAttribute("A01", 0.5),
                    new XAttribute("A02", 2), new XAttribute("A10", 0), new XAttribute("A11", 1), new XAttribute("A12", -3)));
            AddRegion("ROI:Added", rectangle);
            var mask = AddMask("Plain", 17, 9, 4, 4, null, "none", "8A8=");
            mask.SetAttributeValue("FillColor", 0x346ab0a0);
            using (var buffer = new MemoryStream())
            {
                using (var compression = new System.IO.Compression.ZLibStream(buffer, System.IO.Compression.CompressionLevel.Fastest, true))
                    compression.Write([0xb4, 0x76]);
                var rotated = AddMask("Rotated", 17, 9, 5, 3, 1, "zlib", Convert.ToBase64String(buffer.ToArray()));
                rotated.Element(Ome + "BinData")!.AddBeforeSelf(new XElement(Ome + "Transform",
                    new XAttribute("A00", 0), new XAttribute("A01", -1), new XAttribute("A02", 29),
                    new XAttribute("A10", 1), new XAttribute("A11", 0), new XAttribute("A12", -8)));
            }
            // bzip2-compressed single byte 0xb0, with six valid mask bits.
            AddMask("Bzip2", 1, 1, 3, 2, 2, "bzip2", "QlpoOTFBWSZTWQzJzTUAAAAACEAAIAAhGEaC7kinChIBmTmmoA==");
            structures.Add(new XElement(Ome + "CommentAnnotation", new XAttribute("ID", "Annotation:Edit"),
                new XElement(Ome + "Value", "Reviewed in TIFF")));
            line.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", "Annotation:Edit")));
            WriteDescription(partial, document);
            var original = Snapshot(partial);

            string completed = Path.Combine(directory, "completed.ome.tif");
            Require(await Microscope.ResumeSlideScanAsync(partial, completed) == (completed, 4, 4) &&
                await VerifySavedScanAsync(completed) == (4, 0, null), "Could not finish the edited TIFF mosaic.");
            using (var tiff = Tiff.Open(completed, "r")!)
            {
                var saved = ReadOme(tiff);
                var savedLine = saved.Descendants(Ome + "Line").Single();
                var annotationId = (string?)savedLine.Element(Ome + "AnnotationRef")?.Attribute("ID");
                Require((string?)savedLine.Attribute("Text") == "Moved in TIFF µm" &&
                    (double)savedLine.Attribute("X1")! == 31.5 && (int)savedLine.Attribute("TheC")! == 2 &&
                    XNode.DeepEquals(rectangle, saved.Descendants(Ome + "Rectangle").Single()) &&
                    XNode.DeepEquals(mask, saved.Descendants(Ome + "Mask").First()) &&
                    saved.Descendants(Ome + "CommentAnnotation").Any(annotation => (string?)annotation.Attribute("ID") == annotationId &&
                        (string?)annotation.Element(Ome + "Value") == "Reviewed in TIFF") &&
                    !saved.Descendants(Ome + "Label").Any() && !saved.Descendants(Ome + "Polygon").Any(),
                    "The resumed TIFF lost an added or moved ROI, its linked note, or restored a deleted ROI.");
            }

            string zarr = Path.Combine(directory, "completed.ome.zarr");
            Require(await Microscope.ResumeSlideScanAsync(partial, zarr) == (zarr, 4, 4) &&
                await VerifySavedScanAsync(zarr) == (4, 0, null), "Could not resume the edited TIFF mosaic into Zarr.");
            await CheckTiffMaskLabelsAsync(zarr, pyramidal: true);
            var sidecar = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(zarr, BioLib.Zarr.RoiFileName)))!.AsArray();
            var moved = sidecar.Single(roi => (string?)roi?["Text"] == "Moved in TIFF µm")!;
            var sheared = sidecar.Single(roi => (string?)roi?["Text"] == "Added and sheared")!;
            double x = (double)stage.Attribute("X")! + 31.5 * (double)pixels.Attribute("PhysicalSizeX")!;
            double y = (double)stage.Attribute("Y")! + 23.75 * (double)pixels.Attribute("PhysicalSizeY")!;
            Require(Math.Abs((double)moved["X"]! - x) < 1e-10 && Math.Abs((double)moved["Y"]! - y) < 1e-10 &&
                (int)moved["C"]! == 2 && (string?)moved["StrokeColor"] == "255,52,106,176" &&
                (!originalMeasurement || (string?)moved["Measurements"]?["Unit"] == "micrometer") &&
                (string?)sheared["Type"] == "Polygon" &&
                sheared["PathPixels"]!.AsArray().Select(value => (double)value!).SequenceEqual([19.5, 6, 26.5, 6, 29, 11, 22, 11]) &&
                !sidecar.Any(roi => (string?)roi?["Text"] is "Anchor µm" or "Boundary" or "Line in µm"),
                "The resumed Zarr lost the edited geometry in microns, its plane, or restored a deleted ROI.");
            Require(original.SequenceEqual(Snapshot(partial)), "ROI resume wrote to the input TIFF.");
            Console.WriteLine("PASS native TIFF ROI moves, additions, and deletions survived TIFF and Zarr resume.");

            var edited = await OpenCameraReviewAsync(partial);
            string flatLabels = Path.Combine(directory, "flat-labels.ome.zarr");
            await ExportSavedCameraImageAsync(edited, flatLabels, null, CancellationToken.None, pyramidal: false);
            await CheckTiffMaskLabelsAsync(flatLabels, pyramidal: false);
            await CheckZarrLabelReplayAsync(flatLabels, directory);

            string canceled = Path.Combine(directory, "canceled-labels.ome.zarr");
            using var cancel = new CancellationTokenSource();
            try
            {
                await ExportSavedCameraImageAsync(edited, canceled, new InlineProgress<(string Message, long, long?)>(update =>
                {
                    if (update.Message.StartsWith("Writing mask label layers", StringComparison.Ordinal))
                        cancel.Cancel();
                }), cancel.Token, pyramidal: false);
                throw new Exception("Canceling while writing labels published the mosaic.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Require(!Path.Exists(canceled) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "Canceling label export left output or staged files.");
            }
            string deleted = Path.Combine(directory, "deleted.ome.tif");
            await ExportSavedCameraImageAsync(edited, deleted, null, CancellationToken.None, pyramidal: false);
            XDocument withoutRois;
            using (var tiff = Tiff.Open(deleted, "r")!)
                withoutRois = ReadOme(tiff);
            withoutRois.Root!.Elements(Ome + "ROI").Remove();
            withoutRois.Root!.Element(Ome + "Image")!.Elements(Ome + "ROIRef").Remove();
            WriteDescription(deleted, withoutRois);
            string cleared = Path.Combine(directory, "cleared.ome.zarr");
            Require(await Microscope.ResumeSlideScanAsync(deleted, cleared) == (cleared, 4, 4),
                "Could not finish the TIFF after deleting its native ROI groups.");
            var remaining = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(cleared, BioLib.Zarr.RoiFileName)))!.AsArray();
            Require(!remaining.Any(roi => (string?)roi?["Text"] is "Moved in TIFF µm" or "Added and sheared") &&
                !Directory.Exists(Path.Combine(cleared, "labels")),
                "Deleting all native ROIs resurrected shapes from the TIFF's embedded JSON.");
            Console.WriteLine("PASS deleting all TIFF ROI groups did not restore shapes from the embedded sidecar.");

            void AddRegion(string id, XElement shape)
            {
                root.Add(new XElement(Ome + "ROI", new XAttribute("ID", id), new XElement(Ome + "Union", shape)));
                image.Element(Ome + "AnnotationRef")!.AddBeforeSelf(new XElement(Ome + "ROIRef", new XAttribute("ID", id)));
            }

            XElement AddMask(string name, int left, int top, int width, int height, int? channel, string codec, string data)
            {
                var shape = new XElement(Ome + "Mask", new XAttribute("ID", $"Shape:{name}"), new XAttribute("Text", name),
                    new XAttribute("X", left), new XAttribute("Y", top), new XAttribute("Width", width), new XAttribute("Height", height),
                    new XElement(Ome + "BinData", new XAttribute("BigEndian", false), new XAttribute("Length", data.Length),
                        new XAttribute("Compression", codec), data));
                shape.SetAttributeValue("TheC", channel);
                AddRegion($"ROI:{name}", shape);
                return shape;
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

    }

    private static void WriteDescription(string path, XDocument document)
    {
        var index = typeof(Microscope).Assembly.GetType("BioImager.CameraTiffPyramidIndex", throwOnError: true)!;
        index.GetMethod("WriteDescription", BindingFlags.Static | BindingFlags.NonPublic, [typeof(string), typeof(string)])!
            .Invoke(null, [path, document.Declaration + document.ToString(SaveOptions.DisableFormatting)]);
    }

    private static async Task CheckZarrLabelReplayAsync(string partial, string directory)
    {
        const string layer = "labels/mask-1";
        const int x = 260, y = 260;
        using (var source = await OmeZarrReader.OpenAsync(partial))
        {
            var array = await source.RootGroup.OpenArrayAsync($"{layer}/0");
            await array.WriteRegionAsync([0, 2, 0, y, x], [1, 3, 1, y + 1, x + 1], new byte[] { 7 });
        }
        string metadata = Path.Combine(partial, layer, "zarr.json");
        var attributes = JsonNode.Parse(await File.ReadAllTextAsync(metadata))!["attributes"]!.AsObject();
        attributes["editedByTest"] = true;
        var display = attributes["ome"]!["image-label"]!;
        display["colors"]!.AsArray().Add(JsonNode.Parse("""{"label-value":7,"rgba":[250,100,30,125]}"""));
        display["properties"]!.AsArray().Add(JsonNode.Parse("""{"label-value":7,"name":"A manually added label","kind":"manual"}"""));
        await File.WriteAllTextAsync(metadata, JsonSerializer.Serialize(new { zarr_format = 3, node_type = "group", attributes }));
        var original = Snapshot(partial);

        string completed = Path.Combine(directory, "labels-resumed-flat.ome.zarr");
        Require(await Microscope.ResumeSlideScanAsync(partial, completed) == (completed, 4, 4) &&
            await VerifySavedScanAsync(completed) == (4, 0, null), "Could not finish the labeled Zarr mosaic.");
        await CheckExactArraysAsync(partial, completed);
        Require(await ReadLabelAsync(completed, 0, x, y) == 7, "Resume lost an edit made directly to the label array.");

        string pyramid = Path.Combine(directory, "labels-pyramid.ome.zarr");
        var review = await OpenCameraReviewAsync(partial);
        await ExportSavedCameraImageAsync(review, pyramid, null, CancellationToken.None, pyramidal: true);
        await CheckTiffMaskLabelsAsync(pyramid, pyramidal: true);
        Require(await ReadLabelAsync(pyramid, 0, x, y) == 7 && await ReadLabelAsync(pyramid, 1, x / 2, y / 2) == 7 &&
            await ReadLabelAsync(pyramid, 2, x / 4, y / 4) == 7, "The new label levels did not sample the edited base on the camera pyramid grid.");

        using (var source = await OmeZarrReader.OpenAsync(pyramid))
        {
            var array = await source.RootGroup.OpenArrayAsync($"{layer}/1");
            await array.WriteRegionAsync([0, 2, 0, 48, 47], [1, 3, 1, 49, 48], new byte[] { 7 });
        }
        var editedPyramid = Snapshot(pyramid);
        string resumed = Path.Combine(directory, "labels-resumed-pyramid.ome.zarr");
        Require(await Microscope.ResumeSlideScanAsync(pyramid, resumed) == (resumed, 4, 4) &&
            await VerifySavedScanAsync(resumed) == (4, 0, null), "Could not finish the pyramidal labeled Zarr mosaic.");
        await CheckExactArraysAsync(pyramid, resumed);
        Require(await ReadLabelAsync(resumed, 0, 94, 96) == 0 && await ReadLabelAsync(resumed, 1, 47, 48) == 7,
            "The same-layout resume erased an edit made directly to an existing reduced array.");

        string flattened = Path.Combine(directory, "labels-flattened.ome.zarr");
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(pyramid), flattened, null, CancellationToken.None, pyramidal: false);
        await CheckTiffMaskLabelsAsync(flattened, pyramidal: false);
        Require(await ReadLabelAsync(flattened, 0, x, y) == 7 && !Directory.Exists(Path.Combine(flattened, layer, "1")),
            "A flat copy lost the base label data or kept an orphaned label pyramid.");

        string rebuilt = Path.Combine(directory, "labels-rebuilt-pyramid.ome.zarr");
        await RebuildSavedPyramidAsync(pyramid, rebuilt);
        await CheckExactArraysAsync(pyramid, rebuilt);
        await CheckCopiedRoisAsync(pyramid, rebuilt);
        Require(await VerifySavedScanAsync(rebuilt) == (3, 0, null) && await ReadLabelAsync(rebuilt, 1, 47, 48) == 7,
            "Rebuilding the image pyramid changed an edited label level.");

        string tiffExport = Path.Combine(directory, "labels-export-flat.ome.tif");
        await ExportSavedCameraImageAsync(review, tiffExport, null, CancellationToken.None, pyramidal: false);
        Require(await VerifySavedScanAsync(tiffExport) == (3, 0, null), "The TIFF mask export lost the copied mosaic fields.");
        await CheckSavedTiffMasksAsync(partial, tiffExport);

        string tiffResume = Path.Combine(directory, "labels-resumed-pyramid.ome.tif");
        Require(await Microscope.ResumeSlideScanAsync(pyramid, tiffResume) == (tiffResume, 4, 4) &&
            await VerifySavedScanAsync(tiffResume) == (4, 0, null), "Could not finish the labeled Zarr mosaic as OME-TIFF.");
        await CheckSavedTiffMasksAsync(pyramid, tiffResume);
        await CheckTiffLabelRoundTripAsync(partial, tiffExport, tiffResume, directory, x, y);
        string canceledTiff = Path.Combine(directory, "labels-canceled.ome.tif");
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                await ExportSavedCameraImageAsync(review, canceledTiff, new InlineProgress<(string Message, long, long?)>(update =>
                {
                    if (update.Message == "Converting Zarr labels to OME-TIFF masks")
                        cancellation.Cancel();
                }), cancellation.Token, pyramidal: false);
                throw new Exception("Canceling TIFF mask conversion published the mosaic.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Require(!Path.Exists(canceledTiff) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "Canceling TIFF mask conversion left a published or staged dataset.");
            }
        }

        string canceled = Path.Combine(directory, "labels-replay-canceled.ome.zarr");
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                await ExportSavedCameraImageAsync(review, canceled, new InlineProgress<(string Message, long, long?)>(update =>
                {
                    if (update.Message.StartsWith("Preserving Zarr label layers", StringComparison.Ordinal))
                        cancellation.Cancel();
                }), cancellation.Token, pyramidal: true);
                throw new Exception("Canceling during label replay published the mosaic.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Require(!Path.Exists(canceled) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "Canceling label replay left a published or staged dataset.");
            }
        }
        Require(original.SequenceEqual(Snapshot(partial)) && editedPyramid.SequenceEqual(Snapshot(pyramid)),
            "Resuming, exporting, or rebuilding changed a label layer in the source.");
        await CheckLegacyLabelReplayAsync(partial, directory, x, y + 4);
        Console.WriteLine("PASS Zarr label edits survived resume, flattening, pyramid creation and image-pyramid rebuild.");

        static async Task<byte> ReadLabelAsync(string path, int level, int x, int y)
        {
            using var reader = await OmeZarrReader.OpenAsync(path);
            var array = await reader.RootGroup.OpenArrayAsync($"{layer}/{level}");
            return (await array.ReadRegionAsync([0, 2, 0, y, x], [1, 3, 1, y + 1, x + 1])).Single();
        }

        static async Task CheckExactArraysAsync(string source, string destination)
        {
            var input = Path.Combine(source, "labels");
            var output = Path.Combine(destination, "labels");
            string[] inputArrays = Directory.GetDirectories(input, "*", System.IO.SearchOption.AllDirectories)
                .Where(path => File.Exists(Path.Combine(path, "zarr.json")) &&
                    (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(path, "zarr.json")))?["node_type"] == "array").ToArray();
            Require(inputArrays.Length > 0 && inputArrays.All(array =>
                Snapshot(array).SequenceEqual(Snapshot(Path.Combine(output, Path.GetRelativePath(input, array))))),
                "The resumed mosaic rewrote an existing label array's metadata or stored chunks.");
            var expected = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(source, layer, "zarr.json")));
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(destination, layer, "zarr.json")));
            Require(JsonNode.DeepEquals(expected?["attributes"], saved?["attributes"]), "Label colors or custom attributes changed.");
        }
    }

    private static async Task CheckTiffLabelRoundTripAsync(string source, string partialTiff, string completedTiff, string directory,
        int originalX, int originalY)
    {
        string restored = Path.Combine(directory, "labels-from-tiff.ome.zarr");
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(completedTiff), restored, null, CancellationToken.None, pyramidal: true);
        await CheckTiffMaskLabelsAsync(restored, pyramidal: true);
        using (var expected = await OmeZarrReader.OpenAsync(source))
        using (var result = await OmeZarrReader.OpenAsync(restored))
            foreach (string layer in new[] { "mask-1", "mask-2", "mask-3" })
            {
                var input = await expected.RootGroup.OpenArrayAsync($"labels/{layer}/0");
                var output = await result.RootGroup.OpenArrayAsync($"labels/{layer}/0");
                Require(input.Metadata.Shape.SequenceEqual(output.Metadata.Shape) && input.Metadata.DataType.TypeString == output.Metadata.DataType.TypeString,
                    "The TIFF round trip changed the label array dimensions or data type.");
                long[] start = new long[input.Metadata.Rank];
                byte[] original = await input.ReadRegionAsync(start, input.Metadata.Shape);
                byte[] copied = await output.ReadRegionAsync(start, output.Metadata.Shape);
                Require(original.SequenceEqual(copied), "A full-resolution label ID changed during a TIFF round trip.");
            }

        XDocument document;
        using (var tiff = Tiff.Open(partialTiff, "r")!)
            document = ReadOme(tiff);
        var root = document.Root!;
        var notes = ReadTiffMaskNotes(root);
        var added = root.Descendants(Ome + "Mask").Single(mask => Note(mask)["label-value"] == "7");
        added.SetAttributeValue("X", 274);
        added.SetAttributeValue("Y", 272);
        added.SetAttributeValue("TheC", 1);
        added.SetAttributeValue("FillColor", unchecked((int)0x21436500));
        added.SetAttributeValue("Text", "Edited in TIFF µm");
        var duplicate = new XElement(added);
        duplicate.SetAttributeValue("ID", "Shape:DuplicateLabel");
        duplicate.SetAttributeValue("X", 280);
        added.AddAfterSelf(duplicate);
        var deleted = root.Elements(Ome + "ROI").Single(roi =>
            roi.Descendants(Ome + "Mask").Any(mask => Note(mask)["layer"] == "mask-3"));
        string deletedId = (string)deleted.Attribute("ID")!;
        root.Element(Ome + "Image")!.Elements(Ome + "ROIRef")
            .Where(reference => (string?)reference.Attribute("ID") == deletedId).Remove();
        deleted.Remove();
        string editedTiff = Path.Combine(directory, "labels-edited-tiff.ome.tif");
        File.Copy(partialTiff, editedTiff);
        WriteDescription(editedTiff, document);
        var editedSnapshot = Snapshot(editedTiff);

        string reSaved = Path.Combine(directory, "labels-edited-resaved.ome.tif");
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(editedTiff), reSaved, null, CancellationToken.None, pyramidal: true);
        string resumed = Path.Combine(directory, "labels-edited-restored.ome.zarr");
        Require(await Microscope.ResumeSlideScanAsync(reSaved, resumed) == (resumed, 4, 4) &&
            await VerifySavedScanAsync(resumed) == (4, 0, null), "The TIFF with edited masks could not resume as Zarr.");
        using (var result = await OmeZarrReader.OpenAsync(resumed))
        {
            var group = await result.RootGroup.OpenGroupAsync("labels/mask-1");
            var attributes = group.Metadata.RawAttributes!.Value;
            var display = attributes.GetProperty("ome").GetProperty("image-label");
            var property = display.GetProperty("properties").EnumerateArray().Single(property => property.GetProperty("label-value").GetInt32() == 7);
            var color = display.GetProperty("colors").EnumerateArray().Single(color => color.GetProperty("label-value").GetInt32() == 7);
            Require(attributes.GetProperty("editedByTest").GetBoolean() &&
                property.GetProperty("name").GetString() == "Edited in TIFF µm" && property.GetProperty("kind").GetString() == "manual" &&
                color.GetProperty("rgba").EnumerateArray().Select(value => value.GetInt32()).SequenceEqual([33, 67, 101, 0]),
                "The TIFF round trip lost the edited name, opacity or original label properties.");
            for (int level = 0; level < 3; level++)
            {
                var array = await group.OpenArrayAsync(level.ToString(CultureInfo.InvariantCulture));
                int factor = 1 << level;
                Require(await Pixel(array, 2, originalX / factor, originalY / factor) == 0 &&
                    await Pixel(array, 1, 280 / factor, 272 / factor) == 7 &&
                    (level == 2 || await Pixel(array, 1, 274 / factor, 272 / factor) == 7),
                    "The moved and duplicated TIFF mask did not retain its label ID or edited channel.");
            }
            var emptied = await result.RootGroup.OpenArrayAsync("labels/mask-3/0");
            var data = await emptied.ReadRegionAsync(new long[emptied.Metadata.Rank], emptied.Metadata.Shape);
            Require(data.All(value => value == 0), "Deleting the final TIFF mask resurrected a label in the restored layer.");
        }
        Require(Snapshot(editedTiff).SequenceEqual(editedSnapshot), "TIFF label restoration changed the source.");

        // The first export preview stored the identity and palette on each mask, before the image had a layer grid record.
        var catalogues = root.Descendants(Ome + "MapAnnotation").Where(annotation =>
            (string?)annotation.Attribute("Namespace") == "https://biologytools.org/metadata/camera/zarr-label-layer/1").ToArray();
        var catalogueIds = catalogues.Select(annotation => (string?)annotation.Attribute("ID")).ToHashSet(StringComparer.Ordinal);
        root.Element(Ome + "Image")!.Elements(Ome + "AnnotationRef").Where(reference =>
            catalogueIds.Contains((string?)reference.Attribute("ID"))).Remove();
        catalogues.Remove();
        string legacyTiff = Path.Combine(directory, "labels-preview12.ome.tif");
        File.Copy(partialTiff, legacyTiff);
        WriteDescription(legacyTiff, document);
        string legacy = Path.Combine(directory, "labels-preview12.ome.zarr");
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(legacyTiff), legacy, null, CancellationToken.None, pyramidal: false);
        using (var result = await OmeZarrReader.OpenAsync(legacy))
            Require(await Pixel(await result.RootGroup.OpenArrayAsync("labels/mask-1/0"), 1, 274, 272) == 7,
                "An earlier TIFF export lost its original label ID or layer.");
        Console.WriteLine("PASS the TIFF round trip preserved label IDs, channels and colors, including moved, duplicated and deleted masks.");

        Dictionary<string, string> Note(XElement mask) => notes[(string)mask.Element(Ome + "AnnotationRef")!.Attribute("ID")!];

        static async Task<byte> Pixel(ZarrNET.Core.Zarr.ZarrArray array, int c, int x, int y) =>
            (await array.ReadRegionAsync([0, c, 0, y, x], [1, c + 1, 1, y + 1, x + 1])).Single();
    }

    private static async Task CheckSavedTiffMasksAsync(string source, string destination)
    {
        using var tiff = Tiff.Open(destination, "r") ?? throw new IOException("Cannot read TIFF mask export.");
        var root = ReadOme(tiff).Root!;
        var notes = ReadTiffMaskNotes(root);
        var imageRefs = root.Element(Ome + "Image")!.Elements(Ome + "ROIRef").Select(reference => (string?)reference.Attribute("ID"))
            .ToHashSet(StringComparer.Ordinal);
        Require(root.Elements(Ome + "ROI").All(roi => imageRefs.Contains((string?)roi.Attribute("ID"))) &&
            root.Descendants(Ome + "Line").Any(), "The TIFF image lost mask references or its editable vector ROI.");
        using var reader = await OmeZarrReader.OpenAsync(source);
        var catalogue = await reader.RootGroup.OpenGroupAsync("labels");
        foreach (var name in catalogue.Metadata.RawAttributes!.Value.GetProperty("ome").GetProperty("labels").EnumerateArray())
        {
            string layer = name.GetString()!;
            var group = await catalogue.OpenGroupAsync(layer);
            var array = await group.OpenArrayAsync("0");
            int height = (int)array.Metadata.Shape[3], width = (int)array.Metadata.Shape[4];
            var planes = new[] { new byte[width * height], new byte[width * height], new byte[width * height] };
            foreach (var mask in root.Descendants(Ome + "Mask"))
            {
                var refId = (string)mask.Element(Ome + "AnnotationRef")!.Attribute("ID")!;
                var note = notes[refId];
                if (note["layer"] != layer)
                    continue;
                int channel = (int)mask.Attribute("TheC")!;
                byte label = byte.Parse(note["label-value"], CultureInfo.InvariantCulture);
                Require(mask.Element(Ome + "Transform") == null && note["zarr-channel"] == channel.ToString(CultureInfo.InvariantCulture),
                    "The TIFF mask shifted a calibrated grid or changed its channel.");
                if (label == 7)
                    Require((int)mask.Attribute("FillColor")! == unchecked((int)0xfa641e7d) &&
                        (string?)mask.Attribute("Text") == "A manually added label", "The edited label lost its color or name.");

                int left = (int)(double)mask.Attribute("X")!, top = (int)(double)mask.Attribute("Y")!;
                int w = (int)(double)mask.Attribute("Width")!, h = (int)(double)mask.Attribute("Height")!;
                byte[] bitmap = Convert.FromBase64String(mask.Element(Ome + "BinData")!.Value);
                for (int i = 0; i < w * h; i++)
                {
                    if ((bitmap[i >> 3] & (0x80 >> (i & 7))) == 0)
                        continue;
                    int offset = (top + i / w) * width + left + i % w;
                    Require(planes[channel][offset] == 0, "One source label pixel was represented twice in its TIFF layer.");
                    planes[channel][offset] = label;
                }
            }
            for (int c = 0; c < planes.Length; c++)
            {
                var expected = await array.ReadRegionAsync([0, c, 0, 0, 0], [1, c + 1, 1, height, width]);
                Require(planes[c].SequenceEqual(expected), "The TIFF's editable mask pixels differ from the Zarr layer.");
            }
        }
        Console.WriteLine("PASS editable TIFF masks preserved every base label pixel and the edited label metadata.");
    }

    private static Dictionary<string, Dictionary<string, string>> ReadTiffMaskNotes(XElement root) =>
        root.Descendants(Ome + "MapAnnotation")
            .Where(item => (string?)item.Attribute("Namespace") == "https://biologytools.org/metadata/camera/zarr-label/1")
            .ToDictionary(item => (string)item.Attribute("ID")!, item => item.Element(Ome + "Value")!.Elements(Ome + "M")
                .ToDictionary(value => (string)value.Attribute("K")!, value => value.Value));

    private static async Task CheckSparseTiffLabelRoundTripAsync(string source, string directory)
    {
        string input = Path.Combine(directory, "sparse-label-source.ome.zarr");
        FileSystem.CopyDirectory(source, input);
        string metadataPath = Path.Combine(input, "zarr.json");
        var metadata = JsonNode.Parse(await File.ReadAllTextAsync(metadataPath))!;
        var imageDatasets = metadata["attributes"]!["ome"]!["multiscales"]![0]!["datasets"]!.AsArray();
        foreach (var dataset in imageDatasets)
        {
            var translation = dataset!["coordinateTransformations"]![1]!["translation"]!;
            translation[4] = translation[4]!.GetValue<double>() + 0.125;
            translation[3] = translation[3]!.GetValue<double>() - 0.5;
        }
        var firstReduction = imageDatasets[1]!["coordinateTransformations"]!;
        var reducedX = firstReduction[0]!["scale"]!;
        var reducedOffset = firstReduction[1]!["translation"]!;
        reducedX[4] = reducedX[4]!.GetValue<double>() * 1.05;
        reducedOffset[4] = reducedOffset[4]!.GetValue<double>() - 0.375;
        await File.WriteAllTextAsync(metadataPath, metadata.ToJsonString());

        string labels = Path.Combine(input, "labels");
        Directory.CreateDirectory(labels);
        const ulong fill = ulong.MaxValue;
        const ulong wide = ulong.MaxValue - 5;
        const int width = 530, height = 275, chunkSize = 16;
        const int zeroX = 514, zeroY = 10, wideX = 516, wideY = 12;
        const double scaleX = 0.31, scaleY = 0.43, originX = 25.125, originY = 31.75;
        await WriteJsonAsync(labels, new { ome = new { version = "0.5", labels = new[] { "nested/sparse", "holes" } } });
        foreach (string layer in new[] { "nested/sparse", "holes" })
        {
            string group = Path.Combine(labels, layer);
            bool showZero = layer == "nested/sparse";
            object[] colors = showZero ? [Color(fill, 0), Color(0, 173), Color(wide, 125)] : [Color(fill, 0), Color(wide, 125)];
            await WriteJsonAsync(group, new { ome = new Dictionary<string, object>
            {
                ["version"] = "0.5",
                ["multiscales"] = new[] { new
                {
                    axes = new[] { new { name = "x", type = "space", unit = "micrometer" },
                        new { name = "y", type = "space", unit = "micrometer" } },
                    datasets = new[] { new { path = "0", coordinateTransformations = new object[]
                    {
                        new { type = "scale", scale = new[] { scaleX, scaleY } },
                        new { type = "translation", translation = new[] { originX, originY } }
                    } } }
                } },
                ["image-label"] = new { version = "0.5", colors }
            } });
            string array = Path.Combine(group, "0");
            string tilePath = Path.Combine(array, "c", "32");
            Directory.CreateDirectory(tilePath);
            var data = new byte[chunkSize * chunkSize * sizeof(ulong)];
            data.AsSpan().Fill(255);
            SetValue(zeroX, zeroY, 0);
            SetValue(wideX, wideY, wide);
            await File.WriteAllBytesAsync(Path.Combine(tilePath, "0"), data);
            await File.WriteAllBytesAsync(Path.Combine(array, "zarr.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                zarr_format = 3, node_type = "array", shape = new[] { width, height }, data_type = "uint64", fill_value = fill,
                chunk_grid = new { name = "regular", configuration = new { chunk_shape = new[] { chunkSize, chunkSize } } },
                chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
                dimension_names = new[] { "x", "y" }, codecs = new[] { new { name = "bytes", configuration = new { endian = "little" } } }
            }));

            void SetValue(int x, int y, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(
                data.AsSpan(((x % chunkSize) * chunkSize + y) * sizeof(ulong)), value);
        }

        var snapshot = Snapshot(input);
        string tiffPath = Path.Combine(directory, "sparse-labels.ome.tif");
        string copied = Path.Combine(directory, "copied-labels.ome.zarr");
        string restored = Path.Combine(directory, "restored-labels.ome.zarr");
        var review = await OpenCameraReviewAsync(input);
        await ExportSavedCameraImageAsync(review, copied, null, CancellationToken.None, pyramidal: true);
        await ExportSavedCameraImageAsync(review, tiffPath, preservePyramid: true);
        XDocument ome;
        using (var tiff = OpenTiff(tiffPath))
            ome = ReadOme(tiff);
        var notes = ReadTiffMaskNotes(ome.Root!);
        var masks = ome.Descendants(Ome + "Mask").Select(mask =>
            (Mask: mask, Note: notes[(string)mask.Element(Ome + "AnnotationRef")!.Attribute("ID")!])).ToArray();
        Require(masks.Length == 4 && masks.All(item => item.Note["label-value"] != fill.ToString(CultureInfo.InvariantCulture)),
            "An invisible nonzero background generated TIFF masks or an explicit foreground sample was lost.");

        var visible = masks.Single(item => item.Note["layer"] == "nested/sparse" && item.Note["label-value"] == "0").Mask;
        var hidden = masks.Single(item => item.Note["layer"] == "holes" && item.Note["label-value"] == "0").Mask;
        Require(((int)visible.Attribute("FillColor")! & 255) == 173 && ((int)hidden.Attribute("FillColor")! & 255) == 0,
            "The TIFF masks did not distinguish visible and transparent zero samples.");
        var stage = ome.Descendants(Ome + "StageLabel").Single();
        var pixels = ome.Descendants(Ome + "Pixels").Single();
        double pixelX = (double)pixels.Attribute("PhysicalSizeX")!, pixelY = (double)pixels.Attribute("PhysicalSizeY")!;
        var transform = visible.Element(Ome + "Transform")!;
        var expectedOrigin = imageDatasets[0]!["coordinateTransformations"]![1]!["translation"]!;
        Require((string?)pixels.Attribute("PhysicalSizeXUnit") == "µm" &&
            (double)stage.Attribute("X")! == expectedOrigin[4]!.GetValue<double>() &&
            (double)stage.Attribute("Y")! == expectedOrigin[3]!.GetValue<double>() &&
            Math.Abs((double)transform.Attribute("A00")! * pixelX - scaleX) < 1e-10 &&
            Math.Abs((double)transform.Attribute("A11")! * pixelY - scaleY) < 1e-10 &&
            Math.Abs((double)stage.Attribute("X")! + (double)visible.Attribute("X")! * pixelX - (originX + zeroX * scaleX)) < 1e-10 &&
            Math.Abs((double)stage.Attribute("Y")! + (double)visible.Attribute("Y")! * pixelY - (originY + zeroY * scaleY)) < 1e-10,
            "The TIFF shifted the overlay's independent micron grid.");

        var tiffReview = await OpenCameraReviewAsync(tiffPath);
        Require(await MatchCopyResolutionAsync(review, tiffReview, 1) == 1,
            "The saved OME-TIFF mosaic lost its shifted and anisotropic reduced grid.");
        await ExportSavedCameraImageAsync(tiffReview, restored, null, CancellationToken.None, pyramidal: true);
        Require(await MatchCopyResolutionAsync(review, await OpenCameraReviewAsync(restored), 1) == 1,
            "The mosaic round trip changed its native reduced grid.");
        await using (var restoredReader = await OmeZarrReader.OpenAsync(restored))
        {
            var restoredDatasets = restoredReader.RootGroup.Metadata.RawAttributes!.Value
                .GetProperty("ome").GetProperty("multiscales")[0].GetProperty("datasets");
            var translation = restoredDatasets[0].GetProperty("coordinateTransformations")[1].GetProperty("translation");
            Require(translation[4].GetDouble() == expectedOrigin[4]!.GetValue<double>() &&
                translation[3].GetDouble() == expectedOrigin[3]!.GetValue<double>(),
                "The mosaic round trip moved the full-resolution grid in microns.");
        }
        foreach (string destination in new[] { copied, restored })
        {
            using var reader = await OmeZarrReader.OpenAsync(destination);
            foreach (string layer in new[] { "nested/sparse", "holes" })
            {
                string key = $"labels/{layer}";
                for (int level = 0; level < 3; level++)
                {
                    int factor = 1 << level;
                    var array = await reader.RootGroup.OpenArrayAsync($"{key}/{level}");
                    Require(array.Metadata.DataType.TypeString == "uint64" && array.Metadata.Shape.SequenceEqual(
                        new long[] { (width + factor - 1) / factor, (height + factor - 1) / factor }) &&
                        await SampleAsync(array, 0, 0) == fill && await SampleAsync(array, wideX / factor, wideY / factor) == wide &&
                        (level == 2 || await SampleAsync(array, zeroX / factor, zeroY / factor) == 0),
                        "Zarr export changed the independent extent, exact wide label, explicit zero or sparse fill.");
                    string chunks = Path.Combine(destination, key, level.ToString(CultureInfo.InvariantCulture), "c");
                    Require(Directory.EnumerateFiles(chunks, "*", System.IO.SearchOption.AllDirectories).Count() == 1,
                        "Zarr export stored tiles containing only the implicit fill.");
                }
            }
        }
        Require(Snapshot(input).SequenceEqual(snapshot), "Exporting sparse TIFF labels changed the source.");
        Console.WriteLine("PASS TIFF preserved sparse wide labels, their independent micron grid, and visible or transparent zero.");

        static object Color(ulong id, int alpha) => new Dictionary<string, object>
        {
            ["label-value"] = id, ["rgba"] = new[] { 10, 20, 30, alpha }
        };

        static Task WriteJsonAsync(string group, object attributes)
        {
            Directory.CreateDirectory(group);
            return File.WriteAllBytesAsync(Path.Combine(group, "zarr.json"), JsonSerializer.SerializeToUtf8Bytes(new
                { zarr_format = 3, node_type = "group", attributes }));
        }

        static async Task<ulong> SampleAsync(ZarrNET.Core.Zarr.ZarrArray array, int x, int y) =>
            BinaryPrimitives.ReadUInt64LittleEndian(await array.ReadRegionAsync([x, y], [x + 1, y + 1]));
    }

    private static async Task CheckLegacyLabelReplayAsync(string source, string directory, int x, int y)
    {
        string partial = Path.Combine(directory, "legacy-labels.ome.zarr");
        Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(source, partial);
        string labels = Path.Combine(partial, "labels");
        Directory.Delete(labels, recursive: true);
        string group = Path.Combine(labels, "nested", "legacy");
        string array = Path.Combine(group, "0");
        Directory.CreateDirectory(array);
        const string v2Group = """{"zarr_format":2}""";
        await File.WriteAllTextAsync(Path.Combine(labels, ".zgroup"), v2Group);
        await File.WriteAllTextAsync(Path.Combine(labels, ".zattrs"), """{"labels":["nested/legacy"]}""");
        await File.WriteAllTextAsync(Path.Combine(group, ".zgroup"), v2Group);
        long[] shape;
        using (var reader = await OmeZarrReader.OpenAsync(partial))
            shape = (await reader.RootGroup.OpenArrayAsync("0")).Metadata.Shape;
        await File.WriteAllTextAsync(Path.Combine(group, ".zattrs"), """
            {"multiscales":[{"version":"0.4","axes":[{"name":"x","type":"space","unit":"micrometer"},{"name":"y","type":"space","unit":"micrometer"}],
            "datasets":[{"path":"0","coordinateTransformations":[{"type":"scale","scale":[0.25,0.2]},{"type":"translation","translation":[12.5,23.5]}]}]}],
            "image-label":{"version":"0.4","colors":[{"label-value":511,"rgba":[9,10,11,190]},{"label-value":0,"rgba":[10,20,30,160]}]}}
            """);
        await File.WriteAllTextAsync(Path.Combine(array, ".zarray"), JsonSerializer.Serialize(new
        {
            zarr_format = 2,
            shape = new[] { shape[4], shape[3] },
            chunks = new[] { 8, 8 },
            dtype = ">u2",
            compressor = (object?)null,
            fill_value = 17,
            order = "C",
            filters = (object?)null,
            dimension_separator = "."
        }));
        var data = new byte[8 * 8 * 2];
        for (int i = 0; i < data.Length; i += 2)
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(i), 17);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(((x % 8) * 8 + y % 8) * 2), 511);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan((((x + 1) % 8) * 8 + y % 8) * 2), 0);
        await File.WriteAllBytesAsync(Path.Combine(array, $"{x / 8}.{y / 8}"), data);
        const decimal repackedChunkBytes = 256m * 256 * sizeof(ushort);
        decimal annotationEstimate = await EstimateResumeAnnotationBytesAsync(partial);
        Require(annotationEstimate >= repackedChunkBytes && annotationEstimate < 2 * repackedChunkBytes,
            "The annotation estimate used the small legacy chunk size or counted unstored label chunks.");
        string destination = Path.Combine(directory, "legacy-labels-pyramid.ome.zarr");
        var legacyReview = await OpenCameraReviewAsync(partial);
        await ExportSavedCameraImageAsync(legacyReview, destination, null, CancellationToken.None, pyramidal: true);
        await CheckExportAnnotationEstimateAsync(legacyReview, destination, zarr: true, pyramidal: true);
        using var output = await OmeZarrReader.OpenAsync(destination);
        var outputGroup = await output.RootGroup.OpenGroupAsync("labels/nested/legacy");
        var ome = outputGroup.Metadata.RawAttributes!.Value.GetProperty("ome");
        Require(ome.GetProperty("image-label").GetProperty("source").GetProperty("image").GetString() == "../../../" &&
            ome.GetProperty("image-label").GetProperty("colors")[0].GetProperty("rgba")[3].GetInt32() == 190,
            "The nested legacy label lost its parent image link or color.");
        for (int level = 0; level < 3; level++)
        {
            var levelArray = await outputGroup.OpenArrayAsync(level.ToString(CultureInfo.InvariantCulture));
            int sx = x >> level, sy = y >> level;
            var sample = await levelArray.ReadRegionAsync([sx, sy], [sx + 1, sy + 1]);
            var fill = await levelArray.ReadRegionAsync([0, 0], [1, 1]);
            Require(levelArray.Metadata.ZarrVersion == 3 && BinaryPrimitives.ReadUInt16LittleEndian(sample) == 511 &&
                BinaryPrimitives.ReadUInt16LittleEndian(fill) == 17, "The v2 label lost a pixel, its data type, or its fill value.");
        }
        string tiffPath = Path.Combine(directory, "legacy-labels.ome.tif");
        await ExportSavedCameraImageAsync(legacyReview, tiffPath, null, CancellationToken.None, pyramidal: false);
        await CheckExportAnnotationEstimateAsync(legacyReview, tiffPath, zarr: false, pyramidal: false);
        using var tiff = Tiff.Open(tiffPath, "r")!;
        var root = ReadOme(tiff).Root!;
        var notes = ReadTiffMaskNotes(root);
        var mask = root.Descendants(Ome + "Mask").Single(shape =>
            notes[(string)shape.Element(Ome + "AnnotationRef")!.Attribute("ID")!]["label-value"] == "511");
        var stage = root.Descendants(Ome + "StageLabel").Single();
        var pixels = root.Descendants(Ome + "Pixels").Single();
        double pixelX = (double)pixels.Attribute("PhysicalSizeX")!, pixelY = (double)pixels.Attribute("PhysicalSizeY")!;
        var transform = mask.Element(Ome + "Transform")!;
        Require(mask.Attribute("TheC") == null && (string?)stage.Attribute("XUnit") == "µm" &&
            Math.Abs((double)transform.Attribute("A00")! * pixelX - 0.25) < 1e-10 &&
            Math.Abs((double)transform.Attribute("A11")! * pixelY - 0.2) < 1e-10 &&
            Math.Abs((double)stage.Attribute("X")! + (double)mask.Attribute("X")! * pixelX - (12.5 + x * 0.25)) < 1e-10 &&
            Math.Abs((double)stage.Attribute("Y")! + (double)mask.Attribute("Y")! * pixelY - (23.5 + y * 0.2)) < 1e-10 &&
            Convert.FromBase64String(mask.Element(Ome + "BinData")!.Value).SequenceEqual([(byte)0x80]) &&
            root.Descendants(Ome + "Mask").Any(shape =>
                notes[(string)shape.Element(Ome + "AnnotationRef")!.Attribute("ID")!]["label-value"] == "17"),
            "The TIFF mask lost the transposed v2 label's physical position, spacing, broadcast channels, or fill label.");
        string restored = Path.Combine(directory, "legacy-labels-restored.ome.zarr");
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(tiffPath), restored, null, CancellationToken.None, pyramidal: true);
        using var roundTrip = await OmeZarrReader.OpenAsync(restored);
        for (int level = 0; level < 3; level++)
        {
            string key = $"labels/nested/legacy/{level}";
            var expected = await output.RootGroup.OpenArrayAsync(key);
            var copied = await roundTrip.RootGroup.OpenArrayAsync(key);
            var before = await expected.ReadRegionAsync([0, 0], expected.Metadata.Shape);
            var after = await copied.ReadRegionAsync([0, 0], copied.Metadata.Shape);
            var arrayMetadata = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(restored, key, "zarr.json")));
            Require(before.SequenceEqual(after) && (int?)arrayMetadata?["fill_value"] == 17 &&
                copied.Metadata.DataType.TypeString == "uint16", "The calibrated v2 label lost pixels, data type or fill during a TIFF round trip.");
        }
        Console.WriteLine("PASS nested big-endian Zarr v2 labels preserved their full grid, visible zero and nonzero fill through TIFF.");
    }

    private static async Task CheckTiffMaskLabelsAsync(string path, bool pyramidal)
    {
        await using var reader = await OmeZarrReader.OpenAsync(path);
        var image = reader.RootGroup.Metadata.RawAttributes!.Value.GetProperty("ome").GetProperty("multiscales")[0];
        var catalogue = await reader.RootGroup.OpenGroupAsync("labels");
        var labels = catalogue.Metadata.RawAttributes!.Value.GetProperty("ome").GetProperty("labels").EnumerateArray().ToArray();
        Require(labels.Length == 3, "The overlapping masks were merged or omitted.");
        var imageLevels = image.GetProperty("datasets");
        Require((imageLevels.GetArrayLength() > 1) == pyramidal, "The parent mosaic did not have the requested layout.");
        for (int mask = 0; mask < labels.Length; mask++)
        {
            var group = await catalogue.OpenGroupAsync(labels[mask].GetString()!);
            var ome = group.Metadata.RawAttributes!.Value.GetProperty("ome");
            var label = ome.GetProperty("multiscales")[0];
            var labelLevels = label.GetProperty("datasets");
            Require(JsonElement.DeepEquals(image.GetProperty("axes"), label.GetProperty("axes")) &&
                JsonElement.DeepEquals(imageLevels, labelLevels) &&
                (ome.GetProperty("image-label").GetProperty("source").GetProperty("image").GetString() == "../../"),
                "The label axes or transforms do not match the parent calibration in microns.");
            if (mask == 0)
                Require(ome.GetProperty("image-label").GetProperty("colors")[0].GetProperty("rgba").EnumerateArray()
                    .Select(value => value.GetInt32()).SequenceEqual([52, 106, 176, 160]), "The mask's fill color changed.");

            for (int level = 0; level < labelLevels.GetArrayLength(); level++)
            {
                string key = labelLevels[level].GetProperty("path").GetString()!;
                var array = await group.OpenArrayAsync(key);
                var parent = await reader.RootGroup.OpenArrayAsync(key);
                Require(array.Metadata.Shape.SequenceEqual(parent.Metadata.Shape), "A label level did not match the parent raster or channels.");
                int factor = 1 << level;
                for (int c = 0; c < 3; c++)
                {
                    byte[] data = await array.ReadRegionAsync([0, c, 0, 0, 0], [1, c + 1, 1, 24, 24]);
                    var expected = new byte[24 * 24];
                    for (int y = 0; y < 24; y++)
                    for (int x = 0; x < 24; x++)
                    {
                        int px = x * factor, py = y * factor;
                        bool inside = mask switch
                        {
                            0 => px is >= 17 and <= 20 && py is 9 or 12,
                            1 => c == 1 && px is >= 17 and <= 19 && py is >= 9 and <= 13 &&
                                "101101000111011"[(19 - px) * 5 + py - 9] == '1',
                            _ => c == 2 && ((py == 1 && px is 1 or 3) || (py == 2 && px == 1))
                        };
                        expected[y * 24 + x] = inside ? (byte)1 : (byte)0;
                    }
                    Require(data.SequenceEqual(expected), $"Mask {mask + 1} shifted or changed at level {level}, channel {c}.");
                }
            }
        }
        Console.WriteLine($"PASS TIFF raster masks became separate aligned {(pyramidal ? "pyramidal" : "flat")} NGFF label layers.");
    }

    private static async Task CheckMosaicTiffRoisAsync(string source, string destination)
    {
        string sidecar = Path.Combine(source, BioLib.Zarr.RoiFileName);
        using var tiff = Tiff.Open(destination, "r") ?? throw new IOException("Cannot read the completed OME-TIFF.");
        var root = ReadOme(tiff).Root!;
        var image = root.Element(Ome + "Image")!;
        var rois = root.Elements(Ome + "ROI").ToArray();
        var stored = root.Descendants(XName.Get("EditableRois", "https://biologytools.org/metadata/camera/editable-rois/1")).SingleOrDefault();
        if (!File.Exists(sidecar))
        {
            Require(stored == null && rois.Length == 0, "Resume added ROIs to a scan without saved annotations.");
            return;
        }

        byte[] expected = await File.ReadAllBytesAsync(sidecar);
        Require(stored != null && Convert.FromBase64String(stored.Value).SequenceEqual(expected),
            "The OME-TIFF did not preserve the exact editable sidecar.");
        Require(image.Elements(Ome + "ROIRef").Select(reference => (string?)reference.Attribute("ID"))
            .SequenceEqual(rois.Select(roi => (string?)roi.Attribute("ID"))), "The TIFF image did not reference all ROI groups.");

        if (Encoding.UTF8.GetString(expected).Contains("Line in µm", StringComparison.Ordinal))
        {
            var line = rois.SelectMany(roi => roi.Descendants(Ome + "Line"))
                .Single(shape => (string?)shape.Attribute("Text") == "Line in µm");
            Require((double)line.Attribute("X1")! == 13.25 && (double)line.Attribute("Y1")! == 7.5 &&
                (double)line.Attribute("X2")! == 29.5 && (double)line.Attribute("Y2")! == 19.25 &&
                (int)line.Attribute("TheC")! == 1 && (int)line.Attribute("TheZ")! == 0 &&
                (int)line.Attribute("TheT")! == 0 && (int)line.Attribute("StrokeColor")! == 0x14283cff &&
                (double)line.Attribute("StrokeWidth")! == 1.25, "The OME-TIFF line lost its geometry, style or plane.");
            var label = rois.SelectMany(roi => roi.Descendants(Ome + "Label")).Single();
            Require(Math.Abs((double)label.Attribute("X")! - 13.25) < 1e-10 &&
                Math.Abs((double)label.Attribute("Y")! - 7.5) < 1e-10 &&
                (string?)label.Attribute("Text") == "Anchor µm", "The OME-TIFF label moved on the calibrated micron grid.");
            var polygon = rois.SelectMany(roi => roi.Descendants(Ome + "Polygon")).Single();
            Require((string?)polygon.Attribute("Points") == "13.25,7.5 29.5,19.25 13.25,19.25" &&
                polygon.Parent!.Elements(Ome + "Line").Single() == line, "The OME-TIFF polygon lost its vertices or group.");
        }
        Console.WriteLine("PASS OME-TIFF retained the exact editable ROI sidecar and linked OME shapes.");
    }

    private static async Task CheckResumedSlideScansAsync(string output)
    {
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        var replayType = typeof(Microscope).Assembly.GetType("BioImager.CameraMosaicReplay", throwOnError: true)!;
        var takeSlide = typeof(Microscope).GetMethod("TakeSlideAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var resume = typeof(Microscope).GetMethod("ResumeSlideScanAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var area = new RectangleD(12.5, 23.5, 350.25, 250.5);
        (int Row, int Column)[] order = [(0, 0), (0, 1), (0, 2), (1, 2), (1, 1), (1, 0), (2, 0), (2, 1), (2, 2)];
        foreach (bool zarr in new[] { false, true })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, $"resume-slide-{zarr}")).FullName;
            string extension = zarr ? ".ome.zarr" : ".ome.tif";
            string partial = Path.Combine(directory, "partial" + extension);
            using var finish = new CancellationTokenSource();
            SetFocusMarker(camera, 0);
            var beforeScan = DateTimeOffset.UtcNow;
            var partialProgress = new InlineProgress<int>(captured =>
            {
                SetFocusMarker(camera, captured);
                if (captured == 4)
                    finish.Cancel();
            });
            var partialCapture = (Task<(string Path, int CapturedTiles, int PlannedTiles)?>)takeSlide.Invoke(null,
                [partial, area, 0, 45d, true, partialProgress, CancellationToken.None, null, finish.Token, 17.25d, null])!;
            var stopped = await partialCapture;
            Require(stopped == (partial, 4, 9), "The resume fixture did not contain four fields.");
            await CheckAcquisitionStartAsync(partial, beforeScan, DateTimeOffset.UtcNow);
            DateTimeOffset originalStart = ReadStoredAcquisitionStart(partial);
            string rememberedPartial = ReadRememberedSlideScan(partial, partial: true, zarr);
            var partialReview = await OpenCameraReviewAsync(rememberedPartial);
            Require(HasPartialSlideScan(partialReview),
                "Camera Review did not offer resume for a partial scan with its acquisition plan.");
            object replay = Activator.CreateInstance(replayType, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [partialReview], null)!;
            var fieldStarts = order.Take(4).Select(cell => ReadFieldAcquisitionStart(partialReview, cell.Row, cell.Column)).ToArray();
            Require(fieldStarts[0] == originalStart && fieldStarts.All(start => start >= originalStart),
                "The partial scan did not save its original field acquisition times.");
            var storage = await EstimateResumeStorageAsync(partial, zarr);
            const decimal tileBytes = 256 * 256 * 2 * Channels;
            const decimal zarrBytes = 13 * tileBytes + 176 * 157 * 2 * Channels;
            Require(storage == (zarr ? (zarrBytes, zarrBytes) : (14 * tileBytes, 23 * tileBytes)),
                "Resume storage did not include already acquired fields, the pyramid, or staging space.");
            Require(await EstimateResumeStorageAsync(partial, !zarr) ==
                (zarr ? (14 * tileBytes, 23 * tileBytes) : (zarrBytes, zarrBytes)),
                "The resume storage estimate did not follow the alternate output format.");
            var exportStorage = await EstimateImageExportStorageAsync(partialReview);
            decimal partialZarrBytes = zarr ? 10 * tileBytes + 176 * 157 * 2 * Channels : 11 * tileBytes + 175 * 156 * 2 * Channels;
            Require(exportStorage == ((14 * tileBytes, 16 * tileBytes), (partialZarrBytes, partialZarrBytes)),
                "The partial mosaic export estimate did not deduplicate chunk boundaries or count the TIFF staging peak.");
            Require(await EstimateImageExportStorageAsync(partialReview, pyramidal: false)
                == ((9 * tileBytes, 16 * tileBytes), (7 * tileBytes, 7 * tileBytes)),
                "The flat mosaic estimate kept pyramid storage or omitted the TIFF staging space.");
            Require((await EstimateImageExportStorageAsync(partialReview, preservePyramid: true)).Tiff
                == (14 * tileBytes, 16 * tileBytes),
                "The preserved TIFF mosaic estimate did not include both the native levels and the base staging peak.");
            var originals = Snapshot(partial);
            Require(await VerifySavedPyramidAsync(partial) == (2 * Channels, 0, null),
                "A stopped scan did not verify its reduced levels including the uncaptured area.");
            if (!zarr)
            {
                string nativeCopy = Path.Combine(output, "partial-native-pyramid.ome.zarr");
                await ExportSavedCameraImageAsync(partialReview, nativeCopy);
                var copiedReview = await OpenCameraReviewAsync(nativeCopy);
                const BindingFlags NativeMetadata = BindingFlags.Instance | BindingFlags.NonPublic;
                var sourcePyramid = partialReview.GetType().GetProperty("PyramidChecksums", NativeMetadata)!.GetValue(partialReview);
                var copiedPyramid = copiedReview.GetType().GetProperty("PyramidChecksums", NativeMetadata)!.GetValue(copiedReview);
                Require(JsonSerializer.Serialize(sourcePyramid) == JsonSerializer.Serialize(copiedPyramid) &&
                    await VerifySavedScanAsync(nativeCopy) == (4, 0, null) && await VerifySavedPyramidAsync(nativeCopy) == (2 * Channels, 0, null),
                    "The copied mosaic changed a captured field, native pyramid dimensions, or reduced pixels.");
            }
            if (zarr)
            {
                decimal estimate = await EstimatePyramidRebuildBytesAsync(partial);
                const decimal reducedBytes = (512 * 512 + 176 * 157) * 2 * Channels;
                Require(estimate == ReadStoredZarrBaseBytes(partial) + reducedBytes,
                    "The rebuild estimate did not include stored base chunks, the field log and padded reduced levels.");
            }
            string copy = Path.Combine(output, $"partial-rebuilt-{zarr}" + extension);
            var rebuildUpdates = new List<(string Message, long Completed, long? Total)>();
            await RebuildSavedPyramidAsync(partial, copy, new InlineProgress<(string, long, long?)>(rebuildUpdates.Add));
            CheckRebuildProgress(rebuildUpdates, "Checking full-resolution pixels", 701L * 627 * Channels);
            Require(await VerifySavedScanAsync(copy) == (4, 0, null) && await VerifySavedPyramidAsync(copy) == (2 * Channels, 0, null)
                && originals.SequenceEqual(Snapshot(partial)) && ReadStoredAcquisitionStart(copy) == originalStart,
                "Rebuilding a partial scan changed the source, coverage, acquisition time or pyramid checksums.");
            if (zarr)
            {
                string filled = Path.Combine(partial, "0", "c", "0", "0", "0", "0", "0");
                string uncaptured = Path.Combine(partial, "0", "c", "0", "0", "0", "2", "0");
                Directory.CreateDirectory(Path.GetDirectoryName(uncaptured)!);
                File.Copy(filled, uncaptured);
                try
                {
                    Require(await VerifySavedScanAsync(partial) == (4, 0, null), "The test chunk overlapped the captured field checksums.");
                    await CheckRebuildRefusesDamagedBaseAsync(partial, Path.Combine(output, "unexpected-uncaptured-copy.ome.zarr"));
                }
                finally
                {
                    File.Delete(uncaptured);
                }
            }
            var verifiedCounts = new List<int>();
            Microscope.Stage.SetPosition(6.5, 7.25);
            Microscope.Focus.SetFocus(30);
            Require(await VerifySavedScanAsync(partial, new InlineProgress<int>(verifiedCounts.Add)) == (4, 0, null)
                && verifiedCounts.SequenceEqual([1, 2, 3, 4]) && Microscope.GetFocus() == 30
                && Microscope.Stage.GetPosition(false).X == 6.5 && Microscope.Stage.GetPosition(false).Y == 7.25,
                "Verification did not check exactly the four saved fields without moving the microscope.");
            using (var stopVerification = new CancellationTokenSource())
            {
                try
                {
                    await VerifySavedScanAsync(partial, new InlineProgress<int>(_ => stopVerification.Cancel()), stopVerification.Token);
                    throw new Exception("A verification ignored its cancellation token.");
                }
                catch (OperationCanceledException) when (stopVerification.IsCancellationRequested)
                {
                    Require(originals.SequenceEqual(Snapshot(partial)), "Canceling verification modified the scan.");
                }
            }
            await CheckDamagedSlidePixelsAsync(partial, directory, zarr);
            if (zarr)
                await CheckLegacySlideChecksumsAsync(partial, Path.Combine(output, "resumed-legacy-checksums.ome.zarr"));
            Require(originals.SequenceEqual(Snapshot(partial)), "Integrity checks modified the original scan.");
            try
            {
                await Microscope.ResumeSlideScanAsync(partial, partial);
                throw new Exception("A resume accepted the source as its output path.");
            }
            catch (IOException ex) when (ex.Message.Contains("already exists"))
            {
                Require(originals.SequenceEqual(Snapshot(partial)), "Rejecting the source as an output changed its bytes.");
            }

            string aborted = Path.Combine(directory, "stopped-while-copying" + extension);
            using var stopCopying = new CancellationTokenSource();
            var exposureReadbacks = new List<(double Requested, double Applied)>();
            Action<double, double> reportExposure = (requested, applied) =>
            {
                VerifyMosaicStaging(directory, zarr);
                exposureReadbacks.Add((requested, applied));
            };
            Microscope.SetCameraExposureMilliseconds(28.5);
            var copyStopped = await ResumeWithSavedExposureAsync(aborted,
                new InlineProgress<int>(_ => stopCopying.Cancel()), stopCopying.Token);
            Require(copyStopped == null && !File.Exists(aborted) && !Directory.Exists(aborted)
                && Microscope.GetCameraExposureMilliseconds() == 28.5 && exposureReadbacks.Count == 0,
                "Stopping before the first new capture changed exposure or created a duplicate partial scan.");

            string incompatible = Path.Combine(directory, "incompatible" + extension);
            var objective = Microscope.Objectives.List[0];
            double previousWidth = objective.ViewWidth;
            objective.ViewWidth += 1;
            try
            {
                await Microscope.ResumeSlideScanAsync(partial, incompatible);
                throw new Exception("A changed objective calibration was accepted on resume.");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("objective calibration"))
            {
                Require(!File.Exists(incompatible) && !Directory.Exists(incompatible), "A mismatched scan published an output.");
            }
            finally
            {
                objective.ViewWidth = previousWidth;
            }

            string completed = Path.Combine(directory, "resumed" + extension);
            Microscope.Stage.SetPosition(6.5, 7.25);
            Microscope.Focus.SetFocus(30);
            Microscope.SetCameraExposureMilliseconds(28.5);
            var visits = new List<PointD>();
            SetFocusMarker(camera, 4);
            var beforeResume = DateTimeOffset.UtcNow;
            var progress = new InlineProgress<int>(captured =>
            {
                var stage = Microscope.Stage.GetPosition(false);
                if (captured <= 4)
                    Require(stage.X == 6.5 && stage.Y == 7.25 && Microscope.GetFocus() == 30
                        && Microscope.GetCameraExposureMilliseconds() == 28.5 && exposureReadbacks.Count == 0,
                        "The microscope moved or changed exposure while reading an already acquired field.");
                else
                {
                    visits.Add(stage);
                    Require(Microscope.GetFocus() == 45, "Resume did not restore the saved focus before capturing the missing field.");
                    SetFocusMarker(camera, captured);
                }
            });
            var result = zarr
                ? await ResumeWithSavedExposureAsync(completed, progress, CancellationToken.None)
                : await Microscope.ResumeSlideScanAsync(rememberedPartial, completed, progress);
            Require(zarr ? exposureReadbacks.SequenceEqual([(17.25, 17.25)]) : exposureReadbacks.Count == 0,
                "Resume reported an exposure during copy or skipped the selected exposure readback.");
            Require(result == (completed, 9, 9) && visits.Count == 5 && visits.Zip(order.Skip(4)).All(pair =>
                Math.Abs(pair.First.X - (area.X + pair.Second.Column * 150.5)) < 1e-8
                && Math.Abs(pair.First.Y - (area.Y + pair.Second.Row * 102.8)) < 1e-8),
                "Resume did not visit only the missing fields in serpentine order.");
            Require(await VerifySavedScanAsync(completed) == (9, 0, null), "A complete resumed scan failed standalone verification.");
            Require(await VerifySavedPyramidAsync(completed) == (2 * Channels, 0, null), "A resumed scan did not verify its reduced levels.");
            Require(originals.SequenceEqual(Snapshot(partial)) && Directory.EnumerateFileSystemEntries(directory).Count() == 2,
                "Resume changed the original scan or left temporary data.");
            var review = await OpenCameraReviewAsync(ReadRememberedSlideScan(completed, partial: false, zarr));
            Require(!HasPartialSlideScan(review), "Camera Review offered resume for a completed scan.");
            decimal completeZarrBytes = zarr ? zarrBytes : 13 * tileBytes + 175 * 156 * 2 * Channels;
            Require(await EstimateImageExportStorageAsync(review) == ((14 * tileBytes, 18 * tileBytes), (completeZarrBytes, completeZarrBytes)),
                "The complete mosaic export estimate did not include every pyramid tile, chunk and staging byte.");
            const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
            var mosaic = review.GetType().GetProperty("Mosaic", Internal)!.GetValue(review)!;
            var fieldAt = mosaic.GetType().GetMethod("FieldAt", Internal, null, [typeof(int), typeof(int)], null)!;
            Require(ReadStoredAcquisitionStart(completed) == originalStart, "Resuming a scan reset its start time.");
            string metadataPath = Path.Combine(directory, "resumed-metadata.csv");
            await ExportCameraMetadataAsync(review, metadataPath);
            var metadataRows = ReadAcquisitionMetadata(metadataPath);
            Require(metadataRows.Count == order.Length * Channels, "The resumed mosaic CSV did not include every field and channel.");
            for (int i = 0; i < order.Length; i++)
            {
                var cell = order[i];
                var pixel = new Point(cell.Column * CameraWidth, cell.Row * CameraHeight);
                var (image, read) = await RenderCameraRegionAsync(review, 0, 1, 0, new Rectangle(pixel, new Size(1, 1)));
                using (image)
                    Require(read(pixel).First == FocusMarker(i, 1), "An original or resumed field contains the wrong samples.");
                var metadata = fieldAt.Invoke(mosaic, [cell.Row, cell.Column])!;
                var exposures = (double?[])metadata.GetType().GetProperty("ExposureSeconds")!.GetValue(metadata)!;
                Require(exposures.Length == Channels && exposures.All(exposure => exposure == (i < 4 || zarr ? 17.25 : 28.5) / 1000),
                    "Resume changed the exposure records of copied fields or failed to record new exposures.");
                double? requestedExposure = (double?)metadata.GetType().GetProperty("RequestedExposureMilliseconds")!.GetValue(metadata);
                Require(requestedExposure == (i < 4 || zarr ? 17.25 : (double?)null),
                    "Resume lost the exposure requested for a copied or newly captured field.");
                Require(metadataRows.Skip((cell.Row * 3 + cell.Column) * Channels).Take(Channels).All(row =>
                    double.Parse(row[10], CultureInfo.InvariantCulture) == (i < 4 || zarr ? 17.25 : 28.5)
                    && row[14] == (i < 4 || zarr ? "17.25" : "") && row[15] == ""),
                    "The resumed mosaic CSV did not preserve the measured and optional requested exposures for a field.");
                var acquisitionStart = ReadFieldAcquisitionStart(review, cell.Row, cell.Column);
                Require(i < 4 ? acquisitionStart == fieldStarts[i] : acquisitionStart >= beforeResume && acquisitionStart <= DateTimeOffset.UtcNow,
                    "Resume changed an original field timestamp or failed to timestamp a new field.");
            }

            string convertedPath = Path.Combine(directory, zarr ? "resumed-other.ome.tif" : "resumed-other.ome.zarr");
            var beforeCopy = new PointD(6.5, 7.25);
            Microscope.Stage.SetPosition(beforeCopy.X, beforeCopy.Y);
            Microscope.Focus.SetFocus(30);
            SetFocusMarker(camera, 4);
            var convertedVisits = new List<PointD>();
            var convertProgress = new InlineProgress<int>(captured =>
            {
                var position = Microscope.Stage.GetPosition(false);
                if (captured <= 4)
                    Require(position.X == beforeCopy.X && position.Y == beforeCopy.Y && Microscope.GetFocus() == 30,
                        "Changing the output format moved the microscope while copying saved fields.");
                else
                {
                    convertedVisits.Add(position);
                    SetFocusMarker(camera, captured);
                }
            });
            var converted = await Microscope.ResumeSlideScanAsync(rememberedPartial, convertedPath, convertProgress);
            Require(converted == (convertedPath, 9, 9) && convertedVisits.SequenceEqual(visits) &&
                (zarr ? File.Exists(convertedPath) : Directory.Exists(convertedPath)) &&
                originals.SequenceEqual(Snapshot(partial)),
                "Cross-format resume acquired the wrong fields, wrote the wrong format, or changed the source.");
            Require(await VerifySavedScanAsync(convertedPath) == (9, 0, null) &&
                await VerifySavedPyramidAsync(convertedPath) == (2 * Channels, 0, null) &&
                ReadStoredAcquisitionStart(convertedPath) == originalStart,
                "Cross-format resume lost the original acquisition start, field checksums, or pyramid.");
            var convertedReview = await OpenCameraReviewAsync(convertedPath);
            for (int i = 0; i < order.Length; i++)
            {
                var cell = order[i];
                var pixel = new Point(cell.Column * CameraWidth, cell.Row * CameraHeight);
                var (image, read) = await RenderCameraRegionAsync(convertedReview, 0, 1, 0,
                    new Rectangle(pixel, new Size(1, 1)));
                using (image)
                    Require(read(pixel).First == FocusMarker(i, 1), "Cross-format resume changed a field's pixels.");
                if (i < 4)
                    Require(ReadFieldAcquisitionStart(convertedReview, cell.Row, cell.Column) == fieldStarts[i],
                        "Cross-format resume changed a saved field's acquisition time.");
            }
            Console.WriteLine($"PASS resumed {(zarr ? "OME-Zarr as OME-TIFF" : "OME-TIFF as OME-Zarr")} with original fields and pyramid intact");

            if (!zarr)
            {
                string convertedMetadataPath = Path.Combine(convertedPath, "zarr.json");
                string metadata = File.ReadAllText(convertedMetadataPath);
                var json = JsonNode.Parse(metadata)!;
                var levels = json["attributes"]!["ome"]!["multiscales"]![0]!["datasets"]!.AsArray();
                levels.RemoveAt(1);
                try
                {
                    File.WriteAllText(convertedMetadataPath, json.ToJsonString());
                    var fewerLevels = await OpenCameraReviewAsync(convertedPath);
                    Require(await MatchCopyResolutionAsync(review, fewerLevels, 2) == 1
                        && await MatchCopyResolutionAsync(review, fewerLevels, 1) == null,
                        "Camera Review did not match a renumbered level or fall back when that sampling was absent.");
                }
                finally
                {
                    File.WriteAllText(convertedMetadataPath, metadata);
                }
            }

            MicroscopeSetup.simImage = null!;
            try
            {
                string exports = Directory.CreateDirectory(Path.Combine(output, $"export-slide-{zarr}")).FullName;
                await CheckMosaicCopyAsync(partial, partialReview, exports, !zarr, 4);
                await CheckMosaicCopyAsync(partial, partialReview, exports, zarr: false, 4, preservePyramid: true);
                if (zarr)
                {
                    await CheckMosaicCopyAsync(partial, partialReview, exports, zarr: true, 4, preservePyramid: true);
                    await CheckSparseTiffLabelRoundTripAsync(partial, exports);
                }
                await CheckMosaicCopyAsync(completed, review, exports, !zarr, 9);
                await CheckMosaicCopyAsync(completed, review, exports, zarr: false, 9, preservePyramid: true);
                if (zarr)
                    await CheckMosaicCopyAsync(completed, review, exports, zarr: true, 9, preservePyramid: true);
                var (flatPath, flatReview) = await CheckMosaicCopyAsync(partial, partialReview, exports, !zarr, 4, pyramidal: false);
                await CheckMosaicCopyAsync(flatPath, flatReview, exports, zarr, 4, pyramidal: true);
            }
            finally
            {
                MicroscopeSetup.simImage = camera;
            }

            Task<(string Path, int CapturedTiles, int PlannedTiles)?> ResumeWithSavedExposureAsync(string path,
                IProgress<int> progress, CancellationToken stopAndSave) =>
                (Task<(string Path, int CapturedTiles, int PlannedTiles)?>)resume.Invoke(null,
                    [replay, path, progress, CancellationToken.None, null, stopAndSave, true, reportExposure])!;
        }
        Console.WriteLine("PASS Camera Review recognizes resumable partial TIFF and Zarr mosaics");
        Console.WriteLine("PASS remembered slide scans retain their format and partial state, and resume through the recorded path");
        Console.WriteLine("Slide verification checked partial and complete TIFF and Zarr scans, reported damaged fields, and preserved the source files.");

    }

    internal static Task ExportSavedCameraImageAsync(object review, string path,
        IProgress<(string Message, long Completed, long? Total)>? progress = null, CancellationToken token = default,
        bool? pyramidal = null, bool preservePyramid = false) =>
        (Task)review.GetType().GetMethod("ExportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [path, progress, token, pyramidal, preservePyramid])!;

    private static async Task CheckTimeRangeCopyAsync(object sourceReview, string source, string destination)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraExportTimeRange", throwOnError: true)!;
        var range = Activator.CreateInstance(type, 1, 2, 3)!;
        await (Task)sourceReview.GetType().GetMethod("ExportTimeRangeAsync", Internal)!
            .Invoke(sourceReview, [destination, null, CancellationToken.None, null, true, range])!;

        var copyReview = await OpenCameraReviewAsync(destination);
        int slices = (int)sourceReview.GetType().GetProperty("SizeZ", Internal)!.GetValue(sourceReview)!;
        int channels = ((IReadOnlyList<string>)sourceReview.GetType().GetProperty("Channels", Internal)!
            .GetValue(sourceReview)!).Count;
        int levels = (int)copyReview.GetType().GetProperty("ReducedLevels", Internal)!.GetValue(copyReview)!;
        Require((int)copyReview.GetType().GetProperty("SizeT", Internal)!.GetValue(copyReview)! == 2 && levels > 0,
            "The selected time range did not create a two-point series with its pyramid.");
        Require(await VerifySavedSeriesAsync(destination) == (2 * slices * channels, 0, null)
            && await VerifySavedPyramidAsync(destination) == (2 * slices * channels * levels, 0, null),
            "The selected time-range pixels or pyramid did not verify.");

        var sourceHashes = Hashes(sourceReview);
        var copiedHashes = Hashes(copyReview);
        var sourceRowsPath = destination + ".source.csv";
        var copiedRowsPath = destination + ".csv";
        await ExportCameraMetadataAsync(sourceReview, sourceRowsPath);
        await ExportCameraMetadataAsync(copyReview, copiedRowsPath);
        var sourceRows = ReadAcquisitionMetadata(sourceRowsPath);
        var copiedRows = ReadAcquisitionMetadata(copiedRowsPath);
        bool reverseZ = (bool)sourceReview.GetType().GetMethod("ExportReversesZ", Internal)!
            .Invoke(sourceReview, [destination, true])!;
        for (int t = 0; t < 2; t++)
        for (int z = 0; z < slices; z++)
        for (int c = 0; c < channels; c++)
        {
            int sourcePlane = (reverseZ ? slices - 1 - z : z) * channels + c;
            int copiedPlane = z * channels + c;
            Require(sourceHashes[t + 1][sourcePlane] == copiedHashes[t][copiedPlane],
                "A selected time-range frame changed pixels or mapped to the wrong source time point.");
            var before = sourceRows[(t + 1) * slices * channels + sourcePlane];
            var after = copiedRows[t * slices * channels + copiedPlane];
            Require(before.Skip(3).SequenceEqual(after.Skip(3)) && after[1] == (t + 1).ToString(CultureInfo.InvariantCulture),
                "A selected time-range frame lost its timing, exposure or stage metadata.");
        }
        Require(ReadStoredAcquisitionStart(source) == ReadStoredAcquisitionStart(destination),
            "The selected time-range export changed its acquisition start.");
        Console.WriteLine($"PASS selected time points in {Path.GetFileName(destination)}");

        static List<string?[]> Hashes(object preview)
        {
            var checksums = preview.GetType().GetProperty("PlaneChecksums", Internal)!.GetValue(preview)!;
            return (List<string?[]>)checksums.GetType().GetProperty("Timepoints")!.GetValue(checksums)!;
        }
    }

    private static async Task<((decimal Output, decimal Peak) Tiff, (decimal Output, decimal Peak) Zarr)>
        EstimateImageExportStorageAsync(object review, bool? pyramidal = null, bool preservePyramid = false)
    {
        var estimate = (Task)review.GetType().GetMethod("EstimateExportStorageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [CancellationToken.None])!;
        await estimate;
        var result = estimate.GetType().GetProperty("Result")!.GetValue(estimate)!;
        bool build = pyramidal ?? ((int)review.GetType().GetProperty("ReducedLevels", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(review)! > 0);
        var layout = (System.Runtime.CompilerServices.ITuple)result.GetType().GetProperty(build ? "Pyramid" : "Flat")!.GetValue(result)!;
        if (!preservePyramid)
            return (Read(layout[0]!), Read(layout[1]!));
        var properties = BindingFlags.Instance | BindingFlags.NonPublic;
        var tiff = result.GetType().GetProperty("PreservedTiff", properties)!.GetValue(result);
        var zarr = result.GetType().GetProperty("PreservedZarr", properties)!.GetValue(result);
        Require(tiff != null && zarr != null, "A preserved pyramid storage estimate is missing.");
        return (Read(tiff!), Read(zarr!));

        static (decimal, decimal) Read(object value) =>
            ((decimal)value.GetType().GetProperty("OutputBytes")!.GetValue(value)!,
             (decimal)value.GetType().GetProperty("PeakBytes")!.GetValue(value)!);
    }

    private static async Task CheckSavedSeriesCopyAsync(string source, string destination, bool? reversedSlices = null,
        bool? pyramidal = null, bool preservePyramid = false)
    {
        var sourceReview = await OpenCameraReviewAsync(source);
        var sourceSnapshot = Snapshot(source);
        var camera = MicroscopeSetup.simImage;
        var progress = new List<(string Message, long Completed, long? Total)>();
        MicroscopeSetup.simImage = null!;
        try
        {
            await ExportSavedCameraImageAsync(sourceReview, destination, new InlineProgress<(string, long, long?)>(progress.Add),
                pyramidal: pyramidal, preservePyramid: preservePyramid);
        }
        finally
        {
            MicroscopeSetup.simImage = camera;
        }

        await CheckSavedSeriesMatchAsync(source, destination, sourceReview, reversedSlices, pyramidal, preservePyramid, progress);
        Require(sourceSnapshot.SequenceEqual(Snapshot(source)), "Camera series export changed its source.");
        Console.WriteLine($"PASS exported camera series {Path.GetFileName(destination)} with calibration in microns");
    }

    private static async Task CheckSavedSeriesMatchAsync(string source, string destination, object sourceReview, bool? reversedSlices = null,
        bool? pyramidal = null, bool preservePyramid = false, List<(string Message, long Completed, long? Total)>? progress = null)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var copyReview = await OpenCameraReviewAsync(destination);
        int slices = (int)Read(sourceReview, "SizeZ")!;
        int timepoints = (int)Read(sourceReview, "SizeT")!;
        int channels = ((IReadOnlyList<string>)Read(sourceReview, "Channels")!).Count;
        int reduced = (int)Read(copyReview, "ReducedLevels")!;
        bool expectedPyramid = preservePyramid || (pyramidal ?? ((int)Read(sourceReview, "ReducedLevels")! > 0));
        Require(Equals(Read(sourceReview, "PixelSizeMicrometers"), Read(copyReview, "PixelSizeMicrometers")) &&
            Equals(Read(sourceReview, "ZSpacingMicrometers"), Read(copyReview, "ZSpacingMicrometers")) &&
            Equals(Read(sourceReview, "ImageSize"), Read(copyReview, "ImageSize")) &&
            Equals(Read(sourceReview, "SizeZ"), Read(copyReview, "SizeZ")) &&
            Equals(Read(sourceReview, "SizeT"), Read(copyReview, "SizeT")) &&
            expectedPyramid == (reduced > 0),
            "The copied camera series changed its dimensions, pyramid, or calibration in microns.");
        Require(Equals(Read(sourceReview, "RecoveryMetadata"), Read(copyReview, "RecoveryMetadata")) &&
            Equals(Read(sourceReview, "StackRecoveryMetadata"), Read(copyReview, "StackRecoveryMetadata")),
            "The copied camera series changed its recovery counts or source time point.");
        Require(await VerifySavedSeriesAsync(destination) == (slices * timepoints * channels, 0, null)
            && await VerifySavedPyramidAsync(destination) == (slices * timepoints * channels * reduced, 0, null),
            "The copied series could not verify its saved full-resolution or pyramid pixels.");
        if (progress != null)
        {
            if (slices * timepoints > 1)
                CheckRebuildProgress(progress, "Copying camera frames", slices * timepoints);
            else
                Require(progress.Where(update => update.Message.StartsWith("Copying camera frames", StringComparison.Ordinal))
                    .Select(update => (update.Completed, update.Total)).SequenceEqual([(0L, (long?)1), (1L, (long?)1)]),
                    "A one-frame export reported the wrong progress.");
        }

        string sourceCsv = destination + ".source.csv";
        string copyCsv = destination + ".csv";
        await ExportCameraMetadataAsync(sourceReview, sourceCsv);
        await ExportCameraMetadataAsync(copyReview, copyCsv);
        var sourceRows = ReadAcquisitionMetadata(sourceCsv);
        var copyRows = ReadAcquisitionMetadata(copyCsv);
        var sourceHashes = Hashes(sourceReview);
        var copyHashes = Hashes(copyReview);
        bool reverseZ = reversedSlices ?? (Directory.Exists(source) != Directory.Exists(destination));
        bool reviewReversesZ = (bool)sourceReview.GetType().GetMethod("ExportReversesZ", Internal)!
            .Invoke(sourceReview, [destination, preservePyramid])!;
        Require(reviewReversesZ == (slices > 1 && reverseZ), "Camera Review mapped the exported Z slices to the wrong order.");
        int sourceLevels = (int)Read(sourceReview, "ReducedLevels")!;
        if (preservePyramid || (File.Exists(source) && Directory.Exists(destination) && expectedPyramid && sourceLevels > 0))
        {
            Require(reduced == sourceLevels, "The TIFF copy changed the number of native pyramid levels.");
            if (Read(sourceReview, "PyramidChecksums") is { } sourcePyramid)
            {
                var before = PyramidLevels(sourcePyramid);
                var after = PyramidLevels(Read(copyReview, "PyramidChecksums")!);
                for (int level = 0; level < reduced; level++)
                for (int t = 0; t < timepoints; t++)
                for (int z = 0; z < slices; z++)
                for (int c = 0; c < channels; c++)
                    Require(before[level][t][(reverseZ ? slices - 1 - z : z) * channels + c] == after[level][t][z * channels + c],
                        "The TIFF copy changed a pixel, channel, Z slice or time point in a native pyramid level.");
            }
        }
        int commonLevels = Math.Min(sourceLevels, reduced);
        for (int level = 0; level <= commonLevels; level++)
            Require(await MatchCopyResolutionAsync(sourceReview, copyReview, level, slices - 1, reverseZ ? 0 : slices - 1,
                channels - 1, timepoints - 1) == level,
                "Camera Review lost a matching resolution, including across TIFF and Zarr edge rounding.");
        for (int t = 0; t < timepoints; t++)
        for (int z = 0; z < slices; z++)
        for (int c = 0; c < channels; c++)
        {
            int sourcePlane = (reverseZ ? slices - 1 - z : z) * channels + c;
            int copyPlane = z * channels + c;
            int firstPlane = t * slices * channels;
            Require(sourceHashes[t][sourcePlane] == copyHashes[t][copyPlane],
                "The copied pixels did not match their source time point, focus position and channel.");
            var before = sourceRows[firstPlane + sourcePlane];
            var after = copyRows[firstPlane + copyPlane];
            Require(before.Skip(3).SequenceEqual(after.Skip(3)) && before[1] == after[1],
                "Camera series export changed timing, stage positions, channel names or exposure metadata.");
        }
        static object? Read(object preview, string property) => preview.GetType().GetProperty(property, Internal)!.GetValue(preview);

        static List<string[]>[] PyramidLevels(object table) => ((System.Collections.IEnumerable)table.GetType().GetProperty("Levels")!.GetValue(table)!)
            .Cast<object>().Select(level => (List<string[]>)level.GetType().GetProperty("Timepoints")!.GetValue(level)!).ToArray();

        static List<string?[]> Hashes(object preview)
        {
            var checksums = Read(preview, "PlaneChecksums")!;
            return (List<string?[]>)checksums.GetType().GetProperty("Timepoints")!.GetValue(checksums)!;
        }
    }

    private static Task<int?> MatchCopyResolutionAsync(object source, object copy, int level, int sourceZ = 0,
        int copyZ = 0, int channel = 0, int time = 0) =>
        (Task<int?>)source.GetType().GetMethod("MatchCopyResolutionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(source, [copy, level, sourceZ, copyZ, channel, time])!;

    private static async Task CheckSeriesCopyFailureAsync(string source, string directory)
    {
        var review = await OpenCameraReviewAsync(source);
        foreach (var extension in new[] { ".ome.tif", ".ome.zarr" })
        {
            string canceled = Path.Combine(directory, "canceled-series-copy" + extension);
            using var cancellation = new CancellationTokenSource();
            try
            {
                await ExportSavedCameraImageAsync(review, canceled, new InlineProgress<(string, long, long?)>(status =>
                {
                    if (status.Item2 > 0 && status.Item1.StartsWith("Copying camera frames", StringComparison.Ordinal))
                        cancellation.Cancel();
                }), cancellation.Token);
                throw new Exception("A canceled camera series export returned successfully.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Require(!Path.Exists(canceled) && !Directory.EnumerateFileSystemEntries(directory, ".bioimager-*").Any(),
                    "A canceled camera series export left a published copy or staging data.");
            }
        }

        string damaged = Path.Combine(directory, "damaged-series-copy-input.ome.tif");
        File.Copy(source, damaged);
        long offset;
        using (var tiff = OpenTiff(damaged))
        {
            Require(tiff.SetDirectory(Channels), "The damaged series fixture could not locate its second frame.");
            offset = tiff.GetField(TiffTag.TILEOFFSETS)[0].TolongArray()[0];
        }
        using (var file = File.Open(damaged, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = offset;
            int previous = file.ReadByte();
            Require(previous >= 0, "The damaged series fixture had no tile pixels.");
            file.Position = offset;
            file.WriteByte((byte)(previous ^ 1));
        }
        await RejectAsync("Could not read the saved pixels for time point 1, Z slice 2, channel 1.",
            "Could not copy the saved pixels for time point 1, Z slice 2, channel 1.");
        File.Copy(source, damaged, overwrite: true);
        CameraRoundTripFixtures.RewriteTiffMetadata(damaged, typeof(Microscope).Assembly, metadata =>
        {
            var table = metadata.Descendants(XName.Get("PlaneChecksums", "urn:bioimager:plane-checksums:1")).Single();
            var checksums = JsonNode.Parse(table.Value)!;
            checksums["timepoints"]![0]![Channels] = new string('0', 64);
            table.Value = checksums.ToJsonString();
        });
        await RejectAsync("The saved pixels for time point 1, Z slice 2, channel 1 failed their checksum.");
        Console.WriteLine("PASS camera series export removed staging data after cancellation and source pixel corruption");

        async Task RejectAsync(string zarrFailure, string? tiffFailure = null)
        {
            var damagedReview = await OpenCameraReviewAsync(damaged);
            foreach (var (extension, failure) in new[] { (".ome.zarr", zarrFailure), (".ome.tif", tiffFailure ?? zarrFailure) })
            {
                string rejected = Path.Combine(directory, "rejected-damaged-series-copy" + extension);
                try
                {
                    await ExportSavedCameraImageAsync(damagedReview, rejected);
                    throw new Exception("A camera series export published a damaged source.");
                }
                catch (InvalidDataException ex) when (ex.Message.StartsWith(failure, StringComparison.Ordinal))
                {
                    Require(!Path.Exists(rejected) && !Directory.EnumerateFileSystemEntries(directory, ".bioimager-*").Any(),
                        "A failed camera series export left a published copy or staging data.");
                }
            }
        }
    }

    private static async Task<(string Path, object Review)> CheckMosaicCopyAsync(string source, object review, string directory,
        bool zarr, int captured, bool? pyramidal = null, bool preservePyramid = false)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        Task Copy(string path, IProgress<(string Message, long Completed, long? Total)>? progress = null, CancellationToken token = default) =>
            ExportSavedCameraImageAsync(review, path, progress, token, pyramidal, preservePyramid);

        string extension = zarr ? ".ome.zarr" : ".ome.tif";
        string layout = preservePyramid ? "-preserved" : pyramidal switch { true => "-with-pyramid", false => "-flat", null => "" };
        string name = $"{captured}{layout}-{(zarr ? "zarr" : "tiff")}";
        string path = Path.Combine(directory, $"copied-{name}" + extension);
        var before = Snapshot(source);
        var updates = new List<(string Message, long Completed, long? Total)>();
        await Copy(path, new InlineProgress<(string, long, long?)>(updates.Add));
        Require((zarr ? Directory.Exists(path) : File.Exists(path)) && before.SequenceEqual(Snapshot(source)),
            "Mosaic export saved the wrong format or changed the source.");
        CheckRebuildProgress(updates, "Copying acquired fields", captured);
        var sourcePlan = ReadPlan(review);
        bool expectedPyramid = preservePyramid || (pyramidal ?? sourcePlan["pyramidal"]!.GetValue<bool>());
        Require(await VerifySavedScanAsync(path) == (captured, 0, null)
            && await VerifySavedPyramidAsync(path) == (expectedPyramid ? 2 * Channels : 0, 0, null),
            "The exported mosaic did not verify its acquired fields, uncaptured area, or pyramid.");

        var copy = await OpenCameraReviewAsync(path);
        string nativePhase = zarr ? "Copying Zarr pyramid pixels" : "Copying native OME-TIFF pyramid";
        if (preservePyramid)
        {
            var beforePyramid = review.GetType().GetProperty("PyramidChecksums", Internal)!.GetValue(review);
            var afterPyramid = copy.GetType().GetProperty("PyramidChecksums", Internal)!.GetValue(copy);
            Require(beforePyramid != null && JsonSerializer.Serialize(beforePyramid) == JsonSerializer.Serialize(afterPyramid),
                "The exported mosaic changed a stored reduction's dimensions or pixels.");
            int levels = (int)review.GetType().GetProperty("ReducedLevels", Internal)!.GetValue(review)!;
            for (int level = 1; level <= levels; level++)
                Require(await MatchCopyResolutionAsync(review, copy, level) == level,
                    "The exported mosaic changed a stored reduction's calibrated sampling grid.");
            Require(updates.Any(update => update.Completed > 0 && update.Completed == update.Total &&
                update.Message.StartsWith(nativePhase, StringComparison.Ordinal)),
                "The preserved mosaic export did not report progress while copying reduced tiles.");
        }
        sourcePlan["pyramidal"] = expectedPyramid;
        var type = review.GetType();
        var pixelSize = type.GetProperty("PixelSizeMicrometers", Internal)!;
        Require(HasPartialSlideScan(copy) == HasPartialSlideScan(review) &&
            ReadStoredAcquisitionStart(path) == ReadStoredAcquisitionStart(source) &&
            Equals(pixelSize.GetValue(review), copy.GetType().GetProperty("PixelSizeMicrometers", Internal)!.GetValue(copy)) &&
            JsonNode.DeepEquals(sourcePlan, ReadPlan(copy)),
            "The exported mosaic changed coverage, calibration in microns or the original acquisition plan.");
        Require(FieldHashes(review).SequenceEqual(FieldHashes(copy)), "Mosaic export changed full-resolution field pixels.");
        string originalCsv = Path.Combine(directory, $"original-{name}.csv");
        string copyCsv = Path.Combine(directory, $"copied-{name}.csv");
        await ExportCameraMetadataAsync(review, originalCsv);
        await ExportCameraMetadataAsync(copy, copyCsv);
        Require(ReadAcquisitionMetadata(originalCsv).SelectMany(row => row.Skip(1))
            .SequenceEqual(ReadAcquisitionMetadata(copyCsv).SelectMany(row => row.Skip(1))),
            "Mosaic export changed stage positions in microns, time stamps or exposure metadata.");

        var copySnapshot = Snapshot(path);
        try
        {
            await Copy(path);
            throw new Exception("Mosaic export replaced an existing destination.");
        }
        catch (IOException ex) when (ex.Message.Contains("already exists", StringComparison.Ordinal))
        {
            Require(copySnapshot.SequenceEqual(Snapshot(path)), "A destination collision changed the existing copy.");
        }

        if (Directory.Exists(source))
        {
            string nested = Path.Combine(source, "nested" + extension);
            try
            {
                await Copy(nested);
                throw new Exception("Mosaic export wrote inside the source dataset.");
            }
            catch (ArgumentException ex) when (ex.Message.Contains("outside the source Zarr dataset", StringComparison.Ordinal))
            {
                Require(!Path.Exists(nested) && before.SequenceEqual(Snapshot(source)),
                    "Rejecting a destination within the source Zarr dataset changed the source.");
            }
        }

        string canceled = Path.Combine(directory, $"canceled-{name}" + extension);
        string cancelPhase = preservePyramid ? nativePhase : "Copying acquired fields";
        using var cancellation = new CancellationTokenSource();
        try
        {
            await Copy(canceled, new InlineProgress<(string Message, long Completed, long? Total)>(status =>
            {
                if (status.Completed > 0 && status.Message.StartsWith(cancelPhase, StringComparison.Ordinal))
                    cancellation.Cancel();
            }), cancellation.Token);
            throw new Exception("A canceled mosaic export returned successfully.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Require(!File.Exists(canceled) && !Directory.Exists(canceled) &&
                !Directory.EnumerateFileSystemEntries(directory, ".bioimager-*").Any(),
                "A canceled mosaic export left staged or published data.");
        }
        Console.WriteLine($"PASS exported {captured} acquired mosaic fields to {(zarr ? "OME-Zarr" : "OME-TIFF")} "
            + $"{(preservePyramid ? "with its native pyramid" : expectedPyramid ? "with a pyramid" : "as a flat image")} and preserved calibration in microns");
        return (path, copy);

        static JsonObject ReadPlan(object preview)
        {
            var plan = preview.GetType().GetProperty("MosaicPlan", Internal)!.GetValue(preview)!;
            string json = (string)plan.GetType().GetMethod("ToJson", Internal)!.Invoke(plan, null)!;
            return JsonNode.Parse(json)!.AsObject();
        }

        static IEnumerable<string?> FieldHashes(object preview)
        {
            var mosaic = preview.GetType().GetProperty("Mosaic", Internal)!.GetValue(preview)!;
            var fields = (System.Collections.IEnumerable)mosaic.GetType().GetProperty("FieldRecords", Internal)!.GetValue(mosaic)!;
            foreach (var field in fields)
                yield return (string?)field.GetType().GetProperty("PixelSha256")!.GetValue(field);
        }
    }

    private static bool HasPartialSlideScan(object review) => (bool)review.GetType()
        .GetProperty("HasPartialSlideScan", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(review)!;

    private static string ReadRememberedSlideScan(string path, bool partial, bool zarr)
    {
        var settings = GetApplicationSettings();
        var previous = (settings["LastSlideScanPath"], settings["LastSlideScanPartial"]);
        var read = typeof(SlideImager).GetMethod("GetAvailableLastScan", BindingFlags.Static | BindingFlags.NonPublic)!;
        try
        {
            (settings["LastSlideScanPath"], settings["LastSlideScanPartial"]) = (path, partial);
            var remembered = ((string Path, bool Partial, bool Zarr)?)read.Invoke(null, null)
                ?? throw new InvalidDataException("Slide Imager could not find the saved scan.");
            Require(remembered == (path, partial, zarr), "Slide Imager lost the saved scan path, format, or partial state.");
            settings["LastSlideScanPath"] = path + ".unavailable";
            Require(read.Invoke(null, null) == null, "Slide Imager offered review or resume for a missing scan.");
            return remembered.Path;
        }
        finally
        {
            (settings["LastSlideScanPath"], settings["LastSlideScanPartial"]) = previous;
        }
    }

    private static string[] Snapshot(string path) => (Directory.Exists(path) ? Directory.GetFiles(path, "*", System.IO.SearchOption.AllDirectories) : [path])
        .Order(StringComparer.Ordinal).Select(file => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))
        .ToArray();

    private static async Task CheckDamagedSlidePixelsAsync(string partial, string directory, bool zarr)
    {
        string damaged = zarr ? partial : Path.Combine(directory, "altered-pixels.ome.tif");
        string output = Path.Combine(directory, zarr ? "invalid-resume.ome.zarr" : "invalid-resume.ome.tif");
        string chunk = Path.Combine(partial, "0", "c", "0", "1", "0", "0", "0");
        string originalChunk = Path.Combine(directory, "stored-test-chunk.bin");
        if (zarr)
            File.Move(chunk, originalChunk);
        else
            RewriteFieldWithChangedPixel(partial, damaged);

        try
        {
            Microscope.Stage.SetPosition(6.5, 7.25);
            Microscope.Focus.SetFocus(30);
            var reports = new List<int>();
            var result = await VerifySavedScanAsync(damaged, new InlineProgress<int>(reports.Add));
            Require(result.Checked == 4 && result.Failed == 1 && result.FirstFailure?.Contains("row 1, column 1 failed their checksum") == true
                && reports.SequenceEqual([1, 2, 3, 4]), "Standalone verification did not report the damaged field and continue checking the remaining fields.");
            var report = await WriteVerificationCsvAsync(damaged,
                Path.Combine(Path.GetDirectoryName(directory)!, zarr ? "zarr-mosaic-verification.csv" : "tiff-mosaic-verification.csv"));
            var summary = report.Single(row => row["record_type"] == "summary" && row["check"] == "mosaic_field");
            var failedField = report.Single(row => row["record_type"] == "failure" && row["check"] == "mosaic_field");
            Require(summary["status"] == "failed" && summary["checked_count"] == "4" && summary["failed_count"] == "1"
                && failedField["field_row_1based"] == "1" && failedField["field_column_1based"] == "1"
                && failedField["channel_1based"].Length == 0 && failedField["pyramid_level"] == "0",
                "The report confused a failed mosaic field with a single channel plane.");
            var review = await OpenCameraReviewAsync(damaged);
            string invalidField = Path.Combine(directory, "invalid-field.ome.tif");
            try
            {
                await ExportCameraFieldAsync(review, invalidField, 0, 0);
                throw new Exception("A corrupted source field was exported with new checksums.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("row 1, column 1 failed their checksum"))
            {
                Require(!File.Exists(invalidField) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "The failed field checksum left staged or published TIFF data.");
            }

            await Microscope.ResumeSlideScanAsync(damaged, output);
            throw new Exception("A resume accepted altered or missing stored pixel samples.");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("row 1, column 1 failed their checksum"))
        {
            var stage = Microscope.Stage.GetPosition(false);
            Require(!File.Exists(output) && !Directory.Exists(output) && stage.X == 6.5 && stage.Y == 7.25 && Microscope.GetFocus() == 30,
                "Resume continued to the microscope or published an output after failing a checksum.");
        }
        finally
        {
            if (zarr)
                File.Move(originalChunk, chunk);
            else
                File.Delete(damaged);
        }
    }

    private static async Task CheckLegacySlideChecksumsAsync(string partial, string legacyOutput)
    {
        string metadataPath = Path.Combine(partial, "zarr.json");
        string fieldPath = Path.Combine(partial, "bioimager", "mosaic-fields.jsonl");
        var metadataBytes = File.ReadAllBytes(metadataPath);
        var fieldBytes = File.ReadAllBytes(fieldPath);
        try
        {
            var metadata = JsonNode.Parse(metadataBytes)!.AsObject();
            var plan = metadata["attributes"]!["bioimager"]!["mosaicPlan"]!.AsObject();
            Require(plan["pixelChecksumAlgorithm"]?.GetValue<string>() == "sha256-bgr-v1", "The source scan did not declare its checksum format.");
            var fields = File.ReadAllLines(fieldPath).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
            // A missing log entry must not make an acquired field look like blank, uncaptured space.
            File.WriteAllLines(fieldPath, fields.Where((_, index) => index != 1).Select(field => field.ToJsonString()));
            try
            {
                await VerifySavedScanAsync(partial);
                throw new Exception("Verification accepted a missing record in the field log.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("recorded coverage"))
            {
            }

            foreach (var field in fields)
                Require(field.Remove("pixelSha256"), "A captured field was saved without a pixel checksum.");
            File.WriteAllLines(fieldPath, fields.Select(field => field.ToJsonString()));
            var missing = await VerifySavedScanAsync(partial);
            Require(missing.Checked == 4 && missing.Failed == 4 && missing.FirstFailure?.Contains("missing or invalid") == true,
                "A scan claiming checksums passed standalone verification with its checksums missing.");
            try
            {
                await Microscope.ResumeSlideScanAsync(partial, legacyOutput);
                throw new Exception("Resume accepted missing checksums in a scan that declared them.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("checksum") && ex.Message.Contains("missing or invalid"))
            {
                Require(!Directory.Exists(legacyOutput), "Missing required checksums left a published output.");
            }

            plan.Remove("pixelChecksumAlgorithm");
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            Require(await VerifySavedScanAsync(partial) == (0, 0, null), "Verification reported a legacy scan as verified without checksums.");
            string legacyField = legacyOutput + "-field.ome.tif";
            await ExportCameraFieldAsync(await OpenCameraReviewAsync(partial), legacyField, 0, 0);
            Require(await VerifySavedSeriesAsync(legacyField) == (Channels, 0, null), "Export from the legacy scan lacked valid output checksums.");
            var resumed = await Microscope.ResumeSlideScanAsync(partial, legacyOutput);
            Require(resumed is { CapturedTiles: 9, PlannedTiles: 9 }, "An earlier scan without checksums could not resume.");
            string newFields = Path.Combine(legacyOutput, "bioimager", "mosaic-fields.jsonl");
            Require(File.ReadAllLines(newFields).All(line =>
                JsonNode.Parse(line)?["pixelSha256"]?.GetValue<string>() is { Length: 64 }),
                "The output of a legacy scan resume lacked checksums for its saved fields.");
        }
        finally
        {
            File.WriteAllBytes(metadataPath, metadataBytes);
            File.WriteAllBytes(fieldPath, fieldBytes);
        }
    }

    private static async Task CheckTimeLapseChecksumsAsync(string path, string directory, bool zarr)
    {
        const int expectedPlanes = 3 * 2 * Channels;
        decimal estimate = await EstimatePyramidRebuildBytesAsync(path);
        decimal expectedEstimate = zarr ? ReadStoredZarrBaseBytes(path) + 151m * 129 * 2 * expectedPlanes
            : (512m * 512 + 256m * 256) * 2 * expectedPlanes;
        Require(estimate == expectedEstimate, "The rebuild estimate did not account for the original Z/C/T planes and storage format.");
        var counts = new List<int>();
        Require(await VerifySavedSeriesAsync(path, new InlineProgress<int>(counts.Add)) == (expectedPlanes, 0, null)
            && counts.SequenceEqual(Enumerable.Range(1, expectedPlanes)),
            "The time-lapse did not verify every Z, channel and time coordinate.");
        counts.Clear();
        Require(await VerifySavedPyramidAsync(path, new InlineProgress<int>(counts.Add)) == (expectedPlanes, 0, null)
            && counts.SequenceEqual(Enumerable.Range(1, expectedPlanes)),
            "The time-lapse did not verify its reduced plane at every Z, channel and time coordinate.");
        var review = await OpenCameraReviewAsync(path);
        var (exactBase, _) = await RenderCameraReviewWithExtentAsync(review, 1, 1, 2, 1024, level: 0);
        using (exactBase)
            Require(exactBase.Size == new Size(CameraWidth, CameraHeight), "Explicit full-resolution review used a reduced level.");
        var (exactReduction, extent) = await RenderCameraReviewWithExtentAsync(review, 1, 1, 2, 1024, level: 1);
        using (exactReduction)
            Require(exactReduction.Size == (zarr ? new Size(151, 129) : new Size(150, 128))
                && extent.Equals(zarr ? new RectangleD(0, 0, 302, 258) : new RectangleD(0, 0, 300, 256)),
                "Explicit pyramid review rendered the wrong resolution level.");

        using var cancellation = new CancellationTokenSource();
        try
        {
            await VerifySavedSeriesAsync(path, new InlineProgress<int>(_ => cancellation.Cancel()), cancellation.Token);
            throw new Exception("Saved series verification ignored cancellation.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }

        using var cancelPyramid = new CancellationTokenSource();
        try
        {
            await VerifySavedPyramidAsync(path, new InlineProgress<int>(_ => cancelPyramid.Cancel()), cancelPyramid.Token);
            throw new Exception("Pyramid verification ignored cancellation.");
        }
        catch (OperationCanceledException) when (cancelPyramid.IsCancellationRequested)
        {
        }

        if (!zarr)
        {
            string damaged = Path.Combine(directory, "damaged-time-lapse.ome.tif");
            RewriteFieldWithChangedPixel(path, damaged);
            var result = await VerifySavedSeriesAsync(damaged);
            Require(result.Checked == expectedPlanes && result.Failed == 1
                && result.FirstFailure?.Contains("Time point 1, Z slice 1, channel 2", StringComparison.Ordinal) == true,
                $"TIFF verification did not locate the changed plane: {result}");
            await CheckRebuildRefusesDamagedBaseAsync(damaged, Path.Combine(directory, "invalid-base-copy.ome.tif"));
            return;
        }

        string chunk = Path.Combine(path, "0", "c", "1", "1", "1", "0", "0");
        string removed = Path.Combine(directory, "removed-time-lapse-chunk");
        File.Move(chunk, removed);
        try
        {
            var result = await VerifySavedSeriesAsync(path);
            Require(result.Checked == expectedPlanes && result.Failed == 1
                && result.FirstFailure?.Contains("Time point 2, Z slice 2, channel 2", StringComparison.Ordinal) == true,
                $"Zarr verification did not locate the missing chunk: {result}");
            await CheckRebuildRefusesDamagedBaseAsync(path, Path.Combine(directory, "invalid-base-copy.ome.zarr"));
        }
        finally
        {
            File.Move(removed, chunk);
        }

        string reducedChunk = Path.Combine(path, "1", "c", "1", "1", "1", "0", "0");
        File.Move(reducedChunk, removed);
        try
        {
            var result = await VerifySavedPyramidAsync(path);
            Require(result.Checked == expectedPlanes && result.Failed == 1
                && result.FirstFailure?.Contains("Pyramid level 1, time point 2, Z slice 2, channel 2", StringComparison.Ordinal) == true,
                $"Zarr verification did not locate the missing pyramid chunk: {result}");
            Require(await VerifySavedSeriesAsync(path) == (expectedPlanes, 0, null), "Reduced chunk damage affected the full-resolution data.");
            Require(await EstimatePyramidRebuildBytesAsync(path) == estimate, "The estimate relied on existing reduced chunks.");
            await CheckZarrVerificationCsvAsync(path, directory, chunk, expectedPlanes);
            string copy = Path.Combine(directory, "rebuilt-time-lapse.ome.zarr");
            var rebuildUpdates = new List<(string Message, long Completed, long? Total)>();
            await RebuildSavedPyramidAsync(path, copy, new InlineProgress<(string, long, long?)>(rebuildUpdates.Add));
            long storedBytes = Directory.EnumerateFiles(Path.Combine(path, "0"), "*", System.IO.SearchOption.AllDirectories)
                .Sum(file => new FileInfo(file).Length);
            CheckRebuildProgress(rebuildUpdates, "Copying full-resolution Zarr data", storedBytes);
            CheckRebuildProgress(rebuildUpdates, "Checking full-resolution pixels", CameraWidth * CameraHeight * expectedPlanes);
            CheckRebuildProgress(rebuildUpdates, "Rebuilding Zarr pyramid tiles", expectedPlanes);
            CheckRebuildProgress(rebuildUpdates, "Checksumming pyramid pixels", 151L * 129 * expectedPlanes);
            Require(rebuildUpdates[0].Message == "Measuring full-resolution Zarr data…" && rebuildUpdates[0].Total == null
                && rebuildUpdates[^1].Message == "Saving rebuilt pyramid…" && rebuildUpdates[^1].Total == null,
                "Indeterminate Zarr rebuild phases reported a misleading total.");
            Require(await VerifySavedSeriesAsync(copy) == (expectedPlanes, 0, null)
                && await VerifySavedPyramidAsync(copy) == (expectedPlanes, 0, null), "The rebuilt Zarr time-lapse did not verify.");
            var originalMetadata = JsonNode.Parse(File.ReadAllBytes(Path.Combine(path, "zarr.json")));
            var rebuiltMetadata = JsonNode.Parse(File.ReadAllBytes(Path.Combine(copy, "zarr.json")));
            Require(JsonNode.DeepEquals(originalMetadata, rebuiltMetadata) && !File.Exists(reducedChunk),
                "The Zarr rebuild changed acquisition metadata, regenerated different reduced pixels, or wrote to the source.");
            await CheckCanceledPyramidRebuildAsync(path, Path.Combine(directory, "canceled-rebuild.ome.zarr"));
        }
        finally
        {
            File.Move(removed, reducedChunk);
        }

        string metadataPath = Path.Combine(path, "zarr.json");
        byte[] original = File.ReadAllBytes(metadataPath);
        try
        {
            var metadata = JsonNode.Parse(original)!.AsObject();
            var acquisition = metadata["attributes"]!["bioimager"]!.AsObject();
            acquisition["planeChecksums"]!["timepoints"]!.AsArray().RemoveAt(2);
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            try
            {
                await VerifySavedSeriesAsync(path);
                throw new Exception("A truncated checksum table verified successfully.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("dimensions", StringComparison.OrdinalIgnoreCase))
            {
            }
            var malformed = await WriteVerificationCsvAsync(path, Path.Combine(directory, "metadata-error.csv"));
            Require(malformed.Count == 2 && malformed[0]["status"] == "error" && malformed[0]["checked_count"].Length == 0
                && malformed[0]["message"].Contains("dimensions", StringComparison.Ordinal) && malformed[1]["status"] == "passed",
                "A broken checksum table hid the other check or created a false verification total.");

            acquisition.Remove("planeChecksums");
            acquisition.Remove("pyramidChecksums");
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            Require(await VerifySavedSeriesAsync(path) == (0, 0, null) && await VerifySavedPyramidAsync(path) == (0, 0, null),
                "Legacy Zarr checksum metadata should be unavailable.");
            var unavailable = await WriteVerificationCsvAsync(path, Path.Combine(directory, "legacy-verification.csv"));
            Require(unavailable.Count == 2 && unavailable.All(row => row["status"] == "unavailable" && row["checked_count"] == "0"),
                "A legacy acquisition appeared to pass in a verification report.");
        }
        finally
        {
            File.WriteAllBytes(metadataPath, original);
        }
        await CheckZarrVerificationReaderReuseAsync(path, directory, expectedPlanes);
    }

    private static async Task CheckZarrVerificationReaderReuseAsync(string path, string directory, int planes)
    {
        string rootMetadata = Path.Combine(path, "zarr.json");
        string baseMetadata = Path.Combine(path, "0", "zarr.json");
        string reducedMetadata = Path.Combine(path, "1", "zarr.json");
        var moved = new List<(string Original, string Backup)>();
        var source = await OpenCameraReviewAsync(path);
        try
        {
            using var report = await CreateVerificationReportAsync(source,
                new InlineProgress<int>(inspected =>
                {
                    if (inspected == 1)
                    {
                        HideMetadata(rootMetadata, "root");
                        HideMetadata(baseMetadata, "base");
                    }
                }), new InlineProgress<int>(inspected =>
                {
                    if (inspected == 1)
                        HideMetadata(reducedMetadata, "pyramid");
                }));
            Require(moved.Count == 3 && ReadReportChecks(report).SequenceEqual([(planes, 0), (planes, 0)]),
                "Verification reopened the Zarr root or resolution metadata during the same run.");
        }
        finally
        {
            foreach (var (original, backup) in moved)
                File.Move(backup, original);
        }

        using var cancel = new CancellationTokenSource();
        try
        {
            using var report = await CreateVerificationReportAsync(source, new InlineProgress<int>(_ => cancel.Cancel()),
                cancellationToken: cancel.Token);
            throw new Exception("A Zarr verification with an open reader ignored cancellation.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }

        string heldReduction = Path.Combine(directory, "removed-reduction-metadata");
        File.Move(reducedMetadata, heldReduction);
        try
        {
            using var report = await CreateVerificationReportAsync(source);
            Require(ReadReportChecks(report).SequenceEqual([(planes, 0), (planes, planes)]),
                "A later verification on the same preview used stale Zarr metadata or lost the healthy base results.");
        }
        finally
        {
            File.Move(heldReduction, reducedMetadata);
        }
        using var restored = await CreateVerificationReportAsync(source);
        Require(ReadReportChecks(restored).SequenceEqual([(planes, 0), (planes, 0)]), "A fresh verification did not see the restored pyramid.");

        void HideMetadata(string original, string name)
        {
            // After a level's first plane, the active reader already has the metadata it needs.
            string backup = Path.Combine(directory, $"held-{name}-metadata.json");
            File.Move(original, backup);
            moved.Add((original, backup));
        }
    }

    private static async Task CheckReexportedSeriesDamageAsync(string path)
    {
        const int basePlanes = 3 * 2 * 2;
        const int reducedPlanes = basePlanes * 2;
        bool v3 = File.Exists(Path.Combine(path, "zarr.json"));
        string version = v3 ? "v3" : "v2";
        Require(await VerifySavedSeriesAsync(path) == (basePlanes, 0, null)
            && await VerifySavedPyramidAsync(path) == (reducedPlanes, 0, null),
            $"Start with a verified RGB16 TIFF-to-Zarr {version} fixture.");

        var workspace = Directory.CreateTempSubdirectory("BioImager-ConvertedZarrDamage-");
        try
        {
            string copy = Path.Combine(workspace.FullName, "damaged.ome.zarr");
            Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(path, copy);
            // Blue of logical channel 2 at T=3, Z=1. The missing chunk decodes as fill pixels.
            string missingBase = Chunk("0", "2", "5", "0");
            Require(File.Exists(missingBase), "The converted fixture lacks the expected full-resolution RGB chunk.");
            File.Delete(missingBase);
            // Green of logical channel 1 at T=1, Z=2 at the second reduced level.
            string truncated = Chunk("2", "0", "1", "1");
            using (var stream = new FileStream(truncated, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                Require(stream.Length > 32, "The converted fixture lacks a complete reduced RGB chunk.");
                // V2 edge chunks are padded. Truncate inside the unpadded rows.
                stream.SetLength(v3 ? stream.Length / 2 : 16);
            }

            var report = await WriteVerificationCsvAsync(copy, Path.Combine(workspace.FullName, "damage.csv"));
            var summaries = report.Where(row => row["record_type"] == "summary").ToArray();
            var failures = report.Where(row => row["record_type"] == "failure").ToArray();
            Require(summaries.Select(row => (row["check"], row["status"], row["checked_count"], row["failed_count"]))
                .SequenceEqual([("full_resolution_plane", "failed", "12", "1"), ("pyramid_plane", "failed", "24", "1")]),
                $"The {version} report did not finish both checks with one failure each. "
                + string.Join(" | ", summaries.Select(row => $"{row["check"]} {row["status"]} {row["message"]}")));
            Require(failures.Select(row => (row["time_point_1based"], row["z_slice_1based"], row["channel_1based"],
                row["channel_name"], row["pyramid_level"]))
                .SequenceEqual([("3", "1", "2", "Caméra 2", "0"), ("1", "2", "1", "Caméra 1", "2")]),
                $"The {version} report identified the wrong camera coordinates or pyramid level.");
            Console.WriteLine($"PASS converted Zarr {version} report localized a missing and a truncated RGB chunk");

            string Chunk(string level, string t, string band, string z)
            {
                string root = Path.Combine(copy, level);
                return Path.Combine(v3 ? Path.Combine(root, "c") : root, t, band, z, "0", "0");
            }
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static async Task CheckZarrVerificationCsvAsync(string path, string directory, string missingBase, int planes)
    {
        string secondBase = Path.Combine(path, "0", "c", "0", "0", "0", "0", "0");
        string heldFirst = Path.Combine(directory, "held-first-chunk");
        string heldSecond = Path.Combine(directory, "held-second-chunk");
        string metadataPath = Path.Combine(path, "zarr.json");
        byte[] original = File.ReadAllBytes(metadataPath);
        File.Move(missingBase, heldFirst);
        try
        {
            File.Move(secondBase, heldSecond);
            var metadata = JsonNode.Parse(original)!;
            metadata["attributes"]!["bioimager"]!["cameraChannelNames"]![0] = "=GFP, \"Caméra\"";
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            string reportPath = Path.Combine(directory, "all-failed-planes.csv");
            var report = await WriteVerificationCsvAsync(path, reportPath);
            Require(report.Count == 5 && report[0]["record_type"] == "summary" && report[0]["check"] == "full_resolution_plane"
                && report[0]["checked_count"] == planes.ToString(CultureInfo.InvariantCulture) && report[0]["failed_count"] == "2"
                && report[1]["record_type"] == "summary" && report[1]["check"] == "pyramid_plane" && report[1]["failed_count"] == "1",
                "The report did not count all failed planes across the two checks.");
            Require(report.Skip(2).Select(row => (row["time_point_1based"], row["z_slice_1based"], row["channel_1based"], row["pyramid_level"]))
                .SequenceEqual([("1", "1", "1", "0"), ("2", "2", "2", "0"), ("2", "2", "2", "1")])
                && report[2]["channel_name"] == "'=GFP, \"Caméra\"" && report[3]["channel_name"] == "Caméra 2"
                && report.All(row => row["format"] == "OME-Zarr" && DateTimeOffset.TryParse(row["verification_started_utc"], out _)),
                "The report lost a plane coordinate, dataset metadata or escaped channel name.");
        }
        finally
        {
            if (File.Exists(heldSecond))
                File.Move(heldSecond, secondBase);
            File.Move(heldFirst, missingBase);
            File.WriteAllBytes(metadataPath, original);
        }
    }

    private static async Task CheckDamagedTiffPyramidAsync(string path, string directory)
    {
        string damaged = Path.Combine(directory, "damaged-reduction.ome.tif");
        File.Copy(path, damaged);
        long offset;
        using (var tiff = OpenTiff(damaged))
        {
            Require(tiff.SetDirectory(1) && tiff.SetSubDirectory(tiff.GetField(TiffTag.SUBIFD)[1].TolongArray()[1]),
                "The fixture did not contain the second time point's lowest resolution.");
            offset = tiff.GetField(TiffTag.TILEOFFSETS)[0].TolongArray()[0];
        }
        using (var output = File.OpenWrite(damaged))
        {
            output.Position = offset;
            output.Write(new byte[8]);
        }
        Require(await VerifySavedSeriesAsync(damaged) == (2, 0, null), "Reduced tile damage affected the full-resolution data.");
        var result = await VerifySavedPyramidAsync(damaged);
        Require(result.Checked == 4 && result.Failed == 1
            && result.FirstFailure?.Contains("Pyramid level 2, time point 2, Z slice 1, channel 1", StringComparison.Ordinal) == true,
            $"TIFF verification did not locate the damaged reduction: {result}");
        var report = await WriteVerificationCsvAsync(damaged, Path.Combine(directory, "tiff-verification.csv"), checkSaveConflicts: true);
        Require(report.Count == 3 && report[0]["format"] == "OME-TIFF" && report[0]["status"] == "passed"
            && report[0]["checked_count"] == "2" && report[1]["checked_count"] == "4"
            && report[2]["pyramid_level"] == "2" && report[2]["time_point_1based"] == "2",
            "The report did not retain the healthy TIFF totals and the exact damaged SubIFD location.");
        string copy = Path.Combine(directory, "rebuilt-reduction.ome.tif");
        byte[] before = File.ReadAllBytes(damaged);
        var rebuildUpdates = new List<(string Message, long Completed, long? Total)>();
        await RebuildSavedPyramidAsync(damaged, copy, new InlineProgress<(string, long, long?)>(rebuildUpdates.Add));
        CheckRebuildProgress(rebuildUpdates, "Copying full-resolution TIFF tiles", 30);
        CheckRebuildProgress(rebuildUpdates, "Checking full-resolution pixels", 1025L * 513 * 2);
        CheckRebuildProgress(rebuildUpdates, "Rebuilding TIFF pyramid tiles", 6);
        CheckRebuildProgress(rebuildUpdates, "Checksumming pyramid pixels", (512L * 256 + 256L * 128) * 2);
        Require(await VerifySavedSeriesAsync(copy) == (2, 0, null) && await VerifySavedPyramidAsync(copy) == (4, 0, null),
            "The rebuilt TIFF did not verify both levels or lost a time point.");
        using (var original = OpenTiff(path))
        using (var rebuilt = OpenTiff(copy))
            Require(XNode.DeepEquals(ReadOme(original), ReadOme(rebuilt)) && File.ReadAllBytes(damaged).SequenceEqual(before),
                "Rebuilding the TIFF changed acquisition metadata, generated different reduced pixels, or wrote to the source.");
        await CheckCanceledPyramidRebuildAsync(damaged, Path.Combine(directory, "canceled-rebuild.ome.tif"));
    }

    private static Task<(int Checked, int Failed, string? FirstFailure)> VerifySavedPyramidAsync(string path,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
        ReadVerificationAsync(path, "VerifyPyramidAsync", [progress, cancellationToken, null, null, null]);

    private static async Task<IDisposable> CreateVerificationReportAsync(object source, IProgress<int>? baseProgress = null,
        IProgress<int>? pyramidProgress = null, CancellationToken cancellationToken = default)
    {
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraVerificationReport", throwOnError: true)!;
        var verification = (Task)type.GetMethod("VerifyAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [source, baseProgress, pyramidProgress, cancellationToken])!;
        await verification;
        return (IDisposable)verification.GetType().GetProperty("Result")!.GetValue(verification)!;
    }

    private static IEnumerable<(int? Checked, int? Failed)> ReadReportChecks(IDisposable report)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var checks = (System.Collections.IEnumerable)report.GetType().GetProperty("Checks", Internal)!.GetValue(report)!;
        foreach (object check in checks)
            yield return ((int?)check.GetType().GetProperty("Checked")!.GetValue(check), (int?)check.GetType().GetProperty("Failed")!.GetValue(check));
    }

    private static async Task<List<Dictionary<string, string>>> WriteVerificationCsvAsync(string sourcePath, string path,
        bool checkSaveConflicts = false)
    {
        const BindingFlags Internal = BindingFlags.NonPublic;
        var source = await OpenCameraReviewAsync(sourcePath);
        using var report = await CreateVerificationReportAsync(source);
        var type = report.GetType();
        await SaveAsync(path, CancellationToken.None);
        if (checkSaveConflicts)
        {
            byte[] original = File.ReadAllBytes(path);
            try
            {
                await SaveAsync(path, CancellationToken.None);
                throw new Exception("A verification report overwrote an existing file.");
            }
            catch (IOException)
            {
                Require(File.ReadAllBytes(path).SequenceEqual(original), "An existing report was modified.");
            }
            string canceledPath = Path.Combine(Path.GetDirectoryName(path)!, "canceled-report.csv");
            try
            {
                await SaveAsync(canceledPath, new CancellationToken(canceled: true));
                throw new Exception("A canceled verification report save succeeded.");
            }
            catch (OperationCanceledException)
            {
                Require(!File.Exists(canceledPath) && !Directory.EnumerateFiles(Path.GetDirectoryName(path)!, ".bioimager-verification-*").Any(),
                    "A canceled report save left output files.");
            }
            string secondCopy = Path.Combine(Path.GetDirectoryName(path)!, "verification-copy.csv");
            await SaveAsync(secondCopy, CancellationToken.None);
            Require(File.ReadAllBytes(secondCopy).SequenceEqual(original), "A second export lost previously captured failures.");
        }

        using var parser = new TextFieldParser(path) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(",");
        string[] columns = parser.ReadFields()!;
        var result = new List<Dictionary<string, string>>();
        while (!parser.EndOfData)
        {
            string[] row = parser.ReadFields()!;
            Require(row.Length == columns.Length, "A verification report row did not match its header.");
            result.Add(columns.Zip(row).ToDictionary(column => column.First, column => column.Second));
        }
        return result;

        Task SaveAsync(string destination, CancellationToken cancellationToken) =>
            (Task)type.GetMethod("SaveAsync", Internal | BindingFlags.Instance)!.Invoke(report, [destination, cancellationToken])!;
    }

    private static async Task RebuildSavedPyramidAsync(string sourcePath, string destination,
        IProgress<(string Message, long Completed, long? Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        var source = await OpenCameraReviewAsync(sourcePath);
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        await (Task)source.GetType().GetMethod("RebuildPyramidAsync", Internal)!.Invoke(source, [destination, progress, cancellationToken])!;
    }

    private static void CheckRebuildProgress(List<(string Message, long Completed, long? Total)> updates, string phase, long total)
    {
        var phaseUpdates = updates.Where(update => update.Message.StartsWith(phase, StringComparison.Ordinal)).ToArray();
        Require(phaseUpdates.Length >= 3 && phaseUpdates[0].Completed == 0 && phaseUpdates[^1].Completed == total
            && phaseUpdates.All(update => update.Total == total)
            && phaseUpdates.Zip(phaseUpdates.Skip(1)).All(pair => pair.First.Completed < pair.Second.Completed),
            $"Pyramid rebuild progress did not increase from zero through {total} for {phase}.");
    }

    private static async Task<decimal> EstimatePyramidRebuildBytesAsync(string path)
    {
        var source = await OpenCameraReviewAsync(path);
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        return (decimal)source.GetType().GetMethod("EstimatePyramidRebuildBytes", Internal)!.Invoke(source, [CancellationToken.None])!;
    }

    private static decimal ReadStoredZarrBaseBytes(string path)
    {
        var files = Directory.EnumerateFiles(Path.Combine(path, "0"), "*", System.IO.SearchOption.AllDirectories)
            .Append(Path.Combine(path, "zarr.json"));
        string log = Path.Combine(path, "bioimager", "mosaic-fields.jsonl");
        return (File.Exists(log) ? files.Append(log) : files).Sum(file => (decimal)new FileInfo(file).Length);
    }

    private static async Task CheckRebuildRefusesDamagedBaseAsync(string path, string destination)
    {
        try
        {
            await RebuildSavedPyramidAsync(path, destination);
            throw new Exception("A rebuilt pyramid was published despite damaged full-resolution pixels.");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("Full-resolution verification failed", StringComparison.Ordinal))
        {
            Require(!File.Exists(destination) && !Directory.Exists(destination)
                && !Directory.EnumerateDirectories(Path.GetDirectoryName(destination)!, ".bioimager-*").Any(),
                "A failed pyramid rebuild left published or staged data.");
        }
    }

    private static async Task CheckCanceledPyramidRebuildAsync(string path, string destination)
    {
        using var cancellation = new CancellationTokenSource();
        try
        {
            await RebuildSavedPyramidAsync(path, destination, new InlineProgress<(string Message, long Completed, long? Total)>(status =>
            {
                if (status.Completed > 0 && status.Message.StartsWith("Rebuilding", StringComparison.Ordinal))
                    cancellation.Cancel();
            }), cancellation.Token);
            throw new Exception("A canceled pyramid rebuild published a copy.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Require(!File.Exists(destination) && !Directory.Exists(destination)
                && !Directory.EnumerateDirectories(Path.GetDirectoryName(destination)!, ".bioimager-*").Any(),
                "Cancellation left a staged or published pyramid copy.");
        }
    }

    private static Task<(int Checked, int Failed, string? FirstFailure)> VerifySavedSeriesAsync(string path,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
        ReadVerificationAsync(path, "VerifySeriesAsync", [progress, cancellationToken, null, null, null]);

    private static Task<(int Checked, int Failed, string? FirstFailure)> VerifySavedScanAsync(string path,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
        ReadVerificationAsync(path, "VerifyMosaicAsync", [progress, cancellationToken, null, null, null]);

    private static async Task<(int Checked, int Failed, string? FirstFailure)> ReadVerificationAsync(string path,
        string method, object?[] arguments)
    {
        var source = await OpenCameraReviewAsync(path);
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var task = (Task)source.GetType().GetMethod(method, Internal)!.Invoke(source, arguments)!;
        await task;
        var result = (System.Runtime.CompilerServices.ITuple)task.GetType().GetProperty("Result")!.GetValue(task)!;
        object? failure = result[2];
        string? message = failure == null ? null : (string?)failure.GetType().GetProperty("Message")!.GetValue(failure);
        return ((int)result[0]!, (int)result[1]!, message);
    }

    private static async Task<(decimal OutputBytes, decimal PeakBytes)> EstimateResumeStorageAsync(string path, bool zarr,
        decimal annotationBytes = 0, decimal outputAnnotationBytes = 0)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var replay = await OpenMosaicReplayAsync(path);
        return ((decimal OutputBytes, decimal PeakBytes))replay.GetType().GetMethod("EstimateStorage", Internal)!
            .Invoke(replay, [zarr, annotationBytes, outputAnnotationBytes])!;
    }

    private static async Task<decimal> EstimateResumeAnnotationBytesAsync(string path)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var replay = await OpenMosaicReplayAsync(path);
        return await (Task<decimal>)replay.GetType().GetMethod("EstimateRecoveryAnnotationBytesAsync", Internal)!
            .Invoke(replay, [CancellationToken.None])!;
    }

    private static async Task<decimal> EstimateResumeOutputAnnotationBytesAsync(string path, bool zarr)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var replay = await OpenMosaicReplayAsync(path);
        return await (Task<decimal>)replay.GetType().GetMethod("EstimateOutputAnnotationBytesAsync", Internal)!
            .Invoke(replay, [zarr, CancellationToken.None])!;
    }

    private static async Task<object> OpenMosaicReplayAsync(string path)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var source = await OpenCameraReviewAsync(path);
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraMosaicReplay", throwOnError: true)!;
        return Activator.CreateInstance(type, Internal, binder: null, args: [source], culture: null)!;
    }

    private static async Task CheckMosaicReviewAsync(string tiffPath, string zarrPath, Size raster)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var points = new[] { new Point(CameraWidth - 1, CameraHeight - 1), new Point(CameraWidth, CameraHeight - 1),
            new Point(CameraWidth - 1, CameraHeight), new Point(raster.Width - 1, raster.Height - 1) };
        int[] columns = [0, 1, 0, 1];
        int[] rows = [0, 0, 1, 1];
        foreach (string path in new[] { tiffPath, zarrPath })
        {
            var review = await OpenCameraReviewAsync(path);
            var mosaic = review.GetType().GetProperty("Mosaic", Internal)!.GetValue(review)
                ?? throw new InvalidDataException("Mosaic metadata is missing from camera review.");
            var at = mosaic.GetType().GetMethod("FieldAt", Internal, null, [typeof(Point)], null)!;
            for (int i = 0; i < points.Length; i++)
            {
                var field = at.Invoke(mosaic, [points[i]])!;
                Require((int)field.GetType().GetProperty("Row")!.GetValue(field)! == rows[i]
                    && (int)field.GetType().GetProperty("Column")!.GetValue(field)! == columns[i],
                    $"Review selected the wrong field near the boundary at {points[i]}.");
            }
            Require(at.Invoke(mosaic, [new Point(raster.Width, raster.Height - 1)]) == null,
                "Mosaic review selected a field outside the image.");
            var (preview, extent) = await RenderCameraReviewWithExtentAsync(review, 0, 1, 0, 100);
            using (preview)
            {
                var expected = path == tiffPath ? new RectangleD(0, 0, 350, 302) : new RectangleD(0, 0, 352, 304);
                Require(extent.Equals(expected), "The review preview projected its pyramid level over the wrong source bounds.");
            }
            // This crop crosses both storage tiles and odd field boundaries. The last crop is one edge pixel.
            Rectangle[] regions = [new(253, 252, 68, 32), new(raster.Width - 1, raster.Height - 1, 1, 1)];
            foreach (var region in regions)
            {
                var (image, readPixel) = await RenderCameraRegionAsync(review, 0, 1, 0, region);
                using var crop = image;
                Require(crop.Size == region.Size, "The detail view did not retain the requested pixel dimensions.");
                for (int y = 0; y < region.Height; y++)
                for (int x = 0; x < region.Width; x++)
                {
                    var position = new Point(region.X + x, region.Y + y);
                    int sample = MonoSample(position.X % CameraWidth, position.Y % CameraHeight, 1);
                    int display = sample >> 8;
                    Require(readPixel(position) == (sample, (int?)null, (int?)null)
                        && crop.GetPixel(x, y) == System.Drawing.Color.FromArgb(display, display, display),
                        $"Full-resolution detail read the wrong mosaic pixel at {region.X + x}, {region.Y + y}.");
                }
            }
        }

        string metadataPath = Path.Combine(zarrPath, "zarr.json");
        string original = File.ReadAllText(metadataPath);
        var metadata = JsonNode.Parse(original)!.AsObject();
        metadata["attributes"]!["bioimager"]!["mosaicFields"]!["path"] = "../region.ome.tif";
        try
        {
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            var review = await OpenCameraReviewAsync(zarrPath);
            Require(review.GetType().GetProperty("Mosaic", Internal)!.GetValue(review) == null,
                "Camera review accepted a field log outside its Zarr dataset.");
            using var preview = await RenderCameraReviewAsync(review, 0, 0, 0, 100);
            Require(preview.Width > 0, "Missing field metadata prevented review.");
        }
        finally
        {
            File.WriteAllText(metadataPath, original);
        }
        Console.WriteLine("Camera review located fields and read original-resolution pixels at seams and cropped edges in both formats.");
    }

    private static async Task CheckMosaicTiffPyramidAsync(string output)
    {
        const int width = 1027, height = 515;
        string directory = Directory.CreateDirectory(Path.Combine(output, "mosaic-pyramid")).FullName;
        string path = Path.Combine(directory, "mosaic.ome.tiff");
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        var fields = new List<int>();
        var updates = new List<CameraTiffMosaicProgress>();
        await Microscope.TakeSlideAsync(path, new RectangleD(0, 0, width * 0.5, height * 0.4), 0, 5, true,
            new InlineProgress<int>(fields.Add), CancellationToken.None, new InlineProgress<CameraTiffMosaicProgress>(status =>
            {
                Require(fields.Count == 12 && !File.Exists(path), "Finalization started before capture ended or after publication.");
                if (status.Phase == CameraTiffMosaicPhase.WritingPyramid && updates.All(update => update.Phase != status.Phase))
                    CheckStagedDirectories(Directory.EnumerateDirectories(directory, ".bioimager-*").Single());
                updates.Add(status);
            }));
        Require(fields.SequenceEqual(Enumerable.Range(1, 12)), "Finalization changed the camera field counts.");
        CameraTiffMosaicPhase[] phases = [CameraTiffMosaicPhase.WritingMosaic, CameraTiffMosaicPhase.WritingPyramid,
            CameraTiffMosaicPhase.Saving];
        Require(updates.Select(status => status.Phase).Distinct().SequenceEqual(phases)
            && updates.Where(status => status.Percent == null).Select(status => status.Phase).SequenceEqual([phases[2]]),
            "The TIFF mosaic finalization did not report all phases in order.");
        CheckPercentages(updates, phases[0], 5 * 3 * Channels);
        CheckPercentages(updates, phases[1], (3 * 2 + 1) * Channels);
        Require(Directory.EnumerateFileSystemEntries(directory).SequenceEqual(new[] { path }),
            "The TIFF mosaic left scratch data behind.");
        Require(await VerifySavedScanAsync(path) == (12, 0, null) && await VerifySavedPyramidAsync(path) == (2 * Channels, 0, null),
            "The TIFF mosaic failed full-resolution field or reduced-resolution plane verification.");
        using var tiff = OpenTiff(path);
        Require(tiff.NumberOfDirectories() == Channels, "Reduced mosaic pages entered the primary TIFF page chain.");
        for (short channel = 0; channel < Channels; channel++)
        {
            Require(tiff.SetDirectory(channel), "A mosaic channel is missing.");
            var entry = tiff.GetField(TiffTag.SUBIFD);
            Require(entry is { Length: 2 } && entry[0].ToInt() == 2, "A mosaic channel lost a reduction.");
            for (int level = 1; level <= 2; level++)
            {
                using var stream = File.OpenRead(path);
                using var reduced = NetVips.Image.NewFromStream(stream,
                    kwargs: new NetVips.VOption { { "page", (int)channel }, { "subifd", level - 1 } });
                Require(reduced.Width == width >> level && reduced.Height == height >> level,
                    "The mosaic reduction has the wrong dimensions.");
                var points = new[] { (0, 0), (CameraWidth >> level, CameraHeight >> level),
                    (reduced.Width - 1, reduced.Height - 1) };
                foreach (var (x, y) in points)
                    Require(reduced.Getpoint(x, y)[0] == ExpectedMean(level, x, y, channel),
                        $"Wrong mosaic mean at ({x}, {y}), channel {channel}, level {level}.");
            }
        }

        string plain = Path.Combine(directory, "single-resolution.ome.tif");
        updates.Clear();
        await Microscope.TakeSlideAsync(plain, new RectangleD(0, 0, 175.25, 121.1), 0, 5, false,
            null, CancellationToken.None, new InlineProgress<CameraTiffMosaicProgress>(updates.Add));
        using var flat = OpenTiff(plain);
        Require(flat.NumberOfDirectories() == Channels && flat.GetField(TiffTag.SUBIFD) == null,
            "The single-resolution mosaic contains a pyramid.");
        Require(updates.Select(status => status.Phase).Distinct().SequenceEqual([phases[0], phases[2]]),
            "The single-resolution mosaic reported pyramid progress.");
        CheckPercentages(updates, phases[0], 2 * 2 * Channels);
        Console.WriteLine("TIFF mosaics preserved pyramid pixels and reported tile progress for each finalization phase.");

        static void CheckStagedDirectories(string scratch)
        {
            Require(Directory.Exists(Path.Combine(scratch, "capture.ome.zarr", "0")),
                "The full-resolution recovery data did not survive until pyramid finalization.");
            using var diagnostics = new StringWriter();
            var original = Console.Error;
            try
            {
                Console.SetError(diagnostics);
                using var staged = OpenTiff(Path.Combine(scratch, "mosaic.tif"));
                Require(staged.NumberOfDirectories() == Channels, "The staged TIFF did not contain exactly the full-resolution pages.");
                for (short page = 0; page < Channels; page++)
                    Require(staged.SetDirectory(page) && staged.GetField(TiffTag.SUBIFD) == null,
                        "A staged full-resolution page linked to a reduction before its pixels were written.");
            }
            finally
            {
                Console.SetError(original);
            }
            Require(!diagnostics.ToString().Contains("SubIFD", StringComparison.Ordinal),
                "Reading the staged TIFF reported an invalid SubIFD tag.");
        }

        static void CheckPercentages(List<CameraTiffMosaicProgress> updates, CameraTiffMosaicPhase phase, int tileCount)
        {
            var actual = updates.Where(status => status.Phase == phase).Select(status => status.Percent);
            var expected = Enumerable.Range(0, tileCount + 1).Select(written => (int?)(100 * written / tileCount));
            Require(actual.SequenceEqual(expected), $"Incorrect tile progress for {phase}.");
        }

        static int ExpectedMean(int level, int x, int y, int channel)
        {
            if (level == 0)
                return MonoSample(x % CameraWidth, y % CameraHeight, channel);
            int left = 2 * x, top = 2 * y;
            return (ExpectedMean(level - 1, left, top, channel) + ExpectedMean(level - 1, left + 1, top, channel)
                + ExpectedMean(level - 1, left, top + 1, channel) + ExpectedMean(level - 1, left + 1, top + 1, channel) + 2) / 4;
        }
    }

    private static async Task CheckMosaicFieldExportAsync(string output)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, "field-export")).FullName;
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        const double exposureMilliseconds = 17.25;
        const double stageZ = 45.125;
        Microscope.SetCameraExposureMilliseconds(exposureMilliseconds);
        var area = new RectangleD(12.5, 23.5, 175.25, 205.6);
        const int width = 50;
        const int height = CameraHeight;
        foreach (bool zarr in new[] { false, true })
        {
            string format = zarr ? "zarr" : "tiff";
            string source = Path.Combine(directory, zarr ? "source.ome.zarr" : "source.ome.tif");
            SetFocusMarker(camera, 0);
            await Microscope.TakeSlideAsync(source, area, 0, stageZ,
                progress: new InlineProgress<int>(captured => SetFocusMarker(camera, captured)));
            var review = await OpenCameraReviewAsync(source);
            string metadataPath = Path.Combine(directory, $"mosaic-metadata-{format}.csv");
            var metadataProgress = new List<(long Rows, long Total, bool Publishing)>();
            await ExportCameraMetadataAsync(review, metadataPath, reportProgress: metadataProgress.Add);
            var metadata = ReadAcquisitionMetadata(metadataPath);
            CheckMetadataProgress(metadataProgress, 4 * Channels);
            Require(metadata.Count == 4 * Channels && metadata.Select((record, i) =>
            {
                int row = i / (2 * Channels);
                int col = i / Channels % 2;
                return record[1] == "" && record[2] == "" && record[9] == ""
                    && record[5] == (row + 1).ToString(CultureInfo.InvariantCulture)
                    && record[6] == (col + 1).ToString(CultureInfo.InvariantCulture)
                    && DateTimeOffset.Parse(record[8], CultureInfo.InvariantCulture) == ReadFieldAcquisitionStart(review, row, col)
                    && Math.Abs(double.Parse(record[10], CultureInfo.InvariantCulture) - exposureMilliseconds) < 1e-9
                    && double.Parse(record[11], CultureInfo.InvariantCulture) == stageZ
                    && Math.Abs(double.Parse(record[12], CultureInfo.InvariantCulture) - (area.X + col * 150.5)) < 1e-8
                    && Math.Abs(double.Parse(record[13], CultureInfo.InvariantCulture) - (area.Y + row * 102.8)) < 1e-8;
            }).All(matches => matches), "The mosaic metadata CSV did not retain the acquired fields, stage position, timing or exposure.");
            string path = Path.Combine(directory, $"field-from-{format}.ome.tif");
            await ExportCameraFieldAsync(review, path, 1, 1);
            Require(ReadStoredAcquisitionStart(path) == ReadFieldAcquisitionStart(review, 1, 1),
                "The field export changed the field's acquisition time.");
            Require(await VerifySavedSeriesAsync(path) == (Channels, 0, null), "The exported field's checksum did not match each saved channel.");
            string changed = Path.Combine(directory, $"altered-field-from-{format}.ome.tif");
            RewriteFieldWithChangedPixel(path, changed);
            var checkedField = await VerifySavedSeriesAsync(changed);
            Require(checkedField.Checked == Channels && checkedField.Failed == 1
                && checkedField.FirstFailure?.Contains("channel 2 (Caméra 2)") == true,
                $"Verification did not report the changed field export channel: {checkedField}");
            using (var tiff = OpenTiff(path))
            {
                var ome = ReadOme(tiff);
                var pixels = ome.Descendants(Ome + "Pixels").Single();
                Require((int)pixels.Attribute("SizeX")! == width && (int)pixels.Attribute("SizeY")! == height
                    && (int)pixels.Attribute("SizeC")! == Channels && tiff.NumberOfDirectories() == Channels
                    && (int)pixels.Attribute("SizeZ")! == 1 && (int)pixels.Attribute("SizeT")! == 1
                    && (string?)pixels.Attribute("Type") == "uint16",
                    "Field export did not preserve the cropped footprint or channel layout.");
                Require(Math.Abs((double)pixels.Attribute("PhysicalSizeX")! - 0.5) < 1e-8
                    && Math.Abs((double)pixels.Attribute("PhysicalSizeY")! - 0.4) < 1e-8
                    && (string?)pixels.Attribute("PhysicalSizeXUnit") == "µm"
                    && (string?)pixels.Attribute("PhysicalSizeYUnit") == "µm", "The exported field lost its pixel calibration.");
                Require(pixels.Elements(Ome + "Channel").Select(channel => (string?)channel.Attribute("Name"))
                    .SequenceEqual(new[] { "Caméra 1", "Caméra 2" }), "The field export lost camera channel names.");
                Require(ome.Descendants(Ome + "Description").Single().Value.Contains("Source pixel origin (301, 257)"),
                    "The exported TIFF lost its field's mosaic coordinates.");
                var provenance = ome.Descendants(Ome + "MapAnnotation").Single(annotation =>
                    (string?)annotation.Attribute("Namespace") == "urn:bioimager:source-field:1");
                string SourceValue(string key) => provenance.Descendants(Ome + "M").Single(entry => (string?)entry.Attribute("K") == key).Value;
                Require(Math.Abs(double.Parse(SourceValue("originXMicrometers"), CultureInfo.InvariantCulture) - 150.5) < 1e-8 &&
                    Math.Abs(double.Parse(SourceValue("originYMicrometers"), CultureInfo.InvariantCulture) - 102.8) < 1e-8,
                    "The TIFF metadata did not record the calibrated offset from the mosaic origin.");
                var origin = ome.Descendants(Ome + "StageLabel").Single();
                CheckPosition(origin, "");
                var planes = pixels.Elements(Ome + "Plane").ToArray();
                Require(planes.Length == Channels, "The field export did not include every plane's metadata.");
                byte[] row = new byte[width * 2];
                for (short c = 0; c < Channels; c++)
                {
                    var plane = planes[c];
                    CheckPosition(plane, "Position");
                    Require((int)plane.Attribute("TheC")! == c && (double)plane.Attribute("ExposureTime")! == exposureMilliseconds / 1000
                        && (string?)plane.Attribute("ExposureTimeUnit") == "s", "The field export lost its channel exposure.");
                    Require(tiff.SetDirectory(c), "An exported channel page is missing.");
                    for (int y = 0; y < height; y++)
                    {
                        Require(tiff.ReadScanline(row, y), "An exported field scanline did not decode.");
                        for (int x = 0; x < width; x++)
                        {
                            ushort expected = x == 0 && y == 0 ? FocusMarker(2, c) : MonoSample(x, y, c);
                            Require(BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(x * 2)) == expected,
                                $"Wrong exported field pixel at ({x}, {y}), channel {c}.");
                        }
                    }
                }
            }

            var original = File.ReadAllBytes(path);
            try
            {
                await ExportCameraFieldAsync(review, path, 0, 0);
                throw new InvalidOperationException("Field export replaced an existing file.");
            }
            catch (IOException)
            {
                Require(original.SequenceEqual(File.ReadAllBytes(path)), "Field export altered an existing file.");
            }
            string canceled = Path.Combine(directory, $"canceled-from-{format}.ome.tif");
            try
            {
                await ExportCameraFieldAsync(review, canceled, 1, 1, new CancellationToken(canceled: true));
                throw new InvalidOperationException("An export succeeded after cancellation.");
            }
            catch (OperationCanceledException)
            {
                Require(!File.Exists(canceled) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "Canceled field export left a staged or published TIFF.");
            }
            await CheckZarrFieldExportAsync(review, directory, format, exposureMilliseconds, stageZ);
            await CheckPyramidalFieldExportsAsync(review, directory, format);
            await CheckMosaicFieldBatchAsync(review, source, directory, format);
        }
        await CheckWideTiffFieldPyramidAsync(directory);
        await CheckIndexedFieldBatchAsync(directory);
        await CheckIncompleteFieldExportAsync(directory);
        Console.WriteLine("Field export verified pixels and preserved channels, calibration, exposures, and stage position from TIFF and Zarr.");

        static void CheckPosition(XElement element, string prefix) =>
            Require(Math.Abs((double)element.Attribute(prefix + "X")! - 163) < 1e-8
                && Math.Abs((double)element.Attribute(prefix + "Y")! - 126.3) < 1e-8
                && (double)element.Attribute(prefix + "Z")! == stageZ, "The field export lost its recorded stage coordinates.");
    }

    private static async Task CheckWideTiffFieldPyramidAsync(string directory)
    {
        const int width = 13057, height = 259, tileSize = 256;
        using var camera = new BioImage("wide-field");
        camera.UpdateCoords(1, 1, 1, BioImage.Order.CZT);
        camera.Resolutions.Add(new Resolution(width, height, PixelFormat.Format16bppGrayScale, 1, 1, 1, 0, 0, 0));
        var pixels = new byte[width * height * 2];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan((y * width + x) * 2), (ushort)(x + 7 * y));
        camera.Buffers.Add(new Bitmap(width, height, PixelFormat.Format16bppGrayScale, pixels, new ZCT(), "wide-field"));
        MicroscopeSetup.simImage = camera;

        var objective = Microscope.Objectives.List[0];
        string source = Path.Combine(directory, "wide-source.ome.zarr");
        await Microscope.TakeSlideAsync(source, new RectangleD(0, 0, objective.ViewWidth, objective.ViewHeight), 0, 0);
        string path = Path.Combine(directory, "wide-field-pyramid.ome.tif");
        var updates = new List<(string Message, long Completed, long? Total)>();
        await ExportCameraFieldAsync(await OpenCameraReviewAsync(source), path, 0, 0, pyramidal: true,
            phaseProgress: new InlineProgress<(string Message, long Completed, long? Total)>(updates.Add));
        CheckRebuildProgress(updates, "Field 1, 1 · Reading source pixels for channel 1 of 1", (long)width * height);
        CheckRebuildProgress(updates, "Field 1, 1 · Writing full-resolution TIFF tiles for channel 1 of 1",
            ((width + tileSize - 1) / tileSize) * ((height + tileSize - 1) / tileSize));
        using var tiff = OpenTiff(path);
        Require(tiff.IsTiled() && tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt() == width &&
            tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt() == height, "The wide TIFF field did not retain its tiled full-resolution plane.");
        var edgeTile = ReadTiffSegment(tiff, width - 1, height - 1);
        int edgeSample = ((height - 1) % tileSize * tileSize + (width - 1) % tileSize) * 2;
        Require(BinaryPrimitives.ReadUInt16LittleEndian(edgeTile.AsSpan(edgeSample)) == width - 1 + 7 * (height - 1),
            "The wide TIFF field lost the sample at the last tile of its second stripe.");
        Require(await VerifySavedSeriesAsync(path) == (1, 0, null) && await VerifySavedPyramidAsync(path) == (6, 0, null),
            "The wide TIFF field could not verify its full-resolution plane and six reduced levels.");
        Console.WriteLine("PASS wide TIFF field preserved its last tile stripe and six pyramid levels");

        string copy = Path.Combine(directory, "wide-series-pyramid.ome.tif");
        await CheckSavedSeriesCopyAsync(path, copy);
        using var copiedTiff = OpenTiff(copy);
        XName pyramidTable = XName.Get("PyramidChecksums", "urn:bioimager:pyramid-checksums:1");
        Require(ReadOme(tiff).Descendants(pyramidTable).Single().Value == ReadOme(copiedTiff).Descendants(pyramidTable).Single().Value,
            "Streaming a wide TIFF series changed its reduced pixels or dimensions across tile stripes.");
        await CheckSavedSeriesCopyAsync(path, Path.Combine(directory, "wide-preserved-pyramid.ome.tif"), preservePyramid: true);
    }

    private static async Task CheckPyramidalFieldExportsAsync(object review, string directory, string sourceFormat)
    {
        foreach (bool omeZarr in new[] { false, true })
        {
            string extension = omeZarr ? ".ome.zarr" : ".ome.tif";
            string format = omeZarr ? "Zarr" : "TIFF";
            var phases = new List<(string Message, long Completed, long? Total)>();
            var phaseProgress = new InlineProgress<(string Message, long Completed, long? Total)>(phases.Add);
            const string crop = "Field 2, 2 · ";
            string building = $"{crop}Building {format} pyramid tiles";
            string single = Path.Combine(directory, $"pyramid-from-{sourceFormat}{extension}");
            decimal croppedBytes = (omeZarr ? 50m * 512 + 25m * 129 : 3m * 256 * 256) * sizeof(ushort) * Channels;
            decimal fullBytes = (omeZarr ? 512m * 512 + 151m * 129 : 5m * 256 * 256) * sizeof(ushort) * Channels;
            var singleEstimate = await EstimateFieldExportAsync(review, single, 1, 1, pyramidal: true);
            Require(singleEstimate.Fields == 1 && singleEstimate.PixelBytes == croppedBytes && singleEstimate.AvailableBytes.HasValue
                && !Path.Exists(single), "Preflight did not estimate the cropped field, its pyramid and destination space.");
            await ExportCameraFieldAsync(review, single, 1, 1, pyramidal: true, phaseProgress: phaseProgress);
            CheckRebuildProgress(phases, $"{crop}Writing full-resolution {format} pixels", 50L * CameraHeight * Channels);
            if (!omeZarr)
                CheckRebuildProgress(phases, crop + "Checking full-resolution pixels", 50L * CameraHeight * Channels);
            CheckRebuildProgress(phases, building, Channels);
            CheckRebuildProgress(phases, crop + "Recording pyramid checksums", 25L * ((CameraHeight + (omeZarr ? 1 : 0)) / 2) * Channels);
            Require(phases[^1] == ($"{crop}Saving OME-{format}…", 0, null), "The field export did not show its final save phase.");
            await CheckPyramidAsync(single, 50, 163, 126.3);

            string interrupted = Path.Combine(directory, $"interrupted-pyramid-from-{sourceFormat}{extension}");
            using (var cancellation = new CancellationTokenSource())
            {
                var interrupt = new InlineProgress<(string Message, long Completed, long? Total)>(status =>
                {
                    if (status.Message.StartsWith(building, StringComparison.Ordinal) && status.Completed > 0)
                        cancellation.Cancel();
                });
                try
                {
                    await ExportCameraFieldAsync(review, interrupted, 1, 1, cancellation.Token, pyramidal: true, phaseProgress: interrupt);
                    throw new InvalidOperationException("The field export ignored cancellation during pyramid construction.");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    Require(!Path.Exists(interrupted) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                        "Canceling while building the pyramid left a staged or published field.");
                }
            }

            string batch = Directory.CreateDirectory(Path.Combine(directory, $"pyramid-batch-{format}-from-{sourceFormat}")).FullName;
            var batchEstimate = await EstimateFieldBatchAsync(review, batch, [(0, 0), (1, 1), (1, 1)],
                resume: false, omeZarr: omeZarr, pyramidal: true);
            Require(batchEstimate.Fields == 2 && batchEstimate.PixelBytes == fullBytes + croppedBytes
                && !Directory.EnumerateFileSystemEntries(batch).Any(), "Batch preflight double-counted a field or created export files.");
            using var stop = new CancellationTokenSource();
            try
            {
                await ExportCameraFieldsAsync(review, batch, [(0, 0), (1, 1)], new InlineProgress<int>(_ => stop.Cancel()),
                    stop.Token, includeIndex: true, omeZarr: omeZarr, pyramidal: true);
                throw new InvalidOperationException("The pyramidal field batch ignored cancellation.");
            }
            catch (OperationCanceledException)
            {
                Require(!Path.Exists(Path.Combine(batch, "source-field-2-2" + extension)) &&
                    !Directory.EnumerateDirectories(batch, ".bioimager-*").Any(), "The canceled pyramid batch left an unwanted field.");
            }
            string index = Path.Combine(batch, "source-field-index.csv");
            string selection = Path.Combine(batch, "source-field-selection.csv");
            Require(ReadBatchIndex(index, pyramidal: true).Length == 1 && ReadBatchIndex(selection, pyramidal: true).Length == 2,
                "The canceled batch did not record its pyramid setting.");
            var before = Directory.GetFileSystemEntries(batch).Order().ToArray();
            var resumeEstimate = await EstimateFieldBatchAsync(review, batch, null, resume: true, omeZarr: !omeZarr, pyramidal: false);
            Require(resumeEstimate.Fields == 1 && resumeEstimate.PixelBytes == croppedBytes &&
                before.SequenceEqual(Directory.GetFileSystemEntries(batch).Order()),
                "Resume preflight did not use the saved format and pyramid setting for just the pending field.");
            await CheckPyramidAsync(Path.Combine(batch, "source-field-1-1" + extension), CameraWidth, 12.5, 23.5);
            phases.Clear();
            Require(await ResumeSavedCameraBatchAsync(review, batch, phaseProgress: phaseProgress) == (1, 1),
                "Resume did not reuse the completed pyramid.");
            const string first = "Field 1, 1 · ";
            CheckRebuildProgress(phases, first + "Comparing full-resolution pixels", (long)CameraWidth * CameraHeight * Channels);
            CheckRebuildProgress(phases, first + "Checking saved pyramid pixels",
                (long)((CameraWidth + (omeZarr ? 1 : 0)) / 2) * ((CameraHeight + (omeZarr ? 1 : 0)) / 2) * Channels);
            Require(phases.FindLastIndex(update => update.Message.StartsWith(first + "Checking saved pyramid pixels", StringComparison.Ordinal)) <
                phases.FindIndex(update => update.Message.StartsWith(crop, StringComparison.Ordinal)) &&
                phases[^1] == ("Saving batch CSV index…", 0, null),
                "The resumed batch did not finish verification before exporting the next field and saving its index.");
            await CheckPyramidAsync(Path.Combine(batch, "source-field-2-2" + extension), 50, 163, 126.3);
            var completeEstimate = await EstimateFieldBatchAsync(review, batch, null, resume: true, omeZarr: false, pyramidal: false);
            Require(completeEstimate.Fields == 0 && completeEstimate.PixelBytes == 0,
                "A verification-only resume estimated new image data.");
            Require(await ResumeSavedCameraBatchAsync(review, batch) == (0, 2), "Resume rewrote a completed pyramid batch.");
            Console.WriteLine($"PASS {sourceFormat} mosaic to {format} pyramids, including pending field storage estimates");

            async Task CheckPyramidAsync(string path, int width, double stageX, double stageY)
            {
                Require(await VerifySavedSeriesAsync(path) == (Channels, 0, null) &&
                    await VerifySavedPyramidAsync(path) == (Channels, 0, null),
                    "The field export did not preserve the full-resolution or pyramid checksums.");
                if (omeZarr)
                {
                    await using var zarr = await OmeZarrReader.OpenAsync(path);
                    var image = zarr.AsMultiscaleImage();
                    var level = await image.OpenResolutionLevelAsync(0, datasetIndex: 1);
                    Require(level.Shape.SequenceEqual([1, Channels, 1, (CameraHeight + 1) / 2, (width + 1) / 2]),
                        "The Zarr pyramid has the wrong reduced dimensions.");
                    var metadata = zarr.RawAttributes!.Value.GetProperty("ome").GetProperty("multiscales")[0];
                    var transforms = metadata.GetProperty("datasets")[1].GetProperty("coordinateTransformations");
                    var shift = transforms[1].GetProperty("translation");
                    Require(Math.Abs(shift[4].GetDouble() - stageX) < 1e-8 && Math.Abs(shift[3].GetDouble() - stageY) < 1e-8 &&
                        transforms[0].GetProperty("scale")[4].GetDouble() == 1.0,
                        "The reduced Zarr field has a different stage origin or pixel scale.");
                    var sample = await level.ReadTileAsync(2, 1, 1, 1);
                    Require(BinaryPrimitives.ReadUInt16LittleEndian((byte[])sample!.Data) == MonoSample(4, 2, 0),
                        "The Zarr pyramid changed the expected sample.");
                }
                else
                {
                    using var tiff = OpenTiff(path);
                    var origin = ReadOme(tiff).Descendants(Ome + "StageLabel").Single();
                    Require(tiff.IsTiled() && Math.Abs((double)origin.Attribute("X")! - stageX) < 1e-8 &&
                        Math.Abs((double)origin.Attribute("Y")! - stageY) < 1e-8, "The TIFF field pyramid changed its stage origin.");
                    var offset = tiff.GetField(TiffTag.SUBIFD)[1].TolongArray().Single();
                    Require(tiff.SetSubDirectory(offset) && tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt() == width / 2 &&
                        tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt() == CameraHeight / 2, "The TIFF SubIFD has the wrong reduced dimensions.");
                    var tile = ReadTiffSegment(tiff, 0, 0);
                    int tileWidth = tiff.GetField(TiffTag.TILEWIDTH)[0].ToInt();
                    var expected = (MonoSample(4, 2, 0) + MonoSample(5, 2, 0) +
                        MonoSample(4, 3, 0) + MonoSample(5, 3, 0) + 2) / 4;
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(tile.AsSpan((tileWidth + 2) * 2)) == expected,
                        "The TIFF pyramid changed the expected reduced sample.");
                }
            }
        }
    }

    private static async Task CheckZarrFieldExportAsync(object review, string directory, string sourceFormat,
        double exposureMilliseconds, double stageZ)
    {
        string path = Path.Combine(directory, $"field-from-{sourceFormat}.ome.zarr");
        await ExportCameraFieldAsync(review, path, 1, 1);
        Require(await VerifySavedSeriesAsync(path) == (Channels, 0, null), "The exported Zarr field failed its channel checksums.");
        Require(ReadStoredAcquisitionStart(path) == ReadFieldAcquisitionStart(review, 1, 1),
            "The Zarr field export lost the acquisition time.");
        await using (var zarr = await OmeZarrReader.OpenAsync(path))
        {
            var metadata = zarr.RawAttributes!.Value;
            var multiscale = metadata.GetProperty("ome").GetProperty("multiscales")[0];
            var transform = multiscale.GetProperty("datasets")[0].GetProperty("coordinateTransformations");
            var scale = transform[0].GetProperty("scale");
            var origin = transform[1].GetProperty("translation");
            Require(Close(scale[4].GetDouble(), 0.5) && Close(scale[3].GetDouble(), 0.4) &&
                multiscale.GetProperty("axes").EnumerateArray().Skip(2).All(axis => axis.GetProperty("unit").GetString() == "micrometer") &&
                Close(origin[4].GetDouble(), 163) && Close(origin[3].GetDouble(), 126.3) && Close(origin[2].GetDouble(), stageZ),
                "The Zarr field export lost its calibrated stage coordinates.");
            var camera = metadata.GetProperty("bioimager");
            var source = camera.GetProperty("sourceField");
            Require(Close(source.GetProperty("originXMicrometers").GetDouble(), 150.5) &&
                Close(source.GetProperty("originYMicrometers").GetDouble(), 102.8),
                "The Zarr metadata did not record the calibrated offset from the mosaic origin.");
            Require(camera.GetProperty("fieldProvenance").GetString()!.Contains("Source pixel origin (301, 257)") &&
                camera.GetProperty("cameraChannelNames").EnumerateArray().Select(name => name.GetString()).SequenceEqual(["Caméra 1", "Caméra 2"]) &&
                camera.GetProperty("planeExposureSecondsByChannel")[0][0].EnumerateArray()
                    .All(exposure => Close(exposure.GetDouble() * 1000, exposureMilliseconds)),
                "The Zarr field export lost its field coordinates, channels or exposure.");
            var level = await zarr.AsMultiscaleImage().OpenResolutionLevelAsync(0);
            Require(level.Shape.SequenceEqual([1, Channels, 1, CameraHeight, 50]), "The exported Zarr field has the wrong cropped shape.");
            for (int c = 0; c < Channels; c++)
            {
                var plane = await level.ReadTileAsync(0, 0, 50, CameraHeight, c: c);
                var bytes = (byte[])plane!.Data;
                for (int y = 0; y < CameraHeight; y++)
                for (int x = 0; x < 50; x++)
                    Require(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((y * 50 + x) * 2)) ==
                        (x == 0 && y == 0 ? FocusMarker(2, c) : MonoSample(x, y, c)), "A Zarr export changed a cropped field sample.");
            }
        }
        string metadataPath = Path.Combine(path, "zarr.json");
        byte[] originalMetadata = File.ReadAllBytes(metadataPath);
        try
        {
            await ExportCameraFieldAsync(review, path, 0, 0);
            throw new InvalidOperationException("The Zarr field export replaced an existing dataset.");
        }
        catch (IOException)
        {
            Require(File.ReadAllBytes(metadataPath).SequenceEqual(originalMetadata), "The existing Zarr dataset was altered.");
        }

        string batch = Directory.CreateDirectory(Path.Combine(directory, $"zarr-batch-from-{sourceFormat}")).FullName;
        using var stop = new CancellationTokenSource();
        try
        {
            await ExportCameraFieldsAsync(review, batch, [(0, 0), (1, 1)], new InlineProgress<int>(_ => stop.Cancel()),
                stop.Token, includeIndex: true, omeZarr: true);
            throw new InvalidOperationException("The Zarr batch completed despite cancellation.");
        }
        catch (OperationCanceledException)
        {
            Require(Directory.EnumerateDirectories(batch).Select(Path.GetFileName).SequenceEqual(["source-field-1-1.ome.zarr"]),
                "The canceled Zarr batch left a staged or unwanted field directory.");
        }
        Require(await ResumeSavedCameraBatchAsync(review, batch) == (1, 1) &&
            ReadBatchIndex(Path.Combine(batch, "source-field-index.csv")).Select(row => row[0])
                .SequenceEqual(["./source-field-1-1.ome.zarr", "./source-field-2-2.ome.zarr"]),
            "Resuming a Zarr batch did not verify the saved field and publish the remaining field in the original format.");
        Require(await ResumeSavedCameraBatchAsync(review, batch) == (0, 2), "A completed Zarr batch was written again.");
        Console.WriteLine($"PASS {sourceFormat} mosaic to Zarr fields preserves cropped pixels, channel metadata, calibration and batch resume");

        static bool Close(double a, double b) => Math.Abs(a - b) < 1e-8;
    }

    private static async Task CheckMosaicFieldBatchAsync(object review, string sourcePath, string directory, string format)
    {
        string batch = Directory.CreateDirectory(Path.Combine(directory, $"batch-{format}")).FullName;
        var counts = new List<int>();
        var movedMetadata = new List<(string Original, string Backup)>();
        try
        {
            await ExportCameraFieldsAsync(review, batch, [(1, 1), (0, 1), (1, 0), (1, 1)], new InlineProgress<int>(count =>
            {
                counts.Add(count);
                if (count == 1)
                    HideZarrMetadata();
            }));
        }
        finally
        {
            RestoreZarrMetadata();
        }
        Require(counts.SequenceEqual([1, 2, 3]) && Directory.GetFileSystemEntries(batch).Length == 3,
            "The field batch did not report each distinct output after opening its source.");
        (string Name, int Capture, int Width)[] expected = [
            ("source-field-1-2.ome.tif", 1, 50), ("source-field-2-1.ome.tif", 3, CameraWidth), ("source-field-2-2.ome.tif", 2, 50)];
        foreach (var (name, capture, width) in expected)
        {
            using var tiff = OpenTiff(Path.Combine(batch, name));
            var pixels = ReadOme(tiff).Descendants(Ome + "Pixels").Single();
            Require((int)pixels.Attribute("SizeX")! == width && (int)pixels.Attribute("SizeY")! == CameraHeight
                && tiff.NumberOfDirectories() == Channels
                && BinaryPrimitives.ReadUInt16LittleEndian(ReadTiffSegment(tiff, 0, 0)) == FocusMarker(capture, 0),
                $"The batch exported the wrong field or channels for {name}.");
        }

        string existing = Path.Combine(batch, expected[0].Name);
        byte[] original = File.ReadAllBytes(existing);
        string first = Path.Combine(batch, "source-field-1-1.ome.tif");
        try
        {
            await ExportCameraFieldsAsync(review, batch, [(0, 0), (0, 1)]);
            throw new InvalidOperationException("The batch accepted an existing destination.");
        }
        catch (IOException)
        {
            Require(!File.Exists(first) && File.ReadAllBytes(existing).SequenceEqual(original),
                "The exporter wrote a field before checking the rest of the batch for conflicts.");
        }

        string indexed = Directory.CreateDirectory(Path.Combine(directory, $"batch-indexed-{format}")).FullName;
        const string indexName = "source-field-index.csv";
        const string selectionName = "source-field-selection.csv";
        string index = Path.Combine(indexed, indexName);
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fi-FI");
            await ExportCameraFieldsAsync(review, indexed, [(1, 1), (0, 1), (1, 0), (1, 1)], includeIndex: true);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
        string source = format == "zarr" ? "./source.ome.zarr" : "./source.ome.tif";
        string[][] rows = ReadBatchIndex(index);
        Require(rows.Length == 3 && Directory.GetFileSystemEntries(indexed).Length == 5,
            "The field index did not contain exactly the completed TIFF files.");
        (string[] GridAndBounds, double StageX, double StageY)[] metadata = [
            (["1", "2", "301", "0", "50", "257"], 163, 23.5),
            (["2", "1", "0", "257", "301", "257"], 12.5, 126.3),
            (["2", "2", "301", "257", "50", "257"], 163, 126.3)];
        for (int i = 0; i < rows.Length; i++)
        {
            string[] row = rows[i];
            Require(row[0] == "./" + expected[i].Name && row[1] == source && File.Exists(Path.Combine(indexed, row[0]))
                && row.Skip(2).Take(6).SequenceEqual(metadata[i].GridAndBounds),
                "The index did not map an exported file to the correct source field.");
            Require(Math.Abs(Parse(row[8]) - 0.5) < 1e-8 && Math.Abs(Parse(row[9]) - 0.4) < 1e-8
                && Math.Abs(Parse(row[10]) - metadata[i].StageX) < 1e-8
                && Math.Abs(Parse(row[11]) - metadata[i].StageY) < 1e-8 && Parse(row[12]) == 45.125
                && row[13] == "1" && row[14] == "1", "The index lost physical metadata or used localized decimal formatting.");
        }
        static double Parse(string value) => double.Parse(value, CultureInfo.InvariantCulture);

        var originalIndex = File.ReadAllBytes(index);
        try
        {
            await ExportCameraFieldsAsync(review, indexed, [(0, 0)], includeIndex: true);
            throw new InvalidOperationException("The batch accepted an existing index.");
        }
        catch (IOException)
        {
            Require(originalIndex.SequenceEqual(File.ReadAllBytes(index)) && Directory.GetFileSystemEntries(indexed).Length == 5,
                "Index collision handling overwrote an index or exported a TIFF.");
        }

        string canceled = Directory.CreateDirectory(Path.Combine(directory, $"batch-canceled-{format}")).FullName;
        using var stop = new CancellationTokenSource();
        try
        {
            await ExportCameraFieldsAsync(review, canceled, [(1, 1), (0, 0), (0, 1)],
                new InlineProgress<int>(_ =>
                {
                    Require(File.Exists(Path.Combine(canceled, selectionName)), "The selection had not been saved before the TIFF was published.");
                    stop.Cancel();
                }), stop.Token, includeIndex: true);
            throw new InvalidOperationException("The canceled batch kept exporting fields.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Require(Directory.GetFileSystemEntries(canceled).Select(Path.GetFileName).Order()
                .SequenceEqual(["source-field-1-1.ome.tif", indexName, selectionName])
                && ReadBatchIndex(Path.Combine(canceled, indexName)).Select(row => row[0]).SequenceEqual(["./source-field-1-1.ome.tif"]),
                "A canceled batch retained scratch data or indexed a TIFF that was not published.");
        }

        string canceledIndex = Path.Combine(canceled, indexName);
        string savedSelection = Path.Combine(canceled, selectionName);
        byte[] selectionBytes = File.ReadAllBytes(savedSelection);
        Require(ReadBatchIndex(savedSelection).Select(row => row[0]).SequenceEqual([
            "./source-field-1-1.ome.tif", "./source-field-1-2.ome.tif", "./source-field-2-2.ome.tif"]),
            "The batch selection did not include both published and pending fields after cancellation.");
        string firstField = Path.Combine(canceled, "source-field-1-1.ome.tif");
        byte[] firstTiff = File.ReadAllBytes(firstField);
        review = await OpenCameraReviewAsync(sourcePath);
        counts.Clear();
        var updates = new List<(int Completed, int Total, bool Verifying)>();
        (int Written, int AlreadySaved) resumed;
        try
        {
            resumed = await ResumeSavedCameraBatchAsync(review, canceled, new InlineProgress<int>(counts.Add),
                batchProgress: new InlineProgress<(int Completed, int Total, bool Verifying)>(status =>
                {
                    updates.Add(status);
                    if (status.Verifying && status.Completed == 1)
                        HideZarrMetadata();
                }));
        }
        finally
        {
            RestoreZarrMetadata();
        }
        Require(counts.SequenceEqual([1, 2]) && File.ReadAllBytes(firstField).SequenceEqual(firstTiff)
            && resumed == (2, 1) && Directory.GetFileSystemEntries(canceled).Length == 5
            && File.ReadAllBytes(savedSelection).SequenceEqual(selectionBytes)
            && ReadBatchIndex(canceledIndex).Select(row => row[0]).SequenceEqual([
                "./source-field-1-1.ome.tif", "./source-field-1-2.ome.tif", "./source-field-2-2.ome.tif"]),
            "Resuming the batch did not skip the verified TIFF or merge the new files into its index.");
        Require(updates.SequenceEqual([(0, 1, true), (1, 1, true), (0, 2, false), (1, 2, false), (2, 2, false)]),
            "Resume did not finish verification before reporting progress for the two pending fields.");

        counts.Clear();
        byte[] resumedIndex = File.ReadAllBytes(canceledIndex);
        if (format == "zarr")
        {
            try
            {
                HideZarrMetadata();
                await ResumeSavedCameraBatchAsync(review, canceled);
                throw new InvalidOperationException("A later batch reused metadata from an earlier operation.");
            }
            catch (IOException ex) when (ex.Message.Contains("Could not verify the saved TIFF", StringComparison.Ordinal))
            {
                Require(File.ReadAllBytes(canceledIndex).SequenceEqual(resumedIndex)
                    && File.ReadAllBytes(firstField).SequenceEqual(firstTiff), "A failed source reopen changed the saved batch.");
            }
            finally
            {
                RestoreZarrMetadata();
            }
        }
        try
        {
            resumed = await ResumeSavedCameraBatchAsync(review, canceled, new InlineProgress<int>(counts.Add),
                batchProgress: new InlineProgress<(int Completed, int Total, bool Verifying)>(status =>
                {
                    if (status.Verifying && status.Completed == 1)
                        HideZarrMetadata();
                }));
        }
        finally
        {
            RestoreZarrMetadata();
        }
        Require(resumed == (0, 3) && counts.Count == 0 && File.ReadAllBytes(canceledIndex).SequenceEqual(resumedIndex),
            "Resuming a complete selection rewrote the existing index or fields.");

        void HideZarrMetadata()
        {
            if (format != "zarr")
                return;
            // Once the first field has been read, the batch reader already has the source metadata.
            foreach (string original in new[] { Path.Combine(sourcePath, "zarr.json"), Path.Combine(sourcePath, "0", "zarr.json") })
            {
                string backup = original + ".held-for-batch-test";
                File.Move(original, backup);
                movedMetadata.Add((original, backup));
            }
        }

        void RestoreZarrMetadata()
        {
            foreach (var (original, backup) in movedMetadata)
                File.Move(backup, original);
            movedMetadata.Clear();
        }

        File.Delete(canceledIndex);
        updates.Clear();
        using (var stopVerification = new CancellationTokenSource())
        {
            try
            {
                await ResumeSavedCameraBatchAsync(review, canceled, batchProgress: new InlineProgress<(int, int, bool)>(status =>
                {
                    updates.Add(status);
                    if (status == (1, 3, true))
                        stopVerification.Cancel();
                }), cancellationToken: stopVerification.Token);
                throw new InvalidOperationException("Resume ignored cancellation during verification.");
            }
            catch (OperationCanceledException) when (stopVerification.IsCancellationRequested)
            {
                Require(updates.SequenceEqual([(0, 3, true), (1, 3, true)]) && !File.Exists(canceledIndex)
                    && File.ReadAllBytes(firstField).SequenceEqual(firstTiff), "Canceling verification changed the index or completed TIFFs.");
            }
        }

        updates.Clear();
        resumed = await ResumeSavedCameraBatchAsync(review, canceled, new InlineProgress<int>(counts.Add),
            batchProgress: new InlineProgress<(int, int, bool)>(updates.Add));
        Require(resumed == (0, 3) && counts.Count == 0 && File.ReadAllBytes(canceledIndex).SequenceEqual(resumedIndex)
            && File.ReadAllBytes(firstField).SequenceEqual(firstTiff)
            && updates.SequenceEqual([(0, 3, true), (1, 3, true), (2, 3, true), (3, 3, true)]),
            "A saved selection could not recover TIFFs that were published before the index was saved.");

        File.Delete(firstField);
        await ExportCameraFieldsAsync(review, canceled, [(0, 0)], new InlineProgress<int>(counts.Add), resume: true);
        Require(counts.SequenceEqual([1]) && File.ReadAllBytes(firstField).SequenceEqual(firstTiff)
            && File.ReadAllBytes(canceledIndex).SequenceEqual(resumedIndex), "Resume did not restore a selected missing TIFF.");

        string remaining = Path.Combine(canceled, "source-field-2-1.ome.tif");
        string conflicting = Path.Combine(canceled, "source-field-1-2.ome.tif");
        byte[] secondTiff = File.ReadAllBytes(conflicting);
        File.WriteAllBytes(conflicting, firstTiff);
        try
        {
            await ExportCameraFieldsAsync(review, canceled, [(1, 0)], resume: true);
            throw new InvalidOperationException("Resume accepted an incorrect indexed TIFF.");
        }
        catch (InvalidDataException ex)
        {
            Require(ex.Message.Contains("saved TIFF") && !File.Exists(remaining)
                && File.ReadAllBytes(canceledIndex).SequenceEqual(resumedIndex), "Failed verification changed the batch.");
        }
        File.WriteAllBytes(conflicting, secondTiff);

        string changedPixels = Path.Combine(canceled, "changed-pixels.tif");
        RewriteFieldWithChangedPixel(conflicting, changedPixels);
        File.Move(changedPixels, conflicting, overwrite: true);
        try
        {
            await ExportCameraFieldsAsync(review, canceled, [(1, 0)], resume: true);
            throw new InvalidOperationException("Resume accepted changed pixels in the second channel.");
        }
        catch (InvalidDataException ex)
        {
            Require(ex.Message.Contains("saved TIFF") && !File.Exists(remaining)
                && File.ReadAllBytes(canceledIndex).SequenceEqual(resumedIndex), "A pixel mismatch changed the batch.");
        }
        File.WriteAllBytes(conflicting, secondTiff);

        string checksum;
        using (var tiff = OpenTiff(conflicting))
        {
            XNamespace checksumNamespace = "urn:bioimager:plane-checksums:1";
            string json = ReadOme(tiff).Descendants(checksumNamespace + "PlaneChecksums").Single().Value;
            using var checksumDocument = JsonDocument.Parse(json);
            checksum = checksumDocument.RootElement.GetProperty("timepoints")[0][0].GetString()!;
        }
        int digestStart = secondTiff.AsSpan().IndexOf(Encoding.ASCII.GetBytes(checksum));
        Require(digestStart >= 0, "The saved field checksum could not be located.");
        char replacement = checksum[0] == '0' ? '1' : '0';
        byte[] alteredDigest = (byte[])secondTiff.Clone();
        alteredDigest[digestStart] = (byte)replacement;
        File.WriteAllBytes(conflicting, alteredDigest);
        try
        {
            await ExportCameraFieldsAsync(review, canceled, [(1, 0)], resume: true);
            throw new InvalidOperationException("Resume accepted a modified TIFF checksum.");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("checksum for channel 1"))
        {
            Require(!File.Exists(remaining) && File.ReadAllBytes(canceledIndex).SequenceEqual(resumedIndex),
                "An invalid checksum changed the batch.");
        }
        File.WriteAllBytes(conflicting, secondTiff);

        string indexText = File.ReadAllText(canceledIndex);
        File.WriteAllText(canceledIndex, indexText.Replace("./source-field-1-1.ome.tif", "../source-field-1-1.ome.tif"));
        try
        {
            await ExportCameraFieldsAsync(review, canceled, [(1, 0)], resume: true);
            throw new InvalidOperationException("Resume accepted a modified output path.");
        }
        catch (InvalidDataException ex)
        {
            Require(ex.Message.Contains("does not match") && !File.Exists(remaining), "A modified index triggered field export.");
        }
        File.WriteAllBytes(canceledIndex, resumedIndex);

        string beforeFirst = Directory.CreateDirectory(Path.Combine(directory, $"batch-before-first-{format}")).FullName;
        string beforeFirstSelection = Path.Combine(beforeFirst, selectionName);
        File.WriteAllBytes(beforeFirstSelection, selectionBytes);
        resumed = await ResumeSavedCameraBatchAsync(review, beforeFirst);
        Require(resumed == (3, 0) && File.ReadAllBytes(Path.Combine(beforeFirst, indexName)).SequenceEqual(resumedIndex),
            "Resume did not start a batch interrupted after saving the selection and before exporting any fields.");

        File.Delete(beforeFirstSelection);
        File.Delete(Path.Combine(beforeFirst, "source-field-1-2.ome.tif"));
        await ExportCameraFieldsAsync(review, beforeFirst, [(0, 0), (0, 1)], resume: true);
        Require(!File.Exists(beforeFirstSelection) && File.ReadAllBytes(Path.Combine(beforeFirst, indexName)).SequenceEqual(resumedIndex),
            "Manual resume stopped supporting a batch with only a completed-field index.");

        const string changedIndex = "Index changed by another writer";
        try
        {
            await ExportCameraFieldsAsync(review, canceled, [(1, 0)],
                new InlineProgress<int>(_ => File.WriteAllText(canceledIndex, changedIndex)), resume: true);
            throw new InvalidOperationException("Resume overwrote an index edited during export.");
        }
        catch (IOException ex)
        {
            Require(ex.Message.Contains("existing CSV index changed") && File.Exists(remaining)
                && File.ReadAllText(canceledIndex) == changedIndex && Directory.GetFileSystemEntries(canceled).Length == 6,
                "Resume replaced the changed index or discarded a published TIFF.");
        }
        Console.WriteLine($"Batch export and resume from {format} preserved verified TIFFs and handled cancellation, missing files and conflicts.");
    }

    private static void RewriteFieldWithChangedPixel(string path, string destination)
    {
        using var source = Tiff.Open(path, "r")!;
        using var changed = Tiff.Open(destination, "w")!;
        for (short c = 0; c < source.NumberOfDirectories(); c++)
        {
            Require(source.SetDirectory(c), "The field fixture did not contain the expected channel.");
            foreach (var tag in new[] { TiffTag.IMAGEWIDTH, TiffTag.IMAGELENGTH, TiffTag.BITSPERSAMPLE,
                TiffTag.SAMPLESPERPIXEL, TiffTag.PHOTOMETRIC, TiffTag.PLANARCONFIG })
                changed.SetField(tag, source.GetField(tag)[0].ToInt());
            changed.SetField(TiffTag.ROWSPERSTRIP, 32);
            if (c == 0)
                changed.SetField(TiffTag.IMAGEDESCRIPTION,
                    Encoding.Latin1.GetString(source.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0'));
            var scanline = new byte[source.ScanlineSize()];
            bool tiled = source.IsTiled();
            int width = source.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
            int height = source.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
            int tileWidth = tiled ? source.GetField(TiffTag.TILEWIDTH)[0].ToInt() : width;
            int tileHeight = tiled ? source.GetField(TiffTag.TILELENGTH)[0].ToInt() : 1;
            int pixelBytes = scanline.Length / width;
            var tiles = new byte[1 + (width - 1) / tileWidth][];
            for (int y = 0; y < height; y++)
            {
                if (tiled)
                {
                    int rowOffset = y % tileHeight;
                    for (int tile = 0; tile < tiles.Length; tile++)
                    {
                        int x = tile * tileWidth;
                        if (rowOffset == 0)
                            tiles[tile] = ReadTiffSegment(source, x, y);
                        tiles[tile].AsSpan(rowOffset * tileWidth * pixelBytes, Math.Min(tileWidth, width - x) * pixelBytes)
                            .CopyTo(scanline.AsSpan(x * pixelBytes));
                    }
                }
                else
                    Require(source.ReadScanline(scanline, y), "A fixture row did not decode.");
                if (y == 0 && c == 1)
                    scanline[0] ^= 1;
                Require(changed.WriteScanline(scanline, y), "Could not write an altered fixture row.");
            }
            Require(changed.WriteDirectory(), "Could not write the altered fixture channel.");
        }
    }

    private static async Task CheckIndexedFieldBatchAsync(string directory)
    {
        string source = Path.Combine(directory, "=scan,Caméra.ome.tif");
        File.Copy(Path.Combine(directory, "source.ome.tif"), source);
        var review = await OpenCameraReviewAsync(source);
        string output = Directory.CreateDirectory(Path.Combine(directory, "csv-filenames")).FullName;
        const string name = "=scan,Caméra-field-index.csv";
        await ExportCameraFieldsAsync(review, output, [(1, 1)], includeIndex: true);
        var row = ReadBatchIndex(Path.Combine(output, name)).Single();
        Require(row[0] == "./=scan,Caméra-field-2-2.ome.tif" && row[1] == "./=scan,Caméra.ome.tif"
            && File.Exists(Path.Combine(output, row[0]))
            && File.ReadAllBytes(Path.Combine(output, name)).AsSpan(0, 3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }),
            "The index did not preserve the delimited and Unicode filenames as portable references.");

        string race = Directory.CreateDirectory(Path.Combine(directory, "csv-index-race")).FullName;
        const string otherIndex = "Another batch wrote this index first.";
        try
        {
            await ExportCameraFieldsAsync(review, race, [(0, 0)],
                new InlineProgress<int>(_ => File.WriteAllText(Path.Combine(race, name), otherIndex)), includeIndex: true);
            throw new InvalidOperationException("The batch accepted an index that appeared during export.");
        }
        catch (IOException ex)
        {
            Require(ex.Message.Contains("Could not save the CSV index")
                && File.ReadAllText(Path.Combine(race, name)) == otherIndex
                && Directory.GetFileSystemEntries(race).Length == 3, "A concurrent index was overwritten or temporary data remained.");
        }
    }

    private static string[][] ReadBatchIndex(string path, bool pyramidal = false)
    {
        using var parser = new TextFieldParser(path) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(",");
        string[] columns = ["output_relative_path", "source_dataset", "field_row_1based",
            "field_column_1based", "source_x_0based_px", "source_y_0based_px", "width_px", "height_px",
            "pixel_size_x_um", "pixel_size_y_um", "stage_x_um", "stage_y_um", "stage_z_um", "z_slice_1based", "time_point_1based"];
        if (pyramidal)
            columns = [.. columns, "pyramidal"];
        Require(parser.ReadFields()!.SequenceEqual(columns), "The field index columns changed.");
        var rows = new List<string[]>();
        while (!parser.EndOfData)
        {
            var row = parser.ReadFields()!;
            Require(row.Length == columns.Length && (!pyramidal || row[^1] == "true"), "A field index row did not match its header.");
            rows.Add(row);
        }
        return rows.ToArray();
    }

    private static async Task CheckIncompleteFieldExportAsync(string directory)
    {
        string damaged = Path.Combine(directory, "missing-channel.ome.tif");
        using (var source = OpenTiff(Path.Combine(directory, "source.ome.tif")))
        using (var partial = Tiff.Open(damaged, "wl") ?? throw new IOException("Could not create an incomplete mosaic fixture."))
        {
            int width = source.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
            int height = source.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
            partial.SetField(TiffTag.IMAGEWIDTH, width);
            partial.SetField(TiffTag.IMAGELENGTH, height);
            partial.SetField(TiffTag.BITSPERSAMPLE, 16);
            partial.SetField(TiffTag.SAMPLESPERPIXEL, 1);
            partial.SetField(TiffTag.ROWSPERSTRIP, 32);
            partial.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK);
            partial.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
            partial.SetField(TiffTag.IMAGEDESCRIPTION,
                Encoding.Latin1.GetString(source.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray()).TrimEnd('\0'));
            byte[] line = new byte[width * 2];
            for (int y = 0; y < height; y++)
                Require(partial.WriteScanline(line, y), "Could not write an incomplete mosaic fixture.");
            Require(partial.WriteDirectory(), "Could not finalize the first source channel.");
        }

        var review = await OpenCameraReviewAsync(damaged);
        foreach (var (extension, pyramidal) in new[] { (".ome.tif", false), (".ome.tif", true), (".ome.zarr", false) })
        {
            string target = Path.Combine(directory, (pyramidal ? "incomplete-pyramid" : "incomplete-export") + extension);
            try
            {
                await ExportCameraFieldAsync(review, target, 1, 1, pyramidal: pyramidal);
                throw new InvalidOperationException("An export succeeded with a missing source channel.");
            }
            catch (NetVips.VipsException)
            {
                Require(!Path.Exists(target) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "A failed channel read left a staged or published field.");
            }
        }
    }

    private static async Task CheckCancellationAsync(string output)
    {
        foreach (bool zarr in new[] { false, true })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, zarr ? "cancel-zarr" : "cancel-tiff")).FullName;
            using var camera = CreateMonoCamera();
            MicroscopeSetup.simImage = camera;
            using var stop = new CancellationTokenSource();
            var reports = new List<int>();
            var progress = new InlineProgress<int>(saved =>
            {
                reports.Add(saved);
                stop.Cancel();
            });
            try
            {
                if (zarr)
                    await Microscope.TakeImageStackZarrAsync(10, 5, 2.5, directory, progress: progress, cancellationToken: stop.Token);
                else
                    await Microscope.TakeImageStackTiffAsync(10, 5, 2.5, directory, progress: progress, cancellationToken: stop.Token);
                throw new InvalidOperationException("The camera continued after cancellation.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                Require(reports.SequenceEqual(new[] { 1 }), "Cancellation did not stop before the second camera frame.");
                Require(!Directory.EnumerateFileSystemEntries(directory).Any(), "Cancellation retained scratch data or published output.");
            }
        }
        foreach (var phase in new[] { CameraTiffMosaicPhase.WritingMosaic, CameraTiffMosaicPhase.WritingPyramid, CameraTiffMosaicPhase.Saving })
        {
            string directory = Directory.CreateDirectory(Path.Combine(output, $"cancel-{phase}")).FullName;
            using var camera = CreateMonoCamera();
            MicroscopeSetup.simImage = camera;
            using var stop = new CancellationTokenSource();
            var finalization = new InlineProgress<CameraTiffMosaicProgress>(status =>
            {
                if (status.Phase == phase && status.Percent != 0)
                    stop.Cancel();
            });
            try
            {
                await Microscope.TakeTilesTiffAsync(2, 2, directory, true, null, stop.Token, finalization);
                throw new InvalidOperationException($"The TIFF mosaic continued after cancellation during {phase}.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                Require(!Directory.EnumerateFileSystemEntries(directory).Any(),
                    $"Canceling during {phase} retained scratch data or published a TIFF.");
            }
        }
        Console.WriteLine("Cancellation stopped the scan and removed temporary files in both formats.");
    }

    private static BioImage CreateMonoCamera()
    {
        var camera = new BioImage("mono.ome.tif");
        camera.UpdateCoords(1, Channels, 1, BioImage.Order.CZT);
        camera.Resolutions.Add(new Resolution(CameraWidth, CameraHeight, PixelFormat.Format16bppGrayScale, 0.5, 0.4, 1, 0, 0, 0));
        for (int c = 0; c < Channels; c++)
        {
            var bytes = new byte[CameraWidth * CameraHeight * 2];
            for (int pixel = 0; pixel < CameraWidth * CameraHeight; pixel++)
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(pixel * 2),
                    MonoSample(pixel % CameraWidth, pixel / CameraWidth, c));
            camera.Buffers.Add(new Bitmap(CameraWidth, CameraHeight, PixelFormat.Format16bppGrayScale, bytes,
                new ZCT(0, c, 0), "mono"));
            camera.Channels.Add(new Channel(c, 16, 1) { Name = $"Caméra {c + 1}" });
        }
        SetFocusMarker(camera, 0);
        return camera;
    }

    private static ushort MonoSample(int x, int y, int c) => (ushort)(1000 + c * 8192 + x + y * 2);

    private static ushort FocusMarker(int capture, int channel) => (ushort)(MonoSample(0, 0, channel) + capture * 10000);

    private static PointD CameraStageMarker(int capture) => new(capture * 1.25, -0.75 - capture * 2.5);

    private static void SetCameraStageMarker(int capture)
    {
        var stage = CameraStageMarker(capture);
        Microscope.Stage.SetPosition(stage.X, stage.Y);
    }

    private static void SetFocusMarker(BioImage camera, int capture)
    {
        for (int c = 0; c < camera.SizeC; c++)
            BinaryPrimitives.WriteUInt16LittleEndian(camera.Buffers[c].Bytes, FocusMarker(capture, c));
    }

    private static Tiff OpenTiff(string path) => Tiff.Open(path, "r") ?? throw new InvalidDataException($"Could not open {path}.");

    private static System.Drawing.Bitmap ReadTiffReview(string path, int z, int c, int t, int maxEdge, out string details)
    {
        const BindingFlags InstanceMethod = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraTiffPreview", throwOnError: true)!;
        var review = Activator.CreateInstance(type, InstanceMethod, null, [path], null)!;
        details = DescribeReviewPlane(review, z, c, t);
        return RenderCameraReviewAsync(review, z, c, t, maxEdge).GetAwaiter().GetResult();
    }

    internal static async Task<object> OpenCameraReviewAsync(string path)
    {
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesPreview", throwOnError: true)!;
        var task = (Task)type.GetMethod("OpenAsync", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [path])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    internal static async Task CheckReviewSpatialUnitsAsync(string directory, bool omeTiff)
    {
        if (omeTiff)
        {
            string source = Path.Combine(directory, "mono16-channel-timing.ome.tif");
            var review = await OpenCameraReviewAsync(source);
            var (pixelX, pixelY) = ReadPixelSize(review);
            Require(Close(pixelX, 0.41) && double.IsNaN(pixelY),
                "Camera Review did not convert the TIFF pixel size from picometers or supplied calibration for Y.");
            Require(ReviewPyramidResolutionLabel(pixelX, pixelY).EndsWith($"X {0.82:G6} µm/px", StringComparison.Ordinal),
                "Camera Review hid the calibrated X spacing when Y was unknown.");
            BioImage.Initialize(string.Empty);
            using (var image = await BioImage.OpenFile(source, 0, false, false, false, 0, 0, 256, 256))
                CheckViewerCursor(image, 0, 0.41, null);
            string details = DescribeReviewPlane(review, 1, 1, 1);
            Require(details.Contains($"Focus {62.75:G6} µm", StringComparison.Ordinal) &&
                details.Contains($"Stage X {171.25:G6}, Y {-22.5:G6} µm", StringComparison.Ordinal),
                "Camera Review did not display the TIFF stage coordinates in microns.");
            var csv = Directory.CreateTempSubdirectory("BioImager-ReviewUnits-");
            try
            {
                string path = Path.Combine(csv.FullName, "positions.csv");
                await ExportCameraMetadataAsync(review, path);
                var rows = ReadAcquisitionMetadata(path).Where(row => row[1] == "2" && row[2] == "2").ToArray();
                Require(rows.Length == 3 && Close(Number(rows[1][11]), 62.75) && Close(Number(rows[1][12]), 171.25) &&
                    Close(Number(rows[1][13]), -22.5) && rows[2][11] == "" && rows[2][13] == "",
                    "The TIFF review CSV changed calibrated positions or treated reference-frame coordinates as microns.");
            }
            finally
            {
                csv.Delete(recursive: true);
            }
            Console.WriteLine("PASS Camera Review OME-TIFF spatial calibration, readout and CSV use microns");
            return;
        }

        string zarr = Path.Combine(directory, "mono16.ome.zarr");
        string metadataPath = Path.Combine(zarr, "zarr.json");
        string original = File.ReadAllText(metadataPath);
        var metadata = JsonNode.Parse(original)!;
        var multiscale = metadata["attributes"]!["ome"]!["multiscales"]![0]!;
        multiscale["axes"]![3]!["unit"] = "inch";
        multiscale["axes"]![4]!["unit"] = "picometer";
        var scale = multiscale["datasets"]![0]!["coordinateTransformations"]!.AsArray()
            .Single(transform => (string?)transform?["type"] == "scale")!["scale"]!;
        scale[3] = 0.52 / 25_400;
        scale[4] = 820_000;
        multiscale["coordinateTransformations"] = JsonNode.Parse("""[{"type":"scale","scale":[1,1,1,1,0.5]}]""");
        try
        {
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            var (pixelX, pixelY) = ReadPixelSize(await OpenCameraReviewAsync(zarr));
            Require(Close(pixelX, 0.41) && Close(pixelY, 0.52),
                "Camera Review did not combine Zarr spatial scales and convert them to microns.");
            Require(ReviewPyramidResolutionLabel(pixelX, pixelY).EndsWith($"{0.82:G6} × {1.56:G6} µm/px", StringComparison.Ordinal) &&
                ReviewPyramidResolutionLabel(double.NaN, pixelY).EndsWith($"Y {1.56:G6} µm/px", StringComparison.Ordinal) &&
                ReviewPyramidResolutionLabel(double.NaN, double.NaN).EndsWith(" px", StringComparison.Ordinal),
                "Camera Review did not display the resolution's calibrated axes in microns per pixel.");
        }
        finally
        {
            File.WriteAllText(metadataPath, original);
        }
        Console.WriteLine("PASS Camera Review OME-Zarr mixed-unit pixel sizes use microns");

        static (double X, double Y) ReadPixelSize(object review) => ((double, double))review.GetType()
            .GetProperty("PixelSizeMicrometers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(review)!;
        static double Number(string value) => double.TryParse(value, CultureInfo.InvariantCulture, out double number) ? number : double.NaN;
        static bool Close(double actual, double expected) => Math.Abs(actual - expected) < 1e-8;
    }

    private static string ReviewPyramidResolutionLabel(double pixelX, double pixelY)
    {
        var assembly = typeof(Microscope).Assembly;
        var resolution = Activator.CreateInstance(assembly.GetType("BioImager.CameraPyramidResolution", throwOnError: true)!,
            new Size(128, 64), 2d, 3d)!;
        return (string)assembly.GetType("BioImager.CameraSeriesPreviewForm", throwOnError: true)!
            .GetMethod("DescribePyramidResolution", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [1, resolution, pixelX, pixelY])!;
    }

    private static async ValueTask<System.Drawing.Bitmap> RenderCameraReviewAsync(object review, int z, int c, int t, int maxEdge)
    {
        var (image, _) = await RenderCameraReviewWithExtentAsync(review, z, c, t, maxEdge);
        return image;
    }

    private static ValueTask<(System.Drawing.Bitmap Image, RectangleD SourceBounds)> RenderCameraReviewWithExtentAsync(
        object review, int z, int c, int t, int maxEdge, int? level = null) =>
        (ValueTask<(System.Drawing.Bitmap, RectangleD)>)review.GetType().GetMethod("RenderAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [z, c, t, maxEdge, CancellationToken.None, level])!;

    private static async Task<(System.Drawing.Bitmap Image, Func<Point, (int First, int? Green, int? Blue)> ReadPixel)>
        RenderCameraRegionAsync(object review, int z, int c, int t, Rectangle region)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var pending = review.GetType().GetMethod("RenderRegionAsync", Internal)!
            .Invoke(review, [z, c, t, region, CancellationToken.None])!;
        var task = (Task)pending.GetType().GetMethod("AsTask")!.Invoke(pending, null)!;
        await task;
        var rendered = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var readPixel = rendered.GetType().GetMethod("ReadPixel", Internal)!
            .CreateDelegate<Func<Point, (int, int?, int?)>>(rendered);
        return ((System.Drawing.Bitmap)rendered.GetType().GetProperty("Image", Internal)!.GetValue(rendered)!, readPixel);
    }

    private static string DescribeReviewPlane(object review, int z, int c, int t) =>
        (string)review.GetType().GetMethod("DescribePlane", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [z, c, t])!;

    internal static Task ExportCameraFieldAsync(object review, string path, int row, int column,
        CancellationToken cancellationToken = default, bool pyramidal = false,
        IProgress<(string Message, long Completed, long? Total)>? phaseProgress = null)
        => (Task)review.GetType().GetMethod("ExportFieldAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [path, row, column, 0, 0, cancellationToken, pyramidal, phaseProgress])!;

    private static Task<(int Fields, decimal? PixelBytes, ulong? AvailableBytes)> EstimateFieldExportAsync(object review,
        string path, int row, int column, bool pyramidal) =>
        (Task<(int, decimal?, ulong?)>)review.GetType().GetMethod("EstimateFieldExportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [path, row, column, 0, 0, pyramidal, CancellationToken.None])!;

    private static Task<(int Fields, decimal? PixelBytes, ulong? AvailableBytes)> EstimateFieldBatchAsync(object review,
        string directory, (int Row, int Column)[]? fields, bool resume, bool omeZarr, bool pyramidal) =>
        (Task<(int, decimal?, ulong?)>)review.GetType().GetMethod("EstimateFieldBatchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [directory, fields, 0, 0, true, resume, omeZarr, pyramidal, CancellationToken.None])!;

    private static Task ExportCameraFieldsAsync(object review, string directory, (int Row, int Column)[] fields,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default, bool includeIndex = false,
        bool resume = false, bool omeZarr = false, bool pyramidal = false)
        => (Task)review.GetType().GetMethod("ExportFieldsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [directory, fields, 0, 0, TrackFieldBatchProgress(progress, null), cancellationToken, includeIndex, resume, omeZarr, pyramidal, null])!;

    private static Task<(int Written, int AlreadySaved)> ResumeSavedCameraBatchAsync(object review, string directory,
        IProgress<int>? progress = null, IProgress<(int Completed, int Total, bool Verifying)>? batchProgress = null,
        CancellationToken cancellationToken = default, IProgress<(string Message, long Completed, long? Total)>? phaseProgress = null)
        => (Task<(int Written, int AlreadySaved)>)review.GetType().GetMethod("ResumeSavedBatchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [directory, TrackFieldBatchProgress(progress, batchProgress), cancellationToken, phaseProgress])!;

    private static IProgress<(int Completed, int Total, bool Verifying)>? TrackFieldBatchProgress(IProgress<int>? written,
        IProgress<(int Completed, int Total, bool Verifying)>? batchProgress)
    {
        if (written == null)
            return batchProgress;
        return new InlineProgress<(int Completed, int Total, bool Verifying)>(status =>
        {
            batchProgress?.Report(status);
            if (!status.Verifying && status.Completed > 0)
                written.Report(status.Completed);
        });
    }

    private static double PlaybackDelay(object review, int z, int c, int t, double speed, double fallbackSeconds) =>
        (double)review.GetType().GetMethod("GetPlaybackDelay", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [z, c, t, speed, fallbackSeconds])!;

    private static async Task CheckNominalZarrTimingAsync(string path, TimeSpan interval)
    {
        string metadataPath = Path.Combine(path, "zarr.json");
        string original = File.ReadAllText(metadataPath);
        var metadata = JsonNode.Parse(original)!.AsObject();
        var camera = metadata["attributes"]!["bioimager"]!.AsObject();
        camera.Remove("planeElapsedSeconds");
        camera.Remove("acquisitionStartUtc");
        camera.Remove("planeStageXMicrometers");
        camera.Remove("planeStageYMicrometers");
        camera.Remove("requestedExposureMilliseconds");
        camera.Remove("requestedIntervalSeconds");
        const string label = " =\"Caméra, 1\"";
        camera["cameraChannelNames"]![0] = label;
        try
        {
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            var review = await OpenCameraReviewAsync(path);
            Require(PlaybackDelay(review, 0, 1, 0, 1, fallbackSeconds: 1) == interval.TotalSeconds,
                "Zarr playback lost the nominal interval when measured times were absent.");
            string csv = Path.Combine(Path.GetDirectoryName(path)!, "older-camera-metadata.csv");
            await ExportCameraMetadataAsync(review, csv);
            var rows = ReadAcquisitionMetadata(csv);
            Require(rows[0][4] == "'" + label && rows.All(row => row[7] == "" && row[9] == "" && row[12] == "" && row[13] == ""
                && row[14] == "" && row[15] == ""),
                "The metadata CSV treated channel text as a formula or filled in missing timing, stage positions or requested settings.");
            string copy = Path.Combine(Path.GetDirectoryName(path)!, "older-camera-timing.ome.tif");
            await CheckSavedSeriesCopyAsync(path, copy);
            Require(PlaybackDelay(await OpenCameraReviewAsync(copy), 0, 1, 0, 1, fallbackSeconds: 1) == interval.TotalSeconds,
                "Exported TIFF lost the source's nominal frame interval.");

            var timeAxis = metadata["attributes"]!["ome"]!["multiscales"]![0]!["axes"]![0]!.AsObject();
            timeAxis.Remove("unit");
            camera.Remove("planeExposureSeconds");
            camera.Remove("planeFocusMicrometers");
            camera["acquisitionStartUtc"] = "2025-01-02T05:34:05+02:30";
            camera["planeElapsedSecondsByChannel"] = JsonNode.Parse("[[[0, null]], [[12.5, 15]]]");
            camera["planeExposureSecondsByChannel"] = JsonNode.Parse("[null, [[0.017625, 0.023875]]]");
            camera["planeStageXMicrometersByChannel"] = JsonNode.Parse("[null, [[17.5, 19.25]]]");
            camera["planeStageYMicrometersByChannel"] = JsonNode.Parse("[null, [[-7.5, null]]]");
            camera["planeFocusMicrometersByChannel"] = JsonNode.Parse("[null, [[-2.25, 0]]]");
            File.WriteAllText(metadataPath, metadata.ToJsonString());
            var channelReview = await OpenCameraReviewAsync(path);
            Require(PlaybackDelay(channelReview, 0, 0, 0, 1, fallbackSeconds: 1) == 12.5 &&
                PlaybackDelay(channelReview, 0, 1, 0, 1, fallbackSeconds: 1) == 1,
                "Zarr playback used another channel's timestamps for a plane without measured timing.");
            string channelCsv = Path.Combine(Path.GetDirectoryName(path)!, "channel-timing-metadata.csv");
            await ExportCameraMetadataAsync(channelReview, channelCsv);
            var channelRows = ReadAcquisitionMetadata(channelCsv).Where(row => row[1] == "2" && row[2] == "1").ToArray();
            Require(channelRows.Length == 2 && channelRows[0][9] == "12.5" && channelRows[1][9] == "15" &&
                Math.Abs(double.Parse(channelRows[0][10], CultureInfo.InvariantCulture) - 17.625) < 1e-10 &&
                Math.Abs(double.Parse(channelRows[1][10], CultureInfo.InvariantCulture) - 23.875) < 1e-10,
                "BioImager's acquisition CSV did not retain the selected channel's timestamps and measured exposure.");
            Require(channelRows.All(row => row[7] == "2025-01-02T03:04:05.0000000Z") &&
                channelRows[0][11] == "-2.25" && channelRows[0][12] == "17.5" && channelRows[0][13] == "-7.5" &&
                channelRows[1][11] == "0" && channelRows[1][12] == "19.25" && channelRows[1][13] == "",
                "BioImager's acquisition CSV did not retain the UTC start or the selected channel's measured positions.");
        }
        finally
        {
            File.WriteAllText(metadataPath, original);
        }
    }

    private static async Task CheckNominalTiffTimingAsync(string path, string directory, TimeSpan interval)
    {
        var app = typeof(Microscope).Assembly;
        var original = await OpenCameraReviewAsync(path);
        string requested = $"Requested interval {interval.TotalSeconds:G6} s";
        Require(DescribeReviewPlane(original, 1, 1, 0).Contains(requested, StringComparison.Ordinal),
            "TIFF camera review did not show the requested interval alongside the measured timestamps.");

        string partial = Path.Combine(directory, "partial-timestamps.ome.tif");
        File.Copy(path, partial);
        CameraRoundTripFixtures.RewriteTiffMetadata(partial, app, metadata =>
        {
            var plane = metadata.Descendants(Ome + "Plane").Single(plane =>
                (int)plane.Attribute("TheT")! == 1 && (int)plane.Attribute("TheZ")! == 1 && (int)plane.Attribute("TheC")! == 1);
            plane.Attributes("DeltaT").Remove();
            plane.Attributes("DeltaTUnit").Remove();
            plane.SetAttributeValue("ExposureTime", 0.023875);
            plane.Attributes("PositionY").Remove();
            plane.Attributes("PositionYUnit").Remove();
        });
        var review = await OpenCameraReviewAsync(partial);
        Require(PlaybackDelay(review, 1, 1, 0, 2, fallbackSeconds: 1) == interval.TotalSeconds / 2 &&
            PlaybackDelay(review, 0, 0, 0, 1, fallbackSeconds: 1) == PlaybackDelay(original, 0, 0, 0, 1, fallbackSeconds: 1),
            "TIFF playback did not use the requested interval only for the transition with missing times.");
        await CheckSavedSeriesCopyAsync(partial, Path.Combine(directory, "partial-timestamps.ome.zarr"));

        string rebuilt = Path.Combine(directory, "rebuilt-partial-timestamps.ome.tif");
        await RebuildSavedPyramidAsync(partial, rebuilt);
        var rebuiltReview = await OpenCameraReviewAsync(rebuilt);
        Require(PlaybackDelay(rebuiltReview, 1, 1, 0, 1, fallbackSeconds: 1) == interval.TotalSeconds &&
            DescribeReviewPlane(rebuiltReview, 1, 1, 1).Contains(requested, StringComparison.Ordinal),
            "Rebuilding the TIFF pyramid discarded the requested interval.");

        string legacy = Path.Combine(directory, "global-timing.ome.tif");
        File.Copy(path, legacy);
        CameraRoundTripFixtures.RewriteTiffMetadata(legacy, app, metadata =>
        {
            var timing = metadata.Descendants(Ome + "MapAnnotation")
                .Single(annotation => (string?)annotation.Attribute("Namespace") == "urn:bioimager:capture-timing:1");
            string id = (string)timing.Attribute("ID")!;
            metadata.Descendants(Ome + "AnnotationRef").Where(reference => (string?)reference.Attribute("ID") == id).Remove();
            timing.Remove();
            metadata.Descendants(Ome + "Plane").Attributes("DeltaT").Remove();
            metadata.Descendants(Ome + "Plane").Attributes("DeltaTUnit").Remove();
            var pixels = metadata.Descendants(Ome + "Pixels").Single();
            pixels.SetAttributeValue("TimeIncrement", 125);
            pixels.SetAttributeValue("TimeIncrementUnit", "ms");
        });
        var legacyReview = await OpenCameraReviewAsync(legacy);
        Require(PlaybackDelay(legacyReview, 1, 1, 0, 1, fallbackSeconds: 1) == 0.125,
            "TIFF playback did not read an older file using only OME TimeIncrement.");
        string csv = Path.Combine(directory, "older-tiff-metadata.csv");
        await ExportCameraMetadataAsync(legacyReview, csv);
        Require(ReadAcquisitionMetadata(csv).All(row => row[9] == "" && row[15] == ""),
            "The TIFF metadata CSV used a global OME TimeIncrement as a measured timestamp or requested interval.");
        string legacyCopy = Path.Combine(directory, "global-timing.ome.zarr");
        await CheckSavedSeriesCopyAsync(legacy, legacyCopy);
        Require(PlaybackDelay(await OpenCameraReviewAsync(legacyCopy), 0, 1, 0, 1, fallbackSeconds: 1) == 0.125,
            "Exported Zarr lost the source's nominal frame interval.");

        string ascendingTiff = Path.Combine(directory, "ascending-focus.ome.tif");
        File.Copy(path, ascendingTiff);
        CameraRoundTripFixtures.RewriteTiffMetadata(ascendingTiff, app, metadata =>
        {
            foreach (var plane in metadata.Descendants(Ome + "Plane"))
                plane.SetAttributeValue("PositionZ", 5 + 5 * (int)plane.Attribute("TheZ")!);
        });
        await CheckSavedSeriesCopyAsync(ascendingTiff, Path.Combine(directory, "copied-ascending-focus.ome.zarr"), reversedSlices: false);
        await CheckSavedSeriesCopyAsync(ascendingTiff, Path.Combine(directory, "copied-ascending-focus.ome.tif"), reversedSlices: true);
    }

    private static async Task CheckBigTiffStackAsync(string output)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, "bigtiff-stack")).FullName;
        using var camera = CreateMonoCamera();
        using var stopAndSave = new CancellationTokenSource();
        MicroscopeSetup.simImage = camera;
        const double upper = 10;
        const double step = 2.5;
        // The planned depth requires BigTIFF, while stopping after three slices keeps the fixture small.
        const int plannedSlices = 10_000;
        var saved = await Microscope.TakeImageStackAsync(upper, upper - (plannedSlices - 1) * step, step,
            stopAndSave.Token, omeZarr: false, outputDirectory: directory, progress: new InlineProgress<int>(completed =>
            {
                if (completed == PlaneCount)
                    stopAndSave.Cancel();
                else
                    SetFocusMarker(camera, completed);
            })) ?? throw new InvalidOperationException("The simulated BigTIFF stack was not saved.");
        Require(saved.CapturedSlices == PlaneCount, "The BigTIFF retained uncaptured slices.");

        int z = PlaneCount - 1, c = Channels - 1;
        using var frame = ReadTiffReview(saved.Path, z, c, 0, 1024, out string details);
        Require(frame.GetPixel(0, 0).R == (FocusMarker(z, c) >> 8) && details.Contains("Focus 5 µm"),
            "The camera review could not read the selected BigTIFF page and its calibrated focus.");
        Require(await VerifySavedSeriesAsync(saved.Path) == (PlaneCount * Channels, 0, null),
            "The stopped BigTIFF did not verify all captured planes.");
        using var exclusive = File.Open(saved.Path, FileMode.Open, FileAccess.Read, FileShare.None);
        Span<byte> header = stackalloc byte[4];
        exclusive.ReadExactly(header);
        Require(BinaryPrimitives.ReadUInt16LittleEndian(header[2..]) == 43,
            "The camera did not save the planned stack as BigTIFF.");
        Console.WriteLine("The camera saved and reopened a stopped BigTIFF stack with calibrated focus and verified planes.");
    }

    private static double? ReadResumeExposure() => (double?)typeof(Microscope)
        .GetMethod("TryReadCameraExposureMilliseconds", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);

    private static Task ExportCameraMetadataAsync(object review, string path, CancellationToken cancellationToken = default,
        Action<(long Rows, long Total, bool Publishing)>? reportProgress = null) =>
        (Task)review.GetType().GetMethod("ExportAcquisitionMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [path, cancellationToken, reportProgress])!;

    private static void CheckMetadataProgress(List<(long Rows, long Total, bool Publishing)> updates, int rows)
    {
        Require(updates.Count == rows + 2 && updates[^1] == (rows, rows, true) &&
            updates.Take(updates.Count - 1).Select((update, index) => update == (index, rows, false)).All(matches => matches),
            "Metadata export did not report every completed row and the final publication count.");
    }

    private static List<string[]> ReadAcquisitionMetadata(string path)
    {
        using var parser = new TextFieldParser(path) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(",");
        Require(parser.ReadFields()!.SequenceEqual(new[]
        {
            "source_dataset", "time_point_1based", "z_slice_1based", "channel_1based", "channel_name", "field_row_1based",
            "field_column_1based", "acquisition_start_utc", "field_start_utc", "elapsed_s", "exposure_ms", "focus_um", "stage_x_um", "stage_y_um",
            "requested_exposure_ms", "requested_interval_s"
        }), "The metadata CSV is missing acquisition columns or unit labels.");
        var records = new List<string[]>();
        while (!parser.EndOfData)
            records.Add(parser.ReadFields()!);
        Require(records.All(record => record.Length == 16), "A metadata CSV row did not preserve its columns.");
        return records;
    }

    private static async Task CheckAcquisitionStartAsync(string path, DateTimeOffset earliest, DateTimeOffset latest)
    {
        var stored = ReadStoredAcquisitionStart(path);
        Require(stored.Offset == TimeSpan.Zero && stored >= earliest && stored <= latest,
            "The saved acquisition date fell outside the first capture or used a non-UTC offset.");
        var review = await OpenCameraReviewAsync(path);
        var start = (DateTimeOffset?)review.GetType().GetProperty("AcquisitionStartUtc",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(review);
        Require(start == stored && DescribeReviewPlane(review, 0, 0, 0).Contains("UTC", StringComparison.Ordinal),
            "The camera review did not show the stored UTC start.");
    }

    private static DateTimeOffset ReadStoredAcquisitionStart(string path)
    {
        if (Directory.Exists(path))
        {
            string v3 = Path.Combine(path, "zarr.json");
            bool isV3 = File.Exists(v3);
            using var json = JsonDocument.Parse(File.ReadAllBytes(isV3 ? v3 : Path.Combine(path, ".zattrs")));
            var attributes = isV3 ? json.RootElement.GetProperty("attributes") : json.RootElement;
            return attributes.GetProperty("bioimager").GetProperty("acquisitionStartUtc").GetDateTimeOffset();
        }

        using var tiff = OpenTiff(path);
        var date = ReadOme(tiff).Root!.Element(Ome + "Image")!.Elements().First();
        Require(date.Name == Ome + "AcquisitionDate", "The OME-TIFF image is missing its acquisition date.");
        return (DateTimeOffset)date;
    }

    private static DateTimeOffset ReadFieldAcquisitionStart(object review, int row, int column)
    {
        var field = ReadMosaicField(review, row, column);
        return (DateTimeOffset)field.GetType().GetProperty("AcquisitionStartUtc")!.GetValue(field)!;
    }

    private static object ReadMosaicField(object review, int row, int column)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var mosaic = review.GetType().GetProperty("Mosaic", Internal)!.GetValue(review)!;
        var fieldAt = mosaic.GetType().GetMethod("FieldAt", Internal, null, [typeof(int), typeof(int)], null)!;
        return fieldAt.Invoke(mosaic, [row, column]) ?? throw new InvalidDataException($"Missing field at row {row}, column {column}.");
    }

    private static XDocument ReadOme(Tiff tiff)
    {
        byte[] description = tiff.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToByteArray();
        return XDocument.Parse(Encoding.UTF8.GetString(description).TrimEnd('\0'));
    }

    private static byte[] ReadTiffSegment(Tiff tiff, int x, int y)
    {
        if (tiff.IsTiled())
        {
            var tile = new byte[tiff.TileSize()];
            Require(tiff.ReadEncodedTile(tiff.ComputeTile(x, y, 0, 0), tile, 0, tile.Length) > 0, "A TIFF tile did not decode.");
            return tile;
        }
        var row = new byte[tiff.ScanlineSize()];
        Require(tiff.ReadScanline(row, y), "A TIFF row did not decode.");
        return row;
    }

    private static void CheckTiffPyramid(string path, Size fullSize)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reduced = NetVips.Image.NewFromStream(stream, kwargs: new NetVips.VOption { { "subifd", 0 } });
        Require(reduced.Width >= fullSize.Width / 2 && reduced.Width <= (fullSize.Width + 1) / 2
            && reduced.Height >= fullSize.Height / 2 && reduced.Height <= (fullSize.Height + 1) / 2,
            "The TIFF does not have a half-resolution SubIFD.");
    }

    private static void Require(bool expected, string message)
    {
        if (!expected)
            throw new InvalidDataException(message);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
