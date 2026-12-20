using System.Text.Json.Nodes;
using System.Xml.Linq;
using BioImager;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private static async Task CheckMappedTiffReviewAsync(string source, string directory)
    {
        var app = typeof(Microscope).Assembly;
        var original = await OpenCameraReviewAsync(source);
        int slices, timepoints, channels;
        using (var tiff = OpenTiff(source))
        {
            var pixels = ReadOme(tiff).Descendants(Ome + "Pixels").Single();
            slices = (int)pixels.Attribute("SizeZ")!;
            timepoints = (int)pixels.Attribute("SizeT")!;
            channels = pixels.Elements(Ome + "Channel").Count();
        }
        int pages = slices * channels * timepoints;
        Require(timepoints > 1 && slices > 1 && channels > 1, "Plane mapping checks need multiple channels, slices and frames.");

        string implicitPath = Path.Combine(directory, "implicit-xyz-tc.ome.tif");
        File.Copy(source, implicitPath);
        CameraRoundTripFixtures.RewriteTiffMetadata(implicitPath, app, metadata =>
        {
            var pixels = metadata.Descendants(Ome + "Pixels").Single();
            pixels.SetAttributeValue("DimensionOrder", "XYZTC");
            pixels.Element(Ome + "TiffData")!.ReplaceWith(new XElement(Ome + "TiffData"));
        });
        var implicitReview = await OpenCameraReviewAsync(implicitPath);
        for (int t = 0; t < timepoints; t++)
        for (int z = 0; z < slices; z++)
        for (int c = 0; c < channels; c++)
        {
            int page = (c * timepoints + t) * slices + z;
            using var expected = await RenderCameraReviewAsync(original, page / channels % slices, page % channels,
                page / (slices * channels), 64);
            using var actual = await RenderCameraReviewAsync(implicitReview, z, c, t, 64);
            Require(actual.GetPixel(0, 0) == expected.GetPixel(0, 0), "The implicit OME-TIFF mapping ignored DimensionOrder.");
        }

        string mapped = Path.Combine(directory, "per-plane-tiffdata.ome.tif");
        File.Copy(source, mapped);
        CameraRoundTripFixtures.RewriteTiffMetadata(mapped, app, metadata =>
        {
            string uuid = "urn:uuid:" + Guid.NewGuid().ToString();
            metadata.Root!.SetAttributeValue("UUID", uuid);
            var pixels = metadata.Descendants(Ome + "Pixels").Single();
            var entries = new List<XElement>(pages);
            for (int t = 0; t < timepoints; t++)
            for (int z = 0; z < slices; z++)
            for (int c = 0; c < channels; c++)
                entries.Add(new XElement(Ome + "TiffData", new XAttribute("FirstT", t), new XAttribute("FirstZ", z),
                    new XAttribute("FirstC", c), new XAttribute("IFD", ((timepoints - 1 - t) * slices + z) * channels + c),
                    new XElement(Ome + "UUID", new XAttribute("FileName", Path.GetFileName(source)), uuid)));
            entries.Reverse();
            pixels.Element(Ome + "TiffData")!.ReplaceWith(entries);

            var planeChecksums = metadata.Descendants().Single(element => element.Name.LocalName == "PlaneChecksums");
            var planeData = JsonNode.Parse(planeChecksums.Value)!;
            ReverseChecksums(planeData);
            planeChecksums.Value = planeData.ToJsonString();
            var pyramidChecksums = metadata.Descendants().Single(element => element.Name.LocalName == "PyramidChecksums");
            var pyramidData = JsonNode.Parse(pyramidChecksums.Value)!;
            foreach (var level in pyramidData["levels"]!.AsArray())
                ReverseChecksums(level!);
            pyramidChecksums.Value = pyramidData.ToJsonString();
        });

        var review = await OpenCameraReviewAsync(mapped);
        Require(await VerifySavedSeriesAsync(mapped) == (pages, 0, null) &&
            await VerifySavedPyramidAsync(mapped) == await VerifySavedPyramidAsync(source),
            "Verification did not follow mapped OME-TIFF base planes and SubIFDs.");
        Require(DescribeReviewPlane(review, 1, 1, 0) == DescribeReviewPlane(original, 1, 1, 0),
            "The OME-TIFF mapping moved metadata to a different logical plane.");
        using (var expected = await RenderCameraReviewAsync(original, 1, 1, timepoints - 1, 1024))
        using (var actual = await RenderCameraReviewAsync(review, 1, 1, 0, 1024))
            Require(actual.GetPixel(0, 0) == expected.GetPixel(0, 0), "Review did not display the mapped OME-TIFF plane.");

        string rebuilt = Path.Combine(directory, "per-plane-rebuilt.ome.tif");
        await RebuildSavedPyramidAsync(mapped, rebuilt);
        Require(await VerifySavedSeriesAsync(rebuilt) == (pages, 0, null) &&
            await VerifySavedPyramidAsync(rebuilt) == await VerifySavedPyramidAsync(mapped),
            "The rebuilt TIFF did not republish mapped pixels and checksums in its own directory order.");
        using (var tiff = OpenTiff(rebuilt))
        {
            var pixels = ReadOme(tiff).Descendants(Ome + "Pixels").Single();
            Require((string?)pixels.Attribute("DimensionOrder") == "XYCZT" &&
                (int?)pixels.Elements(Ome + "TiffData").Single().Attribute("PlaneCount") == pages,
                "Rebuilding retained the original TIFF mapping instead of the rebuilt file's layout.");
        }
        await CheckSavedSeriesCopyAsync(mapped, Path.Combine(directory, "per-plane-copy.ome.zarr"));

        await CheckRejectedMappingAsync("duplicate-tiffdata", pixels =>
        {
            var entries = pixels.Elements(Ome + "TiffData").Take(2).ToArray();
            entries[0].SetAttributeValue("IFD", (int)entries[1].Attribute("IFD")!);
        }, "more than once");
        await CheckRejectedMappingAsync("missing-tiffdata", pixels => pixels.Elements(Ome + "TiffData").Last().Remove(),
            "does not map every image plane");
        await CheckRejectedMappingAsync("external-tiffdata", pixels =>
            pixels.Elements(Ome + "TiffData").First().Element(Ome + "UUID")!.Value = "urn:uuid:" + Guid.NewGuid().ToString(),
            "planes to be in the opened file");
        Console.WriteLine("PASS Camera Review uses implicit and per-plane OME-TIFF mappings for previews, checksums, rebuilds and export.");

        static void ReverseChecksums(JsonNode record) => record["timepoints"] = new JsonArray(
            record["timepoints"]!.AsArray().Reverse().Select(item => item?.DeepClone()).ToArray());

        async Task CheckRejectedMappingAsync(string name, Action<XElement> edit, string expectedMessage)
        {
            string destination = Path.Combine(directory, name + ".ome.tif");
            File.Copy(mapped, destination);
            CameraRoundTripFixtures.RewriteTiffMetadata(destination, app,
                metadata => edit(metadata.Descendants(Ome + "Pixels").Single()));
            try
            {
                await OpenCameraReviewAsync(destination);
                throw new InvalidOperationException($"Camera Review accepted {name}.");
            }
            catch (Exception error) when ((error is InvalidDataException or NotSupportedException) &&
                error.Message.Contains(expectedMessage, StringComparison.Ordinal))
            {
            }
        }
    }
}
