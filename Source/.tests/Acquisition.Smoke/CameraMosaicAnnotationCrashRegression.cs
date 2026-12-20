using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AForge;
using BioImager;
using ZarrNET.Core;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private const int AnnotatedFieldsBeforeCrash = 3;
    private const string AnnotatedMosaicCrashReady = "ANNOTATED MOSAIC CHECKPOINT READY";

    private static async Task<int> StageAnnotatedMosaicForCrashAsync(string directory, string source, bool zarr)
    {
        ConfigureSimulation();
        BioLib.BioImage.Initialize(string.Empty);
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        var progress = new InlineProgress<int>(count =>
        {
            if (count != AnnotatedFieldsBeforeCrash)
                return;
            Console.WriteLine(AnnotatedMosaicCrashReady);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        await Microscope.ResumeSlideScanAsync(source, Path.Combine(directory, zarr ? "crashed.ome.zarr" : "crashed.ome.tif"), progress);
        return 1;
    }

    private static async Task CheckCrashedMosaicAnnotationsAsync(string output)
    {
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var recoveryType = typeof(Microscope).Assembly.GetType("BioImager.CameraMosaicRecovery", throwOnError: true)!;
        string fixtures = Directory.CreateDirectory(Path.Combine(output, "annotation-recovery-fixtures")).FullName;
        string zarrPath = Path.Combine(fixtures, "original.ome.zarr");
        string tiffPath = Path.Combine(fixtures, "original.ome.tif");
        using var camera = CreateMonoCamera();
        MicroscopeSetup.simImage = camera;
        using (var stop = new CancellationTokenSource())
        {
            var scan = await Microscope.TakeSlideAsync(zarrPath, new RectangleD(12.5, 23.5, 350.25, 250.5), 0, 45, true,
                new InlineProgress<int>(_ => stop.Cancel()), CancellationToken.None, null, stop.Token);
            Require(scan is { CapturedTiles: 1, PlannedTiles: 9 }, "The annotated recovery fixture did not save its first field.");
        }
        Require(await EstimateResumeAnnotationBytesAsync(zarrPath) == 0 && await EstimateResumeOutputAnnotationBytesAsync(zarrPath, zarr: true) == 0
            && await EstimateResumeOutputAnnotationBytesAsync(zarrPath, zarr: false) == 0,
            "An unannotated mosaic was charged for annotation storage.");
        await WriteRecoveryAnnotationFixtureAsync(zarrPath);
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(zarrPath), tiffPath, preservePyramid: true);
        XDocument edited;
        using (var tiff = OpenTiff(tiffPath))
            edited = ReadOme(tiff);
        var line = edited.Descendants(Ome + "Line").Single();
        line.SetAttributeValue("X1", 13.75);
        line.SetAttributeValue("Text", "Edited recovery line µm");
        line.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", "Annotation:RecoveryNote")));
        line.Ancestors(Ome + "ROI").Single().Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", "Annotation:RecoveryTag")));
        edited.Descendants(Ome + "Mask").Single().Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", "Annotation:RecoveryMaskNote")));
        edited.Root!.Element(Ome + "StructuredAnnotations")!.Add(new XElement(Ome + "CommentAnnotation",
            new XAttribute("ID", "Annotation:RecoveryNote"),
            new XElement(Ome + "AnnotationRef", new XAttribute("ID", "Annotation:RecoveryMap")),
            new XElement(Ome + "Value", "Keep this note ✓")));
        edited.Root.Element(Ome + "StructuredAnnotations")!.Add(
            new XElement(Ome + "MapAnnotation", new XAttribute("ID", "Annotation:RecoveryMap"),
                new XElement(Ome + "Value", new XElement(Ome + "M", new XAttribute("K", "source"), "manual review"))),
            new XElement(Ome + "TagAnnotation", new XAttribute("ID", "Annotation:RecoveryTag"), new XElement(Ome + "Value", "Review tag")),
            new XElement(Ome + "CommentAnnotation", new XAttribute("ID", "Annotation:RecoveryMaskNote"),
                new XElement(Ome + "Value", "Keep this mask note")));
        WriteDescription(tiffPath, edited);

        foreach (bool sourceZarr in new[] { true, false })
        foreach (bool outputZarr in new[] { true, false })
        {
            string source = sourceZarr ? zarrPath : tiffPath;
            string inputFormat = sourceZarr ? "Zarr" : "TIFF";
            string outputFormat = outputZarr ? "Zarr" : "TIFF";
            string extension = outputZarr ? ".ome.zarr" : ".ome.tif";
            string alternateExtension = outputZarr ? ".ome.tif" : ".ome.zarr";
            string alternateFormat = outputZarr ? "TIFF" : "Zarr";
            string directory = Directory.CreateDirectory(Path.Combine(output, $"annotation-crash-{inputFormat}-{outputFormat}")).FullName;
            string expected = Path.Combine(fixtures, $"expected-{inputFormat}-{outputFormat}" + extension);
            string expectedAlternate = Path.Combine(fixtures, $"expected-{inputFormat}-{alternateFormat}" + alternateExtension);
            await SaveReferenceAsync(source, expected);
            await SaveReferenceAsync(source, expectedAlternate);

            var original = Snapshot(source);
            var sourceReview = await OpenCameraReviewAsync(source);
            string exported = Path.Combine(fixtures, $"exported-{inputFormat}-{outputFormat}" + extension);
            await ExportSavedCameraImageAsync(sourceReview, exported, pyramidal: true);
            await CheckExportAnnotationEstimateAsync(sourceReview, exported, outputZarr, pyramidal: true);
            if (!sourceZarr && outputZarr)
                await CheckZarrRoiNotesAsync(exported, fixtures);
            decimal annotationEstimate = await EstimateResumeAnnotationBytesAsync(source);
            decimal finalAnnotationEstimate = await EstimateResumeOutputAnnotationBytesAsync(source, outputZarr);
            decimal measuredOutput = MeasureWrittenAnnotationBytes(expected, outputZarr);
            Require(finalAnnotationEstimate > 0 && finalAnnotationEstimate == measuredOutput,
                $"The resumed {inputFormat} mosaic to {outputFormat} estimates {finalAnnotationEstimate} output annotation bytes, but wrote {measuredOutput}.");
            var imageEstimate = await EstimateResumeStorageAsync(source, outputZarr);
            var resumeEstimate = await EstimateResumeStorageAsync(source, outputZarr, annotationEstimate, finalAnnotationEstimate);
            Require(annotationEstimate > 0 && resumeEstimate ==
                (imageEstimate.OutputBytes + finalAnnotationEstimate, imageEstimate.PeakBytes + annotationEstimate + finalAnnotationEstimate),
                "The resume estimate did not include output annotations and the coexisting recovery copy.");
            Console.WriteLine($"PASS estimated output and peak annotation storage for resuming {inputFormat} to {outputFormat}.");
            var stage = await InterruptSimulatedCaptureAsync(directory,
                ["--stage-crashed-annotated-mosaic", directory, source, outputZarr ? "zarr" : "tiff"], AnnotatedMosaicCrashReady);
            var before = await ReadAfterProcessExitAsync(() => Task.FromResult(Snapshot(stage)));
            decimal stagedAnnotationBytes = Directory.EnumerateFiles(Path.Combine(stage, "camera-mosaic-annotations"), "*", SearchOption.AllDirectories)
                .Sum(path => (decimal)new FileInfo(path).Length);
            Require(annotationEstimate == stagedAnnotationBytes,
                "The annotation estimate did not match the sidecar, native TIFF XML, or stored Zarr layers written to the checkpoint.");
            string recovered = Path.Combine(directory, "recovered" + extension);
            string alternate = Path.Combine(directory, "converted" + alternateExtension);
            decimal measuredAlternate = MeasureWrittenAnnotationBytes(expectedAlternate, !outputZarr);
            string relocated = source + ".moved";
            if (sourceZarr)
                Directory.Move(source, relocated);
            else
                File.Move(source, relocated);
            try
            {
                var opening = (Task)recoveryType.GetMethod("OpenAsync", Internal)!.Invoke(null, [stage, CancellationToken.None])!;
                await opening;
                var recovery = opening.GetType().GetProperty("Result")!.GetValue(opening)!;
                var withAnnotations = await EstimateRecoveryStorageAsync(recovery, recovered);
                var alternateEstimate = await EstimateRecoveryStorageAsync(recovery, alternate);
                string headerPath = Path.Combine(stage, "camera-mosaic.json");
                byte[] originalHeader = await File.ReadAllBytesAsync(headerPath);
                var header = JsonNode.Parse(originalHeader)!.AsObject();
                header.Remove("annotations");
                (decimal OutputBytes, decimal PeakBytes) withoutAnnotations;
                (decimal OutputBytes, decimal PeakBytes) alternateWithoutAnnotations;
                try
                {
                    await File.WriteAllTextAsync(headerPath, header.ToJsonString());
                    var raw = (Task)recoveryType.GetMethod("OpenAsync", Internal)!.Invoke(null, [stage, CancellationToken.None])!;
                    await raw;
                    var unannotated = raw.GetType().GetProperty("Result")!.GetValue(raw)!;
                    withoutAnnotations = await EstimateRecoveryStorageAsync(unannotated, recovered);
                    alternateWithoutAnnotations = await EstimateRecoveryStorageAsync(unannotated, alternate);
                }
                finally
                {
                    await File.WriteAllBytesAsync(headerPath, originalHeader);
                }
                Require(withAnnotations.OutputBytes - withoutAnnotations.OutputBytes == measuredOutput
                    && withAnnotations.PeakBytes >= withoutAnnotations.PeakBytes && before.SequenceEqual(Snapshot(stage)),
                    $"Recovery of {inputFormat} to {outputFormat} estimated {withAnnotations.OutputBytes - withoutAnnotations.OutputBytes} annotation bytes, expected {measuredOutput}.");
                Require(alternateEstimate.OutputBytes - alternateWithoutAnnotations.OutputBytes == measuredAlternate &&
                    alternateEstimate.PeakBytes >= alternateWithoutAnnotations.PeakBytes,
                    "The alternate recovery format did not include its ROI and label storage.");

                if (sourceZarr && outputZarr)
                {
                    string sidecar = Path.Combine(stage, "camera-mosaic-annotations", "editable-rois.json");
                    string held = sidecar + ".held";
                    File.Move(sidecar, held);
                    try
                    {
                        await RecoverAsync(recovered);
                        throw new InvalidOperationException("Recovery silently dropped a checkpointed ROI sidecar.");
                    }
                    catch (FileNotFoundException)
                    {
                        Require(!Path.Exists(recovered) && Directory.EnumerateDirectories(directory, ".bioimager-*").Single() == stage,
                            "A failed annotation recovery published a mosaic or left temporary files.");
                    }
                    finally
                    {
                        File.Move(held, sidecar);
                    }
                }
                await RecoverAsync(recovered);
                await RecoverAsync(alternate);

                Task RecoverAsync(string path) => (Task)recoveryType.GetMethod("SaveAsync", Internal)!
                    .Invoke(recovery, [path, null, CancellationToken.None, null])!;
            }
            finally
            {
                if (sourceZarr)
                    Directory.Move(relocated, source);
                else
                    File.Move(relocated, source);
            }
            Require(before.SequenceEqual(Snapshot(stage)) && original.SequenceEqual(Snapshot(source)),
                "Recovering annotations changed the source mosaic or its checkpoint.");
            await CheckAnnotationsAsync(outputZarr, sourceZarr, expected, recovered);
            await CheckAnnotationsAsync(!outputZarr, sourceZarr, expectedAlternate, alternate);
            Require(!Directory.EnumerateDirectories(directory, ".bioimager-*").Any(path => path != stage),
                "Annotation recovery left an extra staging directory.");
            Console.WriteLine($"PASS recovered editable ROIs and labels from a resumed {inputFormat} mosaic to {outputFormat}.");
            Console.WriteLine($"PASS recovered an annotated {outputFormat} mosaic directly to {alternateFormat}.");
        }
        await CheckLegacyResumeAnnotationEstimateAsync(zarrPath, fixtures);

        static async Task SaveReferenceAsync(string source, string destination)
        {
            if (Path.Exists(destination))
                return;
            using var stop = new CancellationTokenSource();
            var scan = await Microscope.ResumeSlideScanAsync(source, destination, new InlineProgress<int>(count =>
            {
                if (count == AnnotatedFieldsBeforeCrash)
                    stop.Cancel();
            }), stopAndSaveToken: stop.Token);
            Require(scan is { CapturedTiles: AnnotatedFieldsBeforeCrash, PlannedTiles: 9 },
                "The uninterrupted reference scan saved the wrong fields.");
        }

        static async Task CheckAnnotationsAsync(bool outputZarr, bool sourceZarr, string expected, string recovered)
        {
            var review = await OpenCameraReviewAsync(recovered);
            var pixel = ((double X, double Y))review.GetType().GetProperty("PixelSizeMicrometers", Internal)!.GetValue(review)!;
            Require(pixel == (0.5, 0.4) && HasPartialSlideScan(review) &&
                await VerifySavedScanAsync(recovered) == (AnnotatedFieldsBeforeCrash, 0, null) &&
                await VerifySavedPyramidAsync(recovered) == (2 * Channels, 0, null),
                "The mosaic recovery changed the committed fields, pyramid or spacing in microns.");
            if (outputZarr)
            {
                var expectedSidecar = await File.ReadAllBytesAsync(Path.Combine(expected, BioLib.Zarr.RoiFileName));
                var recoveredSidecar = await File.ReadAllBytesAsync(Path.Combine(recovered, BioLib.Zarr.RoiFileName));
                Require(expectedSidecar.AsSpan().SequenceEqual(recoveredSidecar),
                    "Recovery changed the editable ROI sidecar.");
                var rois = JsonSerializer.Deserialize<JsonElement>(expectedSidecar);
                var savedLine = rois.EnumerateArray().Single(roi => roi.GetProperty("Type").GetString() == "Line");
                Require(savedLine.GetProperty("Text").GetString() == (sourceZarr ? "Recovery line µm" : "Edited recovery line µm")
                    && savedLine.GetProperty("LinePixels")[0].GetDouble() == (sourceZarr ? 11.25 : 13.75),
                    "The expected Zarr copy lost the current editable line.");
                Require(Snapshot(Path.Combine(expected, "labels")).SequenceEqual(Snapshot(Path.Combine(recovered, "labels"))),
                    "Recovery changed a Zarr label, its attributes, or its coordinate grid.");
                if (!sourceZarr)
                {
                    var expectedNotes = await File.ReadAllBytesAsync(NotesPath(expected));
                    var recoveredNotes = await File.ReadAllBytesAsync(NotesPath(recovered));
                    Require(expectedNotes.AsSpan().SequenceEqual(recoveredNotes),
                        "Recovery changed the cross-format notes or their bindings.");
                }
                await using var reader = await OmeZarrReader.OpenAsync(recovered);
                var first = await reader.RootGroup.OpenArrayAsync("labels/recovery/0");
                Require((await first.ReadRegionAsync([2, 3], [3, 4])).Single() == 17, "The recovered base label lost its edited value.");
                if (sourceZarr)
                {
                    var reduced = await reader.RootGroup.OpenArrayAsync("labels/recovery/1");
                    Require((await reduced.ReadRegionAsync([2, 1], [3, 2])).Single() == 17,
                        "The recovery snapshot resampled an existing reduced label.");
                }
            }
            else
            {
                using var baseline = OpenTiff(expected);
                using var saved = OpenTiff(recovered);
                var reference = ReadOme(baseline);
                var actual = ReadOme(saved);
                var originalRois = reference.Descendants(Ome + "ROI").ToArray();
                var recoveredRois = actual.Descendants(Ome + "ROI").ToArray();
                Require(originalRois.Length > 1 && originalRois.Length == recoveredRois.Length
                    && originalRois.Zip(recoveredRois).All(pair => XNode.DeepEquals(pair.First, pair.Second)),
                    "Recovery changed a TIFF shape or raster mask.");
                var expectedNotes = AnnotationNodes(reference);
                var actualNotes = AnnotationNodes(actual);
                Require(expectedNotes.Length == actualNotes.Length &&
                    expectedNotes.Zip(actualNotes).All(pair => XNode.DeepEquals(pair.First, pair.Second)),
                    "Recovery changed a TIFF ROI note, embedded sidecar, or label transform.");
                var mask = actual.Descendants(Ome + "Mask").Single();
                var maskNote = ReadTiffMaskNotes(actual.Root!)[(string)mask.Element(Ome + "AnnotationRef")!.Attribute("ID")!];
                Require(maskNote["label-value"] == "17" && maskNote["layer"] == "recovery"
                    && (double)mask.Attribute("X")! == 8 && Math.Abs((double)mask.Attribute("Y")! - 9) < 1e-10,
                    "The recovered TIFF mask lost its label value or moved on the micron grid.");
                if (!sourceZarr)
                    CheckRoiLinks(actual, lineText: "Edited recovery line µm");
            }
        }

        static XElement[] AnnotationNodes(XDocument document) => document.Root!.Element(Ome + "StructuredAnnotations")!.Elements()
            .Where(item => !((string?)item.Attribute("ID") is "Annotation:MosaicFields" or "Annotation:PyramidChecksums" or
                "Annotation:PyramidCalibration")).ToArray();
    }

    private static string NotesPath(string zarr) => Path.Combine(zarr, "bioimager", "roi-annotations.xml");

    private static void CheckRoiLinks(XDocument document, string? lineText)
    {
        var root = document.Root!;
        var definitions = root.Element(Ome + "StructuredAnnotations")!.Elements()
            .ToDictionary(element => (string)element.Attribute("ID")!);
        var lines = root.Descendants(Ome + "Line").ToArray();
        if (lineText == null)
        {
            Require(lines.Length == 0 && !definitions.Values.Any(note =>
                note.Element(Ome + "Value")?.Value is "Keep this note ✓" or "Review tag" or "manual review"),
                "A deleted ROI or its unreferenced note was restored.");
        }
        else
        {
            var line = lines.Single();
            Require((string?)line.Attribute("Text") == lineText, "ROI notes replaced the current editable line.");
            var comment = Links(line).Single(annotation => annotation.Name == Ome + "CommentAnnotation");
            Require(comment.Element(Ome + "Value")?.Value == "Keep this note ✓" &&
                Links(comment).Single().Descendants(Ome + "M").Single().Value == "manual review",
                "The linked line note lost its text or nested metadata.");
            Require(Links(line.Ancestors(Ome + "ROI").Single()).Single().Element(Ome + "Value")?.Value == "Review tag",
                "The ROI-level tag was not attached to its original line's group.");
        }
        Require(root.Descendants(Ome + "Mask").SelectMany(Links).Any(note =>
            note.Name == Ome + "CommentAnnotation" && note.Element(Ome + "Value")?.Value == "Keep this mask note"),
            "The mask's note was lost while its pixels were represented as a Zarr label layer.");

        IEnumerable<XElement> Links(XElement node) => node.Elements(Ome + "AnnotationRef")
            .Select(reference => definitions[(string)reference.Attribute("ID")!]);
    }

    private static async Task CheckZarrRoiNotesAsync(string exported, string fixtures)
    {
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraMosaicRecovery", throwOnError: true)!;
        string rebuilt = Path.Combine(fixtures, "notes-rebuilt.ome.zarr");
        await RebuildSavedPyramidAsync(exported, rebuilt);
        byte[] notes = await File.ReadAllBytesAsync(NotesPath(exported));
        byte[] rebuiltNotes = await File.ReadAllBytesAsync(NotesPath(rebuilt));
        Require(notes.AsSpan().SequenceEqual(rebuiltNotes),
            "Rebuilding the pyramid dropped the linked ROI annotations.");
        var original = await OpenCameraReviewAsync(exported);
        if (original.GetType().GetProperty("CanRewriteV3", Internal)!.GetValue(original) is true)
        {
            string rewritten = Path.Combine(fixtures, "notes-rewritten.ome.zarr");
            var converter = type.Assembly.GetType("BioImager.CameraZarrConversion", throwOnError: true)!;
            await (Task)converter.GetMethod("SaveCopyAsync", Internal)!
                .Invoke(null, [original, rewritten, null, CancellationToken.None, ZarrCompression.None])!;
            var rewrittenNotes = await File.ReadAllBytesAsync(NotesPath(rewritten));
            Require(notes.AsSpan().SequenceEqual(rewrittenNotes), "The Zarr copy lost its linked ROI annotations.");
        }
        string sidecar = Path.Combine(rebuilt, BioLib.Zarr.RoiFileName);
        var rows = JsonNode.Parse(await File.ReadAllBytesAsync(sidecar))!.AsArray();
        var line = rows.OfType<JsonObject>().Single(roi => (string?)roi["Type"] == "Line");
        line["Text"] = "Updated in Zarr µm";
        line["LinePixels"]![0] = 15.5;
        await File.WriteAllTextAsync(sidecar, rows.ToJsonString());

        string roundTrip = Path.Combine(fixtures, "roi-notes-round-trip.ome.tif");
        var review = await OpenCameraReviewAsync(rebuilt);
        await ExportSavedCameraImageAsync(review, roundTrip, pyramidal: true);
        await CheckExportAnnotationEstimateAsync(review, roundTrip, zarr: false, pyramidal: true);
        using (var tiff = OpenTiff(roundTrip))
        {
            var ome = ReadOme(tiff);
            Require((double)ome.Descendants(Ome + "Line").Single().Attribute("X1")! == 15.5,
                "The exported line restored stale geometry from its TIFF source.");
            CheckRoiLinks(ome, "Updated in Zarr µm");
        }

        string directory = Directory.CreateDirectory(Path.Combine(fixtures, "linked-roi-crash")).FullName;
        decimal estimate = await EstimateResumeAnnotationBytesAsync(rebuilt);
        string stage = await InterruptSimulatedCaptureAsync(directory,
            ["--stage-crashed-annotated-mosaic", directory, rebuilt, "zarr"], AnnotatedMosaicCrashReady);
        string annotations = Path.Combine(stage, "camera-mosaic-annotations");
        byte[] capturedNotes = await File.ReadAllBytesAsync(Path.Combine(annotations, "roi-annotations.xml"));
        Require(notes.AsSpan().SequenceEqual(capturedNotes) &&
            Directory.EnumerateFiles(annotations, "*", SearchOption.AllDirectories).Sum(file => (decimal)new FileInfo(file).Length) == estimate,
            "The Zarr recovery snapshot omitted the ROI notes or their estimated storage.");
        string relocated = rebuilt + ".moved";
        Directory.Move(rebuilt, relocated);
        try
        {
            var recovery = await ReadAfterProcessExitAsync(async () =>
            {
                var open = (Task)type.GetMethod("OpenAsync", Internal)!.Invoke(null, [stage, CancellationToken.None])!;
                await open;
                return open.GetType().GetProperty("Result")!.GetValue(open)!;
            });
            string recovered = Path.Combine(directory, "notes-recovered.ome.tif");
            await (Task)type.GetMethod("SaveAsync", Internal)!.Invoke(recovery, [recovered, null, CancellationToken.None, null])!;
            using var tiff = OpenTiff(recovered);
            CheckRoiLinks(ReadOme(tiff), "Updated in Zarr µm");
        }
        finally
        {
            Directory.Move(relocated, rebuilt);
        }

        rows.Remove(line);
        await File.WriteAllTextAsync(sidecar, rows.ToJsonString());
        string deleted = Path.Combine(fixtures, "roi-note-after-delete.ome.tif");
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(rebuilt), deleted, pyramidal: true);
        using (var tiff = OpenTiff(deleted))
            CheckRoiLinks(ReadOme(tiff), lineText: null);
        Console.WriteLine("PASS round-tripped linked ROI and mask notes through Zarr edits, pyramid rebuild and interrupted scan recovery.");
    }

    private static Task<decimal> EstimateExportAnnotationsAsync(object review, bool zarr, bool pyramidal, bool preserve = false) =>
        (Task<decimal>)review.GetType().GetMethod("EstimateExportAnnotationBytesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(review, [zarr, pyramidal, preserve, CancellationToken.None])!;

    private static async Task CheckExportAnnotationEstimateAsync(object review, string path, bool zarr, bool pyramidal, bool preserve = false)
    {
        decimal estimate = await EstimateExportAnnotationsAsync(review, zarr, pyramidal, preserve);
        decimal expected = MeasureWrittenAnnotationBytes(path, zarr);
        Require(expected > 0 && estimate == expected,
            $"Estimated {(zarr ? "Zarr" : "TIFF")} annotations used {estimate} bytes, but the output contains {expected}.");
        await CheckAnnotationPeakAsync(review, estimate, zarr, pyramidal, preserve);
        Console.WriteLine($"PASS estimated exported ROIs and labels in {(zarr ? "OME-Zarr" : "OME-TIFF")}.");
    }

    private static decimal MeasureWrittenAnnotationBytes(string path, bool zarr)
    {
        if (zarr)
        {
            string labels = Path.Combine(path, "labels");
            string sidecar = Path.Combine(path, BioLib.Zarr.RoiFileName);
            decimal bytes = Directory.Exists(labels)
                ? Directory.EnumerateFiles(labels, "*", SearchOption.AllDirectories).Sum(file => (decimal)new FileInfo(file).Length) : 0;
            string notes = NotesPath(path);
            return bytes + (File.Exists(sidecar) ? new FileInfo(sidecar).Length : 0) +
                (File.Exists(notes) ? new FileInfo(notes).Length : 0);
        }
        else
        {
            using var tiff = OpenTiff(path);
            var ome = ReadOme(tiff).Root!;
            var image = ome.Element(Ome + "Image")!;
            var structured = (ome.Element(Ome + "StructuredAnnotations")?.Elements() ?? []).ToArray();
            var byId = structured.ToDictionary(annotation => (string)annotation.Attribute("ID")!);
            var pending = new Queue<string>(ome.Elements(Ome + "ROI").SelectMany(roi => roi.Descendants(Ome + "AnnotationRef"))
                .Select(reference => (string)reference.Attribute("ID")!));
            foreach (var annotation in structured)
                if ((string?)annotation.Attribute("Namespace") is CameraTiffLabelLayerNamespace or "https://biologytools.org/metadata/camera/editable-rois/1")
                    pending.Enqueue((string)annotation.Attribute("ID")!);
            var ids = new HashSet<string>();
            while (pending.TryDequeue(out string? id))
                if (ids.Add(id) && byId.TryGetValue(id, out var item))
                    foreach (var reference in item.Elements(Ome + "AnnotationRef"))
                        pending.Enqueue((string)reference.Attribute("ID")!);
            var outputAnnotations = structured.Where(annotation => ids.Contains((string)annotation.Attribute("ID")!)).ToArray();
            var refs = image.Elements().Where(child => child.Name == Ome + "ROIRef"
                || child.Name == Ome + "AnnotationRef" && (string?)child.Attribute("ID") is string id && ids.Contains(id)).ToArray();
            var fragment = new XElement(Ome + "OME", new XElement(Ome + "Image", refs),
                outputAnnotations.Length > 0 ? new XElement(Ome + "StructuredAnnotations", outputAnnotations) : null,
                ome.Elements(Ome + "ROI"));
            return System.Text.Encoding.UTF8.GetByteCount(fragment.ToString(SaveOptions.DisableFormatting))
                - System.Text.Encoding.UTF8.GetByteCount(new XElement(Ome + "OME", new XElement(Ome + "Image")).ToString(SaveOptions.DisableFormatting));
        }
    }

    private static async Task CheckLegacyResumeAnnotationEstimateAsync(string original, string fixtures)
    {
        string source = Path.Combine(fixtures, "legacy-annotation-resume.ome.zarr");
        Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(original, source);
        Directory.Move(Path.Combine(source, "labels"), Path.Combine(fixtures, "original-labels"));
        string labels = Directory.CreateDirectory(Path.Combine(source, "labels")).FullName;
        string group = Directory.CreateDirectory(Path.Combine(labels, "legacy")).FullName;
        string array = Directory.CreateDirectory(Path.Combine(group, "0")).FullName;
        const string v2Group = """{"zarr_format":2}""";
        await File.WriteAllTextAsync(Path.Combine(labels, ".zgroup"), v2Group);
        await File.WriteAllTextAsync(Path.Combine(labels, ".zattrs"), """{"labels":["legacy"]}""");
        await File.WriteAllTextAsync(Path.Combine(group, ".zgroup"), v2Group);
        await File.WriteAllTextAsync(Path.Combine(group, ".zattrs"), """
            {"multiscales":[{"version":"0.4","axes":[{"name":"y","type":"space","unit":"micrometer"},
              {"name":"x","type":"space","unit":"micrometer"}],"datasets":[{"path":"0","coordinateTransformations":[
                {"type":"scale","scale":[0.4,0.5]},{"type":"translation","translation":[26.3,15]}]}]}],
              "image-label":{"version":"0.4","colors":[{"label-value":17,"rgba":[20,125,240,180]}]}}
            """);
        // Two legacy tiles contribute to a single full-size sparse tile in the annotation checkpoint.
        await File.WriteAllTextAsync(Path.Combine(array, ".zarray"), """
            {"zarr_format":2,"shape":[401,401],"chunks":[8,8],"dtype":"|u1","compressor":null,
             "fill_value":0,"order":"C","filters":null,"dimension_separator":"."}
            """);
        var tile = new byte[8 * 8];
        tile[0] = 17;
        await File.WriteAllBytesAsync(Path.Combine(array, "0.0"), tile);
        await File.WriteAllBytesAsync(Path.Combine(array, "1.1"), tile);
        foreach (bool zarr in new[] { true, false })
        {
            string path = Path.Combine(fixtures, zarr ? "legacy-resumed.ome.zarr" : "legacy-resumed.ome.tif");
            decimal estimate = await EstimateResumeOutputAnnotationBytesAsync(source, zarr);
            using var stop = new CancellationTokenSource();
            var scan = await Microscope.ResumeSlideScanAsync(source, path, new InlineProgress<int>(count =>
            {
                if (count == AnnotatedFieldsBeforeCrash)
                    stop.Cancel();
            }), stopAndSaveToken: stop.Token);
            Require(scan is { CapturedTiles: AnnotatedFieldsBeforeCrash, PlannedTiles: 9 }, "The legacy resume did not save its completed fields.");
            decimal actual = MeasureWrittenAnnotationBytes(path, zarr);
            Require(estimate == actual && actual > 0,
                $"The legacy resume estimate was {estimate} bytes, but {actual} bytes of annotations were written.");
        }
        Console.WriteLine("PASS estimated sparse legacy labels after recovery repacking and final TIFF or Zarr conversion.");
    }

    private const string CameraTiffLabelNamespace = "https://biologytools.org/metadata/camera/zarr-label/1";
    private const string CameraTiffLabelLayerNamespace = "https://biologytools.org/metadata/camera/zarr-label-layer/1";

    private static async Task CheckAnnotationPeakAsync(object review, decimal bytes, bool zarr, bool pyramidal, bool preserve)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var image = await EstimateImageExportStorageAsync(review, pyramidal, preserve);
        var (output, peak) = zarr ? image.Zarr : image.Tiff;
        var method = review.GetType().GetMethod("WithExportAnnotationBytes", Internal)!;
        var storage = Activator.CreateInstance(method.GetParameters()[0].ParameterType, [output, peak])!;
        var result = method.Invoke(review, [storage, bytes, zarr, pyramidal])!;
        bool flatMosaicTiff = !zarr && !pyramidal && (bool)review.GetType().GetProperty("IsMosaicScan", Internal)!.GetValue(review)!;
        Require((decimal)result.GetType().GetProperty("OutputBytes")!.GetValue(result)! == output + bytes
            && (decimal)result.GetType().GetProperty("PeakBytes")!.GetValue(result)! ==
                (flatMosaicTiff ? peak + bytes : Math.Max(peak, output + bytes)),
            "The storage estimate did not include output annotations at the phase that writes them.");
    }

    private static async Task WriteRecoveryAnnotationFixtureAsync(string path)
    {
        await File.WriteAllTextAsync(Path.Combine(path, BioLib.Zarr.RoiFileName), """
            [{"Type":"Line","Serie":0,"Id":"Shape:0","RoiId":"ROI:0","Text":"Recovery line µm",
              "C":1,"Z":0,"T":0,"LinePixels":[11.25,8.5,24,16],"Points":"18.125,26.9 24.5,29.9",
              "StrokeColor":"255,52,106,176","StrokeWidth":1.25}]
            """);
        string labels = Path.Combine(path, "labels");
        Directory.CreateDirectory(labels);
        await File.WriteAllTextAsync(Path.Combine(labels, "zarr.json"), """
            {"zarr_format":3,"node_type":"group","attributes":{"ome":{"version":"0.5","labels":["recovery"]}}}
            """);
        string layer = Directory.CreateDirectory(Path.Combine(labels, "recovery")).FullName;
        await File.WriteAllTextAsync(Path.Combine(layer, "zarr.json"), """
            {"zarr_format":3,"node_type":"group","attributes":{"ome":{"version":"0.5","multiscales":[
              {"axes":[{"name":"y","type":"space","unit":"micrometer"},{"name":"x","type":"space","unit":"micrometer"}],
               "datasets":[{"path":"0","coordinateTransformations":[{"type":"scale","scale":[0.4,0.5]},
                  {"type":"translation","translation":[26.3,15]}]},
                  {"path":"1","coordinateTransformations":[{"type":"scale","scale":[0.8,1]},
                  {"type":"translation","translation":[26.3,15]}]}]}],
              "image-label":{"version":"0.5","colors":[{"label-value":17,"rgba":[20,125,240,180]}],
                "properties":[{"label-value":17,"name":"Confirmed marker"}]}}}}
            """);
        await WriteArrayAsync("0", 16, 20, 2, 3);
        await WriteArrayAsync("1", 8, 10, 2, 1);

        async Task WriteArrayAsync(string name, int height, int width, int y, int x)
        {
            string array = Path.Combine(layer, name);
            string chunk = Directory.CreateDirectory(Path.Combine(array, "c", "0")).FullName;
            await File.WriteAllTextAsync(Path.Combine(array, "zarr.json"), JsonSerializer.Serialize(new
            {
                zarr_format = 3, node_type = "array", shape = new[] { height, width }, data_type = "uint8",
                fill_value = 0, dimension_names = new[] { "y", "x" },
                chunk_grid = new { name = "regular", configuration = new { chunk_shape = new[] { height, width } } },
                chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
                codecs = new[] { new { name = "bytes" } }
            }));
            var data = new byte[height * width];
            data[y * width + x] = 17;
            await File.WriteAllBytesAsync(Path.Combine(chunk, "0"), data);
        }
    }
}
