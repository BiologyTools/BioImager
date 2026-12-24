using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using AForge;
using BioLib;
using BitMiracle.LibTiff.Classic;
using ZarrNET.Core;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;
using TiffOrientation = BitMiracle.LibTiff.Classic.Orientation;

namespace BioImager
{
    public enum CameraTiffMosaicPhase
    {
        WritingMosaic,
        RemovingTemporaryTiles,
        WritingPyramid,
        Saving,
        WritingLabels,
        CopyingPyramid
    }

    /// <summary>The percentage is relative to the current phase and is absent for cleanup and publication.</summary>
    public readonly record struct CameraTiffMosaicProgress(CameraTiffMosaicPhase Phase, int? Percent)
    {
        internal string StatusText => Phase switch
        {
            CameraTiffMosaicPhase.WritingMosaic => $"Assembling OME-TIFF · {Percent}%",
            CameraTiffMosaicPhase.RemovingTemporaryTiles => "Removing temporary tiles",
            CameraTiffMosaicPhase.WritingPyramid => $"Building OME-TIFF pyramid · {Percent}%",
            CameraTiffMosaicPhase.CopyingPyramid => $"Copying native OME-TIFF pyramid · {Percent}%",
            CameraTiffMosaicPhase.WritingLabels => "Converting Zarr labels to OME-TIFF masks",
            _ => "Saving OME-TIFF"
        };
    }

    internal static partial class CameraTiff
    {
        internal const int PyramidTileSize = 256;
        private const int TileStripeWidth = 16 * PyramidTileSize;
        internal const string TimingAnnotationNamespace = "urn:bioimager:capture-timing:1";
        internal const string RequestedIntervalKey = "requestedIntervalSeconds";
        internal const string ExposureAnnotationNamespace = "urn:bioimager:capture-exposure:1";
        internal const string RequestedExposureKey = "requestedExposureMilliseconds";
        private const string PendingDescription = "Acquisition metadata pending";
        private static readonly XNamespace Ome = "http://www.openmicroscopy.org/Schemas/OME/2016-06";
        private static readonly XNamespace MosaicFields = CameraMosaicField.XmlNamespace;
        private const string OmeXmlDeclaration = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>";

        internal static IEnumerable<(int Width, int Height)> GetReducedSizes(int width, int height, bool fullDepth = false)
        {
            while (fullDepth ? Math.Max(width, height) > 1
                : Math.Max(width, height) > PyramidTileSize && Math.Min(width, height) > 1)
            {
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
                yield return (width, height);
            }
        }

        internal static void Save(BioImage image, string path, bool pyramidal, int? levelCount = null)
        {
            if (levelCount is < 2)
                throw new ArgumentOutOfRangeException(nameof(levelCount), "A pyramid needs at least two levels.");
            if (image.Buffers.Count == 0 || (long)image.SizeZ * image.SizeC * image.SizeT != image.Buffers.Count)
                throw new InvalidOperationException("The capture does not contain a complete set of image planes.");
            var first = image.Buffers[0];
            var layout = CameraPixelLayout.For(first.PixelFormat);
            var (sampleBytes, sourceSamples) = layout;
            int expectedBytes = checked(first.Width * first.Height * sourceSamples * sampleBytes);

            var pixels = CreatePixels((first.Width, first.Height, image.SizeZ, image.SizeC, image.SizeT), layout,
                (image.PhysicalSizeX, image.PhysicalSizeY, image.PhysicalSizeZ), image.Buffers.Count,
                c => c < image.Channels.Count ? image.Channels[c].Name : null);

            var planes = new List<AForge.Bitmap>(image.Buffers.Count);
            var checksums = new List<string?[]>(image.SizeT);
            for (int t = 0; t < image.SizeT; t++)
            {
                var timepointChecksums = new string?[checked(image.SizeZ * image.SizeC)];
                checksums.Add(timepointChecksums);
                for (int z = 0; z < image.SizeZ; z++)
                {
                    for (int c = 0; c < image.SizeC; c++)
                    {
                        var plane = image.Buffers[image.GetFrameIndex(z, c, t)];
                        if (plane.Width != first.Width || plane.Height != first.Height || plane.PixelFormat != first.PixelFormat)
                            throw new InvalidOperationException("The camera changed its frame layout during acquisition.");
                        if (plane.Bytes.Length != expectedBytes)
                            throw new InvalidDataException("A camera plane does not contain the expected number of bytes.");
                        planes.Add(plane);
                        timepointChecksums[z * image.SizeC + c] = CameraPixelChecksum.ComputePlane(plane, layout, CancellationToken.None);

                        AddPlaneMetadata(pixels, plane.Plane, image.Volume.Location, z, c, t, image.SizeT > 1);
                    }
                }
            }

            var origin = first.Plane?.Location ?? image.Volume.Location;
            var acquisitionStartUtc = (first.Plane as CameraPlane)?.AcquisitionStartUtc;
            var planeChecksums = new CameraPlaneChecksums(CameraPixelChecksum.Algorithm, checksums);

            // Stage the file beside its destination so an interrupted export leaves no partial capture.
            string stagingPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,
                ".bioimager-" + Guid.NewGuid().ToString("N") + ".tif");
            var reducedSizes = pyramidal
                ? GetReducedSizes(first.Width, first.Height, fullDepth: levelCount.HasValue)
                    .Take(levelCount is int count ? count - 1 : int.MaxValue).ToArray()
                : [];
            if (levelCount is int requested && reducedSizes.Length != requested - 1)
                throw new InvalidOperationException("The camera image is too small for the requested pyramid levels.");
            bool hasPyramid = reducedSizes.Length > 0;
            var size = new CameraFrameSize(first.Width, first.Height, layout.OutputBytesPerPixel);
            bool bigTiff = CameraStorageEstimate.ForSeries(size, planes.Count, omeZarr: false, pyramidal, levelCount)
                >= 2L * 1024 * 1024 * 1024;
            try
            {
                string description = hasPyramid ? PendingDescription : CreateDescription(path, pixels, origin,
                    checksums: planeChecksums, acquisitionStartUtc: acquisitionStartUtc);
                WriteStack(stagingPath, description, planes, layout, reducedSizes, bigTiff);
                if (hasPyramid)
                {
                    CameraTiffPyramidIndex.Attach(stagingPath, planes.Count, reducedSizes.Length, CancellationToken.None);
                    var pyramid = CameraTiffPreview.CapturePyramidAsync(stagingPath, image.SizeZ, image.SizeT, image.SizeC,
                        CancellationToken.None, reducedSizes.Length).GetAwaiter().GetResult();
                    CameraTiffPyramidIndex.WriteDescription(stagingPath, CreateDescription(path, pixels, origin,
                        checksums: planeChecksums, pyramid: pyramid, acquisitionStartUtc: acquisitionStartUtc));
                }
                File.Move(stagingPath, path);
            }
            finally
            {
                File.Delete(stagingPath);
            }
        }

        internal static Task<(long UncompressedBytes, int CapturedFrames)> SaveSeriesAsync(string path, CameraSeries series, bool pyramidal,
            Func<int, ValueTask<BioImage?>> capture, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<(string Message, long Completed, long? Total)>? finalizationProgress = null,
            bool writeFramesOnCaller = false, Action<CameraSeriesCheckpoint.PendingCapture>? pendingStackReady = null) =>
            SaveSeriesCoreAsync(path, series, pyramidal, capture, progress, cancellationToken, finalizationProgress, writeFramesOnCaller,
                recordCheckpoints: series.IsTimeLapse || series.IsZStack, pendingStackReady);

        private static async Task<(long UncompressedBytes, int CapturedFrames)> SaveSeriesCoreAsync(string path, CameraSeries series,
            bool pyramidal, Func<int, ValueTask<BioImage?>> capture, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<(string Message, long Completed, long? Total)>? finalizationProgress, bool writeFramesOnCaller,
            bool recordCheckpoints, Action<CameraSeriesCheckpoint.PendingCapture>? pendingStackReady)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(series.SizeZ);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(series.SizeT);
            int captureCount = series.CaptureCount;
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException($"The output already exists: {path}");
            string scratch = CreateScratchDirectory(path);
            string stagedTiff = Path.Combine(scratch, "base.tif");
            CameraSeriesCheckpoint? checkpoint = null;
            try
            {
                Tiff? writer = null;
                FileStream? stagedStream = null;
                XElement? pixels = null;
                CameraPixelLayout layout = default;
                PixelFormat format = default;
                Point3D origin = default;
                DateTimeOffset? acquisitionStartUtc = null;
                int width = 0, height = 0, channels = 0, expectedBytes = 0;
                long frameBytes = 0;
                long completedLength = 0;
                int captured = 0;
                var checksums = new List<string?[]>();
                var pendingChecksums = new List<string?>();
                var pendingMeasurements = new List<CameraCapturePlane[]>();
                (int Width, int Height)[] reducedSizes = [];
                byte[]? pyramidTile = null;
                try
                {
                    stagedStream = new FileStream(stagedTiff, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    for (int index = 0; index < captureCount; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // Capture on the caller's context for microscope backends that require the UI thread.
                        using var frame = await capture(index);
                        if (frame == null)
                            break;
                        if (frame.Buffers.Count == 0 || frame.Buffers.Count != frame.SizeC
                            || frame.SizeZ != 1 || frame.SizeT != 1)
                            throw new InvalidDataException("The camera did not return one frame with the expected channels.");
                        if (writer == null)
                        {
                            var first = frame.Buffers[0];
                            width = first.Width;
                            height = first.Height;
                            channels = frame.SizeC;
                            format = first.PixelFormat;
                            layout = CameraPixelLayout.For(format);
                            origin = first.Plane?.Location ?? frame.Volume.Location;
                            acquisitionStartUtc = (first.Plane as CameraPlane)?.AcquisitionStartUtc;
                            expectedBytes = checked(width * height * layout.SourceSamples * layout.SampleBytes);
                            long plannedPages = (long)captureCount * channels;
                            frameBytes = (long)expectedBytes / layout.SourceSamples * layout.OutputSamples * channels;
                            if (pyramidal)
                                reducedSizes = GetReducedSizes(width, height).ToArray();
                            decimal totalBytes = (decimal)frameBytes * captureCount;
                            if (reducedSizes.Length > 0)
                            {
                                long tiledPixels = TiledPixels(width, height)
                                    + reducedSizes.Sum(level => TiledPixels(level.Width, level.Height));
                                totalBytes = (decimal)tiledPixels * layout.OutputBytesPerPixel * plannedPages;
                                pyramidTile = new byte[PyramidTileSize * PyramidTileSize * layout.OutputBytesPerPixel];
                            }
                            bool bigTiff = totalBytes >= 2L * 1024 * 1024 * 1024;
                            pixels = CreatePixels((width, height, series.SizeZ, channels, series.SizeT), layout,
                                (frame.PhysicalSizeX, frame.PhysicalSizeY, series.ZSpacing), 0,
                                c => c < frame.Channels.Count ? frame.Channels[c].Name : null);
                            if (series.SizeZ == 1)
                                AddLength(pixels, "PhysicalSizeZ", series.ZSpacing, true);
                            writer = Tiff.ClientOpen(stagedTiff, bigTiff ? "w8l" : "wl", stagedStream, new TiffStream())
                                ?? throw new IOException("Could not create the OME-TIFF stack.");
                            if (recordCheckpoints)
                            {
                                var names = Enumerable.Range(0, channels)
                                    .Select(c => c < frame.Channels.Count ? frame.Channels[c].Name : null).ToArray();
                                checkpoint = CameraSeriesCheckpoint.Create(scratch, path, zarr: false, width, height, layout, names,
                                    series, reducedSizes.Length, frame.PhysicalSizeX, frame.PhysicalSizeY, series.ZSpacing, origin, acquisitionStartUtc);
                            }
                        }
                        if (frame.SizeC != channels)
                            throw new InvalidDataException("The camera changed its channel count during acquisition.");

                        var (z, t) = series.GetCoordinates(index);
                        if ((index + 1L) * channels > int.MaxValue)
                            throw new InvalidOperationException("The capture reached the maximum OME-TIFF page count.");
                        int firstPage = index * channels;
                        var measurements = checkpoint != null ? new CameraCapturePlane[channels] : null;
                        void WriteFrame()
                        {
                            for (int c = 0; c < channels; c++)
                            {
                                var plane = frame.Buffers[frame.GetFrameIndex(0, c, 0)];
                                if (plane.Width != width || plane.Height != height || plane.PixelFormat != format
                                    || plane.Bytes.Length != expectedBytes)
                                    throw new InvalidDataException("The camera changed its frame layout during acquisition.");
                                int page = firstPage + c;
                                if (page == 0 && !SetDescription(writer, PendingDescription))
                                    throw new IOException("Could not reserve the OME image description.");
                                if (pyramidTile == null)
                                    WriteScanlinePlane(writer, plane, layout.SampleBytes, layout.SourceSamples,
                                        layout.OutputSamples, page, cancellationToken);
                                else
                                    WritePyramidPlane(writer, plane, layout, reducedSizes, pyramidTile, cancellationToken);
                                pendingChecksums.Add(CameraPixelChecksum.ComputePlane(plane, layout, cancellationToken));
                                AddPlaneMetadata(pixels!, plane.Plane, frame.Volume.Location, z, c, t, series.IsTimeLapse);
                                if (measurements != null)
                                    measurements[c] = CameraCapturePlane.Measure(plane.Plane, frame.Volume.Location, series.IsTimeLapse);
                            }
                        }
                        if (writeFramesOnCaller)
                            WriteFrame();
                        else
                            await Task.Run(WriteFrame, cancellationToken);
                        captured++;
                        if (checkpoint != null && series.IsZStack)
                        {
                            stagedStream!.Flush();
                            completedLength = stagedStream.Length;
                            checkpoint.Append(captured, completedLength, [measurements!],
                                pendingChecksums.GetRange(pendingChecksums.Count - channels, channels).ToArray());
                        }
                        else if (checkpoint != null && measurements != null)
                        {
                            if (series.SizeZ > 1)
                            {
                                stagedStream!.Flush();
                                checkpoint.AppendPendingSlice(t + 1, z + 1, stagedStream.Length, measurements,
                                    pendingChecksums.GetRange(pendingChecksums.Count - channels, channels).ToArray());
                            }
                            pendingMeasurements.Add(measurements);
                        }
                        if (z == series.SizeZ - 1)
                        {
                            checksums.Add(pendingChecksums.ToArray());
                            pendingChecksums.Clear();
                            if (checkpoint != null && series.IsTimeLapse)
                            {
                                // WriteDirectory already commits each TIFF page and reduction to the underlying stream.
                                stagedStream!.Flush();
                                checkpoint.Append(t + 1, stagedStream.Length, pendingMeasurements.ToArray(), checksums[^1]);
                                pendingMeasurements.Clear();
                            }
                            // The last full time point is a safe truncation boundary before attaching metadata and SubIFDs.
                            if (series.IsTimeLapse)
                                completedLength = stagedStream!.Length;
                        }
                        progress?.Report(captured);
                    }
                }
                finally
                {
                    try
                    {
                        writer?.Dispose();
                    }
                    finally
                    {
                        stagedStream?.Dispose();
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (pixels == null)
                    return default;
                int incomplete = series.IsTimeLapse ? captured % series.SizeZ : 0;
                captured -= incomplete;
                if (captured == 0)
                {
                    checkpoint?.RetainPendingStack(pendingStackReady);
                    return default;
                }
                int slices = series.IsTimeLapse ? series.SizeZ : captured;
                int timepoints = series.IsTimeLapse ? series.CompletedTimepoints(captured) : 1;
                pixels.SetAttributeValue("SizeZ", slices);
                pixels.SetAttributeValue("SizeT", timepoints);
                int capturedPages = checked(captured * channels);
                if (!series.IsTimeLapse && slices < series.SizeZ)
                    checksums.Add(pendingChecksums.ToArray());
                if (incomplete > 0)
                {
                    pixels.Elements(Ome + "Plane").Where(plane => (int)plane.Attribute("TheT")! >= timepoints).Remove();
                }
                pixels.Element(Ome + "TiffData")!.SetAttributeValue("PlaneCount", capturedPages);
                var planeChecksums = new CameraPlaneChecksums(CameraPixelChecksum.Algorithm, checksums);
                // Add the OME metadata after writing all planes so it can include measured stage positions.
                var writing = new CameraWriteProgress(finalizationProgress);
                await Task.Run(async () =>
                {
                    writing.Begin("Preparing OME-TIFF");
                    long capturedDirectories = (long)capturedPages * (reducedSizes.Length + 1);
                    if (incomplete > 0 && checkpoint is { PendingSlices.Count: > 0 })
                    {
                        var pending = new CameraSeriesRecovery(scratch, checkpoint.Capture, checkpoint.PendingSlices, timepoints + 1);
                        ArchivePendingStack(pending, writing, cancellationToken);
                    }
                    if (checkpoint != null)
                    {
                        // A flat TIFF updates the first directory's XML entry. Recovery rewrites the last link itself.
                        long directoriesToSave = reducedSizes.Length == 0 ? 1 : capturedDirectories;
                        CameraTiffPyramidIndex.SaveDirectoryCheckpoint(stagedTiff, Path.Combine(scratch, CameraTiffPyramidIndex.CheckpointFileName),
                            directoriesToSave, completedLength, cancellationToken);
                    }
                    if (incomplete > 0)
                        CameraTiffPyramidIndex.TrimTrailingDirectories(stagedTiff, capturedDirectories, completedLength, cancellationToken);
                    CameraPyramidChecksums? pyramid = null;
                    if (reducedSizes.Length > 0)
                    {
                        if (checkpoint != null)
                            writing.Begin("Indexing TIFF pyramid pages", capturedPages);
                        CameraTiffPyramidIndex.Attach(stagedTiff, capturedPages, reducedSizes.Length, cancellationToken,
                            pageIndexed: checkpoint != null ? writing.Advance : null);
                        writing.Begin("Recording pyramid checksums",
                            checked(reducedSizes.Sum(level => (long)level.Width * level.Height) * capturedPages));
                        pyramid = await CameraTiffPreview.CapturePyramidAsync(stagedTiff, slices, timepoints, channels,
                            cancellationToken, reducedSizes.Length, writing.Advance).ConfigureAwait(false);
                    }
                    writing.Begin("Saving OME-TIFF");
                    cancellationToken.ThrowIfCancellationRequested();
                    CameraTiffPyramidIndex.WriteDescription(stagedTiff, CreateDescription(path, pixels, origin,
                        checksums: planeChecksums, pyramid: pyramid, acquisitionStartUtc: acquisitionStartUtc,
                        requestedInterval: series.TimeInterval, requestedExposureMilliseconds: series.RequestedExposureMilliseconds,
                        nominalIntervalSeconds: series.NominalTimeIntervalSeconds, recoveryMetadata: series.RecoveryMetadata,
                        stackRecoveryMetadata: series.StackRecoveryMetadata));
                }, cancellationToken).ConfigureAwait(false);
                if (checkpoint != null)
                {
                    writing.Begin("Publishing OME-TIFF");
                    checkpoint.Dispose();
                }
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(stagedTiff, path);
                checkpoint?.RetainPendingStack(pendingStackReady);
                if (checkpoint?.RetainStaging == true)
                {
                    try { File.Delete(Path.Combine(scratch, CameraTiffPyramidIndex.CheckpointFileName)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Trace.WriteLine($"Could not remove the published TIFF directory checkpoint: {ex.Message}");
                    }
                }
                return (frameBytes * captured, captured);
            }
            catch (Exception ex) when (checkpoint is { CanRecover: true })
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw checkpoint.RetainAfterSaveFailure(ex);
            }
            finally
            {
                try { checkpoint?.Dispose(); }
                finally
                {
                    if (checkpoint?.RetainStaging != true)
                        Directory.Delete(scratch, recursive: true);
                }
            }
        }

        internal static async Task RecoverSeriesAsync(CameraSeriesRecovery source, string destination, CameraWriteProgress writing,
            CancellationToken cancellationToken)
        {
            var header = source.Header;
            int slices = source.SizeZ, timepoints = source.SizeT, channels = header.Channels.Length;
            int pages = checked(slices * channels * timepoints);
            long committedBytes = source.RetainedTiffLength;
            string stagedTiff = Path.Combine(source.StagingPath, "base.tif");
            if ((File.GetAttributes(stagedTiff) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The staged TIFF is a linked file.");

            writing.Begin("Copying completed TIFF pages", committedBytes, bytes: true);
            await using (var input = File.OpenRead(stagedTiff))
            await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (input.Length < committedBytes)
                    throw new InvalidDataException("The staged TIFF ends before the checkpoint.");
                var buffer = new byte[128 * 1024];
                for (long remaining = committedBytes; remaining > 0;)
                {
                    var block = buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length));
                    await input.ReadExactlyAsync(block, cancellationToken).ConfigureAwait(false);
                    await output.WriteAsync(block, cancellationToken).ConfigureAwait(false);
                    remaining -= block.Length;
                    writing.Advance(block.Length);
                }
            }

            long directories = (long)pages * (header.ReducedLevels + 1L);
            string directoryCheckpoint = Path.Combine(source.StagingPath, CameraTiffPyramidIndex.CheckpointFileName);
            if (File.Exists(directoryCheckpoint))
                CameraTiffPyramidIndex.RestoreDirectoryCheckpoint(destination, directoryCheckpoint, header.ReducedLevels == 0 ? 1 : directories,
                    committedBytes, cancellationToken);
            CameraTiffPyramidIndex.TrimTrailingDirectories(destination, directories, committedBytes,
                cancellationToken, interruptedWrite: true);
            await FinalizeRecoveredTiffAsync(source, destination, writing, cancellationToken).ConfigureAwait(false);
        }

        private static async Task FinalizeRecoveredTiffAsync(CameraSeriesRecovery source, string destination, CameraWriteProgress writing,
            CancellationToken cancellationToken)
        {
            int slices = source.SizeZ, timepoints = source.SizeT, channels = source.Header.Channels.Length;
            int reducedLevels = source.Header.ReducedLevels;
            CameraPyramidChecksums? pyramid = null;
            if (reducedLevels > 0)
            {
                writing.Begin("Validating TIFF pyramid pages");
                CameraTiffPyramidIndex.Attach(destination, checked(slices * channels * timepoints), reducedLevels, cancellationToken);
                pyramid = await CameraTiffPreview.CapturePyramidAsync(destination, slices, timepoints, channels,
                    cancellationToken, reducedLevels, writing.Advance).ConfigureAwait(false);
            }

            CameraTiffPyramidIndex.WriteDescription(destination, RecoveredSeriesDescription(source, destination, pyramid, cancellationToken));
        }

        internal static CameraExportStorage EstimateSeriesRecoveryStorage(CameraSeriesRecovery source, string destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var header = source.Header;
            int planes = checked(source.SizeZ * header.Channels.Length);
            var reduced = (header.ReducedLevels > 0
                ? GetReducedSizes(header.Width, header.Height, fullDepth: true).Take(header.ReducedLevels)
                : []).ToArray();
            if (reduced.Length != header.ReducedLevels)
                throw new InvalidDataException("The TIFF checkpoint does not match the capture pyramid layout.");
            var pyramid = reduced.Length == 0 ? null : CameraStorageEstimate.MeasurePyramidLayout(reduced, source.SizeT, planes);
            string description = RecoveredSeriesDescription(source, destination, pyramid, token);
            long bytes = CameraTiffPyramidIndex.MeasureRecoveredLength(Path.Combine(source.StagingPath, "base.tif"),
                source.RetainedTiffLength, (long)planes * source.SizeT, reduced.Length, Encoding.UTF8.GetByteCount(description));
            return new(bytes, bytes);
        }

        private static string RecoveredSeriesDescription(CameraSeriesRecovery source, string destination,
            CameraPyramidChecksums? pyramid, CancellationToken cancellationToken)
        {
            var header = source.Header;
            int slices = source.SizeZ, timepoints = source.SizeT, channels = header.Channels.Length;
            int pages = checked(slices * channels * timepoints);
            var pixels = CreatePixels((header.Width, header.Height, slices, channels, timepoints), header.Layout,
                (header.PixelSizeX ?? double.NaN, header.PixelSizeY ?? double.NaN, header.PixelSizeZ ?? double.NaN), pages,
                c => header.Channels[c]);
            if (slices == 1)
                AddLength(pixels, "PhysicalSizeZ", header.PixelSizeZ ?? double.NaN, true);
            var measurements = source.ReadPlaneTimepoints();
            for (int t = 0; t < timepoints; t++)
            for (int z = 0; z < slices; z++)
            for (int c = 0; c < channels; c++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var plane = measurements[t][z][c];
                AddPlaneMetadata(pixels, new Point3D(plane.StageX ?? double.NaN, plane.StageY ?? double.NaN, plane.Focus ?? double.NaN),
                    z, c, t, plane.Exposure, plane.Elapsed);
            }
            return CreateDescription(destination, pixels, source.Origin,
                checksums: source.Checksums, pyramid: pyramid, acquisitionStartUtc: header.Started,
                requestedInterval: source.IsStack ? TimeSpan.Zero : header.Series.TimeInterval,
                requestedExposureMilliseconds: header.Series.RequestedExposureMilliseconds,
                recoveryMetadata: source.Metadata, stackRecoveryMetadata: source.StackMetadata);
        }

        internal static long TiledPixels(int width, int height) => CountTiles(width, height) * PyramidTileSize * PyramidTileSize;

        private static long CountTiles(int width, int height) =>
            (1L + (width - 1) / PyramidTileSize) * (1L + (height - 1) / PyramidTileSize);

        private static void WritePyramidPlane(Tiff tiff, AForge.Bitmap plane, CameraPixelLayout layout,
            (int Width, int Height)[] reducedSizes, byte[] tile, CancellationToken cancellationToken)
        {
            ReservePyramidEntry(tiff);
            byte[] pixels = GetTiffSamples(plane, layout.SourceSamples, layout.OutputSamples);
            int width = plane.Width;
            WriteTiledPlane(tiff, pixels, width, plane.Height, layout, tile, cancellationToken);
            foreach (var level in reducedSizes)
            {
                byte[] reduced = new byte[checked(level.Width * level.Height * layout.OutputBytesPerPixel)];
                ReducePixels(pixels, reduced, width, level.Width, level.Width, level.Height, layout, cancellationToken);
                if (!tiff.SetField(TiffTag.SUBFILETYPE, FileType.REDUCEDIMAGE))
                    throw new IOException("Could not mark the TIFF pyramid level as a reduced image.");
                WriteTiledPlane(tiff, reduced, level.Width, level.Height, layout, tile, cancellationToken);
                pixels = reduced;
                width = level.Width;
            }
        }

        private static void WriteTiledPlane(Tiff tiff, byte[] pixels, int width, int height, CameraPixelLayout layout,
            byte[] tile, CancellationToken cancellationToken)
        {
            SetTiledImageTags(tiff, width, height, layout);
            int pixelBytes = layout.OutputBytesPerPixel;
            int rowBytes = checked(width * pixelBytes);
            int tileStride = PyramidTileSize * pixelBytes;
            for (int y = 0; y < height;)
            {
                int rows = Math.Min(PyramidTileSize, height - y);
                for (int x = 0; x < width;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int columns = Math.Min(PyramidTileSize, width - x);
                    if (columns != PyramidTileSize || rows != PyramidTileSize)
                        Array.Clear(tile);
                    int copyBytes = columns * pixelBytes;
                    for (int row = 0; row < rows; row++)
                        pixels.AsSpan((y + row) * rowBytes + x * pixelBytes, copyBytes)
                            .CopyTo(tile.AsSpan(row * tileStride, copyBytes));
                    if (tiff.WriteEncodedTile(tiff.ComputeTile(x, y, 0, 0), tile, tile.Length) <= 0)
                        throw new IOException($"Could not write the OME-TIFF pyramid tile at {x}, {y}.");
                    x += columns;
                }
                y += rows;
            }
            if (!tiff.WriteDirectory())
                throw new IOException("Could not write the OME-TIFF pyramid directory.");
        }

        private static void ReservePyramidEntry(Tiff tiff)
        {
            // Write a valid full-resolution tag until the reduced directory offsets are known.
            if (!tiff.SetField(TiffTag.SUBFILETYPE, 0))
                throw new IOException("Could not reserve the TIFF pyramid directory entry.");
        }

        private static void SetTiledImageTags(Tiff tiff, int width, int height, CameraPixelLayout layout)
        {
            SetImageTags(tiff, width, height, layout.SampleBytes, layout.OutputSamples);
            if (!tiff.SetField(TiffTag.TILEWIDTH, PyramidTileSize) || !tiff.SetField(TiffTag.TILELENGTH, PyramidTileSize)
                || !tiff.SetField(TiffTag.PREDICTOR, Predictor.HORIZONTAL))
                throw new IOException("Could not configure the TIFF tiles.");
        }

        private static void ReducePixels(ReadOnlySpan<byte> source, Span<byte> target, int sourceWidth, int targetWidth,
            int width, int height, CameraPixelLayout layout, CancellationToken cancellationToken)
        {
            int samples = layout.OutputSamples;
            if (layout.SampleBytes == 1)
                Average2x2(source, target, sourceWidth * samples, targetWidth * samples, width, height, samples, cancellationToken);
            else
                Average2x2(MemoryMarshal.Cast<byte, ushort>(source), MemoryMarshal.Cast<byte, ushort>(target),
                    sourceWidth * samples, targetWidth * samples, width, height, samples, cancellationToken);
        }

        private static void Average2x2<T>(ReadOnlySpan<T> source, Span<T> target, int sourceStride, int targetStride,
            int width, int height, int samples, CancellationToken cancellationToken) where T : unmanaged, System.Numerics.IBinaryInteger<T>
        {
            for (int y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int left = y * 2 * sourceStride;
                int destination = y * targetStride;
                for (int x = 0; x < width; x++, left += 2 * samples)
                {
                    for (int sample = 0; sample < samples; sample++)
                    {
                        int top = left + sample;
                        int bottom = top + sourceStride;
                        int sum = int.CreateChecked(source[top]) + int.CreateChecked(source[top + samples])
                            + int.CreateChecked(source[bottom]) + int.CreateChecked(source[bottom + samples]);
                        target[destination++] = T.CreateTruncating((sum + 2) / 4);
                    }
                }
            }
        }

        internal static async Task<int> SaveMosaicAsync(string path, CameraMosaicPlan plan,
            Func<int, ValueTask<BioImage?>> capture, IProgress<int>? progress, CancellationToken cancellationToken,
            IProgress<CameraTiffMosaicProgress>? finalizationProgress, int copiedFields = 0, CameraMosaicRoiData? editableRois = null,
            (CameraSeriesPreview Source, CameraPyramidResolution[] Levels)? nativePyramid = null, bool recordRecovery = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException($"The output already exists: {path}");
            string scratch = CreateScratchDirectory(path);
            CameraMosaicRecovery.Recorder? recovery = null;
            bool retain = false;
            try
            {
                if (recordRecovery)
                {
                    recovery = new(scratch, path);
                    editableRois = await recovery.SnapshotAnnotationsAsync(editableRois, new(null), cancellationToken).ConfigureAwait(false);
                }
                string stagedTiff = Path.Combine(scratch, "mosaic.tif");
                using (File.Create(stagedTiff))
                {
                }
                string capturedTiles = Path.Combine(scratch, CameraMosaicRecovery.TiffCaptureName);
                var info = await CameraZarr.SaveMosaicAsync(capturedTiles, plan, false, capture, progress, cancellationToken, copiedFields,
                    mosaicRecovery: recovery)
                    .ConfigureAwait(false);
                if (info == null)
                    return 0;
                var image = info.Image;
                var pixels = CreatePixels((image.SizeX, image.SizeY, 1, info.ChannelNames.Length, 1), info.Layout,
                    (image.PhysicalSizeX, image.PhysicalSizeY, image.PhysicalSizeZ), info.ChannelNames.Length,
                    c => info.ChannelNames[c]);
                var reducedSizes = nativePyramid is { } native
                    ? GetNativeReducedSizes(native.Levels, new Size(image.SizeX, image.SizeY))
                    : plan.Pyramidal ? GetReducedSizes(image.SizeX, image.SizeY).ToArray() : [];
                var origin = nativePyramid?.Source.ExportImageOrigin(info.Origin) ?? info.Origin;
                long baseTiles = CountTiles(image.SizeX, image.SizeY);
                long pyramidTiles = reducedSizes.Sum(level => CountTiles(level.Width, level.Height));
                int channels = info.ChannelNames.Length;
                bool bigTiff = (decimal)(baseTiles + pyramidTiles) * PyramidTileSize * PyramidTileSize
                    * info.Layout.OutputBytesPerPixel * channels
                    >= 2L * 1024 * 1024 * 1024;
                var writing = new MosaicProgress(finalizationProgress);
                // Capture uses the caller's context. Finalization runs off that context so progress and cancellation stay responsive.
                await Task.Run(async () =>
                {
                    (IReadOnlyList<XElement> Regions, IReadOnlyList<XElement> Annotations) masks = ([], []);
                    if (editableRois?.LabelSourcePath is string labelSource)
                    {
                        writing.Begin(CameraTiffMosaicPhase.WritingLabels);
                        var grid = new CameraZarrLabelMasks.ImageGrid(image.PhysicalSizeX, image.PhysicalSizeY,
                            origin, channels, info.Layout.OutputSamples);
                        masks = await CameraZarrLabelMasks.ReadAsync(labelSource, Ome, grid, reverseZ: false, cancellationToken).ConfigureAwait(false);
                    }
                    writing.Begin(CameraTiffMosaicPhase.WritingMosaic, baseTiles * channels);
                    bool hasPyramid = reducedSizes.Length > 0;
                    string description = hasPyramid ? PendingDescription : CreateMosaicDescription(path, pixels, origin,
                        capturedTiles, info.CapturedCount, info.MosaicPlan!, info.AcquisitionStartUtc, cancellationToken, editableRois, masks);
                    long[] baseOffsets = await WriteTiledMosaicAsync(capturedTiles, stagedTiff, description, info, bigTiff,
                        hasPyramid, writing, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    string logRoot = capturedTiles;
                    if (recovery == null)
                    {
                        writing.Begin(CameraTiffMosaicPhase.RemovingTemporaryTiles);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (hasPyramid)
                        {
                            string log = Path.Combine(scratch, CameraZarr.MosaicFieldsPath);
                            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                            File.Move(Path.Combine(capturedTiles, CameraZarr.MosaicFieldsPath), log);
                            logRoot = scratch;
                        }
                        Directory.Delete(capturedTiles, recursive: true);
                    }
                    CameraPyramidChecksums.Level[]? copied = null;
                    if (hasPyramid)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (nativePyramid is { } stored)
                        {
                            writing.Begin(CameraTiffMosaicPhase.CopyingPyramid, pyramidTiles * channels);
                            var tile = new byte[PyramidTileSize * PyramidTileSize * info.Layout.OutputBytesPerPixel];
                            copied = await CopyNativePyramidAsync(stagedTiff, stored.Source, info.Layout, reducedSizes,
                                reverseZ: false, new CameraExportTimeRange(0, stored.Source.SizeT, stored.Source.SizeT),
                                tile, writing.TileWritten, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            writing.Begin(CameraTiffMosaicPhase.WritingPyramid, pyramidTiles * channels);
                            AppendTiledPyramid(stagedTiff, baseOffsets, image.SizeX, image.SizeY, info.Layout, reducedSizes,
                                writing.TileWritten, cancellationToken);
                        }
                        CameraTiffPyramidIndex.Attach(stagedTiff, baseOffsets.Length, reducedSizes.Length, cancellationToken, basesFirst: true);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    writing.Begin(CameraTiffMosaicPhase.Saving);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (hasPyramid)
                    {
                        var pyramid = await CameraTiffPreview.CapturePyramidAsync(stagedTiff, 1, 1, channels, cancellationToken, reducedSizes.Length)
                            .ConfigureAwait(false);
                        if (copied != null)
                            VerifyNativePyramid(pyramid!, copied, cancellationToken);
                        CameraTiffPyramidIndex.WriteDescription(stagedTiff, CreateMosaicDescription(path, pixels, origin,
                            logRoot, info.CapturedCount, info.MosaicPlan!, info.AcquisitionStartUtc, cancellationToken, editableRois, masks,
                            pyramid, nativePyramid?.Levels));
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(stagedTiff, path);
                }, cancellationToken).ConfigureAwait(false);
                return info.CapturedCount;
            }
            catch (Exception ex) when (recovery is { Completed: > 0 } && !cancellationToken.IsCancellationRequested)
            {
                retain = true;
                throw recovery.SaveFailure(ex);
            }
            finally
            {
                recovery?.Dispose();
                if (!retain)
                    Directory.Delete(scratch, recursive: true);
            }
        }

        internal static async Task ExportMosaicFieldAsync(string path, CameraSeriesPreview source, CameraSeriesReader reader, CameraMosaicField field,
            int z, int t, bool pyramidal, CameraWriteProgress work, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path) || Directory.Exists(path))
                throw new IOException("An item already exists at the export path. Choose a new filename.");

            using var fieldHash = source.CreateFieldChecksum(field);
            using var planeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var planeChecksums = new string?[source.Channels.Count];

            var region = field.PixelBounds;
            var reducedSizes = pyramidal ? GetReducedSizes(region.Width, region.Height).ToArray() : [];
            var baseOffsets = reducedSizes.Length > 0 ? new long[source.Channels.Count] : null;
            // Write a tile row directly when it fits in one stripe. Wider fields are hashed in scanline order
            // and then written in bounded stripes.
            bool writeTileRows = baseOffsets != null && region.Width <= TileStripeWidth;
            bool separateTileCopy = baseOffsets != null && !writeTileRows;
            int rowsPerBlock = writeTileRows ? PyramidTileSize : (int)Math.Clamp(8 * 1024 * 1024 / (6L * region.Width), 1, PyramidTileSize);
            long pixelsPerChannel = (long)region.Width * region.Height;
            if (!separateTileCopy)
                work.Begin("Writing full-resolution TIFF pixels", checked(pixelsPerChannel * source.Channels.Count));
            string scratch = CreateScratchDirectory(path);
            string stagedPath = Path.Combine(scratch, "field.tif");
            try
            {
                Tiff? writer = null;
                CameraPixelLayout layout = default;
                byte[]? packedRow = null;
                byte[]? tile = null;
                try
                {
                    for (int c = 0; c < source.Channels.Count; c++)
                    {
                        if (separateTileCopy)
                            work.Begin($"Reading source pixels for channel {c + 1} of {source.Channels.Count}", pixelsPerChannel);
                        int written = 0;
                        await foreach (var (samples, blockLayout, rows) in reader.ReadRegionRowsAsync(z, c, t, region,
                            rowsPerBlock, cancellationToken, alignChunkRows: !writeTileRows).ConfigureAwait(false))
                        {
                            if (writer == null)
                            {
                                layout = blockLayout;
                                var frameSize = new CameraFrameSize(region.Width, region.Height, layout.OutputBytesPerPixel);
                                decimal outputBytes = baseOffsets != null
                                    ? CameraStorageEstimate.ForPyramidRebuild(frameSize, source.Channels.Count)
                                    : (decimal)region.Width * region.Height * layout.OutputBytesPerPixel * source.Channels.Count;
                                bool bigTiff = outputBytes >= 2L * 1024 * 1024 * 1024;
                                writer = Tiff.Open(stagedPath, bigTiff ? "w8l" : "wl")
                                    ?? throw new IOException("Could not create the field OME-TIFF.");
                                if (baseOffsets != null)
                                    tile = new byte[PyramidTileSize * PyramidTileSize * layout.OutputBytesPerPixel];
                            }
                            int rowLength = checked(region.Width * layout.OutputBytesPerPixel);
                            if (blockLayout != layout || rows <= 0 || rows > region.Height - written
                                || samples.LongLength != (long)rowLength * rows
                                || (writeTileRows && rows != Math.Min(PyramidTileSize, region.Height - written)))
                                throw new InvalidDataException("A source channel contains an unexpected set of field pixels.");
                            if (written == 0)
                            {
                                if (baseOffsets == null)
                                    SetScanlineTags(writer, region.Width, region.Height, layout.SampleBytes, layout.OutputSamples);
                                else
                                {
                                    SetTiledImageTags(writer, region.Width, region.Height, layout);
                                    ReservePyramidEntry(writer);
                                }
                                if (c == 0 && !SetDescription(writer, PendingDescription))
                                    throw new IOException("Could not reserve the field's OME image description.");
                            }
                            CameraPixelChecksum.AppendDecodedRows(planeHash, fieldHash, samples, layout, rowLength, ref packedRow, cancellationToken);
                            if (writeTileRows)
                                WriteTileRow(writer, samples, tile!, layout, 0, written, region.Width, rows, null, cancellationToken);
                            else if (baseOffsets == null)
                                WriteScanlines(writer, samples, rowLength, written, rows, c, cancellationToken);
                            written += rows;
                            work.Advance((long)region.Width * rows);
                        }
                        if (written != region.Height)
                            throw new InvalidDataException("A source channel did not provide every row of the field.");
                        if (baseOffsets != null)
                        {
                            if (separateTileCopy)
                            {
                                work.Begin($"Writing full-resolution TIFF tiles for channel {c + 1} of {source.Channels.Count}",
                                    CountTiles(region.Width, region.Height));
                                    await CopyTiledPlaneAsync(reader, region, writer!, z, c, t, layout, tile!, () => work.Advance(1), cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            baseOffsets[c] = CheckpointDirectory(writer!);
                        }
                        if (!writer!.WriteDirectory())
                            throw new IOException($"Could not finalize field channel {c + 1}.");
                        planeChecksums[c] = CameraPixelChecksum.Finish(planeHash);
                    }
                }
                finally
                {
                    writer?.Dispose();
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (fieldHash != null)
                    CameraMosaicChecksum.VerifyPixels(field, fieldHash);
                var checksums = new CameraPlaneChecksums(CameraPixelChecksum.Algorithm, [planeChecksums]);
                CameraPyramidChecksums? pyramid = null;
                if (baseOffsets != null)
                {
                    CameraTiffPyramidIndex.WriteDescription(stagedPath, CreateFieldDescription(path, source, field, layout, checksums));
                    await new CameraTiffPreview(stagedPath).VerifyRebuildBaseAsync(work, cancellationToken)
                        .ConfigureAwait(false);
                    work.Begin("Building TIFF pyramid tiles", checked(reducedSizes.Sum(level => CountTiles(level.Width, level.Height)) * source.Channels.Count));
                    AppendTiledPyramid(stagedPath, baseOffsets, region.Width, region.Height, layout, reducedSizes, () => work.Advance(1), cancellationToken);
                    CameraTiffPyramidIndex.Attach(stagedPath, source.Channels.Count, reducedSizes.Length, cancellationToken, basesFirst: true);
                    work.Begin("Recording pyramid checksums", checked(reducedSizes.Sum(level => (long)level.Width * level.Height) * source.Channels.Count));
                    pyramid = await CameraTiffPreview.CapturePyramidAsync(stagedPath, 1, 1, source.Channels.Count,
                        cancellationToken, reducedSizes.Length, work.Advance).ConfigureAwait(false);
                }
                work.Begin("Saving OME-TIFF");
                cancellationToken.ThrowIfCancellationRequested();
                CameraTiffPyramidIndex.WriteDescription(stagedPath, CreateFieldDescription(path, source, field, layout, checksums, pyramid));
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(stagedPath, path);
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }

        private sealed class MosaicProgress(IProgress<CameraTiffMosaicProgress>? progress)
        {
            private CameraTiffMosaicPhase phase;
            private long totalTiles;
            private long writtenTiles;
            private int percent;

            internal void Begin(CameraTiffMosaicPhase nextPhase, long tiles = 0)
            {
                phase = nextPhase;
                totalTiles = tiles;
                writtenTiles = 0;
                percent = 0;
                progress?.Report(new(phase, tiles > 0 ? 0 : null));
            }

            internal void TileWritten()
            {
                if (progress == null)
                    return;
                // Post at most one update per percentage point, even when the mosaic contains many tiles.
                int nextPercent = (int)(100m * ++writtenTiles / totalTiles);
                if (nextPercent == percent)
                    return;
                percent = nextPercent;
                progress.Report(new(phase, percent));
            }
        }

        private static string CreateScratchDirectory(string path)
        {
            string scratch = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,
                ".bioimager-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            return scratch;
        }

        internal static async Task RebuildPyramidAsync(CameraTiffPreview source, string path,
            IProgress<(string Message, long Completed, long? Total)>? progress, CancellationToken cancellationToken)
        {
            var (metadata, layout) = source.ReadRebuildSource();
            var size = source.ImageSize;
            var levels = GetReducedSizes(size.Width, size.Height).ToArray();
            if (levels.Length == 0)
                throw new InvalidDataException("The TIFF image geometry does not support a reduced level.");
            int pages = checked(source.SizeT * source.SizeZ * source.Channels.Count);
            SetRebuiltPlaneMapping(metadata, pages);
            var plane = new CameraFrameSize(size.Width, size.Height, layout.OutputBytesPerPixel);
            bool big = CameraStorageEstimate.ForPyramidRebuild(plane, pages) >= 2L * 1024 * 1024 * 1024;

            string scratch = CreateScratchDirectory(path);
            string staged = Path.Combine(scratch, "rebuilt.tif");
            var work = new CameraWriteProgress(progress);
            try
            {
                work.Begin("Copying full-resolution TIFF tiles", checked(CountTiles(size.Width, size.Height) * pages));
                var offsets = new long[pages];
                using (var writer = Tiff.Open(staged, big ? "w8l" : "wl") ?? throw new IOException("Could not create the rebuilt TIFF."))
                {
                    await using var reader = source.CreateReader();
                    var region = new Rectangle(System.Drawing.Point.Empty, size);
                    var tile = new byte[PyramidTileSize * PyramidTileSize * layout.OutputBytesPerPixel];
                    for (int t = 0, page = 0; t < source.SizeT; t++)
                    for (int z = 0; z < source.SizeZ; z++)
                    for (int c = 0; c < source.Channels.Count; c++, page++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        SetTiledImageTags(writer, size.Width, size.Height, layout);
                        ReservePyramidEntry(writer);
                        if (page == 0 && !SetDescription(writer, OmeXmlDeclaration + metadata.ToString(SaveOptions.DisableFormatting)))
                            throw new IOException("Could not copy the OME image description.");
                        await CopyTiledPlaneAsync(reader, region, writer, z, c, t, layout, tile, () => work.Advance(1), cancellationToken)
                            .ConfigureAwait(false);
                        offsets[page] = CheckpointDirectory(writer);
                        if (!writer.WriteDirectory())
                            throw new IOException($"Could not finalize full-resolution TIFF page {page + 1}.");
                    }
                }

                await new CameraTiffPreview(staged).VerifyRebuildBaseAsync(work, cancellationToken).ConfigureAwait(false);
                work.Begin("Rebuilding TIFF pyramid tiles", checked(levels.Sum(level => CountTiles(level.Width, level.Height)) * pages));
                AppendTiledPyramid(staged, offsets, size.Width, size.Height, layout, levels, () => work.Advance(1), cancellationToken);
                CameraTiffPyramidIndex.Attach(staged, pages, levels.Length, cancellationToken, basesFirst: true);
                work.Begin("Checksumming pyramid pixels", checked(levels.Sum(level => (long)level.Width * level.Height) * pages));
                var pyramid = await CameraTiffPreview.CapturePyramidAsync(staged, source.SizeZ, source.SizeT, source.Channels.Count,
                    cancellationToken, levels.Length, work.Advance).ConfigureAwait(false);
                work.Begin("Saving rebuilt pyramid");
                CameraTiffPyramidIndex.WriteDescription(staged, ReplacePyramidAnnotations(metadata, pyramid!));
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staged, path);
            }
            finally
            {
                Directory.Delete(scratch, recursive: true);
            }
        }

        internal static decimal EstimatePyramidRebuildBytes(CameraTiffPreview source)
        {
            var layout = source.ReadPixelLayout();
            var size = source.ImageSize;
            return CameraStorageEstimate.ForPyramidRebuild(new CameraFrameSize(size.Width, size.Height, layout.OutputBytesPerPixel),
                checked((long)source.SizeT * source.SizeZ * source.Channels.Count));
        }

        private static void SetRebuiltPlaneMapping(XDocument metadata, int pages)
        {
            var root = metadata.Root ?? throw new InvalidDataException("The OME metadata has no root.");
            XNamespace ome = root.Name.Namespace;
            var image = root.Element(ome + "Image") ?? throw new InvalidDataException("The OME metadata has no image.");
            var pixels = image.Element(ome + "Pixels") ?? throw new InvalidDataException("The OME image has no pixels.");
            var mapping = pixels.Elements(ome + "TiffData").ToArray();
            // The rebuild writes the reviewed image in C/Z/T order into a new TIFF file.
            pixels.SetAttributeValue("DimensionOrder", "XYCZT");
            mapping[0].ReplaceWith(new XElement(ome + "TiffData", new XAttribute("IFD", 0), new XAttribute("PlaneCount", pages)));
            mapping.Skip(1).Remove();
            image.ElementsAfterSelf(ome + "Image").Remove();
            root.Attribute("UUID")?.Remove();
        }

        private static async Task CopyTiledPlaneAsync(CameraSeriesReader reader, Rectangle region, Tiff writer, int z, int c, int t,
            CameraPixelLayout layout, byte[] tile, System.Action tileWritten, CancellationToken cancellationToken, int level = 0)
        {
            int pixelBytes = layout.OutputBytesPerPixel;
            for (int stripe = 0; stripe < region.Width;)
            {
                int width = Math.Min(TileStripeWidth, region.Width - stripe);
                var bounds = new Rectangle(region.X + stripe, region.Y, width, region.Height);
                int stride = width * pixelBytes;
                int y = 0;
                await foreach (var (pixels, decodedLayout, rows) in reader.ReadRegionRowsAsync(z, c, t, bounds,
                    PyramidTileSize, cancellationToken, alignChunkRows: false, level: level).ConfigureAwait(false))
                {
                    if (decodedLayout != layout || rows != Math.Min(PyramidTileSize, bounds.Height - y) || pixels.Length != stride * rows)
                        throw new InvalidDataException("The TIFF plane has an unexpected pixel layout.");
                    WriteTileRow(writer, pixels, tile, layout, stripe, y, width, rows, tileWritten, cancellationToken);
                    y += rows;
                }
                if (y != bounds.Height)
                    throw new InvalidDataException("The TIFF plane is missing rows.");
                stripe += width;
            }
        }

        private static void WriteTileRow(Tiff writer, byte[] pixels, byte[] tile, CameraPixelLayout layout, int left, int top,
            int width, int rows, System.Action? tileWritten, CancellationToken cancellationToken)
        {
            int pixelBytes = layout.OutputBytesPerPixel;
            int stride = width * pixelBytes;
            int tileStride = PyramidTileSize * pixelBytes;
            for (int x = 0; x < width; x += PyramidTileSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int columns = Math.Min(PyramidTileSize, width - x);
                if (columns != PyramidTileSize || rows != PyramidTileSize)
                    Array.Clear(tile);
                for (int row = 0; row < rows; row++)
                    pixels.AsSpan(row * stride + x * pixelBytes, columns * pixelBytes).CopyTo(tile.AsSpan(row * tileStride));
                if (writer.WriteEncodedTile(writer.ComputeTile(left + x, top, 0, 0), tile, tile.Length) <= 0)
                    throw new IOException($"Could not copy the TIFF tile at {left + x}, {top}.");
                tileWritten?.Invoke();
            }
        }

        private static string ReplacePyramidAnnotations(XDocument metadata, CameraPyramidChecksums pyramid)
        {
            var root = metadata.Root ?? throw new InvalidDataException("The OME metadata has no root.");
            XNamespace ome = root.Name.Namespace;
            var image = root.Element(ome + "Image") ?? throw new InvalidDataException("The OME metadata has no image.");
            var annotations = root.Element(ome + "StructuredAnnotations");
            if (annotations == null)
            {
                annotations = new XElement(ome + "StructuredAnnotations");
                root.Add(annotations);
            }
            var old = annotations.Elements(ome + "XMLAnnotation").Where(annotation =>
                (string?)annotation.Attribute("Namespace") == CameraPyramidChecksums.XmlNamespace).ToArray();
            var ids = old.Select(annotation => (string?)annotation.Attribute("ID")).ToHashSet();
            image.Elements(ome + "AnnotationRef").Where(reference => ids.Contains((string?)reference.Attribute("ID"))).Remove();
            old.Remove();
            annotations.Add(CreateXmlAnnotation(image, "PyramidChecksums", CameraPyramidChecksums.XmlNamespace, pyramid.ToJson()));
            CameraTiffPyramidCalibration.RemoveStale(image, annotations);
            annotations.Add(CameraTiffPyramidCalibration.Create(image, annotations, pyramid));
            return OmeXmlDeclaration + metadata.ToString(SaveOptions.DisableFormatting);
        }

        private static void AppendTiledPyramid(string path, long[] baseOffsets, int width, int height, CameraPixelLayout layout,
            (int Width, int Height)[] reducedSizes, System.Action tileWritten, CancellationToken cancellationToken)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using var writer = Tiff.ClientOpen(path, "al", stream, new TiffStream())
                ?? throw new IOException("Could not reopen the TIFF mosaic to append its pyramid.");
            var input = new byte[PyramidTileSize * PyramidTileSize * layout.OutputBytesPerPixel];
            var output = new byte[input.Length];
            foreach (long baseOffset in baseOffsets)
            {
                long parentOffset = baseOffset;
                var parentSize = (Width: width, Height: height);
                foreach (var level in reducedSizes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Flush the completed parent so the reader can decode it while the writer appends the next level.
                    stream.Flush();
                    using var parentStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var parent = Tiff.ClientOpen(path, "rh", parentStream, new TiffStream());
                    if (parent == null || !parent.SetSubDirectory(parentOffset) || parent.TileSize() != input.Length)
                        throw new IOException("Could not read the preceding TIFF mosaic level.");
                    if (!writer.SetField(TiffTag.SUBFILETYPE, FileType.REDUCEDIMAGE))
                        throw new IOException("Could not mark the TIFF pyramid level as a reduced image.");
                    SetTiledImageTags(writer, level.Width, level.Height, layout);
                    WriteReducedMosaicTiles(writer, parent, parentSize, level, layout, input, output, tileWritten, cancellationToken);
                    parentOffset = CheckpointDirectory(writer);
                    if (!writer.WriteDirectory())
                        throw new IOException("Could not write the TIFF mosaic pyramid directory.");
                    parentSize = level;
                }
            }
        }

        private static void WriteReducedMosaicTiles(Tiff writer, Tiff parent, (int Width, int Height) parentSize,
            (int Width, int Height) level, CameraPixelLayout layout, byte[] input, byte[] output,
            System.Action tileWritten, CancellationToken cancellationToken)
        {
            const int halfTile = PyramidTileSize / 2;
            for (int y = 0; y < level.Height; y += PyramidTileSize)
            {
                for (int x = 0; x < level.Width; x += PyramidTileSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Array.Clear(output);
                    // The even tile size aligns each parent tile with one quadrant of a reduced tile.
                    for (int dy = 0; dy < PyramidTileSize && dy < level.Height - y; dy += halfTile)
                    {
                        int parentY = 2 * (y + dy);
                        int rows = Math.Min(PyramidTileSize, parentSize.Height - parentY) / 2;
                        for (int dx = 0; dx < PyramidTileSize && dx < level.Width - x; dx += halfTile)
                        {
                            int parentX = 2 * (x + dx);
                            int columns = Math.Min(PyramidTileSize, parentSize.Width - parentX) / 2;
                            int parentTile = parent.ComputeTile(parentX, parentY, 0, 0);
                            if (parent.ReadEncodedTile(parentTile, input, 0, input.Length) != input.Length)
                                throw new IOException($"Could not read the TIFF mosaic tile at {parentX}, {parentY}.");
                            int offset = (dy * PyramidTileSize + dx) * layout.OutputBytesPerPixel;
                            ReducePixels(input, output.AsSpan(offset), PyramidTileSize, PyramidTileSize,
                                columns, rows, layout, cancellationToken);
                        }
                    }
                    if (writer.WriteEncodedTile(writer.ComputeTile(x, y, 0, 0), output, output.Length) <= 0)
                        throw new IOException($"Could not write the TIFF mosaic pyramid tile at {x}, {y}.");
                    tileWritten();
                }
            }
        }

        private static long CheckpointDirectory(Tiff tiff)
        {
            if (!tiff.CheckpointDirectory() || tiff.CurrentDirOffset() <= 0)
                throw new IOException("Could not locate the staged TIFF mosaic directory.");
            return tiff.CurrentDirOffset();
        }

        private static async Task<long[]> WriteTiledMosaicAsync(string capturedTiles, string path, string description,
            CameraCaptureInfo info, bool bigTiff, bool pyramidal, MosaicProgress progress, CancellationToken cancellationToken)
        {
            await using var reader = await OmeZarrReader.OpenAsync(capturedTiles, cancellationToken).ConfigureAwait(false);
            var baseLevel = await reader.AsMultiscaleImage().OpenResolutionLevelAsync(0, ct: cancellationToken).ConfigureAwait(false);
            using var tiff = Tiff.Open(path, bigTiff ? "w8l" : "wl")
                ?? throw new IOException("Could not create the OME-TIFF mosaic.");
            int samples = info.Layout.OutputSamples;
            int sampleBytes = info.Layout.SampleBytes;
            var tile = new byte[PyramidTileSize * PyramidTileSize * samples * sampleBytes];
            var baseOffsets = pyramidal ? new long[info.ChannelNames.Length] : [];
            for (int channel = 0; channel < info.ChannelNames.Length; channel++)
            {
                SetTiledImageTags(tiff, info.Image.SizeX, info.Image.SizeY, info.Layout);
                if (pyramidal)
                    ReservePyramidEntry(tiff);
                if (channel == 0 && !SetDescription(tiff, description))
                    throw new IOException("Could not write the OME image description.");
                for (int y = 0; y < info.Image.SizeY;)
                {
                    int height = Math.Min(PyramidTileSize, info.Image.SizeY - y);
                    for (int x = 0; x < info.Image.SizeX;)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int width = Math.Min(PyramidTileSize, info.Image.SizeX - x);
                        if (width != PyramidTileSize || height != PyramidTileSize)
                            Array.Clear(tile);
                        for (int sample = 0; sample < samples; sample++)
                        {
                            var source = await baseLevel.ReadTileAsync(x, y, width, height,
                                c: channel * samples + sample, ct: cancellationToken).ConfigureAwait(false);
                            byte[] bytes = source?.Data ?? throw new InvalidDataException("A camera mosaic tile is missing.");
                            CopyTiffTile(bytes, tile, width, height, samples, sample, sampleBytes);
                        }
                        if (tiff.WriteEncodedTile(tiff.ComputeTile(x, y, 0, 0), tile, tile.Length) <= 0)
                            throw new IOException($"Could not write the OME-TIFF tile at {x}, {y}.");
                        progress.TileWritten();
                        x += width;
                    }
                    y += height;
                }
                if (pyramidal)
                    baseOffsets[channel] = CheckpointDirectory(tiff);
                if (!tiff.WriteDirectory())
                    throw new IOException($"Could not finalize OME-TIFF channel {channel + 1}.");
            }
            return baseOffsets;
        }

        private static void CopyTiffTile(byte[] source, byte[] output, int width, int height,
            int samples, int sample, int sampleBytes)
        {
            int inputRowBytes = width * sampleBytes;
            if (source.Length != inputRowBytes * height)
                throw new InvalidDataException("A camera mosaic tile contains an unexpected number of bytes.");
            int pixelBytes = samples * sampleBytes;
            for (int row = 0; row < height; row++)
            {
                int input = row * inputRowBytes;
                int target = row * PyramidTileSize * pixelBytes + sample * sampleBytes;
                if (samples == 1)
                {
                    source.AsSpan(input, inputRowBytes).CopyTo(output.AsSpan(target, inputRowBytes));
                    continue;
                }
                for (int x = 0; x < width; x++, input += sampleBytes, target += pixelBytes)
                {
                    output[target] = source[input];
                    if (sampleBytes == 2)
                        output[target + 1] = source[input + 1];
                }
            }
        }

        private static void WriteStack(string path, string description, List<AForge.Bitmap> planes,
            CameraPixelLayout layout, (int Width, int Height)[] reducedSizes, bool bigTiff)
        {
            using var tiff = Tiff.Open(path, bigTiff ? "w8l" : "wl")
                ?? throw new IOException("Could not create the OME-TIFF file.");
            if (!SetDescription(tiff, description))
                throw new IOException("Could not write the OME image description.");
            var tile = reducedSizes.Length > 0 ? new byte[PyramidTileSize * PyramidTileSize * layout.OutputBytesPerPixel] : null;
            for (int i = 0; i < planes.Count; i++)
            {
                if (tile == null)
                    WriteScanlinePlane(tiff, planes[i], layout.SampleBytes, layout.SourceSamples, layout.OutputSamples, i, CancellationToken.None);
                else
                    WritePyramidPlane(tiff, planes[i], layout, reducedSizes, tile, CancellationToken.None);
            }
        }

        private static void WriteScanlinePlane(Tiff tiff, AForge.Bitmap plane, int sampleBytes, int sourceSamples,
            int samples, int index, CancellationToken cancellationToken)
        {
            SetScanlineTags(tiff, plane.Width, plane.Height, sampleBytes, samples);
            byte[] bytes = GetTiffSamples(plane, sourceSamples, samples);
            int rowLength = plane.Width * samples * sampleBytes;
            WriteScanlines(tiff, bytes, rowLength, 0, plane.Height, index, cancellationToken);
            if (!tiff.WriteDirectory())
                throw new IOException($"Could not finalize camera plane {index + 1}.");
        }

        private static void SetScanlineTags(Tiff tiff, int width, int height, int sampleBytes, int samples)
        {
            SetImageTags(tiff, width, height, sampleBytes, samples);
            tiff.SetField(TiffTag.ROWSPERSTRIP, tiff.DefaultStripSize(0));
        }

        private static void WriteScanlines(Tiff tiff, byte[] bytes, int rowLength, int firstRow, int rows, int plane,
            CancellationToken cancellationToken)
        {
            for (int row = 0; row < rows; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!tiff.WriteScanline(bytes, row * rowLength, firstRow + row, 0))
                    throw new IOException($"Could not write row {firstRow + row + 1} of camera plane {plane + 1}.");
            }
        }

        private static void SetImageTags(Tiff tiff, int width, int height, int sampleBytes, int samples)
        {
            tiff.SetField(TiffTag.IMAGEWIDTH, width);
            tiff.SetField(TiffTag.IMAGELENGTH, height);
            tiff.SetField(TiffTag.BITSPERSAMPLE, 8 * sampleBytes);
            tiff.SetField(TiffTag.SAMPLESPERPIXEL, samples);
            tiff.SetField(TiffTag.SAMPLEFORMAT, SampleFormat.UINT);
            tiff.SetField(TiffTag.PHOTOMETRIC, samples == 1 ? Photometric.MINISBLACK : Photometric.RGB);
            tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
            tiff.SetField(TiffTag.ORIENTATION, TiffOrientation.TOPLEFT);
            tiff.SetField(TiffTag.COMPRESSION, Compression.ADOBE_DEFLATE);
        }

        private static bool SetDescription(Tiff tiff, string description)
        {
            // LibTiff.NET encodes TIFF strings as Latin-1. Preserve the OME-XML's UTF-8 bytes.
            return tiff.SetField(TiffTag.IMAGEDESCRIPTION, Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(description)));
        }

        private static byte[] GetTiffSamples(AForge.Bitmap plane, int sourceSamples, int samples)
        {
            if (sourceSamples == 1)
                return plane.Bytes;
            byte[] swapped = plane.GetSaveBytes(true);
            if (sourceSamples == samples)
                return swapped;

            var rgb = new byte[swapped.Length / sourceSamples * samples];
            for (int source = 0, dest = 0; source < swapped.Length; source += sourceSamples, dest += samples)
                Buffer.BlockCopy(swapped, source, rgb, dest, samples);
            return rgb;
        }

        private static XElement CreatePixels((int X, int Y, int Z, int C, int T) size, CameraPixelLayout layout,
            (double X, double Y, double Z) scale, int planeCount, Func<int, string?> channelName)
        {
            int samples = layout.OutputSamples;
            var pixels = new XElement(Ome + "Pixels",
                new XAttribute("ID", "Pixels:0"), new XAttribute("DimensionOrder", "XYCZT"),
                new XAttribute("Type", layout.SampleBytes == 1 ? "uint8" : "uint16"),
                new XAttribute("Interleaved", samples > 1),
                new XAttribute("SizeX", size.X), new XAttribute("SizeY", size.Y),
                new XAttribute("SizeZ", size.Z), new XAttribute("SizeC", size.C * samples),
                new XAttribute("SizeT", size.T));
            AddLength(pixels, "PhysicalSizeX", scale.X, true);
            AddLength(pixels, "PhysicalSizeY", scale.Y, true);
            if (size.Z > 1)
                AddLength(pixels, "PhysicalSizeZ", scale.Z, true);
            for (int c = 0; c < size.C; c++)
            {
                var channel = new XElement(Ome + "Channel",
                    new XAttribute("ID", $"Channel:0:{c}"), new XAttribute("SamplesPerPixel", samples));
                string? name = channelName(c);
                if (!string.IsNullOrEmpty(name))
                    channel.SetAttributeValue("Name", name);
                pixels.Add(channel);
            }
            pixels.Add(new XElement(Ome + "TiffData", new XAttribute("IFD", 0), new XAttribute("PlaneCount", planeCount)));
            return pixels;
        }

        private static string CreateDescription(string path, XElement pixels, Point3D origin, string? description = null,
            CameraPlaneChecksums? checksums = null, CameraPyramidChecksums? pyramid = null,
            DateTimeOffset? acquisitionStartUtc = null, TimeSpan requestedInterval = default, double? requestedExposureMilliseconds = null,
            CameraFieldSource? sourceField = null, double? nominalIntervalSeconds = null,
            (IReadOnlyList<XElement> Regions, IReadOnlyList<XElement> Annotations)? labelMetadata = null,
            CameraTimeLapseRecoveryMetadata? recoveryMetadata = null, CameraPyramidResolution[]? nativePyramid = null,
            CameraStackRecoveryMetadata? stackRecoveryMetadata = null, CameraMosaicRoiData? editableRois = null)
        {
            var image = CreateImageElement(path, pixels, origin, description, acquisitionStartUtc);
            var ome = new XElement(Ome + "OME", image);
            var annotations = new XElement(Ome + "StructuredAnnotations");
            double requestedSeconds = requestedInterval.TotalSeconds;
            // Use the requested interval as the nominal interval only when no measured timing was recorded.
            if (nominalIntervalSeconds == null && requestedSeconds > 0 && (int)pixels.Attribute("SizeT")! > 1
                && !pixels.Elements(Ome + "Plane").Any(plane => plane.Attribute("DeltaT") != null))
                nominalIntervalSeconds = requestedSeconds;
            if (nominalIntervalSeconds is > 0 and < double.PositiveInfinity)
            {
                pixels.SetAttributeValue("TimeIncrement", nominalIntervalSeconds.Value);
                pixels.SetAttributeValue("TimeIncrementUnit", "s");
            }
            if (requestedSeconds > 0)
                AddMeasurement("Annotation:CaptureTiming", TimingAnnotationNamespace, RequestedIntervalKey, requestedSeconds);
            if (requestedExposureMilliseconds is > 0 and < double.PositiveInfinity)
                AddMeasurement("Annotation:CaptureExposure", ExposureAnnotationNamespace, RequestedExposureKey, requestedExposureMilliseconds.Value);
            if (recoveryMetadata is { } recovery)
                AddRecoveryCounts("Annotation:TimeLapseRecovery", CameraTimeLapseRecoveryMetadata.XmlNamespace,
                    CameraTimeLapseRecoveryMetadata.PlannedKey, recovery.PlannedTimePoints,
                    CameraTimeLapseRecoveryMetadata.RecoveredKey, recovery.RecoveredTimePoints);
            if (stackRecoveryMetadata is { } stack)
                AddRecoveryCounts("Annotation:ZStackRecovery", CameraStackRecoveryMetadata.XmlNamespace,
                    CameraStackRecoveryMetadata.PlannedKey, stack.PlannedSlices,
                    CameraStackRecoveryMetadata.RecoveredKey, stack.RecoveredSlices, stack.SourceTimepoint);
            if (sourceField is { } field)
            {
                const string id = "Annotation:SourceField";
                image.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", id)));
                annotations.Add(new XElement(Ome + "MapAnnotation", new XAttribute("ID", id),
                    new XAttribute("Namespace", CameraFieldSource.AnnotationNamespace), new XElement(Ome + "Value",
                        new XElement(Ome + "M", new XAttribute("K", "dataset"), field.Dataset),
                        new XElement(Ome + "M", new XAttribute("K", "row"), field.Row),
                        new XElement(Ome + "M", new XAttribute("K", "column"), field.Column),
                        new XElement(Ome + "M", new XAttribute("K", "pixelX"), field.PixelX),
                        new XElement(Ome + "M", new XAttribute("K", "pixelY"), field.PixelY),
                        field.OriginXMicrometers is double x ? new XElement(Ome + "M", new XAttribute("K", "originXMicrometers"), x) : null,
                        field.OriginYMicrometers is double y ? new XElement(Ome + "M", new XAttribute("K", "originYMicrometers"), y) : null)));
            }
            if (checksums != null)
                annotations.Add(CreateXmlAnnotation(image, "PlaneChecksums", CameraPlaneChecksums.XmlNamespace, checksums.ToJson()));
            if (pyramid != null)
                annotations.Add(CreateXmlAnnotation(image, "PyramidChecksums", CameraPyramidChecksums.XmlNamespace, pyramid.ToJson()));
            if (labelMetadata is { } labels)
            {
                AddRoiReferences(image, labels.Regions, labels.Annotations);
                annotations.Add(labels.Annotations);
                annotations.Add(EditableRoiAnnotation(image, editableRois, labels.Regions));
            }
            if (pyramid != null)
                annotations.Add(CameraTiffPyramidCalibration.Create(image, annotations, pyramid, nativePyramid));
            if (annotations.HasElements)
                ome.Add(annotations);
            if (labelMetadata is { } native)
                ome.Add(native.Regions);
            return OmeXmlDeclaration + ome.ToString(SaveOptions.DisableFormatting);

            void AddRecoveryCounts(string id, string annotationNamespace, string plannedKey, int planned, string savedKey, int saved,
                int? timepoint = null)
            {
                image.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", id)));
                annotations.Add(new XElement(Ome + "MapAnnotation", new XAttribute("ID", id),
                    new XAttribute("Namespace", annotationNamespace), new XElement(Ome + "Value",
                        new XElement(Ome + "M", new XAttribute("K", plannedKey), planned),
                        new XElement(Ome + "M", new XAttribute("K", savedKey), saved),
                        timepoint is int t ? new XElement(Ome + "M", new XAttribute("K", CameraStackRecoveryMetadata.TimepointKey), t) : null)));
            }

            void AddMeasurement(string id, string annotationNamespace, string key, double value)
            {
                image.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", id)));
                annotations.Add(new XElement(Ome + "MapAnnotation", new XAttribute("ID", id),
                    new XAttribute("Namespace", annotationNamespace),
                    new XElement(Ome + "Value", new XElement(Ome + "M", new XAttribute("K", key), value))));
            }
        }

        private static XElement CreateXmlAnnotation(XElement image, string name, XNamespace ns, string value)
        {
            XNamespace ome = image.Name.Namespace;
            string id = $"Annotation:{name}";
            image.Add(new XElement(ome + "AnnotationRef", new XAttribute("ID", id)));
            return new XElement(ome + "XMLAnnotation", new XAttribute("ID", id), new XAttribute("Namespace", ns.NamespaceName),
                new XElement(ome + "Value", new XElement(ns + name, value)));
        }

        private static string CreateFieldDescription(string path, CameraSeriesPreview source, CameraMosaicField field,
            CameraPixelLayout layout, CameraPlaneChecksums checksums, CameraPyramidChecksums? pyramid = null)
        {
            int channels = source.Channels.Count;
            var (pixelX, pixelY) = source.PixelSizeMicrometers;
            var origin = new Point3D(field.StageXMicrometers ?? double.NaN, field.StageYMicrometers ?? double.NaN,
                field.StageZMicrometers ?? double.NaN);
            var pixels = CreatePixels((field.PixelWidth, field.PixelHeight, 1, channels, 1), layout,
                (pixelX, pixelY, double.NaN), channels, c => source.Channels[c]);
            for (int c = 0; c < channels; c++)
            {
                double? exposure = field.ExposureSeconds is { } exposures && c < exposures.Length ? exposures[c] : null;
                AddPlaneMetadata(pixels, origin, 0, c, 0, exposure, null);
            }
            var sourceField = source.GetFieldSource(field);
            return CreateDescription(path, pixels, origin, sourceField.Describe(), checksums, pyramid,
                acquisitionStartUtc: field.AcquisitionStartUtc, requestedExposureMilliseconds: field.RequestedExposureMilliseconds,
                sourceField: sourceField);
        }

        private static XElement CreateImageElement(string path, XElement pixels, Point3D origin, string? description,
            DateTimeOffset? acquisitionStartUtc)
        {
            var stageLabel = new XElement(Ome + "StageLabel", new XAttribute("Name", "Camera stage"));
            AddLength(stageLabel, "X", origin.X);
            AddLength(stageLabel, "Y", origin.Y);
            AddLength(stageLabel, "Z", origin.Z);
            return new XElement(Ome + "Image", new XAttribute("ID", "Image:0"),
                new XAttribute("Name", Path.GetFileName(path)),
                acquisitionStartUtc is { } started ? new XElement(Ome + "AcquisitionDate", started) : null,
                description == null ? null : new XElement(Ome + "Description", description), stageLabel, pixels);
        }

        private static string CreateMosaicDescription(string path, XElement pixels, Point3D origin,
            string fieldLogRoot, int captured, CameraMosaicPlan plan, DateTimeOffset? acquisitionStartUtc, CancellationToken cancellationToken,
            CameraMosaicRoiData? editableRois, (IReadOnlyList<XElement> Regions, IReadOnlyList<XElement> Annotations) masks,
            CameraPyramidChecksums? pyramid = null, CameraPyramidResolution[]? nativePyramid = null)
        {
            const string annotationId = "Annotation:MosaicFields";
            int planned = plan.Grid.TileCount;
            string? description = captured < planned ? $"Partial slide scan. {captured} of {planned} fields acquired." : null;
            var image = CreateImageElement(path, pixels, origin, description, acquisitionStartUtc);
            image.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", annotationId)));
            var pyramidAnnotation = pyramid == null ? null
                : CreateXmlAnnotation(image, "PyramidChecksums", CameraPyramidChecksums.XmlNamespace, pyramid.ToJson());
            var spacing = ((double)pixels.Attribute("PhysicalSizeX")!, (double)pixels.Attribute("PhysicalSizeY")!);
            var (regions, roiAnnotations) = CombineRoisAndMasks(editableRois, masks, spacing, new(origin.X, origin.Y), cancellationToken);
            AddRoiReferences(image, regions, roiAnnotations);
            var calibration = pyramid == null ? null : CameraTiffPyramidCalibration.Create(image, null, pyramid, nativePyramid);
            var roiAnnotation = EditableRoiAnnotation(image, editableRois, regions);
            // Write one field at a time without building an XML tree for the complete capture log.
            var log = new XStreamingElement(MosaicFields + "MosaicFields",
                new XAttribute("capturedCount", captured), new XAttribute("plannedCount", planned),
                new XElement(MosaicFields + "Plan", plan.ToJson()),
                CameraZarr.ReadMosaicFields(fieldLogRoot, cancellationToken).Select(FieldElement));
            var metadata = new XStreamingElement(Ome + "OME", image, new XStreamingElement(Ome + "StructuredAnnotations",
                new XStreamingElement(Ome + "XMLAnnotation", new XAttribute("ID", annotationId),
                    new XAttribute("Namespace", MosaicFields.NamespaceName), new XStreamingElement(Ome + "Value", log)),
                pyramidAnnotation, calibration, roiAnnotation, roiAnnotations), regions);
            return OmeXmlDeclaration + metadata.ToString(SaveOptions.DisableFormatting);
        }

        private static XElement FieldElement(CameraMosaicField field)
        {
            var element = new XElement(MosaicFields + "Field",
                new XAttribute("row", field.Row), new XAttribute("column", field.Column),
                new XAttribute("pixelX", field.PixelX), new XAttribute("pixelY", field.PixelY),
                new XAttribute("pixelWidth", field.PixelWidth), new XAttribute("pixelHeight", field.PixelHeight));
            element.SetAttributeValue("stageXMicrometers", field.StageXMicrometers);
            element.SetAttributeValue("stageYMicrometers", field.StageYMicrometers);
            element.SetAttributeValue("stageZMicrometers", field.StageZMicrometers);
            element.SetAttributeValue("pixelSha256", field.PixelSha256);
            element.SetAttributeValue("acquisitionStartUtc", field.AcquisitionStartUtc);
            element.SetAttributeValue(RequestedExposureKey, field.RequestedExposureMilliseconds);
            for (int channel = 0; channel < field.ExposureSeconds.Length; channel++)
            {
                if (field.ExposureSeconds[channel] is double exposure)
                    element.Add(new XElement(MosaicFields + "Exposure", new XAttribute("channel", channel),
                        new XAttribute("seconds", exposure)));
            }
            return element;
        }

        private static void AddPlaneMetadata(XElement pixels, Plane? source, Point3D fallback, int z, int c, int t,
            bool includeTiming) => AddPlaneMetadata(pixels, source?.Location ?? fallback, z, c, t, source?.Exposure,
                source is CameraPlane camera ? camera.ElapsedSeconds : includeTiming ? source?.Delta : null);

        private static void AddPlaneMetadata(XElement pixels, Point3D position, int z, int c, int t,
            double? exposure, double? elapsed)
        {
            var plane = new XElement(Ome + "Plane",
                new XAttribute("TheZ", z), new XAttribute("TheC", c), new XAttribute("TheT", t));
            AddLength(plane, "PositionX", position.X);
            AddLength(plane, "PositionY", position.Y);
            AddLength(plane, "PositionZ", position.Z);
            if (exposure is > 0 and < double.PositiveInfinity)
            {
                plane.SetAttributeValue("ExposureTime", exposure);
                plane.SetAttributeValue("ExposureTimeUnit", "s");
            }
            if (elapsed is >= 0 and < double.PositiveInfinity)
            {
                plane.SetAttributeValue("DeltaT", elapsed);
                plane.SetAttributeValue("DeltaTUnit", "s");
            }
            pixels.Add(plane);
        }

        private static void AddLength(XElement element, string name, double value, bool mustBePositive = false)
        {
            if (!double.IsFinite(value) || (mustBePositive && value <= 0))
                return;
            element.SetAttributeValue(name, value);
            element.SetAttributeValue(name + "Unit", "µm");
        }
    }
}
