using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ZarrNET.Core;
using ZarrNET.Core.Zarr;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private static async Task CheckSeriesLabelExportsAsync(string source, string directory)
    {
        string labeled = Path.Combine(directory, "labeled-series.ome.zarr");
        Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(source, labeled);
        string labels = Path.Combine(labeled, "labels");
        string layer = Path.Combine(labels, "events");
        string dataset = Path.Combine(layer, "0");
        Directory.CreateDirectory(dataset);
        const ulong wide = ulong.MaxValue - 7;
        const ulong fill = 1;
        const int timepoints = 3, slices = 2;
        string[] axes = ["x", "t", "c", "z", "y"];
        var (pixelX, pixelY, originX, originY) = (0.35, 0.55, 30.75, 25.25);
        await WriteJsonAsync(Path.Combine(labels, "zarr.json"), Group(new { labels = new[] { "events", "overview" } }));
        await WriteJsonAsync(Path.Combine(layer, "zarr.json"), Group(new Dictionary<string, object>
        {
            ["multiscales"] = new[] { new
            {
                axes = new object[] { new { name = "x", type = "space", unit = "micrometer" },
                    new { name = "t", type = "time", unit = "second" }, new { name = "c", type = "channel" },
                    new { name = "z", type = "space", unit = "micrometer" }, new { name = "y", type = "space", unit = "micrometer" } },
                datasets = new[] { new { path = "0", coordinateTransformations = new object[]
                {
                    new { type = "scale", scale = new[] { pixelX, 0.1, 1, 2.5, pixelY } },
                    new { type = "translation", translation = new[] { originX, 0, 0, 5, originY } }
                } } }
            } },
            ["image-label"] = new { version = "0.5", colors = new[]
            {
                new { label_value = fill, rgba = new[] { 0, 0, 0, 0 } },
                new { label_value = 0UL, rgba = new[] { 20, 40, 60, 170 } },
                new { label_value = wide, rgba = new[] { 10, 30, 50, 190 } }
            }.Select(entry => new Dictionary<string, object> { ["label-value"] = entry.label_value, ["rgba"] = entry.rgba }) }
        }));
        await WriteJsonAsync(Path.Combine(dataset, "zarr.json"), new
        {
            zarr_format = 3, node_type = "array", shape = new[] { 7, timepoints, Channels, slices, 5 }, data_type = "uint64", fill_value = fill,
            dimension_names = axes, chunk_grid = new { name = "regular", configuration = new { chunk_shape = new[] { 7, 1, 1, 2, 5 } } },
            chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
            codecs = new[] { new { name = "bytes", configuration = new { endian = "little" } } }
        });
        string overview = Path.Combine(labels, "overview");
        Directory.CreateDirectory(Path.Combine(overview, "0"));
        await WriteJsonAsync(Path.Combine(overview, "zarr.json"), Group(new Dictionary<string, object>
        {
            ["multiscales"] = new[] { new
            {
                axes = new[] { new { name = "x", type = "space", unit = "micrometer" },
                    new { name = "y", type = "space", unit = "micrometer" } },
                datasets = new[] { new { path = "0", coordinateTransformations = new object[]
                {
                    new { type = "scale", scale = new[] { pixelX, pixelY } },
                    new { type = "translation", translation = new[] { originX, originY } }
                } } }
            } },
            ["image-label"] = new { version = "0.5" }
        }));
        await WriteJsonAsync(Path.Combine(overview, "0", "zarr.json"), new
        {
            zarr_format = 3, node_type = "array", shape = new[] { 7, 5 }, data_type = "uint8", fill_value = 0,
            dimension_names = new[] { "x", "y" }, chunk_grid = new { name = "regular", configuration = new { chunk_shape = new[] { 7, 5 } } },
            chunk_key_encoding = new { name = "default", configuration = new { separator = "/" } },
            codecs = new[] { new { name = "bytes" } }
        });
        using (var input = await OmeZarrReader.OpenAsync(labeled))
        {
            var array = await input.RootGroup.OpenArrayAsync("labels/events/0");
            var filledChunk = new byte[7 * slices * 5 * sizeof(ulong)];
            for (int offset = 0; offset < filledChunk.Length; offset += sizeof(ulong))
                BinaryPrimitives.WriteUInt64LittleEndian(filledChunk.AsSpan(offset), fill);
            foreach (var (time, channel) in new[] { (2, 1), (1, 0), (0, 1) })
                await array.WriteRegionAsync([0, time, channel, 0, 0], [7, time + 1, channel + 1, slices, 5], filledChunk);
            await array.WriteRegionAsync([4, 2, 1, 0, 2], [5, 3, 2, 1, 3], BitConverter.GetBytes(wide));
            await array.WriteRegionAsync([2, 1, 0, 1, 4], [3, 2, 1, 2, 5], BitConverter.GetBytes(wide));
            await array.WriteRegionAsync([6, 0, 1, 1, 0], [7, 1, 2, 2, 1], BitConverter.GetBytes(0UL));
            var broadcast = await input.RootGroup.OpenArrayAsync("labels/overview/0");
            await broadcast.WriteRegionAsync([4, 2], [5, 3], new byte[] { 13 });
        }

        string[] original = Snapshot(labeled);
        var sourceReview = await OpenCameraReviewAsync(labeled);
        using (var cancellation = new CancellationTokenSource())
        {
            string canceled = Path.Combine(directory, "canceled-label-export.ome.tif");
            var progress = new InlineProgress<(string Message, long Completed, long? Total)>(update =>
            {
                if (update.Message.StartsWith("Converting OME-Zarr labels to OME-TIFF masks", StringComparison.Ordinal))
                    cancellation.Cancel();
            });
            try
            {
                await ExportSavedCameraImageAsync(sourceReview, canceled, progress, cancellation.Token, pyramidal: false);
                throw new InvalidOperationException("Canceling during label conversion still published the TIFF.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Require(!File.Exists(canceled) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "Canceling label conversion retained staged or published data.");
            }
        }
        string direct = Path.Combine(directory, "labeled-series-copy.ome.zarr");
        string tiff = Path.Combine(directory, "labeled-series.ome.tif");
        string tiffCopy = Path.Combine(directory, "labeled-series-copy.ome.tif");
        string restored = Path.Combine(directory, "labeled-series-restored.ome.zarr");
        await ExportSavedCameraImageAsync(sourceReview, direct, null, CancellationToken.None, pyramidal: true);
        await ExportSavedCameraImageAsync(sourceReview, tiff, null, CancellationToken.None, pyramidal: true);
        await CheckTiffAsync(tiff);
        await CheckCameraLabelOverlayAsync(labeled, tiff);
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(tiff), tiffCopy, null, CancellationToken.None, pyramidal: false);
        await CheckTiffAsync(tiffCopy);
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(tiffCopy), restored, null, CancellationToken.None, pyramidal: true);
        await CheckZarrAsync(direct, reversed: false);
        await CheckZarrAsync(restored, reversed: false);
        var rangeType = typeof(Microscope).Assembly.GetType("BioImager.CameraExportTimeRange", throwOnError: true)!;
        var selectedRange = Activator.CreateInstance(rangeType, 1, 2, timepoints)!;
        string selectedTiff = Path.Combine(directory, "labeled-series-selected.ome.tif");
        string selectedZarr = Path.Combine(directory, "labeled-series-selected.ome.zarr");
        string selectedRestored = Path.Combine(directory, "labeled-series-selected-restored.ome.zarr");
        await ExportRangeAsync(sourceReview, selectedTiff);
        await ExportRangeAsync(sourceReview, selectedZarr);
        await ExportRangeAsync(await OpenCameraReviewAsync(tiff), selectedRestored);
        using (var file = OpenTiff(selectedTiff))
        {
            var root = ReadOme(file).Root!;
            var notes = ReadTiffMaskNotes(root);
            var masks = root.Descendants(Ome + "Mask").ToArray();
            Require(masks.Length == 3 && masks.Count(mask =>
                notes[(string)mask.Element(Ome + "AnnotationRef")!.Attribute("ID")!]["label-value"] ==
                wide.ToString(CultureInfo.InvariantCulture)) == 2 &&
                masks.Select(mask => (int?)mask.Attribute("TheT")).Order().SequenceEqual(new int?[] { null, 0, 1 }),
                "Selected time-range TIFF labels were not cropped and rebased with the image.");
        }
        foreach (var path in new[] { selectedZarr, selectedRestored })
        {
            using var reader = await OmeZarrReader.OpenAsync(path);
            var array = await reader.RootGroup.OpenArrayAsync("labels/events/0");
            Require(array.Metadata.Shape.SequenceEqual([7L, 2L, Channels, slices, 5L]) &&
                BinaryPrimitives.ReadUInt64LittleEndian(await array.ReadRegionAsync([2, 0, 0, 1, 4], [3, 1, 1, 2, 5])) == wide &&
                BinaryPrimitives.ReadUInt64LittleEndian(await array.ReadRegionAsync([4, 1, 1, 0, 2], [5, 2, 2, 1, 3])) == wide,
                "Selected time-range Zarr labels were not cropped and rebased with the image.");
        }
        await CheckEditedBroadcastAsync(tiff);
        Require(Snapshot(labeled).SequenceEqual(original), "Exporting the labeled time-lapse modified its source.");

        // Force a descending source without moving its pixels. The image and labels must now reverse together when exported to Zarr.
        string imageMetadata = Path.Combine(labeled, "zarr.json");
        var metadata = JsonNode.Parse(await File.ReadAllTextAsync(imageMetadata))!;
        var focus = metadata["attributes"]!["bioimager"]!["planeFocusMicrometers"]!.AsArray();
        for (int time = 0; time < timepoints; time++)
            focus[time] = new JsonArray(focus[time]![1]!.DeepClone(), focus[time]![0]!.DeepClone());
        var attributes = metadata["attributes"]!["bioimager"]!.AsObject();
        attributes.Remove("planeFocusMicrometersByChannel");
        await File.WriteAllTextAsync(imageMetadata, metadata.ToJsonString());
        var labelMetadata = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(layer, "zarr.json")))!;
        var transforms = labelMetadata["attributes"]!["ome"]!["multiscales"]![0]!["datasets"]![0]!["coordinateTransformations"]!;
        transforms[0]!["scale"]![3] = -2.5;
        transforms[1]!["translation"]![3] = 7.5;
        await File.WriteAllTextAsync(Path.Combine(layer, "zarr.json"), labelMetadata.ToJsonString());
        string reversedCopy = Path.Combine(directory, "labeled-series-reversed.ome.zarr");
        string descendingTiff = Path.Combine(directory, "labeled-series-descending.ome.tif");
        string reversedRestored = Path.Combine(directory, "labeled-series-reversed-restored.ome.zarr");
        var descending = await OpenCameraReviewAsync(labeled);
        await ExportSavedCameraImageAsync(descending, reversedCopy, null, CancellationToken.None, pyramidal: true);
        await ExportSavedCameraImageAsync(descending, descendingTiff, null, CancellationToken.None, pyramidal: false);
        await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(descendingTiff), reversedRestored, null, CancellationToken.None, pyramidal: true);
        await CheckZarrAsync(reversedCopy, reversed: true);
        await CheckZarrAsync(reversedRestored, reversed: true);
        Console.WriteLine("PASS standalone time-lapse exports preserve exact sparse label IDs, channels, time points, Z order, and micron grids.");

        Task ExportRangeAsync(object review, string path) =>
            (Task)review.GetType().GetMethod("ExportTimeRangeAsync", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.Invoke(review,
                [path, null, CancellationToken.None, null, true, selectedRange])!;

        async Task CheckTiffAsync(string path)
        {
            using var file = OpenTiff(path);
            var root = ReadOme(file).Root!;
            var notes = ReadTiffMaskNotes(root);
            var masks = root.Descendants(Ome + "Mask").ToArray();
            Require(masks.Length == 4 && masks.Any(mask =>
                    GetId(mask) == wide.ToString(CultureInfo.InvariantCulture) && (int?)mask.Attribute("TheT") == 2 &&
                    (int?)mask.Attribute("TheZ") == 1 && (int?)mask.Attribute("TheC") == 1),
                $"A TIFF export omitted a label, changed its ID or attached it to the wrong plane: " +
                string.Join(", ", masks.Select(mask => $"{GetId(mask)}@{(int?)mask.Attribute("TheT")}/{(int?)mask.Attribute("TheZ")}/{(int?)mask.Attribute("TheC")}")));
            var zero = masks.Single(mask => GetId(mask) == "0");
            var broadcast = masks.Single(mask => GetId(mask) == "13");
            Require(broadcast.Attribute("TheZ") == null && broadcast.Attribute("TheT") == null && broadcast.Attribute("TheC") == null,
                "A plane-independent label became attached to a specific plane.");
            var stage = root.Descendants(Ome + "StageLabel").Single();
            var pixels = root.Descendants(Ome + "Pixels").Single();
            Require((int?)zero.Attribute("TheT") == 0 && (int?)zero.Attribute("TheZ") == 0 &&
                    ((int)zero.Attribute("FillColor")! & 255) == 170 &&
                    Math.Abs((double)stage.Attribute("X")! + (double)zero.Attribute("X")! * (double)pixels.Attribute("PhysicalSizeX")! -
                        (originX + 6 * pixelX)) < 1e-10,
                "The TIFF changed the visible zero label or its micron coordinate.");
            Require(await VerifySavedSeriesAsync(path) == (timepoints * slices * Channels, 0, null), "The labeled TIFF did not verify.");

            string GetId(XElement mask) => notes[(string)mask.Element(Ome + "AnnotationRef")!.Attribute("ID")!]["label-value"];
        }

        async Task CheckZarrAsync(string path, bool reversed)
        {
            using var reader = await OmeZarrReader.OpenAsync(path);
            for (int level = 0; level <= 1; level++)
            {
                var array = await reader.RootGroup.OpenArrayAsync($"labels/events/{level}");
                int factor = 1 << level, firstZ = reversed ? 1 : 0, secondZ = 1 - firstZ;
                Require(array.Metadata.DataType.TypeString == "uint64" && await ReadAsync(4 / factor, 2, 1, firstZ, 2 / factor) == wide &&
                    await ReadAsync(2 / factor, 1, 0, secondZ, 4 / factor) == wide && await ReadAsync(6 / factor, 0, 1, secondZ, 0) == 0 &&
                    await ReadAsync(4 / factor, 2, 1, secondZ, 2 / factor) == fill,
                    "A Zarr export changed a label, its sparse fill or its Z/C/T position.");

                async Task<ulong> ReadAsync(int x, int t, int c, int z, int y) =>
                    BinaryPrimitives.ReadUInt64LittleEndian(await array.ReadRegionAsync([x, t, c, z, y], [x + 1, t + 1, c + 1, z + 1, y + 1]));
            }
            var metadata = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(path, "labels", "events", "zarr.json")))!;
            var transforms = metadata["attributes"]!["ome"]!["multiscales"]![0]!["datasets"]![0]!["coordinateTransformations"]!;
            if (reversed)
                Require((double)transforms[0]!["scale"]![3]! == 2.5 && (double)transforms[1]!["translation"]![3]! == 5,
                    "Reversing the label planes changed their physical Z coordinates.");
            var broadcast = await reader.RootGroup.OpenArrayAsync("labels/overview/0");
            Require(broadcast.Metadata.Shape.SequenceEqual([7L, 5L]) &&
                (await broadcast.ReadRegionAsync([4, 2], [5, 3])).Single() == 13,
                "A plane-independent label acquired extra axes or changed its stored value.");
        }

        async Task CheckEditedBroadcastAsync(string path)
        {
            string edited = Path.Combine(directory, "labeled-series-edited.ome.tif");
            string editedZarr = Path.Combine(directory, "labeled-series-edited.ome.zarr");
            File.Copy(path, edited);
            XDocument document;
            using (var file = OpenTiff(edited))
                document = ReadOme(file);
            var notes = ReadTiffMaskNotes(document.Root!);
            var target = document.Descendants(Ome + "Mask").Single(mask =>
                notes[(string)mask.Element(Ome + "AnnotationRef")!.Attribute("ID")!]["layer"] == "overview");
            target.SetAttributeValue("TheT", 1);
            target.SetAttributeValue("TheZ", 0);
            WriteDescription(edited, document);
            await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(edited), editedZarr, null, CancellationToken.None, pyramidal: false);
            using var reader = await OmeZarrReader.OpenAsync(editedZarr);
            var array = await reader.RootGroup.OpenArrayAsync("labels/overview/0");
            Require(array.Metadata.Shape.SequenceEqual([3L, 2L, 7L, 5L]) &&
                (await array.ReadRegionAsync([1, 1, 4, 2], [2, 2, 5, 3])).Single() == 13 &&
                (await array.ReadRegionAsync([1, 0, 4, 2], [2, 1, 5, 3])).Single() == 0 &&
                (await array.ReadRegionAsync([0, 1, 4, 2], [1, 2, 5, 3])).Single() == 0,
                "Editing a broadcast TIFF mask did not attach it exclusively to the selected Z and T plane.");
        }

        static object Group(object ome) => new { zarr_format = 3, node_type = "group", attributes = new { ome } };
        static Task WriteJsonAsync(string path, object value) => File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(value));
    }
}
