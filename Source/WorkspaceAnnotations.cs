#nullable enable

using System.IO.Compression;
using System.Text.Json;
using AForge;
using BioLib;

namespace BioImager;

/// <summary>Versioned, lossless annotation files, separate from microscopy image data.</summary>
internal static class AnnotationArchive
{
    internal static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };
    internal sealed record Source(string Path, int Series, int Width, int Height, int Z, int C, int T,
        long? Length, DateTime? ModifiedUtc, string? MetadataHash = null)
    {
        internal static Source Capture(BioImage image, string path)
        {
            if (IsRemote(path)) return new(path, image.series, image.SizeX, image.SizeY, image.SizeZ, image.SizeC, image.SizeT, null, null);
            var file = new FileInfo(path);
            return new(path, image.series, image.SizeX, image.SizeY, image.SizeZ, image.SizeC, image.SizeT,
                file.Exists ? file.Length : null, file.Exists ? file.LastWriteTimeUtc : null, Directory.Exists(path) ? HashMetadata(path) : null);
        }
        internal void Validate(BioImage image)
        {
            if (Width != image.SizeX || Height != image.SizeY || Z != image.SizeZ || C != image.SizeC || T != image.SizeT)
                throw new InvalidDataException("The image dimensions have changed since these annotations were saved.");
        }
        internal void ValidateFile()
        {
            if (MetadataHash != null && (!Directory.Exists(Path) || HashMetadata(Path) != MetadataHash))
                throw new InvalidDataException("The source image metadata has changed since the session was saved.");
            if (!Length.HasValue) return;
            var file = new FileInfo(Path);
            if (Length.HasValue && (!file.Exists || file.Length != Length || file.LastWriteTimeUtc != ModifiedUtc))
                throw new InvalidDataException("The source image has changed since the session was saved.");
        }
        private static string HashMetadata(string directory)
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            foreach (string name in new[] { ".zattrs", ".zgroup", "zarr.json", "0/.zarray", "0/zarr.json" })
            {
                string path = System.IO.Path.Combine(directory, name);
                if (!File.Exists(path)) continue;
                hash.AppendData(System.Text.Encoding.UTF8.GetBytes(name));
                hash.AppendData(File.ReadAllBytes(path));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }
    internal static bool IsRemote(string path) => Uri.TryCreate(path, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" or "s3";
    internal sealed record MaskData(int Width, int Height, double PixelX, double PixelY, byte[] Values);
    internal sealed record Item(AnnotationHistory.Metadata Properties, PointD[] Points, bool Selected,
        int[] SelectedPoints, MaskData? Mask);
    internal sealed record Document(int Version, Source Source, Item[] Annotations)
    {
        internal void Apply(BioImage image)
        {
            if (Version != 1 || Annotations == null || Source == null)
                throw new InvalidDataException("Unsupported annotation recovery file.");
            Source.Validate(image);
            // Validate and construct everything before replacing any live annotations.
            var restored = Annotations.Select(Restore).ToArray();
            image.Annotations.Clear();
            image.Annotations.AddRange(restored);
        }
    }

    internal static Document Capture(BioImage image, string source) => new(1, Source.Capture(image, source),
        image.Annotations.Select(roi =>
        {
            var state = AnnotationHistory.State.Capture(roi);
            MaskData? data = null;
            if (roi.roiMask is { } mask)
            {
                var values = new byte[checked(mask.Width * mask.Height * sizeof(float))];
                for (int y = 0; y < mask.Height; y++)
                    for (int x = 0; x < mask.Width; x++)
                        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(
                            values.AsSpan((y * mask.Width + x) * sizeof(float), sizeof(float)), mask.GetValue(x, y));
                data = new(mask.Width, mask.Height, mask.PhysicalSizeX, mask.PhysicalSizeY, values);
            }
            return new Item(state.Data with { Mask = null }, state.Points, state.Selected, state.SelectedPoints, data);
        }).ToArray());

    private static ROI Restore(Item item)
    {
        if (item?.Properties == null || item.Points == null || item.SelectedPoints == null ||
            !Enum.IsDefined(item.Properties.Type) || !Enum.IsDefined(item.Properties.Space) ||
            item.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)) ||
            item.SelectedPoints.Any(index => index < 0 || index >= item.Points.Length) ||
            !double.IsFinite(item.Properties.Bounds.X) || !double.IsFinite(item.Properties.Bounds.Y) ||
            !double.IsFinite(item.Properties.Bounds.W) || !double.IsFinite(item.Properties.Bounds.H) ||
            item.Properties.Text == null)
            throw new InvalidDataException("Invalid annotation in recovery file.");
        ROI.Mask? mask = null;
        if (item.Mask is { } data)
        {
            if (data.Width <= 0 || data.Height <= 0 || !(data.PixelX > 0) || !(data.PixelY > 0) ||
                !double.IsFinite(data.PixelX) || !double.IsFinite(data.PixelY) || data.Values == null ||
                (long)data.Width * data.Height > int.MaxValue / sizeof(float) ||
                (long)data.Width * data.Height * sizeof(float) != data.Values.Length)
                throw new InvalidDataException("Invalid mask in recovery file.");
            var values = new float[data.Values.Length / sizeof(float)];
            for (int i = 0; i < values.Length; i++)
                values[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(data.Values.AsSpan(i * sizeof(float), sizeof(float)));
            // BioLib's float constructor always crops. Keep the two corners occupied
            // during construction, then restore their exact values through float storage.
            float first = values[0], last = values[^1];
            if (!(values[0] > 0)) values[0] = float.Epsilon;
            if (!(values[^1] > 0)) values[^1] = float.Epsilon;
            mask = new ROI.Mask(values, data.Width, data.Height, data.PixelX, data.PixelY, 0, 0, useFloatStorage: true);
            mask.SetValue(0, 0, first);
            mask.SetValue(data.Width - 1, data.Height - 1, last);
        }
        if (item.Properties.Type == ROI.Type.Mask && mask == null)
            throw new InvalidDataException("A recovered mask is missing its pixels.");
        var roi = new ROI();
        new AnnotationHistory.State(roi, item.Properties with { Mask = mask }, item.Points,
            item.Selected, item.SelectedPoints).Restore();
        return roi;
    }

    internal static void Write(string path, Document document) => AtomicFile.Write(path, stream =>
    {
        using var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
        JsonSerializer.Serialize(gzip, document, JsonOptions);
    });
    internal static Document Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        var document = JsonSerializer.Deserialize<Document>(gzip, JsonOptions);
        return document is { Version: 1, Source: not null, Annotations: not null } ? document
            : throw new InvalidDataException("Unsupported annotation recovery file.");
    }
}

internal static class AtomicFile
{
    internal static void Write(string path, Action<Stream> write)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

