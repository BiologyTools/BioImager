using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using BioImager;
using BitMiracle.LibTiff.Classic;
using ZarrNET.Core;

namespace BioImager.Acquisition.Smoke;

internal static partial class Program
{
    private static async Task CheckBigEndianBigTiffAsync(string directory)
    {
        await CheckAutomaticTiffResolutionAsync(directory);
        string source = Path.Combine(directory, "big-endian.ome.btf");
        WriteBigEndianBigTiff(source);
        byte[] before = await File.ReadAllBytesAsync(source);
        var review = await OpenCameraReviewAsync(source);
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var pixelSize = ((double X, double Y))review.GetType().GetProperty("PixelSizeMicrometers", Internal)!.GetValue(review)!;
        var channels = (IReadOnlyList<string>)review.GetType().GetProperty("Channels", Internal)!.GetValue(review)!;
        Require(channels.SequenceEqual(["Caméra"]) && Math.Abs(pixelSize.X - 0.2) < 1e-8 && pixelSize.Y == 0.25 &&
            ReviewPyramidResolutionLabel(pixelSize.X, double.NaN).EndsWith($"X {0.4:G6} µm/px", StringComparison.Ordinal),
            "Camera Review lost the UTF-8 metadata or failed to show calibrated spacing in microns.");
        using (var first = await RenderCameraReviewAsync(review, 0, 0, 0, 1024))
        using (var last = await RenderCameraReviewAsync(review, 0, 0, 1, 1024))
        {
            Require(first.Width == 301 && first.Height == 257 && first.GetPixel(0, 0).R == 0xC5 &&
                last.GetPixel(0, 0).R == 0x42, "Camera Review did not read the mapped big-endian 16-bit planes.");
        }
        var (overview, extent) = await RenderCameraReviewWithExtentAsync(review, 0, 0, 0, 1024, level: 1);
        using (overview)
            Require(overview.Width == 150 && overview.Height == 128 && overview.GetPixel(0, 0).R == 0xC5 &&
                Math.Abs(extent.W - 225) < 1e-10 && extent.H == 256,
                "Camera Review did not load the mapped reduction and apply its measured sampling to the preview extent.");
        Require(PlaybackDelay(review, 0, 0, 0, 1, fallbackSeconds: 1) == 0.125,
            "Camera Review lost the big-endian TIFF's frame interval.");
        Require(await VerifySavedSeriesAsync(source) == (2, 0, null) && await VerifySavedPyramidAsync(source) == (2, 0, null),
            "The big-endian TIFF did not match the stored base and pyramid checksums.");

        decimal estimate = await EstimatePyramidRebuildBytesAsync(source);
        Require(estimate == (512 * 512 + 256 * 256) * 2 * 2,
            "The rebuild estimate used the thumbnail's 8-bit layout instead of the mapped 16-bit image.");
        string rebuilt = Path.Combine(directory, "big-endian-rebuilt.ome.tif");
        await RebuildSavedPyramidAsync(source, rebuilt);
        CheckTiffPyramidCalibration(rebuilt, (0.2, 0.25, null), new System.Drawing.Size(150, 128));
        Require(await VerifySavedSeriesAsync(rebuilt) == (2, 0, null) && await VerifySavedPyramidAsync(rebuilt) == (2, 0, null),
            "The rebuilt big-endian TIFF did not preserve the mapped base and reduced pixels.");
        using (var rebuiltTiff = OpenTiff(rebuilt))
        {
            var field = ReadOme(rebuiltTiff).Descendants(Ome + "MapAnnotation")
                .Single(annotation => (string?)annotation.Attribute("Namespace") == "urn:bioimager:source-field:1");
            Require(field.Element(Ome + "Value")!.Elements().Single().Value == "source-scan.ome.tif",
                "Rebuilding did not remove the stale field calibration and retain its provenance.");
        }
        await CheckSavedSeriesCopyAsync(rebuilt, Path.Combine(directory, "big-endian-copy.ome.zarr"));
        string nativeCopy = Path.Combine(directory, "external-grid-copy.ome.zarr");
        await CheckSavedSeriesCopyAsync(source, nativeCopy);
        await using (var reader = await OmeZarrReader.OpenAsync(nativeCopy))
        {
            var reduced = await reader.AsMultiscaleImage().OpenResolutionLevelAsync(0, datasetIndex: 1);
            var transform = reduced.Dataset.CoordinateTransformations!.Single(item => item.Type == "scale").Scale!;
            var firstPixel = await reduced.ReadTileAsync(0, 0, 1, 1, t: 0);
            var secondPixel = await reduced.ReadTileAsync(0, 0, 1, 1, t: 1);
            Require(reduced.Shape.SequenceEqual([2L, 1, 1, 128, 150]) && transform[3] == 0.5 && transform[4] == 0.3 &&
                BinaryPrimitives.ReadUInt16LittleEndian(firstPixel!.Data) == 0xC581 &&
                BinaryPrimitives.ReadUInt16LittleEndian(secondPixel!.Data) == 0x42AC,
                "The OME-Zarr copy changed the stored TIFF pyramid's dimensions, pixels or micron spacing.");
        }
        await CheckTranslatedZarrOverlayAsync(review, nativeCopy);
        await CheckNativeZarrReviewExportAsync(nativeCopy, directory);
        string preservedTiff = Path.Combine(directory, "preserved-native-levels.ome.tif");
        await CheckSavedSeriesCopyAsync(nativeCopy, preservedTiff, preservePyramid: true);
        await CheckSavedSeriesCopyAsync(preservedTiff, Path.Combine(directory, "preserved-native-levels.ome.zarr"));
        var preservedReview = await OpenCameraReviewAsync(preservedTiff);
        var (preservedOverview, preservedBounds) = await RenderCameraReviewWithExtentAsync(preservedReview, 0, 0, 0, 150, level: 1);
        using (preservedOverview)
        {
            Require(preservedOverview.Size == new System.Drawing.Size(150, 128)
                && Math.Abs(preservedBounds.X + 2.125) < 1e-10 && Math.Abs(preservedBounds.Y - 3.125) < 1e-10
                && Math.Abs(preservedBounds.W - 225) < 1e-10 && Math.Abs(preservedBounds.H - 256) < 1e-10,
                "The saved OME-TIFF lost the preserved pyramid's dimensions, origin, or anisotropic spacing.");
            var describe = await CompositeCameraLabelsAsync(preservedReview, preservedOverview, preservedBounds, 0, 0, 0);
            Require(describe?.Invoke(new System.Drawing.Point(3, 2)) == "marker #11",
                "The saved OME-TIFF mask moved relative to the copied reduction.");
        }
        using (var file = OpenTiff(preservedTiff))
        {
            var metadata = ReadOme(file);
            var pixels = metadata.Descendants(Ome + "Pixels").Single();
            var map = metadata.Descendants(Ome + "MapAnnotation")
                .Single(annotation => (string?)annotation.Attribute("Namespace") == "urn:bioimager:pyramid-calibration:1");
            var sizes = map.Descendants(Ome + "M").ToDictionary(item => (string)item.Attribute("K")!, item => item.Value);
            Require((string?)pixels.Attribute("PhysicalSizeXUnit") == "µm" && (string?)pixels.Attribute("PhysicalSizeYUnit") == "µm"
                && Math.Abs(System.Xml.XmlConvert.ToDouble(sizes["pyramid:1:physicalSizeXMicrometers"]) - 0.3) < 1e-10
                && Math.Abs(System.Xml.XmlConvert.ToDouble(sizes["pyramid:1:physicalSizeYMicrometers"]) - 0.5) < 1e-10,
                "The OME-TIFF calibration did not retain the stored level's physical spacing in microns.");
        }
        foreach (bool tiff in new[] { false, true })
        using (var cancel = new CancellationTokenSource())
        {
            string interrupted = Path.Combine(directory, tiff ? "canceled-native-levels.ome.tif" : "canceled-native-levels.ome.zarr");
            string phase = tiff ? "Copying native pyramid tiles" : "Copying TIFF pyramid pixels";
            try
            {
                await ExportSavedCameraImageAsync(review, interrupted, new InlineProgress<(string Message, long Completed, long? Total)>(update =>
                {
                    if (update.Message.StartsWith(phase, StringComparison.Ordinal) && update.Completed > 0)
                        cancel.Cancel();
                }), cancel.Token, preservePyramid: tiff);
                throw new InvalidOperationException("The native TIFF pyramid copy completed after being canceled.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Require(!Path.Exists(interrupted) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "Canceling native pyramid copy left an output or staging directory.");
            }
        }
        string damaged = Path.Combine(directory, "damaged-reduced.ome.tif");
        File.Copy(rebuilt, damaged);
        CameraRoundTripFixtures.RewriteTiffMetadata(damaged, typeof(Microscope).Assembly, metadata =>
        {
            var table = metadata.Descendants(XName.Get("PyramidChecksums", "urn:bioimager:pyramid-checksums:1")).Single();
            var checksums = JsonNode.Parse(table.Value)!;
            checksums["levels"]![0]!["timepoints"]![1]![0] = new string('0', 64);
            table.Value = checksums.ToJsonString();
        });
        var damagedReview = await OpenCameraReviewAsync(damaged);
        foreach (bool tiff in new[] { false, true })
        {
            string rejected = Path.Combine(directory, tiff ? "rejected-native-levels.ome.tif" : "rejected-native-levels.ome.zarr");
            try
            {
                await ExportSavedCameraImageAsync(damagedReview, rejected, preservePyramid: tiff);
                throw new InvalidOperationException("The native TIFF pyramid copy accepted a reduced plane with a bad checksum.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("level 1, time point 2") && ex.Message.Contains("pixel checksum"))
            {
                Require(!Path.Exists(rejected) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                    "Rejecting a damaged reduction left an output or staging directory.");
            }
            await ExportSavedCameraImageAsync(damagedReview, rejected, pyramidal: false);
            Require(await VerifySavedSeriesAsync(rejected) == (2, 0, null) && await VerifySavedPyramidAsync(rejected) == (0, 0, null),
                "The flat export did not retain the healthy full-resolution planes.");
        }
        string partial = Path.Combine(directory, "one-axis.ome.btf");
        WriteBigEndianBigTiff(partial, calibrateY: false);
        string partialRebuilt = Path.Combine(directory, "one-axis-rebuilt.ome.tif");
        await RebuildSavedPyramidAsync(partial, partialRebuilt);
        CheckTiffPyramidCalibration(partialRebuilt, (0.2, null, null), new System.Drawing.Size(150, 128));
        byte[] after = await File.ReadAllBytesAsync(source);
        Require(before.SequenceEqual(after), "The big-endian source TIFF changed during review or export.");
        Console.WriteLine("PASS Camera Review previews, verifies, rebuilds and exports a mapped big-endian OME-BigTIFF.");
        Console.WriteLine("PASS OME-TIFF copies native pyramid pixels, micron spacing, and fractional origins.");
        await CheckLargeSeriesExportCancellationAsync(directory);
    }

    private static async Task CheckNativeZarrReviewExportAsync(string source, string directory)
    {
        var review = await OpenCameraReviewAsync(source);
        decimal bytes = 2m * sizeof(ushort) * (512 * 512 + 150 * 128);
        Require((await EstimateImageExportStorageAsync(review, preservePyramid: true)).Zarr == (bytes, bytes),
            "The Zarr estimate did not use the preserved reduction's raster size.");
        string output = Path.Combine(directory, "preserved-zarr-pyramid.ome.zarr");
        await CheckSavedSeriesCopyAsync(source, output, preservePyramid: true);
        await CheckExportAnnotationEstimateAsync(review, output, zarr: true, pyramidal: true, preserve: true);
        var savedReview = await OpenCameraReviewAsync(output);
        var (frame, bounds) = await RenderCameraReviewWithExtentAsync(savedReview, 0, 0, 0, 150, level: 1);
        using (frame)
        {
            var describe = await CompositeCameraLabelsAsync(savedReview, frame, bounds, 0, 0, 0);
            Require(describe?.Invoke(new System.Drawing.Point(3, 2)) == "marker #11"
                && describe.Invoke(new System.Drawing.Point(2, 2)) == null,
                "The native Zarr export moved the label relative to the copied reduction.");
        }
        await using (var reader = await OmeZarrReader.OpenAsync(output))
        {
            var image = reader.RootGroup.Metadata.RawAttributes!.Value.GetProperty("ome").GetProperty("multiscales")[0];
            var reduced = image.GetProperty("datasets")[1].GetProperty("coordinateTransformations");
            var scale = reduced[0].GetProperty("scale");
            var offset = reduced[1].GetProperty("translation");
            Require(image.GetProperty("axes")[4].GetProperty("unit").GetString() == "micrometer"
                && image.GetProperty("axes")[0].GetProperty("unit").GetString() == "second"
                && scale[0].GetDouble() == 0.125 && offset[0].GetDouble() == 1.5
                && Math.Abs(scale[4].GetDouble() - 0.3) < 1e-10 && Math.Abs(scale[3].GetDouble() - 0.5) < 1e-10
                && Math.Abs(offset[4].GetDouble() - 24.575) < 1e-10 && Math.Abs(offset[3].GetDouble() - 56.78125) < 1e-10,
                "The copied Zarr dataset changed the physical reduction's composed scale or offset.");
            var label = await reader.RootGroup.OpenGroupAsync("labels/marker");
            Require(label.Metadata.RawAttributes!.Value.GetProperty("ome").GetProperty("multiscales")[0]
                .GetProperty("datasets").GetArrayLength() == 1, "The preserved Zarr label acquired a resampled level.");
        }

        string retry = Path.Combine(directory, "retry-native-zarr.ome.zarr");
        using (var cancel = new CancellationTokenSource())
        {
            try
            {
                await ExportSavedCameraImageAsync(review, retry, new InlineProgress<(string Message, long Completed, long? Total)>(update =>
                {
                    if (update.Message.StartsWith("Copying Zarr pyramid pixels", StringComparison.Ordinal) && update.Completed > 0)
                        cancel.Cancel();
                }), cancel.Token, preservePyramid: true);
                throw new InvalidOperationException("The Zarr copy completed after cancellation during the reduced-level copy.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                CheckClean();
            }
        }

        string metadata = Path.Combine(source, "zarr.json");
        string original = await File.ReadAllTextAsync(metadata);
        try
        {
            var modified = JsonNode.Parse(original)!;
            modified["attributes"]!["bioimager"]!["pyramidChecksums"]!["levels"]![0]!["timepoints"]![1]![0] = new string('0', 64);
            await File.WriteAllTextAsync(metadata, modified.ToJsonString());
            try
            {
                await ExportSavedCameraImageAsync(await OpenCameraReviewAsync(source), retry, preservePyramid: true);
                throw new InvalidOperationException("The Zarr copy accepted an incorrect reduced plane checksum.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("level 1, time point 2") && ex.Message.Contains("pixel checksum"))
            {
                CheckClean();
            }
        }
        finally
        {
            await File.WriteAllTextAsync(metadata, original);
        }
        await ExportSavedCameraImageAsync(review, retry, preservePyramid: true);
        Require(await VerifySavedPyramidAsync(retry) == (2, 0, null), "The retried Zarr copy did not publish its verified levels.");
        Console.WriteLine("PASS OME-Zarr copies native pyramid pixels, micron grids, and independently sampled labels.");

        void CheckClean() => Require(!Path.Exists(retry) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
            "The unsuccessful Zarr copy left a published or staged dataset.");
    }

    private static async Task CheckAutomaticTiffResolutionAsync(string directory)
    {
        string source = Path.Combine(directory, "uneven-pyramid.ome.btf");
        WriteBigEndianBigTiff(source, unevenPreview: true);
        var review = await OpenCameraReviewAsync(source);
        using (var first = await RenderCameraReviewAsync(review, 0, 0, 0, 165))
            Require(first.Width == 165 && first.GetPixel(0, 0).R == 0xD6,
                "Automatic TIFF preview missed a stored reduction large enough for the viewport.");
        using (var second = await RenderCameraReviewAsync(review, 0, 0, 1, 130))
            Require(second.Width == 130 && second.GetPixel(0, 0).R == 0x42,
                "Automatic TIFF preview chose a reduction smaller than the viewport on the second time point.");
        using (var second = await RenderCameraReviewAsync(review, 0, 0, 1, 97))
            Require(second.Width == 97 && second.GetPixel(0, 0).R == 0x7E,
                "Automatic TIFF preview skipped a reduction that exactly fits the viewport.");
        var (exact, _) = await RenderCameraReviewWithExtentAsync(review, 0, 0, 1, 130, level: 1);
        using (exact)
            Require(exact.Width == 97 && exact.GetPixel(0, 0).R == 0x7E,
                "An explicit TIFF preview level did not honor the selected reduction.");

        string incompatible = Path.Combine(directory, "uneven-pyramid.ome.zarr");
        try
        {
            await ExportSavedCameraImageAsync(review, incompatible);
            throw new InvalidOperationException("The native TIFF export accepted different raster sizes for one Zarr array.");
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("level 1, time point 2") && ex.Message.Contains("dimensions"))
        {
            Require(!Directory.Exists(incompatible) && !Directory.EnumerateDirectories(directory, ".bioimager-*").Any(),
                "Rejecting incompatible TIFF pyramid planes left a staged or published dataset.");
        }

        string partial = Path.Combine(directory, "missing-time-point-reduction.ome.btf");
        WriteBigEndianBigTiff(partial, unevenPreview: true, omitLastReduction: true);
        var partialReview = await OpenCameraReviewAsync(partial);
        using var fallback = await RenderCameraReviewAsync(partialReview, 0, 0, 1, 90);
        Require(fallback.Width == 90 && fallback.GetPixel(0, 0).R == 0x42,
            "Automatic TIFF preview could not use the base image when this time point had no reduction.");
        Console.WriteLine("PASS Camera Review chooses automatic TIFF previews from each mapped time point's stored dimensions.");
    }

    private static void WriteBigEndianBigTiff(string path, bool calibrateY = true, bool unevenPreview = false,
        bool omitLastReduction = false)
    {
        const ushort first = 0xC531, last = 0x427B;
        const string algorithm = "sha256-bgr-v1";
        const int thumbnail = 0, physicalLast = 1, physicalFirst = 2, reducedLast = 3, reducedFirst = 4;
        var images = new (int Width, int Height, ushort Bits, ushort Sample)[]
        {
            (12, 9, 8, 77), (301, 257, 16, last), (301, 257, 16, first),
            unevenPreview ? (97, 81, (ushort)16, (ushort)0x7E10) : (150, 128, (ushort)16, (ushort)0x42AC),
            unevenPreview ? (181, 145, (ushort)16, (ushort)0xD662) : (150, 128, (ushort)16, (ushort)0xC581)
        };
        var pixels = new XElement(Ome + "Pixels", new XAttribute("ID", "Pixels:0"), new XAttribute("DimensionOrder", "XYCZT"),
            new XAttribute("Type", "uint16"), new XAttribute("SizeX", 301), new XAttribute("SizeY", 257),
            new XAttribute("SizeZ", 1), new XAttribute("SizeC", 1), new XAttribute("SizeT", 2),
            new XAttribute("PhysicalSizeX", 200), new XAttribute("PhysicalSizeXUnit", "nm"),
            calibrateY ? new XAttribute("PhysicalSizeY", 0.00025) : null,
            calibrateY ? new XAttribute("PhysicalSizeYUnit", "mm") : null,
            new XAttribute("TimeIncrement", 0.125), new XAttribute("TimeIncrementUnit", "s"),
            new XElement(Ome + "Channel", new XAttribute("ID", "Channel:0:0"), new XAttribute("Name", "Caméra"),
                new XAttribute("SamplesPerPixel", 1)),
            new XElement(Ome + "TiffData", new XAttribute("IFD", physicalFirst), new XAttribute("FirstT", 0)),
            new XElement(Ome + "TiffData", new XAttribute("IFD", physicalLast), new XAttribute("FirstT", 1)));
        var image = new XElement(Ome + "Image", new XAttribute("ID", "Image:0"), pixels);
        var metadata = new XElement(Ome + "OME", image, new XElement(Ome + "StructuredAnnotations",
            ChecksumAnnotation("PlaneChecksums", "urn:bioimager:plane-checksums:1",
                new { algorithm, timepoints = Checksums(physicalFirst, physicalLast) }),
            unevenPreview ? null : ChecksumAnnotation("PyramidChecksums", "urn:bioimager:pyramid-checksums:1",
                new { algorithm, levels = new[] { new { width = 150, height = 128, timepoints = Checksums(reducedFirst, reducedLast) } } }),
            unevenPreview ? null : CalibrationAnnotation("ExternalCalibration", TiffPyramidCalibrationNamespace),
            unevenPreview ? null : CalibrationAnnotation("SourceField", "urn:bioimager:source-field:1",
                new XElement(Ome + "M", new XAttribute("K", "dataset"), "source-scan.ome.tif"))));
        byte[] xml = Encoding.UTF8.GetBytes(metadata.ToString(SaveOptions.DisableFormatting) + "\0");

        // Write a small, independent big-endian fixture because LibTiff.NET cannot write this BigTIFF header correctly.
        const int tagCount = 11, headerSize = 16, directorySize = 16 + 20 * tagCount;
        ulong[] directories = Enumerable.Range(0, images.Length).Select(i => (ulong)(headerSize + i * directorySize)).ToArray();
        ulong xmlOffset = (ulong)(headerSize + images.Length * directorySize);
        ulong next = xmlOffset + (ulong)xml.Length;
        ulong[] dataOffsets = new ulong[images.Length];
        for (int i = 0; i < images.Length; i++)
        {
            dataOffsets[i] = (next + 7) & ~7UL;
            next = dataOffsets[i] + ByteCount(i);
        }

        using var writer = new BinaryWriter(File.Create(path));
        Short(0x4D4D);
        Short(43);
        Short(8);
        Short(0);
        Long8(directories[0]);
        for (int i = 0; i < images.Length; i++)
        {
            writer.BaseStream.Position = (long)directories[i];
            var (width, height, bits, _) = images[i];
            bool omitReduction = i == physicalLast && omitLastReduction;
            Long8(omitReduction ? tagCount - 1UL : tagCount);
            if (i >= reducedLast)
                Tag(TiffTag.SUBFILETYPE, TiffType.LONG, 1, (ulong)FileType.REDUCEDIMAGE);
            Tag(TiffTag.IMAGEWIDTH, TiffType.LONG, 1, (ulong)width);
            Tag(TiffTag.IMAGELENGTH, TiffType.LONG, 1, (ulong)height);
            Tag(TiffTag.BITSPERSAMPLE, TiffType.SHORT, 1, bits);
            Tag(TiffTag.COMPRESSION, TiffType.SHORT, 1, (ulong)Compression.NONE);
            Tag(TiffTag.PHOTOMETRIC, TiffType.SHORT, 1, (ulong)Photometric.MINISBLACK);
            if (i == thumbnail)
                Tag(TiffTag.IMAGEDESCRIPTION, TiffType.ASCII, (ulong)xml.Length, xmlOffset);
            Tag(TiffTag.STRIPOFFSETS, TiffType.LONG8, 1, dataOffsets[i]);
            Tag(TiffTag.SAMPLESPERPIXEL, TiffType.SHORT, 1, 1);
            Tag(TiffTag.ROWSPERSTRIP, TiffType.LONG, 1, (ulong)height);
            Tag(TiffTag.STRIPBYTECOUNTS, TiffType.LONG8, 1, ByteCount(i));
            Tag(TiffTag.PLANARCONFIG, TiffType.SHORT, 1, (ulong)PlanarConfig.CONTIG);
            if (i == physicalFirst || (i == physicalLast && !omitReduction))
                Tag(TiffTag.SUBIFD, TiffType.IFD8, 1, directories[i == physicalFirst ? reducedFirst : reducedLast]);
            Long8(i < physicalFirst ? directories[i + 1] : 0);
        }

        writer.Write(xml);
        for (int i = 0; i < images.Length; i++)
        {
            writer.BaseStream.Position = (long)dataOffsets[i];
            var plane = images[i];
            for (int pixel = 0; pixel < plane.Width * plane.Height; pixel++)
            {
                if (plane.Bits == 8)
                    writer.Write((byte)plane.Sample);
                else
                    Short(plane.Sample);
            }
        }

        ulong ByteCount(int index) => (ulong)(images[index].Width * images[index].Height * (images[index].Bits / 8));
        string[][] Checksums(int firstPage, int secondPage) => [[Digest(firstPage)], [Digest(secondPage)]];
        string Digest(int index)
        {
            byte[] data = new byte[(int)ByteCount(index)];
            for (int i = 0; i < data.Length; i += 2)
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i, 2), images[index].Sample);
            return Convert.ToHexString(SHA256.HashData(data));
        }

        XElement ChecksumAnnotation(string name, XNamespace ns, object data)
        {
            string id = "Annotation:" + name;
            image.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", id)));
            return new XElement(Ome + "XMLAnnotation", new XAttribute("ID", id), new XAttribute("Namespace", ns.NamespaceName),
                new XElement(Ome + "Value", new XElement(ns + name, JsonSerializer.Serialize(data))));
        }

        XElement CalibrationAnnotation(string name, string ns, XElement? provenance = null)
        {
            string id = "Annotation:" + name;
            image.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", id)));
            return new XElement(Ome + "MapAnnotation", new XAttribute("ID", id), new XAttribute("Namespace", ns),
                new XElement(Ome + "Value", provenance,
                    new XElement(Ome + "M", new XAttribute("K", "pyramid:1:width"), 150),
                    new XElement(Ome + "M", new XAttribute("K", "pyramid:1:height"), 128),
                    new XElement(Ome + "M", new XAttribute("K", "pyramid:1:physicalSizeXMicrometers"), 0.3),
                    new XElement(Ome + "M", new XAttribute("K", "pyramid:1:physicalSizeYMicrometers"), 0.5)));
        }

        void Short(ushort value) => writer.Write(BinaryPrimitives.ReverseEndianness(value));
        void Long8(ulong value) => writer.Write(BinaryPrimitives.ReverseEndianness(value));
        void Tag(TiffTag tag, TiffType type, ulong count, ulong value)
        {
            Short((ushort)tag);
            Short((ushort)type);
            Long8(count);
            Long8(type == TiffType.SHORT ? value << 48 : type == TiffType.LONG ? value << 32 : value);
        }
    }
}
