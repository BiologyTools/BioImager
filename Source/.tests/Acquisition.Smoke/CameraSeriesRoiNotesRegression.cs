using System.Reflection;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using BioImager;
using ZarrNET.Core;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private static async Task CheckSeriesRoiNotesAsync(string output)
    {
        using var camera = CreateMonoCamera();
        var previousCamera = MicroscopeSetup.simImage;
        MicroscopeSetup.simImage = camera;
        try
        {
            foreach (bool timeLapse in new[] { false, true })
            {
                string kind = timeLapse ? "time-lapse" : "Z-stack";
                string directory = Directory.CreateDirectory(Path.Combine(output, $"roi-notes-{kind}")).FullName;
                string source;
                if (timeLapse)
                {
                    var series = await Microscope.TakeTimeLapseAsync(3, TimeSpan.FromMilliseconds(20), outputDirectory: directory,
                        pyramidal: true, zStack: (10, 5, 2.5));
                    source = (series ?? throw new InvalidDataException("The simulated time-lapse was not saved.")).Path;
                }
                else
                {
                    var stack = await Microscope.TakeImageStackAsync(10, 5, 2.5, CancellationToken.None,
                        outputDirectory: directory, pyramidal: true);
                    source = (stack ?? throw new InvalidDataException("The simulated stack was not saved.")).Path;
                }
                int time = timeLapse ? 2 : 0;
                AddTestRois(source, time);
                var before = Snapshot(source);
                var original = await OpenCameraReviewAsync(source);
                await CheckCameraReviewPlaneNotesAsync(original, markedZ: 0, time, "Series ROI");
                if (timeLapse)
                    await CheckCameraReviewNotesPanelAsync(source, original, markedZ: 0, time);
                string zarr = Path.Combine(directory, "series-roi-notes.ome.zarr");
                await ExportSavedCameraImageAsync(original, zarr, preservePyramid: true);
                await CheckExportAnnotationEstimateAsync(original, zarr, zarr: true, pyramidal: true, preserve: true);
                Require(File.Exists(NotesPath(zarr)), "The Zarr series did not contain the linked ROI annotations.");
                using (var reader = await OmeZarrReader.OpenAsync(zarr))
                {
                    var array = await reader.RootGroup.OpenArrayAsync("labels/mask-1/0");
                    byte[] atMask = await array.ReadRegionAsync([time, 1, 2, 6, 4], [time + 1, 2, 3, 7, 5]);
                    byte[] atOriginalSlice = await array.ReadRegionAsync([time, 1, 0, 6, 4], [time + 1, 2, 1, 7, 5]);
                    byte[] wrongChannel = await array.ReadRegionAsync([time, 0, 2, 6, 4], [time + 1, 1, 3, 7, 5]);
                    Require(atMask.Single() == 1 && atOriginalSlice.Single() == 0 && wrongChannel.Single() == 0,
                        "A converted TIFF mask appeared on the wrong Z slice or channel.");
                    if (timeLapse)
                    {
                        byte[] wrongTime = await array.ReadRegionAsync([0, 1, 2, 6, 4], [1, 2, 3, 7, 5]);
                        Require(wrongTime.Single() == 0, "A converted TIFF mask appeared on the wrong time point.");
                    }
                    var broadcast = await reader.RootGroup.OpenArrayAsync("labels/mask-2/0");
                    byte[] atBroadcast = await broadcast.ReadRegionAsync([0, 0, 0, 9, 9], [1, 1, 1, 10, 10]);
                    Require(broadcast.Metadata.Shape[0] == 1 && broadcast.Metadata.Shape[2] == 1 && atBroadcast.Single() == 1,
                        "A broadcast mask expanded to a full Z/T volume.");
                }
                string sidecar = Path.Combine(zarr, BioLib.Zarr.RoiFileName);
                var rows = JsonNode.Parse(await File.ReadAllBytesAsync(sidecar))!.AsArray();
                var line = rows.OfType<JsonObject>().Single(row => (string?)row["Type"] == "Line");
                var point = rows.OfType<JsonObject>().Single(row => (string?)row["Type"] == "Point");
                Require((int?)line["Z"] == 2 && (int?)line["C"] == 1 && (int?)line["T"] == time &&
                    (int?)point["Z"] == -1 && (int?)point["C"] == -1 && (int?)point["T"] == -1,
                    "The editable sidecar disagreed with the Zarr plane order or changed an all-slices ROI.");
                line["LinePixels"]![0] = 9.25;
                line["Text"] = "Edited series ROI µm";
                await File.WriteAllTextAsync(sidecar, rows.ToJsonString());

                var zarrReview = await OpenCameraReviewAsync(zarr);
                await CheckCameraReviewPlaneNotesAsync(zarrReview, markedZ: 2, time, "Edited series ROI µm");
                if (timeLapse)
                    await CheckCameraReviewNotesPanelAsync(zarr, zarrReview, markedZ: 2, time);
                string roundTrip = Path.Combine(directory, "roi-notes-round-trip.ome.tif");
                await ExportSavedCameraImageAsync(zarrReview, roundTrip, preservePyramid: true);
                await CheckExportAnnotationEstimateAsync(zarrReview, roundTrip, zarr: false, pyramidal: true, preserve: true);
                using (var tiff = OpenTiff(roundTrip))
                {
                    var xml = ReadOme(tiff);
                    var roundTripLine = xml.Descendants(Ome + "Line").Single();
                    var global = xml.Descendants(Ome + "Point").Single();
                    var masks = xml.Descendants(Ome + "Mask").ToArray();
                    Require((double?)roundTripLine.Attribute("X1") == 9.25 &&
                        (string?)roundTripLine.Attribute("Text") == "Edited series ROI µm" &&
                        (int?)roundTripLine.Attribute("TheZ") == 0 && (int?)roundTripLine.Attribute("TheC") == 1 &&
                        (int?)roundTripLine.Attribute("TheT") == time && global.Attribute("TheZ") == null &&
                        global.Attribute("TheT") == null && global.Attribute("TheC") == null,
                        "The TIFF round trip lost the current ROI geometry, Z order, channel, time point, or all-slices placement.");
                    var lookup = xml.Root!.Element(Ome + "StructuredAnnotations")!.Elements()
                        .ToDictionary(item => (string)item.Attribute("ID")!);
                    var note = Links(roundTripLine).Single();
                    var mask = masks.Single(item => HasNote(item, "Mask on the marked plane"));
                    var broadcast = masks.Single(item => HasNote(item, "Mask on every slice and time point"));
                    Require((int?)mask.Attribute("TheZ") == 0 && (int?)mask.Attribute("TheC") == 1 &&
                        (int?)mask.Attribute("TheT") == (timeLapse ? time : null) &&
                        broadcast.Attribute("TheZ") == null && broadcast.Attribute("TheT") == null &&
                        note.Element(Ome + "Value")?.Value == "Record the boundary in µm" &&
                        Links(note).Single().Descendants(Ome + "M").Single().Value == "verified" &&
                        Links(global).Single().Element(Ome + "Value")?.Value == "All slices",
                        "The TIFF round trip detached a shape note or its linked metadata.");

                    IEnumerable<XElement> Links(XElement shape) => shape.Elements(Ome + "AnnotationRef")
                        .Select(reference => lookup[(string)reference.Attribute("ID")!]);
                    bool HasNote(XElement shape, string value) =>
                        Links(shape).Any(item => item.Name == Ome + "CommentAnnotation" && item.Element(Ome + "Value")?.Value == value);
                }
                Require(await VerifySavedSeriesAsync(roundTrip) == ((timeLapse ? 3 : 1) * 3 * Channels, 0, null) &&
                    await VerifySavedPyramidAsync(roundTrip) == ((timeLapse ? 3 : 1) * 3 * Channels, 0, null),
                    "Transferring ROI notes changed the acquired planes or pyramid.");
                var reopened = await OpenCameraReviewAsync(roundTrip);
                await CheckCameraReviewPlaneNotesAsync(reopened, markedZ: 0, time, "Edited series ROI µm");
                Require(reopened.GetType()
                    .GetProperty("ZSpacingMicrometers", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(reopened) is 2.5 && Snapshot(source).SequenceEqual(before),
                    "Exporting ROI notes changed micron calibration or wrote to the source.");
                if (timeLapse)
                {
                    await CombineMaskMultiscalesAsync(zarr);
                    await CheckCameraReviewNotesPanelAsync(zarr, await OpenCameraReviewAsync(zarr), markedZ: 2, time);
                }
                Console.WriteLine($"PASS standalone {kind} ROI notes followed Z order, channels and time points through OME-Zarr and back to TIFF.");
            }
        }
        finally
        {
            MicroscopeSetup.simImage = previousCamera;
        }

        static void AddTestRois(string path, int time)
        {
            XDocument xml;
            using (var tiff = OpenTiff(path))
                xml = ReadOme(tiff);
            var root = xml.Root!;
            var image = root.Element(Ome + "Image")!;
            var records = root.Element(Ome + "StructuredAnnotations")!;
            foreach (var shape in new[]
            {
                new XElement(Ome + "Line", new XAttribute("ID", "Shape:SeriesLine"), new XAttribute("X1", 7.5), new XAttribute("Y1", 8),
                    new XAttribute("X2", 12), new XAttribute("Y2", 13), new XAttribute("TheZ", 0), new XAttribute("TheC", 1),
                    new XAttribute("TheT", time), new XAttribute("Text", "Series ROI"), Reference("LineNote")),
                new XElement(Ome + "Point", new XAttribute("ID", "Shape:SeriesPoint"), new XAttribute("X", 22), new XAttribute("Y", 24),
                    Reference("GlobalNote")),
                new XElement(Ome + "Mask", new XAttribute("ID", "Shape:SeriesMask"), new XAttribute("X", 4), new XAttribute("Y", 6),
                    new XAttribute("Width", 2), new XAttribute("Height", 2), new XAttribute("TheZ", 0), new XAttribute("TheC", 1),
                    new XAttribute("TheT", time), Reference("MaskNote"),
                    new XElement(Ome + "BinData", new XAttribute("BigEndian", false), new XAttribute("Length", 4), Convert.ToBase64String([0xB0]))),
                new XElement(Ome + "Mask", new XAttribute("ID", "Shape:SeriesBroadcast"), new XAttribute("X", 9), new XAttribute("Y", 9),
                    new XAttribute("Width", 1), new XAttribute("Height", 1), new XAttribute("TheC", 0), Reference("BroadcastNote"),
                    new XElement(Ome + "BinData", new XAttribute("BigEndian", false), new XAttribute("Length", 4), Convert.ToBase64String([0x80]))),
                new XElement(Ome + "Mask", new XAttribute("ID", "Shape:SeriesOverlap"), new XAttribute("X", 4), new XAttribute("Y", 7),
                    new XAttribute("Width", 1), new XAttribute("Height", 1), new XAttribute("TheZ", 0), new XAttribute("TheC", 1),
                    new XAttribute("TheT", time), Reference("OverlapNote"),
                    new XElement(Ome + "BinData", new XAttribute("BigEndian", false), new XAttribute("Length", 4), Convert.ToBase64String([0x80])))
            })
            {
                string id = "ROI:" + ((string)shape.Attribute("ID")!)["Shape:".Length..];
                image.Element(Ome + "AnnotationRef")!.AddBeforeSelf(new XElement(Ome + "ROIRef", new XAttribute("ID", id)));
                root.Add(new XElement(Ome + "ROI", new XAttribute("ID", id),
                    id is "ROI:SeriesMask" or "ROI:SeriesOverlap" ? new XAttribute("Name", "Overlap fixture") : null,
                    new XElement(Ome + "Union", shape)));
            }
            records.Add(Comment("LineNote", "Record the boundary in µm", Reference("LinkedMap")),
                Comment("GlobalNote", "All slices"), Comment("MaskNote", "Mask on the marked plane"),
                Comment("BroadcastNote", "Mask on every slice and time point"), Comment("OverlapNote", "Second overlapping mask"),
                new XElement(Ome + "MapAnnotation", new XAttribute("ID", "Annotation:LinkedMap"),
                    new XElement(Ome + "Value", new XElement(Ome + "M", new XAttribute("K", "review"), "verified"))));
            WriteDescription(path, xml);

            static XElement Reference(string id) => new(Ome + "AnnotationRef", new XAttribute("ID", $"Annotation:{id}"));
            static XElement Comment(string id, string value, XElement? reference = null) =>
                new(Ome + "CommentAnnotation", new XAttribute("ID", $"Annotation:{id}"), reference, new XElement(Ome + "Value", value));
        }
    }

    private static async Task CombineMaskMultiscalesAsync(string zarr)
    {
        string labels = Path.Combine(zarr, "labels");
        string marked = Path.Combine(labels, "mask-1");
        string overlap = Path.Combine(labels, "mask-3");
        string markedPath = Path.Combine(marked, "zarr.json");
        string cataloguePath = Path.Combine(labels, "zarr.json");
        var metadata = JsonNode.Parse(await File.ReadAllTextAsync(markedPath))!;
        var alternate = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(overlap, "zarr.json")))!;
        var multiscale = alternate["attributes"]!["ome"]!["multiscales"]![0]!.DeepClone();
        foreach (var dataset in multiscale["datasets"]!.AsArray())
            dataset!["path"] = $"alternate/{(string?)dataset["path"]}";
        metadata["attributes"]!["ome"]!["multiscales"]!.AsArray().Add(multiscale);
        Directory.Move(overlap, Path.Combine(marked, "alternate"));
        await File.WriteAllTextAsync(markedPath, metadata.ToJsonString());

        var catalogue = JsonNode.Parse(await File.ReadAllTextAsync(cataloguePath))!;
        var names = catalogue["attributes"]!["ome"]!["labels"]!.AsArray();
        names.Remove(names.Single(name => (string?)name == "mask-3"));
        await File.WriteAllTextAsync(cataloguePath, catalogue.ToJsonString());

        string notesPath = NotesPath(zarr);
        var document = XDocument.Load(notesPath);
        XNamespace notes = document.Root!.Name.Namespace;
        foreach (var target in document.Descendants(notes + "Mask"))
        {
            int scale = (string?)target.Attribute("ShapeId") switch
            {
                "Shape:SeriesMask" => 0,
                "Shape:SeriesOverlap" => 1,
                _ => -1
            };
            if (scale < 0)
                continue;
            target.SetAttributeValue("RoiId", null);
            target.SetAttributeValue("ShapeId", null);
            target.SetAttributeValue("Layer", "mask-1");
            target.SetAttributeValue("Value", 1);
            target.SetAttributeValue("Multiscale", scale);
            target.SetAttributeValue("ZarrChannel", 1);
        }
        document.Save(notesPath);
    }

    private static async Task CheckCameraReviewPlaneNotesAsync(object review, int markedZ, int time, string text)
    {
        const BindingFlags Internal = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(Microscope).Assembly.GetType("BioImager.CameraReviewNotes", throwOnError: true)!;
        Require((bool)type.GetMethod("IsAvailable", Internal)!.Invoke(null, [review])!,
            "Camera Review did not offer ROI notes for the annotated series.");
        var load = (Task)type.GetMethod("LoadAsync", Internal)!.Invoke(null, [review, CancellationToken.None])!;
        await load;
        var catalog = load.GetType().GetProperty("Result")!.GetValue(load)!;
        var describe = type.GetMethod("DescribePlane", Internal)!;
        string current = Notes(markedZ, 1, time);
        Require(current.Contains(text, StringComparison.Ordinal) && current.Contains("Record the boundary in µm", StringComparison.Ordinal) &&
            current.Contains("review = verified", StringComparison.Ordinal) &&
            current.Contains("Mask on the marked plane", StringComparison.Ordinal) && current.Contains("All slices", StringComparison.Ordinal),
            "The plane's ROI description lost editable text, linked notes, or mask notes.");
        Require(!Notes(1, 1, time).Contains("Mask on the marked plane", StringComparison.Ordinal) &&
            !Notes(1, 1, time).Contains("Record the boundary in µm", StringComparison.Ordinal) &&
            !Notes(markedZ, 0, time).Contains("Record the boundary in µm", StringComparison.Ordinal) &&
            Notes(1, 0, 0).Contains("Mask on every slice and time point", StringComparison.Ordinal),
            "Camera Review showed a slice- or channel-specific annotation on an unrelated plane.");
        if (time > 0)
            Require(!Notes(markedZ, 1, 0).Contains("Record the boundary in µm", StringComparison.Ordinal) &&
                !Notes(markedZ, 1, 0).Contains("Mask on the marked plane", StringComparison.Ordinal),
                "Camera Review showed a time-point annotation on an unrelated frame.");

        string Notes(int z, int c, int t) => (string?)describe.Invoke(catalog, [z, c, t]) ?? "";
    }

    private static async Task CheckCameraReviewNotesPanelAsync(string path, object review, int markedZ, int markedTime)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
                var type = typeof(Microscope).Assembly.GetType("BioImager.CameraSeriesPreviewForm", throwOnError: true)!;
                using var form = (Form)Activator.CreateInstance(type, Internal, null, [path, review], null)!;
                var toggle = Get<CheckBox>("showNotes");
                var panelText = Get<TextBox>("planeNotes");
                var timeline = Get<TrackBar>("timeline");
                var picture = Get<PictureBox>("picture");
                var labels = Get<CheckBox>("showLabels");
                _ = form.Handle;
                Get<ComboBox>("channel").SelectedIndex = 1;
                Get<NumericUpDown>("z").Value = markedZ + 1;
                timeline.Value = markedTime + 1;
                Require(toggle.Parent != null && panelText.Parent != null && panelText.ReadOnly && !toggle.Checked,
                    "Camera Review did not mount a collapsed read-only ROI notes panel.");

                const string MarkedNote = "Mask on the marked plane";
                const string OverlapNote = "Second overlapping mask";
                const string WholePlaneNote = "All slices";
                labels.Checked = true;
                var displayedLabels = type.GetField("displayedLabels", Internal)!;
                Require(WaitUntil(() => displayedLabels.GetValue(form) != null), "Camera Review did not display the mask overlays.");
                ClickImagePixel(4, 6);
                Require(WaitUntil(() => toggle.Checked && Has(MarkedNote)),
                    $"Clicking the labeled pixel did not open its saved notes. Panel text: {panelText.Text}");
                Require(!Has(WholePlaneNote) && !Has(OverlapNote), "Clicking a mask included unrelated notes from the same plane.");

                ClickImagePixel(4, 7);
                Require(Has(MarkedNote) && Has(OverlapNote) && !Has(WholePlaneNote),
                    $"Clicking overlapping masks did not show the notes for both masks. Panel text: {panelText.Text}");
                ClickImagePixel(5, 6);
                Require(Has(MarkedNote) && Has(OverlapNote) && Has(WholePlaneNote),
                    "Clicking a background pixel did not restore all notes from the plane.");

                ClickImagePixel(4, 6);
                var allNotes = Get<LinkLabel>("clearMaskNotes");
                typeof(LinkLabel).GetMethod("OnLinkClicked", Internal)!.Invoke(allNotes, [new LinkLabelLinkClickedEventArgs(allNotes.Links[0])]);
                Require(Has(WholePlaneNote), "The all-notes link did not clear the mask selection.");
                ClickImagePixel(4, 6);
                Require(!Has(WholePlaneNote), "The mask selection did not restore the filtered view.");

                timeline.Value = 1;
                Require(!Has(MarkedNote) && Has(WholePlaneNote), "The ROI notes panel kept a mask selected on another time point.");
                timeline.Value = markedTime + 1;
                Require(Has(MarkedNote) && Has(WholePlaneNote),
                    "The ROI notes panel did not follow the timeline back to the marked time point.");
                result.SetResult();

                void ClickImagePixel(int x, int y)
                {
                    var bounds = (Rectangle)type.GetMethod("PreviewBounds", Internal)!.Invoke(form, null)!;
                    var image = picture.Image!;
                    int mouseX = bounds.X + (int)Math.Ceiling((double)x * bounds.Width / image.Width);
                    int mouseY = bounds.Y + (int)Math.Ceiling((double)y * bounds.Height / image.Height);
                    var displayed = (Point?)type.GetMethod("DisplayedPixelAt", Internal)!.Invoke(form, [new Point(mouseX, mouseY)]);
                    Require(displayed == new Point(x, y), $"The fixture could not click image pixel ({x}, {y}) in viewport {bounds}.");
                    typeof(PictureBox).GetMethod("OnMouseClick", Internal)!.Invoke(picture,
                        [new MouseEventArgs(MouseButtons.Left, 1, mouseX, mouseY, 0)]);
                }

                bool Has(string value) => panelText.Text.Contains(value, StringComparison.Ordinal);
                T Get<T>(string name) where T : Control => (T)type.GetField(name, Internal)!.GetValue(form)!;
            }
            catch (Exception ex)
            {
                result.TrySetException(ex);
            }
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(25));
        Console.WriteLine($"PASS Camera Review selects visible and overlapping mask notes and follows the timeline in {Path.GetExtension(path)}.");

        static bool WaitUntil(Func<bool> ready) => SpinWait.SpinUntil(() =>
        {
            Application.DoEvents();
            return ready();
        }, TimeSpan.FromSeconds(10));
    }
}
