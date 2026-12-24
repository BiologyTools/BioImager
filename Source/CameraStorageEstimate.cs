using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using AForge;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace BioImager
{
    internal readonly record struct CameraFrameSize(int Width, int Height, int BytesPerPixel);
    internal readonly record struct CameraExportStorage(decimal OutputBytes, decimal PeakBytes)
    {
        internal bool BeforeCompression { get; init; }
    }
    internal readonly record struct CameraExportStorageEstimates(
        (CameraExportStorage Tiff, CameraExportStorage Zarr) Flat,
        (CameraExportStorage Tiff, CameraExportStorage Zarr) Pyramid)
    {
        internal CameraExportStorage? PreservedTiff { get; init; }
        internal CameraExportStorage? PreservedZarr { get; init; }
    }

    internal static class CameraStorageEstimate
    {
        internal static async Task<long> MeasureJsonBytesAsync(object value, JsonSerializerOptions? options, CancellationToken token)
        {
            using var counter = new ByteCountStream();
            await JsonSerializer.SerializeAsync(counter, value, options, token).ConfigureAwait(false);
            return counter.Length;
        }

        internal static CameraPyramidChecksums? MeasurePyramidLayout(IEnumerable<(int Width, int Height)> reduced, int timepoints,
            int planesPerTimepoint)
        {
            // All stored SHA-256 digests serialize to the same number of ASCII bytes.
            var planeDigests = Enumerable.Repeat(new string('0', 64), planesPerTimepoint).ToArray();
            var timeline = Enumerable.Repeat(planeDigests, timepoints).ToList();
            var levels = reduced.Select(size => new CameraPyramidChecksums.Level(size.Width, size.Height, timeline)).ToList();
            return levels.Count == 0 ? null : new(CameraPixelChecksum.Algorithm, levels);
        }

        internal static async Task<long> MeasureXmlBytesAsync(XElement xml, CancellationToken token)
        {
            using var counter = new ByteCountStream();
            await xml.SaveAsync(counter, SaveOptions.DisableFormatting, token).ConfigureAwait(false);
            return counter.Length;
        }

        internal static CameraExportStorage WithOutputAnnotations(CameraExportStorage image, decimal annotationBytes, bool flatTiffMosaic)
        {
            decimal output = image.OutputBytes + annotationBytes;
            // Flat TIFF mosaics write their description while the temporary base tiles still exist.
            decimal peak = flatTiffMosaic ? image.PeakBytes + annotationBytes : Math.Max(image.PeakBytes, output);
            return new(output, peak);
        }

        private sealed class ByteCountStream : Stream
        {
            private long length;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => length;
            public override long Position { get => length; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => length = checked(length + count);

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                length = checked(length + buffer.Length);
                return ValueTask.CompletedTask;
            }
        }

        internal static decimal ForSeries(CameraFrameSize camera, long frames, bool omeZarr, bool pyramidal,
            int? levelCount = null)
        {
            ValidateFrameSize(camera);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frames);
            if (levelCount is < 2)
                throw new ArgumentOutOfRangeException(nameof(levelCount), "A pyramid needs at least two levels.");

            int width = camera.Width;
            int height = camera.Height;
            decimal pixels;
            if (omeZarr)
            {
                pixels = CameraZarr.GetLevels(width, height, pyramidal, fullDepth: levelCount.HasValue)
                    .Take(levelCount ?? int.MaxValue)
                    .Sum(level => (decimal)ZarrChunkedPixels(level.SizeX, level.SizeY));
            }
            else
            {
                var reduced = pyramidal
                    ? CameraTiff.GetReducedSizes(width, height, fullDepth: levelCount.HasValue)
                        .Take(levelCount is int count ? count - 1 : int.MaxValue).ToArray()
                    : [];
                pixels = reduced.Length == 0 ? (decimal)width * height
                    : CameraTiff.TiledPixels(width, height)
                        + reduced.Sum(level => (decimal)CameraTiff.TiledPixels(level.Width, level.Height));
            }
            return pixels * camera.BytesPerPixel * frames;
        }

        internal static decimal ForStoredZarrLevels(IEnumerable<CameraPyramidResolution> levels, int bytesPerPixel, long frames) =>
            levels.Sum(level => (decimal)ZarrChunkedPixels(level.RasterSize.Width, level.RasterSize.Height)) * bytesPerPixel * frames;

        internal static decimal ForStoredTiffLevels(IEnumerable<CameraPyramidResolution> levels, int bytesPerPixel, long frames) =>
            levels.Sum(level => (decimal)CameraTiff.TiledPixels(level.RasterSize.Width, level.RasterSize.Height)) * bytesPerPixel * frames;

        internal static (decimal OutputBytes, decimal PeakBytes) ForSlideScans(CameraFrameSize camera,
            IEnumerable<(CameraScanGrid Grid, PointD FieldSize)> scans, bool omeZarr, bool pyramidal)
        {
            ValidateFrameSize(camera);
            decimal output = 0;
            decimal peak = 0;
            foreach (var (grid, fieldSize) in scans)
            {
                var (width, height) = grid.GetRasterSize(camera.Width, camera.Height,
                    fieldSize.X / camera.Width, fieldSize.Y / camera.Height);
                decimal bytesPerPixel = camera.BytesPerPixel;
                decimal scanBytes;
                decimal scanPeak;
                if (omeZarr)
                {
                    scanBytes = CameraZarr.GetLevels(width, height, pyramidal)
                        .Sum(level => ZarrChunkedPixels(level.SizeX, level.SizeY) * bytesPerPixel);
                    scanPeak = scanBytes;
                }
                else
                {
                    decimal staged = ZarrChunkedPixels(width, height) * bytesPerPixel;
                    var storage = ForTiffMosaic(new Size(width, height), bytesPerPixel, pyramidal, staged);
                    scanBytes = storage.OutputBytes;
                    // Camera scans retain the base Zarr until the finished TIFF is published.
                    scanPeak = scanBytes + staged;
                }
                peak = Math.Max(peak, output + scanPeak);
                output += scanBytes;
            }
            return (output, peak);
        }

        internal static CameraExportStorageEstimates ForMosaicExport(CameraFrameSize camera,
            CameraScanGrid grid, Size raster, int captured)
        {
            ValidateFrameSize(camera);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(captured);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(captured, grid.TileCount);

            int fullRows = captured / grid.Columns;
            int rowBottom = Math.Min(raster.Height, fullRows * camera.Height);
            var full = new Rectangle(0, 0, raster.Width, rowBottom);
            Rectangle partial = Rectangle.Empty;
            if (captured % grid.Columns != 0)
            {
                var (first, _) = grid.GetTile(fullRows * grid.Columns);
                var (last, _) = grid.GetTile(captured - 1);
                partial = Rectangle.FromLTRB(Math.Min(first, last) * camera.Width, rowBottom,
                    Math.Min(raster.Width, (Math.Max(first, last) + 1) * camera.Width),
                    Math.Min(raster.Height, (fullRows + 1) * camera.Height));
            }

            // A serpentine prefix occupies complete rows and at most one segment of the next row.
            decimal baseBytes = BytesAtLevel(raster.Width, raster.Height, 1);
            decimal zarrBytes = baseBytes;
            foreach (var level in CameraZarr.GetLevels(raster.Width, raster.Height, pyramidal: true).Skip(1))
                zarrBytes += BytesAtLevel(level.SizeX, level.SizeY, (int)level.Downsample);
            return new(
                (ForTiffMosaic(raster, camera.BytesPerPixel, pyramidal: false, baseBytes), new(baseBytes, baseBytes)),
                (ForTiffMosaic(raster, camera.BytesPerPixel, pyramidal: true, baseBytes), new(zarrBytes, zarrBytes)));

            decimal BytesAtLevel(int width, int height, int factor)
            {
                int chunkWidth = Math.Min(width, CameraZarr.ChunkSize);
                int chunkHeight = Math.Min(height, CameraZarr.ChunkSize);
                var completeChunks = Chunks(full);
                var partialChunks = Chunks(partial);
                decimal count = Area(completeChunks) + Area(partialChunks) - Area(Rectangle.Intersect(completeChunks, partialChunks));
                return count * chunkWidth * chunkHeight * camera.BytesPerPixel;

                Rectangle Chunks(Rectangle pixels)
                {
                    int left = CameraZarr.DivideRoundUp(pixels.Left, factor);
                    int top = CameraZarr.DivideRoundUp(pixels.Top, factor);
                    int right = CameraZarr.DivideRoundUp(pixels.Right, factor);
                    int bottom = CameraZarr.DivideRoundUp(pixels.Bottom, factor);
                    return left >= right || top >= bottom ? Rectangle.Empty : Rectangle.FromLTRB(left / chunkWidth,
                        top / chunkHeight, CameraZarr.DivideRoundUp(right, chunkWidth), CameraZarr.DivideRoundUp(bottom, chunkHeight));
                }

                static decimal Area(Rectangle bounds) => (decimal)bounds.Width * bounds.Height;
            }
        }

        private static CameraExportStorage ForTiffMosaic(Size raster, decimal bytesPerPixel, bool pyramidal, decimal stagedZarrBytes)
        {
            decimal baseBytes = CameraTiff.TiledPixels(raster.Width, raster.Height) * bytesPerPixel;
            decimal output = baseBytes;
            if (pyramidal)
                output += CameraTiff.GetReducedSizes(raster.Width, raster.Height)
                    .Sum(level => CameraTiff.TiledPixels(level.Width, level.Height) * bytesPerPixel);
            // The full-resolution TIFF and staged Zarr coexist until pyramid generation begins.
            return new(output, Math.Max(output, baseBytes + stagedZarrBytes));
        }

        internal static decimal ForPyramidRebuild(CameraFrameSize plane, long planes, decimal? storedZarrBytes = null)
        {
            ValidateFrameSize(plane);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(planes);
            decimal bytesPerPixelAcrossPlanes = (decimal)plane.BytesPerPixel * planes;
            if (storedZarrBytes is decimal stored)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(stored);
                var reduced = CameraZarr.GetLevels(plane.Width, plane.Height, pyramidal: true).Skip(1);
                return stored + reduced.Sum(level => (decimal)ZarrChunkedPixels(level.SizeX, level.SizeY)) * bytesPerPixelAcrossPlanes;
            }

            decimal tiledPixels = CameraTiff.TiledPixels(plane.Width, plane.Height) + CameraTiff.GetReducedSizes(plane.Width, plane.Height)
                .Sum(level => (decimal)CameraTiff.TiledPixels(level.Width, level.Height));
            return tiledPixels * bytesPerPixelAcrossPlanes;
        }

        private static long ZarrChunkedPixels(int width, int height)
        {
            // ZarrNET caps the chunk shape to the extent of each resolution level.
            int chunkWidth = Math.Min(width, CameraZarr.ChunkSize);
            int chunkHeight = Math.Min(height, CameraZarr.ChunkSize);
            return (1L + (width - 1) / chunkWidth) * chunkWidth * (1L + (height - 1) / chunkHeight) * chunkHeight;
        }

        private static void ValidateFrameSize(CameraFrameSize camera)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(camera.Width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(camera.Height);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(camera.BytesPerPixel);
        }

        internal static string FormatBytes(decimal bytes)
        {
            string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
            int unit = 0;
            while (bytes >= 1024 && unit < units.Length - 1)
            {
                bytes /= 1024;
                unit++;
            }
            return unit == 0 ? $"{bytes:N0} B" : $"{bytes:N1} {units[unit]}";
        }

        internal static ulong? AvailableBytes(string destination)
        {
            if (string.IsNullOrWhiteSpace(destination))
                return null;
            try
            {
                DirectoryInfo? directory = new(Path.GetFullPath(destination));
                while (directory != null && !directory.Exists)
                    directory = directory.Parent;
                if (directory == null)
                    return null;

                string path = directory.FullName;
                if (!Path.EndsInDirectorySeparator(path))
                    path += Path.DirectorySeparatorChar;
                return GetDiskFreeSpaceEx(path, out ulong available, out _, out _) ? available : null;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
    }
}
