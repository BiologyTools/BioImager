#nullable enable

using AForge;
using BioLib;
using System.Windows.Forms;

namespace BioImager;

/// <summary>Lossless disk snapshots for commands that modify an in-memory image.</summary>
internal sealed class ImageCommandHistory : IDisposable
{
    private readonly BioImage image;
    private readonly string description;
    private readonly IDisposable commandLock;
    private PixelSnapshot? before;

    internal ImageCommandHistory(BioImage image, string description)
    {
        this.image = image;
        this.description = description;
        App.tools?.FinishAnnotationGesture();
        before = new PixelSnapshot(image);
        commandLock = AnnotationHistory.For(image).LockCommand();
    }

    internal void Complete()
    {
        var previous = before ?? throw new InvalidOperationException("The command has already completed.");
        var after = new PixelSnapshot(image);
        AnnotationHistory.For(image).Add(new PixelEdit(description, image, previous, after));
        before = null;
    }

    public void Dispose()
    {
        try
        {
            // A failed command must not leave a partially processed stack behind.
            if (before is { } snapshot)
            {
                before = null;
                try { snapshot.Restore(image); }
                finally { snapshot.Dispose(); }
            }
        }
        finally { commandLock.Dispose(); }
    }

    internal static void Run(BioImage? image, string description, System.Action action)
    {
        if (image == null)
            return;
        try
        {
            using var command = new ImageCommandHistory(image, description);
            action();
            command.Complete();
        }
        catch (Exception error)
        {
            ReportError(error);
        }
        finally { ImageView.RefreshAnnotationHistory(image, pixelsChanged: true); }
    }

    internal static void ReportError(Exception error)
    {
        Console.Error.WriteLine(error);
        MessageBox.Show(App.tabsView, error.Message, "Image command failed",
            MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private sealed record PixelEdit(string Description, BioImage Image, PixelSnapshot Before, PixelSnapshot After)
        : AnnotationHistory.IEdit
    {
        public IReadOnlyList<BioImage> Images => [Image];
        public DocumentChange ChangeKind => DocumentChange.All;
        public long StorageBytes => Before.Length + After.Length;
        public bool Undo() { Before.Restore(Image); ImageView.RefreshAnnotationHistory(Image, true); return true; }
        public bool Redo() { After.Restore(Image); ImageView.RefreshAnnotationHistory(Image, true); return true; }
        public void Dispose() { Before.Dispose(); After.Dispose(); }
    }

    private sealed class PixelSnapshot : IDisposable
    {
        private readonly string path = Path.Combine(Path.GetTempPath(), $"BioImager-undo-{Guid.NewGuid():N}.bin");
        private readonly PlaneInfo[] planes;
        private readonly Channel[] channels;
        private readonly Resolution[] resolutions;
        private readonly int[,,] coordinates;
        private readonly int sizeZ, sizeC, sizeT;
        private readonly BioImage.Order order;
        private readonly int[] rgb;
        private readonly VolumeD volume;
        private readonly bool littleEndian;
        private readonly AnnotationHistory.Snapshot annotations;
        internal long Length { get; }

        internal PixelSnapshot(BioImage image)
        {
            channels = image.Channels.Select(CopyChannel).ToArray();
            resolutions = image.Resolutions.Select(resolution => resolution.Copy()).ToArray();
            coordinates = (int[,,])image.Coords.Clone();
            sizeZ = image.SizeZ;
            sizeC = image.SizeC;
            sizeT = image.SizeT;
            order = image.StackOrder;
            rgb = (int[])image.rgbChannels.Clone();
            volume = image.Volume;
            littleEndian = image.littleEndian;
            annotations = AnnotationHistory.Snapshot.Capture(image);
            planes = image.Buffers.Select(buffer => new PlaneInfo(buffer.SizeX, buffer.SizeY,
                buffer.PixelFormat, buffer.Coordinate, buffer.ID, buffer.Plane, buffer.LittleEndian,
                buffer.Bytes.Length)).ToArray();
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                foreach (var buffer in image.Buffers)
                    stream.Write(buffer.Bytes);
                Length = stream.Length;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Restore(BioImage image)
        {
            var buffers = new List<AForge.Bitmap>();
            try
            {
                using var stream = File.OpenRead(path);
                foreach (var plane in planes)
                {
                    var bytes = new byte[plane.Length];
                    stream.ReadExactly(bytes);
                    buffers.Add(new AForge.Bitmap(plane.Width, plane.Height, plane.Format, bytes,
                        plane.Coordinate, plane.Id) { Plane = plane.Plane!, LittleEndian = plane.LittleEndian });
                }
            }
            catch
            {
                foreach (var buffer in buffers)
                    buffer.Dispose();
                throw;
            }
            var oldBuffers = image.Buffers;
            image.Buffers = buffers;
            image.Channels = channels.Select(CopyChannel).ToList();
            image.Resolutions = resolutions.Select(resolution => resolution.Copy()).ToList();
            image.UpdateCoords(sizeZ, sizeC, sizeT);
            image.Coords = (int[,,])coordinates.Clone();
            image.StackOrder = order;
            image.Coordinate = new ZCT(Math.Clamp(image.Coordinate.Z, 0, Math.Max(0, sizeZ - 1)),
                Math.Clamp(image.Coordinate.C, 0, Math.Max(0, sizeC - 1)),
                Math.Clamp(image.Coordinate.T, 0, Math.Max(0, sizeT - 1)));
            image.rgbChannels = (int[])rgb.Clone();
            image.Volume = volume;
            image.littleEndian = littleEndian;
            image.Statistics = null!;
            annotations.Restore(image);
            foreach (var buffer in oldBuffers)
                buffer.Dispose();
        }

        public void Dispose()
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine($"Unable to remove an Undo snapshot: {error.Message}"); }
            GC.SuppressFinalize(this);
        }

        ~PixelSnapshot() => Dispose();

        private static Channel CopyChannel(Channel channel)
        {
            var copy = channel.Copy();
            copy.range = channel.range.ToArray();
            return copy;
        }

        private sealed record PlaneInfo(int Width, int Height, PixelFormat Format, ZCT Coordinate,
            string Id, Plane? Plane, bool LittleEndian, int Length);
    }
}
