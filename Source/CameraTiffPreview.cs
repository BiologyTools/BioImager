using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using BitMiracle.LibTiff.Classic;
using NetVips;
using VipsImage = NetVips.Image;

namespace BioImager
{
    internal sealed class CameraTiffPreview : CameraSeriesPreview
    {
        private readonly Dictionary<int, PlaneDetails> planes = [];
        private readonly bool useVipsMetadata;
        private readonly int[]? planePages;
        private readonly long firstPlaneOffset;
        private readonly int subIfds;
        private readonly int imageWidth;
        private readonly int imageHeight;
        private readonly XElement? pyramidCalibration;

        internal override int SizeZ { get; }
        internal override int SizeT { get; }
        internal override IReadOnlyList<string> Channels { get; }
        internal override Size ImageSize => new(imageWidth, imageHeight);
        internal override int ReducedLevels => subIfds;
        internal CameraMosaicRoiData? EditableRois { get; }
        internal AForge.PointD? LabelOrigin { get; }
        protected override bool HasMeasuredTimes => planes.Values.Any(plane => plane.Elapsed > 0);
        protected override double? NominalIntervalSeconds { get; }

        internal CameraTiffPreview(string path) : base(path)
        {
            useVipsMetadata = IsBigEndianBigTiff(path);
            using var tiff = OpenMetadataTiff();
            var xml = ReadOmeMetadata(tiff);
            var ome = xml.Root?.Name.Namespace ?? XNamespace.None;
            var image = xml.Root?.Element(ome + "Image");
            var pixels = image?.Element(ome + "Pixels");
            if (xml.Root?.Name.LocalName != "OME" || image == null || pixels == null)
                throw new InvalidDataException("This TIFF has no OME image metadata.");

            Description = (string?)image.Element(ome + "Description");
            AcquisitionStartUtc = CameraPlane.ReadAcquisitionStart((string?)image.Element(ome + "AcquisitionDate"));
            imageWidth = (int?)pixels.Attribute("SizeX") ?? 0;
            imageHeight = (int?)pixels.Attribute("SizeY") ?? 0;
            PixelSizeMicrometers = (ReadPixelSize(pixels, "PhysicalSizeX"), ReadPixelSize(pixels, "PhysicalSizeY"));
            ZSpacingMicrometers = ReadPixelSize(pixels, "PhysicalSizeZ");
            SizeZ = (int?)pixels.Attribute("SizeZ") ?? 0;
            SizeT = (int?)pixels.Attribute("SizeT") ?? 0;
            Channels = pixels.Elements(ome + "Channel")
                .Select((channel, index) => (string?)channel.Attribute("Name") is { Length: > 0 } name
                    ? name : $"Channel {index + 1}")
                .ToArray();
            if (imageWidth <= 0 || imageHeight <= 0 || SizeZ <= 0 || SizeT <= 0 || Channels.Count == 0)
                throw new InvalidDataException("The OME-TIFF has invalid image dimensions.");
            var annotations = xml.Root!.Element(ome + "StructuredAnnotations");
            pyramidCalibration = CameraTiffPyramidCalibration.Find(image, annotations);
            var timing = FindImageAnnotation(image, annotations, CameraTiff.TimingAnnotationNamespace, "MapAnnotation");
            RequestedIntervalSeconds = ReadMeasurement(timing, CameraTiff.RequestedIntervalKey);
            var captureExposure = FindImageAnnotation(image, annotations, CameraTiff.ExposureAnnotationNamespace, "MapAnnotation");
            RequestedExposureMilliseconds = ReadMeasurement(captureExposure, CameraTiff.RequestedExposureKey);
            var recovery = FindImageAnnotation(image, annotations, CameraTimeLapseRecoveryMetadata.XmlNamespace, "MapAnnotation");
            RecoveryMetadata = CameraTimeLapseRecoveryMetadata.FromCounts(ReadCount(recovery, CameraTimeLapseRecoveryMetadata.PlannedKey),
                ReadCount(recovery, CameraTimeLapseRecoveryMetadata.RecoveredKey), SizeT);
            var stack = FindImageAnnotation(image, annotations, CameraStackRecoveryMetadata.XmlNamespace, "MapAnnotation");
            StackRecoveryMetadata = CameraStackRecoveryMetadata.FromCounts(ReadCount(stack, CameraStackRecoveryMetadata.PlannedKey),
                ReadCount(stack, CameraStackRecoveryMetadata.RecoveredKey), SizeZ, SizeT, ReadCount(stack, CameraStackRecoveryMetadata.TimepointKey));
            static int? ReadCount(XElement? annotation, string key) => int.TryParse(ReadMapValue(annotation, key), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int count) ? count : null;
            double? nominal = Seconds(pixels, "TimeIncrement");
            NominalIntervalSeconds = nominal is > 0 and < double.PositiveInfinity ? nominal : RequestedIntervalSeconds;
            Mosaic = ReadMosaic(FindImageAnnotation(image, annotations, CameraMosaicField.XmlNamespace), Channels.Count, ImageSize, out var plan);
            MosaicPlan = plan;
            if (Mosaic != null || image.Elements(ome + "ROIRef").Any() || annotations?.Elements().Any(annotation =>
                (string?)annotation.Attribute("Namespace") == CameraZarrLabelMasks.LayerNamespace) == true)
            {
                var rois = FindImageAnnotation(image, annotations, CameraMosaicRois.AnnotationNamespace);
                var payload = rois?.Element(ome + "Value")
                    ?.Element(CameraMosaicRois.AnnotationNamespace + CameraMosaicRois.AnnotationName);
                var native = CameraNativeMosaicRois.Read(xml.Root, image, payload);
                if (payload != null || native.Regions.Count > 0 || native.Annotations.Count > 0)
                    EditableRois = new(payload == null ? null : Convert.FromBase64String(payload.Value), native);
            }
            if (image.Element(ome + "StageLabel") is { } stage && ReadPosition(stage, "X") is double x && ReadPosition(stage, "Y") is double y)
                LabelOrigin = new AForge.PointD(x, y);
            XNamespace checksumNamespace = CameraPlaneChecksums.XmlNamespace;
            var checksumAnnotation = FindImageAnnotation(image, annotations, checksumNamespace);
            if (checksumAnnotation != null)
                PlaneChecksums = CameraPlaneChecksums.Read((string?)checksumAnnotation.Element(ome + "Value")?.Element(checksumNamespace + "PlaneChecksums"));
            XNamespace pyramidNamespace = CameraPyramidChecksums.XmlNamespace;
            var pyramidAnnotation = FindImageAnnotation(image, annotations, pyramidNamespace);
            if (pyramidAnnotation != null)
                PyramidChecksums = CameraPyramidChecksums.Read((string?)pyramidAnnotation.Element(ome + "Value")?.Element(pyramidNamespace + "PyramidChecksums"));

            int planeCount = checked(Channels.Count * SizeZ * SizeT);
            if (HasContiguousCameraMapping(pixels, planeCount))
            {
                // Native captures can still be inspected when a later directory is missing.
                firstPlaneOffset = tiff?.CurrentDirOffset() ?? 0;
            }
            else
            {
                var offsets = CameraTiffPyramidIndex.ReadBaseDirectoryOffsets(path, tiff?.IsBigEndian() ?? true);
                planePages = ReadPlanePages(pixels, xml.Root!, planeCount, offsets.Count);
                firstPlaneOffset = offsets[planePages[0]];
            }
            if (tiff != null)
            {
                SelectFirstPlane(tiff);
                ValidateBasePlaneSize(tiff.GetField(TiffTag.IMAGEWIDTH)?[0].ToInt() ?? 0,
                    tiff.GetField(TiffTag.IMAGELENGTH)?[0].ToInt() ?? 0);
                subIfds = tiff.GetField(TiffTag.SUBIFD)?[0].ToInt() ?? 0;
            }
            else
            {
                using var input = OpenSource(path);
                using var first = OpenVipsPlane(input, GetPage(0, 0, 0), -1, Enums.Access.Sequential);
                ValidateBasePlaneSize(first.Width, first.Height);
                subIfds = first.Contains("n-subifds") && first.Get("n-subifds") is int count ? count : 0;
            }
            foreach (var plane in pixels.Elements(ome + "Plane"))
            {
                int z = (int?)plane.Attribute("TheZ") ?? -1;
                int c = (int?)plane.Attribute("TheC") ?? -1;
                int t = (int?)plane.Attribute("TheT") ?? -1;
                if ((uint)z >= SizeZ || (uint)c >= Channels.Count || (uint)t >= SizeT)
                    continue;
                planes[GetPage(z, c, t)] = new PlaneDetails(
                    Seconds(plane, "DeltaT"), Seconds(plane, "ExposureTime"),
                    ReadPosition(plane, "PositionZ"), ReadPosition(plane, "PositionX"), ReadPosition(plane, "PositionY"));
            }
        }

        internal (XDocument Metadata, CameraPixelLayout Layout) ReadRebuildSource()
        {
            using var tiff = OpenMetadataTiff();
            return (ReadOmeMetadata(tiff), ReadPixelLayout(tiff));
        }

        internal CameraPixelLayout ReadPixelLayout()
        {
            using var tiff = OpenMetadataTiff();
            return ReadPixelLayout(tiff);
        }

        private CameraPixelLayout ReadPixelLayout(Tiff? tiff)
        {
            if (tiff == null)
            {
                using var input = OpenSource(SourcePath);
                using var first = OpenVipsPlane(input, GetPage(0, 0, 0), -1, Enums.Access.Sequential);
                ValidateBasePlaneSize(first.Width, first.Height);
                return ReadVipsPixelLayout(first);
            }

            SelectFirstPlane(tiff);
            int bits = tiff.GetField(TiffTag.BITSPERSAMPLE)?[0].ToInt() ?? 0;
            int samples = tiff.GetField(TiffTag.SAMPLESPERPIXEL)?[0].ToInt() ?? 0;
            if (bits is not (8 or 16) || samples is not (1 or 3))
                throw new NotSupportedException("Rebuilding requires 8-bit or 16-bit grayscale or RGB samples.");
            return new CameraPixelLayout(bits / 8, samples);
        }

        internal static bool IsBigEndianBigTiff(string path)
        {
            using var input = OpenSource(path);
            Span<byte> header = stackalloc byte[4];
            return input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
                BinaryPrimitives.ReadUInt32BigEndian(header) == 0x4D4D002B;
        }

        private Tiff? OpenMetadataTiff()
        {
            // LibTiff.NET cannot open big-endian BigTIFF directories. libvips already reads their pixels.
            return useVipsMetadata ? null : Tiff.Open(SourcePath, "r") ?? throw new IOException("Could not open the OME-TIFF.");
        }

        private XDocument ReadOmeMetadata(Tiff? tiff)
        {
            string? description = ReadTiffDescription(SourcePath, tiff);
            return string.IsNullOrEmpty(description)
                ? throw new InvalidDataException("This TIFF has no OME metadata.") : XDocument.Parse(description);
        }

        internal static string? ReadTiffDescription(string path, Tiff? tiff)
        {
            string? description;
            if (tiff != null)
            {
                var field = tiff.GetField(TiffTag.IMAGEDESCRIPTION);
                description = field == null ? null : Encoding.UTF8.GetString(field[0].ToByteArray());
            }
            else
            {
                // OME-XML is stored in the first physical directory, which can be outside the reviewed image.
                using var input = OpenSource(path);
                using var firstDirectory = OpenVipsPlane(input, 0, -1, Enums.Access.Sequential);
                description = firstDirectory.Contains("image-description")
                    ? firstDirectory.Get("image-description") as string : null;
            }

            return description?.TrimEnd('\0');
        }

        private void ValidateBasePlaneSize(int width, int height)
        {
            if (width != imageWidth || height != imageHeight)
                throw new InvalidDataException("The mapped OME-TIFF plane does not match the image dimensions.");
        }

        private void SelectFirstPlane(Tiff tiff)
        {
            if (tiff.CurrentDirOffset() != firstPlaneOffset && !tiff.SetSubDirectory(firstPlaneOffset))
                throw new InvalidDataException("Could not open the first mapped OME-TIFF plane.");
        }

        private static bool HasContiguousCameraMapping(XElement pixels, int planeCount)
        {
            XName tiffData = pixels.Name.Namespace + "TiffData";
            var mapping = pixels.Element(tiffData);
            return (string?)pixels.Attribute("DimensionOrder") == "XYCZT" && mapping is { HasElements: false } &&
                !mapping.ElementsAfterSelf(tiffData).Any() && (ReadMappingIndex(mapping, "IFD") ?? 0) == 0 &&
                (ReadMappingIndex(mapping, "FirstC") ?? 0) == 0 && (ReadMappingIndex(mapping, "FirstZ") ?? 0) == 0 &&
                (ReadMappingIndex(mapping, "FirstT") ?? 0) == 0 && ReadMappingIndex(mapping, "PlaneCount") == planeCount;
        }

        private int[] ReadPlanePages(XElement pixels, XElement root, int planeCount, int directoryCount)
        {
            string? order = (string?)pixels.Attribute("DimensionOrder");
            if (order is not ("XYCZT" or "XYCTZ" or "XYZCT" or "XYZTC" or "XYTCZ" or "XYTZC"))
                throw new InvalidDataException("The OME-TIFF has an invalid dimension order.");

            if (planeCount > directoryCount)
                throw new InvalidDataException("The TIFF does not contain every plane required by the OME image dimensions.");

            int[] dimensions = [Channels.Count, SizeZ, SizeT];
            int[] axisOrder = ["CZT".IndexOf(order[2]), "CZT".IndexOf(order[3]), "CZT".IndexOf(order[4])];
            int[] pages = new int[planeCount];
            Array.Fill(pages, -1);
            var usedPages = new HashSet<int>();
            Span<int> coordinates = stackalloc int[3];
            XNamespace ome = pixels.Name.Namespace;
            foreach (var mapping in pixels.Elements(ome + "TiffData"))
            {
                CheckLocalMapping(mapping, root);
                int firstPage = ReadMappingIndex(mapping, "IFD") ?? 0;
                coordinates[0] = ReadMappingIndex(mapping, "FirstC") ?? 0;
                coordinates[1] = ReadMappingIndex(mapping, "FirstZ") ?? 0;
                coordinates[2] = ReadMappingIndex(mapping, "FirstT") ?? 0;
                for (int axis = 0; axis < dimensions.Length; axis++)
                    if (coordinates[axis] >= dimensions[axis])
                        throw new InvalidDataException("An OME-TIFF mapping starts outside the image dimensions.");

                int firstPlane = 0;
                for (int axis = axisOrder.Length - 1; axis >= 0; axis--)
                    firstPlane = firstPlane * dimensions[axisOrder[axis]] + coordinates[axisOrder[axis]];
                // With neither attribute present, any extra directories after the image planes are ignored.
                int count = ReadMappingIndex(mapping, "PlaneCount") ?? (mapping.Attribute("IFD") != null
                    ? 1 : Math.Min(directoryCount, pages.Length - firstPlane));
                if (firstPage >= directoryCount || count > directoryCount - firstPage || count > pages.Length - firstPlane)
                    throw new InvalidDataException("An OME-TIFF mapping extends outside the image or TIFF directory chain.");

                for (int offset = 0; offset < count; offset++)
                {
                    int remaining = firstPlane + offset;
                    foreach (int axis in axisOrder)
                    {
                        coordinates[axis] = remaining % dimensions[axis];
                        remaining /= dimensions[axis];
                    }
                    int plane = (coordinates[2] * SizeZ + coordinates[1]) * Channels.Count + coordinates[0];
                    int page = firstPage + offset;
                    if (pages[plane] != -1 || !usedPages.Add(page))
                        throw new InvalidDataException("The OME-TIFF assigns a logical plane or TIFF directory more than once.");
                    pages[plane] = page;
                }
            }

            if (usedPages.Count != pages.Length)
                throw new InvalidDataException("The OME-TIFF does not map every image plane.");
            return pages;
        }

        private void CheckLocalMapping(XElement mapping, XElement root)
        {
            var reference = mapping.Elements().FirstOrDefault();
            if (reference == null)
                return;
            if (reference.Name != mapping.Name.Namespace + "UUID" || reference.ElementsAfterSelf().Any())
                throw new InvalidDataException("The OME-TIFF contains an invalid file reference.");

            string? fileUuid = ((string?)root.Attribute("UUID"))?.Trim();
            if (!string.IsNullOrEmpty(fileUuid))
            {
                // The UUID still identifies this file after it has been renamed.
                if (string.Equals(fileUuid, reference.Value.Trim(), StringComparison.OrdinalIgnoreCase))
                    return;
            }
            else if ((string?)reference.Attribute("FileName") is { Length: > 0 } fileName)
            {
                string path = Path.GetFullPath(SourcePath);
                string referencedPath = Path.GetFullPath(fileName, Path.GetDirectoryName(path)!);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.Equals(path, referencedPath, comparison))
                    return;
            }

            throw new NotSupportedException("Camera Review requires the OME-TIFF planes to be in the opened file.");
        }

        private static int? ReadMappingIndex(XElement mapping, string name)
        {
            var attribute = mapping.Attribute(name);
            if (attribute == null)
                return null;
            if (!int.TryParse(attribute.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < 0)
                throw new InvalidDataException($"The OME-TIFF mapping has an invalid {name} value.");
            return value;
        }

        protected override PlaneDetails GetPlaneDetails(int z, int c, int t) =>
            planes.GetValueOrDefault(GetPage(z, c, t));

        internal override ValueTask<(Bitmap Image, AForge.RectangleD SourceBounds)> RenderAsync(int z, int c, int t, int maxEdge,
            CancellationToken cancellationToken, int? level = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEdge);
            int page = GetPage(z, c, t);
            cancellationToken.ThrowIfCancellationRequested();
            if (level is int exact && (uint)exact > subIfds)
                throw new ArgumentOutOfRangeException(nameof(level));
            using var input = OpenSource(SourcePath);
            var (loaded, sourceLevel) = OpenPreviewPlane(input, page, maxEdge, level, cancellationToken);
            using var plane = loaded;
            if (sourceLevel == 0)
                ValidateBasePlaneSize(plane.Width, plane.Height);
            double scale = Math.Min(1, (double)maxEdge / Math.Max(plane.Width, plane.Height));
            // Independent scales retain a one-pixel row or column when the aspect ratio is extreme.
            using var resized = scale < 1
                ? plane.Resize(Math.Max(1d / plane.Width, scale), vscale: Math.Max(1d / plane.Height, scale))
                : null;
            // TIFF pyramid reducers may drop odd edge pixels. Use the sampling of the loaded level for overlays.
            var resolution = PyramidResolution(sourceLevel, new Size(plane.Width, plane.Height));
            var bounds = new AForge.RectangleD(resolution.SourceOrigin.X, resolution.SourceOrigin.Y,
                plane.Width * resolution.DownsampleX, plane.Height * resolution.DownsampleY);
            var preview = resized ?? plane;
            var (samples, layout) = ReadPixels(preview, cancellationToken);
            return ValueTask.FromResult((CreateBitmap(samples, new Size(preview.Width, preview.Height), layout, cancellationToken), bounds));
        }

        private (VipsImage Image, int Level) OpenPreviewPlane(Stream input, int page, int maxEdge, int? level,
            CancellationToken cancellationToken)
        {
            if (level is int exact)
                return (OpenVipsPlane(input, page, exact - 1, Enums.Access.Sequential), exact);

            if (maxEdge < Math.Max(imageWidth, imageHeight))
            {
                // TIFF lists SubIFDs from largest to smallest. libvips reads only the header until pixels are requested.
                for (int candidate = subIfds; candidate > 0; candidate--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    input.Position = 0;
                    VipsImage reduced;
                    try
                    {
                        reduced = OpenVipsPlane(input, page, candidate - 1, Enums.Access.Sequential);
                    }
                    catch (VipsException ex)
                    {
                        System.Diagnostics.Trace.WriteLine($"Could not inspect TIFF preview page {page}, level {candidate}. {ex.Message}");
                        continue;
                    }

                    if (Math.Max(reduced.Width, reduced.Height) >= maxEdge && reduced.Width <= imageWidth && reduced.Height <= imageHeight)
                        return (reduced, candidate);
                    reduced.Dispose();
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            input.Position = 0;
            return (OpenVipsPlane(input, page, -1, Enums.Access.Sequential), 0);
        }

        internal override async IAsyncEnumerable<(byte[] Samples, CameraPixelLayout Layout, int Rows)> ReadRegionRowsAsync(
            int z, int c, int t, Rectangle region, int rowsPerBlock, [EnumeratorCancellation] CancellationToken cancellationToken,
            int level = 0)
        {
            if ((uint)level > subIfds)
                throw new ArgumentOutOfRangeException(nameof(level));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowsPerBlock);
            await foreach (var (samples, layout, rows, _) in ReadLevelRowsAsync(SourcePath, GetPage(z, c, t), level - 1,
                region, rowsPerBlock, cancellationToken, level == 0 ? ImageSize : null).ConfigureAwait(false))
                yield return (samples, layout, rows);
        }

        internal override IAsyncEnumerable<CameraPyramidChecksums.RowBlock> ReadPyramidRowsAsync(int level, int z, int c, int t,
            CancellationToken cancellationToken) => ReadLevelRowsAsync(SourcePath, GetPage(z, c, t), level - 1, null, null,
                cancellationToken, level == 0 ? ImageSize : null);

        protected override ValueTask<CameraPyramidResolution> ReadPyramidResolutionAsync(int level, int z, int c, int t) =>
            new(Task.Run(() =>
            {
                using var input = OpenSource(SourcePath);
                using var plane = OpenVipsPlane(input, GetPage(z, c, t), level - 1, Enums.Access.Sequential);
                return PyramidResolution(level, new Size(plane.Width, plane.Height));
            }));

        private CameraPyramidResolution PyramidResolution(int level, Size size)
        {
            var stored = CameraTiffPyramidCalibration.ReadLevel(pyramidCalibration, level, size);
            double nominal = Math.ScaleB(1, level);
            var fallback = new CameraPyramidResolution(size,
                GetDownsample(stored.X, PixelSizeMicrometers.X, imageWidth, size.Width),
                GetDownsample(stored.Y, PixelSizeMicrometers.Y, imageHeight, size.Height)) { StoredPixelSizeMicrometers = stored };
            return CameraTiffPyramidCalibration.ReadGeometry(pyramidCalibration, level, fallback);

            double GetDownsample(double? spacing, double baseSpacing, int full, int reduced) =>
                spacing / baseSpacing is double scale && scale is > 0 and < double.PositiveInfinity
                    ? scale : Downsample(full, reduced, nominal);
        }

        internal static double Downsample(int full, int reduced, double nominal) =>
            reduced == Math.Floor(full / nominal) || reduced == Math.Ceiling(full / nominal)
                ? nominal : (double)full / reduced;

        internal static Task<CameraPyramidChecksums?> CapturePyramidAsync(string path, int sizeZ, int sizeT, int channels,
            CancellationToken cancellationToken, int? expectedLevels = null, Action<long>? pixelsRead = null)
        {
            int levels;
            using (var tiff = Tiff.Open(path, "r") ?? throw new IOException("Could not open the staged TIFF pyramid."))
                levels = tiff.GetField(TiffTag.SUBIFD)?[0].ToInt() ?? 0;
            if (expectedLevels.HasValue && expectedLevels.Value != levels)
                throw new InvalidDataException("The staged TIFF pyramid contains an unexpected number of levels.");
            return CameraPyramidChecksums.CaptureAsync(levels, sizeZ, sizeT, channels, (level, z, c, t, token) =>
                ReadLevelRowsAsync(path, (t * sizeZ + z) * channels + c, level - 1, null, null, token), cancellationToken, pixelsRead);
        }

        private static async IAsyncEnumerable<CameraPyramidChecksums.RowBlock> ReadLevelRowsAsync(string path, int page, int subIfd,
            Rectangle? region, int? rowsPerBlock, [EnumeratorCancellation] CancellationToken cancellationToken, Size? expectedSize = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = OpenSource(path);
            await using var disposal = input.ConfigureAwait(false);
            using var plane = OpenVipsPlane(input, page, subIfd, region.HasValue ? Enums.Access.Random : Enums.Access.Sequential);
            var size = new Size(plane.Width, plane.Height);
            if (expectedSize.HasValue && size != expectedSize.Value)
                throw new InvalidDataException("The mapped OME-TIFF plane does not match the image dimensions.");
            var bounds = region ?? new Rectangle(Point.Empty, size);
            ValidateRegion(bounds, size);
            int blockHeight = rowsPerBlock ?? CameraPyramidChecksums.RowsPerBlock(size.Width);
            for (int y = bounds.Y; y < bounds.Bottom;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rows = Math.Min(blockHeight, bounds.Bottom - y);
                var (samples, layout) = FetchRows(plane, bounds.X, y, bounds.Width, rows, cancellationToken);
                yield return new CameraPyramidChecksums.RowBlock(samples, layout, rows, size);
                y += rows;
            }
        }

        private static (byte[] Samples, CameraPixelLayout Layout) FetchRows(VipsImage image, int x, int y, int width, int height,
            CancellationToken cancellationToken)
        {
            var layout = ReadVipsPixelLayout(image);
            using var cancellation = cancellationToken.Register(() => image.SetKill(true));
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var region = NetVips.Region.New(image);
                byte[] samples = region.Fetch(x, y, width, height);
                cancellationToken.ThrowIfCancellationRequested();
                if (samples.LongLength != (long)width * height * layout.OutputBytesPerPixel)
                    throw new InvalidDataException("The TIFF region contains an unexpected number of bytes.");
                return (samples, layout);
            }
            catch (VipsException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        private static FileStream OpenSource(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        private static VipsImage OpenVipsPlane(Stream input, int page, int subIfd, Enums.Access access) =>
            VipsImage.NewFromStream(input, access: access, failOn: Enums.FailOn.Error,
                kwargs: new VOption { { "page", page }, { "n", 1 }, { "subifd", subIfd } });

        private static CameraPixelLayout ReadVipsPixelLayout(VipsImage image)
        {
            if (image.Format is not (Enums.BandFormat.Uchar or Enums.BandFormat.Ushort) || image.Bands is not (1 or 3))
                throw new NotSupportedException("The camera review window requires 8-bit or 16-bit grayscale or RGB samples.");
            return new CameraPixelLayout(image.Format == Enums.BandFormat.Uchar ? 1 : 2, image.Bands);
        }

        private static (byte[] Samples, CameraPixelLayout Layout) ReadPixels(VipsImage image, CancellationToken cancellationToken)
        {
            var layout = ReadVipsPixelLayout(image);
            using var cancellation = cancellationToken.Register(() => image.SetKill(true));
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                nint buffer = image.WriteToMemory(out ulong length);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int expected = checked(image.Width * image.Height * layout.OutputBytesPerPixel);
                    if (length != (ulong)expected)
                        throw new InvalidDataException("The TIFF region contains an unexpected number of bytes.");
                    var pixels = new byte[expected];
                    Marshal.Copy(buffer, pixels, 0, expected);
                    return (pixels, layout);
                }
                finally
                {
                    NetVips.NetVips.Free(buffer);
                }
            }
            catch (VipsException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        internal static XElement? FindImageAnnotation(XElement image, XElement? annotations, XNamespace annotationNamespace,
            string elementName = "XMLAnnotation")
        {
            XNamespace ome = image.Name.Namespace;
            var linked = image.Elements(ome + "AnnotationRef").Select(reference => (string?)reference.Attribute("ID")).ToHashSet();
            return annotations?.Elements(ome + elementName).FirstOrDefault(annotation =>
                (string?)annotation.Attribute("Namespace") == annotationNamespace.NamespaceName
                && (string?)annotation.Attribute("ID") is { } id && linked.Contains(id));
        }

        internal static string? ReadMapValue(XElement? annotation, string key)
        {
            if (annotation == null)
                return null;
            XNamespace ome = annotation.Name.Namespace;
            return (string?)annotation.Element(ome + "Value")?.Elements(ome + "M")
                .FirstOrDefault(entry => (string?)entry.Attribute("K") == key);
        }

        internal static double? ReadMeasurement(XElement? annotation, string key) => double.TryParse(ReadMapValue(annotation, key),
            NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value is > 0 and < double.PositiveInfinity ? value : null;

        private static CameraMosaicLayout? ReadMosaic(XElement? annotation, int channels, Size size,
            out CameraMosaicPlan? plan)
        {
            plan = null;
            XNamespace mosaic = CameraMosaicField.XmlNamespace;
            var fields = annotation?.Element(annotation.Name.Namespace + "Value")?.Element(mosaic + "MosaicFields");
            if (fields == null)
                return null;
            try
            {
                plan = CameraMosaicPlan.Read((string?)fields.Element(mosaic + "Plan"));
                return CameraMosaicLayout.Create(fields.Elements(mosaic + "Field").Select(ReadField), size,
                    ReadCount("capturedCount"), ReadCount("plannedCount"));
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not read the TIFF mosaic field metadata: {ex.Message}");
                return null;
            }

            int? ReadCount(string name) => int.TryParse((string?)fields.Attribute(name),
                NumberStyles.None, CultureInfo.InvariantCulture, out int count) ? count : null;

            CameraMosaicField ReadField(XElement field)
            {
                var exposure = new double?[channels];
                foreach (var sample in field.Elements(mosaic + "Exposure"))
                {
                    int channel = (int?)sample.Attribute("channel") ?? -1;
                    if ((uint)channel < exposure.Length)
                        exposure[channel] = ReadNumber(sample, "seconds");
                }
                return new CameraMosaicField((int?)field.Attribute("row") ?? -1, (int?)field.Attribute("column") ?? -1,
                    (int?)field.Attribute("pixelX") ?? -1, (int?)field.Attribute("pixelY") ?? -1,
                    (int?)field.Attribute("pixelWidth") ?? 0, (int?)field.Attribute("pixelHeight") ?? 0,
                    ReadNumber(field, "stageXMicrometers"), ReadNumber(field, "stageYMicrometers"),
                    ReadNumber(field, "stageZMicrometers"), exposure, (string?)field.Attribute("pixelSha256"),
                    CameraPlane.ReadAcquisitionStart((string?)field.Attribute("acquisitionStartUtc")),
                    ReadNumber(field, CameraTiff.RequestedExposureKey));
            }
        }

        private int GetPage(int z, int c, int t)
        {
            if ((uint)z >= SizeZ || (uint)c >= Channels.Count || (uint)t >= SizeT)
                throw new ArgumentOutOfRangeException(nameof(z), $"Plane Z{z}, C{c}, T{t} is outside the series.");
            int plane = (t * SizeZ + z) * Channels.Count + c;
            return planePages == null ? plane : planePages[plane];
        }

        private static double? Seconds(XElement plane, string field)
        {
            double? value = ReadNumber(plane, field);
            return (string?)plane.Attribute(field + "Unit") switch
            {
                null or "s" => value,
                "ms" => value / 1000,
                "µs" => value / 1_000_000,
                "min" => value * 60,
                "h" => value * 3600,
                _ => null
            };
        }

        private static double? ReadNumber(XElement plane, string field) =>
            double.TryParse((string?)plane.Attribute(field), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                && double.IsFinite(value) ? value : null;

        private static double? ReadPosition(XElement plane, string field)
        {
            double? micrometers = ReadNumber(plane, field) * MicrometersPerUnit((string?)plane.Attribute(field + "Unit"));
            return micrometers is double value && double.IsFinite(value) ? value : null;
        }

        internal static double ReadPixelSize(XElement pixels, string field) =>
            ToMicrometers(ReadNumber(pixels, field), (string?)pixels.Attribute(field + "Unit") ?? "µm");
    }
}
