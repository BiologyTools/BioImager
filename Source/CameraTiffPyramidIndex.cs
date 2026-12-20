using System.Buffers.Binary;
using System.Text;
using BitMiracle.LibTiff.Classic;

namespace BioImager
{
    // LibTiff.NET 2.4.660 can corrupt the SubIFD offsets it patches while writing pixel data.
    // Only the private staging file is edited here. The emitted image and compression tags stay intact.
    internal static class CameraTiffPyramidIndex
    {
        internal const string CheckpointFileName = "camera-tiff-directories.bin";
        private const uint CheckpointMagic = 0x31444649; // IFD1
        private readonly record struct DirectoryFields(long NextPointer, long PyramidSlot, long SubIfdInsertion, long Description);

        internal static List<long> ReadBaseDirectoryOffsets(string path, bool bigEndian)
        {
            // LibTiff.NET returns a signed 16-bit directory count. Walk the primary chain without decoding pixels.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new BinaryReader(stream);
            bool big = ReadHeader(reader, bigEndian);
            var offsets = new List<long>();
            var visited = new HashSet<long>();
            long next = ReadOffset(reader, big, bigEndian);
            while (next != 0)
            {
                if (!visited.Add(next))
                    throw new InvalidDataException("The TIFF image directories contain a cycle.");
                offsets.Add(next);
                stream.Position = ReadDirectory(reader, next, stream.Length, big, inspectTags: false, bigEndian).NextPointer;
                next = ReadOffset(reader, big, bigEndian);
            }
            return offsets;
        }

        internal static IEnumerable<long> ReadCommittedDirectoryOffsets(string path, long skip, long count, long committedLength,
            CancellationToken token)
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            bool big = ReadHeader(reader);
            long next = ReadOffset(reader, big);
            if (stream.Length < committedLength)
                throw new InvalidDataException("The staged TIFF ends before the pending slice checkpoint.");
            long previous = 0;
            long end = checked(skip + count);
            for (long directory = 0; directory < end; directory++)
            {
                token.ThrowIfCancellationRequested();
                if (next <= previous)
                    throw new InvalidDataException("The staged TIFF has an invalid directory chain before the pending slice checkpoint.");
                long offset = next;
                var fields = ReadDirectory(reader, offset, committedLength, big, inspectTags: false);
                stream.Position = fields.NextPointer;
                next = ReadOffset(reader, big);
                previous = offset;
                if (directory >= skip)
                    yield return offset;
            }
        }

        internal static void SaveDirectoryCheckpoint(string path, string checkpoint, long directories, long retainedLength,
            CancellationToken cancellationToken)
        {
            // Snapshot only the IFD tables and their links before finalization edits them in place.
            string pending = checkpoint + ".tmp";
            using (var stream = File.OpenRead(path))
            using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
            using (var output = new BinaryWriter(new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                bool big = ReadHeader(reader);
                if (retainedLength > stream.Length)
                    throw new InvalidDataException("The staged TIFF ends before the checkpoint.");
                long offset = ReadOffset(reader, big);
                output.Write(CheckpointMagic);
                output.Write(retainedLength);
                output.Write(directories);
                var buffer = new byte[16 * 1024];
                long previousEnd = 0;
                for (long directory = 0; directory < directories; directory++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (offset < previousEnd)
                        throw new InvalidDataException("The staged TIFF contains overlapping image directories.");
                    var fields = ReadDirectory(reader, offset, retainedLength, big, inspectTags: false);
                    previousEnd = fields.NextPointer + (big ? 8 : 4);
                    output.Write(offset);
                    output.Write(previousEnd - offset);
                    stream.Position = offset;
                    CopyBytes(stream, output.BaseStream, previousEnd - offset, buffer, cancellationToken);
                    stream.Position = fields.NextPointer;
                    offset = ReadOffset(reader, big);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, checkpoint);
        }

        internal static void RestoreDirectoryCheckpoint(string path, string checkpoint, long directories, long retainedLength,
            CancellationToken cancellationToken)
        {
            if ((File.GetAttributes(checkpoint) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The TIFF directory checkpoint is a linked file.");
            using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var header = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            using var backup = new BinaryReader(File.OpenRead(checkpoint));
            bool big = ReadHeader(header);
            if (backup.ReadUInt32() != CheckpointMagic || backup.ReadInt64() != retainedLength || backup.ReadInt64() != directories ||
                stream.Length != retainedLength)
                throw new InvalidDataException("The TIFF directory checkpoint does not match the saved time points.");
            int entrySize = big ? 20 : 12, overhead = big ? 16 : 6;
            var buffer = new byte[16 * 1024];
            long previousEnd = big ? 16 : 8;
            for (long directory = 0; directory < directories; directory++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long offset = backup.ReadInt64(), bytes = backup.ReadInt64();
                if (offset < previousEnd || bytes < overhead + entrySize || (bytes - overhead) % entrySize != 0 || bytes > retainedLength - offset)
                    throw new InvalidDataException("A saved TIFF directory is outside the checkpoint.");
                stream.Position = offset;
                CopyBytes(backup.BaseStream, stream, bytes, buffer, cancellationToken);
                previousEnd = offset + bytes;
            }
            if (backup.BaseStream.Position != backup.BaseStream.Length)
                throw new InvalidDataException("The TIFF directory checkpoint contains unexpected data.");
        }

        private static void CopyBytes(Stream input, Stream output, long length, byte[] buffer, CancellationToken cancellationToken)
        {
            for (long remaining = length; remaining > 0;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var block = buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length));
                input.ReadExactly(block);
                output.Write(block);
                remaining -= block.Length;
            }
        }

        internal static void WriteDescription(string path, string description)
        {
            // Rewriting the first directory with LibTiff.NET can invalidate a flat BigTIFF header.
            using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            bool big = ReadHeader(reader);
            var first = ReadDirectory(reader, ReadOffset(reader, big), stream.Length, big, inspectTags: true);
            WriteDescription(writer, first.Description, big, description);
        }

        internal static long MeasureRecoveredLength(string path, long committedBytes, long pages, int reducedLevels, int descriptionBytes)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The time-lapse TIFF is a linked file.");
            using var stream = File.OpenRead(path);
            if (stream.Length < committedBytes)
                throw new InvalidDataException("The staged TIFF ends before the checkpoint.");
            using var reader = new BinaryReader(stream);
            int offsetBytes = ReadHeader(reader) ? 8 : 4;
            long firstAppend = AlignedOffset(committedBytes, offsetBytes);
            long subIfdBytes = reducedLevels > 1 ? checked(pages * reducedLevels * offsetBytes) : 0;
            return checked(firstAppend + subIfdBytes + descriptionBytes + 1);
        }

        internal static void TrimTrailingDirectories(string path, long retainedDirectories, long retainedLength,
            CancellationToken cancellationToken, bool interruptedWrite = false)
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            bool big = ReadHeader(reader);
            long next = ReadOffset(reader, big);
            long lastPointer = 0;
            long previousDirectory = 0;
            if (retainedLength > stream.Length)
                throw new InvalidDataException("The staged TIFF ends before the checkpoint.");
            for (long directory = 0; directory < retainedDirectories; directory++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (interruptedWrite && next <= previousDirectory)
                    throw new InvalidDataException("The staged TIFF contains an invalid directory chain before the checkpoint.");
                lastPointer = ReadDirectory(reader, next, retainedLength, big, inspectTags: false).NextPointer;
                previousDirectory = next;
                stream.Position = lastPointer;
                next = ReadOffset(reader, big);
            }
            // An abrupt exit can leave the successor of the last committed directory missing or corrupt.
            if (lastPointer == 0 || (!interruptedWrite && (next < retainedLength || next >= stream.Length)))
                throw new InvalidDataException("The staged TIFF has an invalid time-point boundary.");
            stream.Position = lastPointer;
            WriteOffset(writer, big, 0);
            stream.SetLength(retainedLength);
        }

        internal static void Attach(string path, int pages, int reducedLevels, CancellationToken cancellationToken,
            bool basesFirst = false, Action<long>? pageIndexed = null)
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            bool big = ReadHeader(reader);
            long originalLength = stream.Length;
            long next = ReadOffset(reader, big);
            DirectoryFields[]? baseFields = null;
            if (basesFirst)
            {
                // Mosaics write every full-resolution channel before appending their reductions.
                baseFields = new DirectoryFields[pages];
                for (int page = 0; page < pages; page++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    baseFields[page] = ReadDirectory(reader, next, originalLength, big, inspectTags: true);
                    stream.Position = baseFields[page].NextPointer;
                    next = ReadOffset(reader, big);
                }
            }
            var reduced = new long[reducedLevels];
            for (int page = 0; page < pages; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fields = baseFields?[page] ?? ReadDirectory(reader, next, originalLength, big, inspectTags: true);
                if (!basesFirst)
                {
                    stream.Position = fields.NextPointer;
                    next = ReadOffset(reader, big);
                }
                for (int level = 0; level < reduced.Length; level++)
                {
                    reduced[level] = next;
                    long nextPointer = ReadDirectory(reader, next, originalLength, big, inspectTags: false).NextPointer;
                    stream.Position = nextPointer;
                    next = ReadOffset(reader, big);
                    // The reduced IFDs belong to this page's SubIFD array, outside the primary page chain.
                    stream.Position = nextPointer;
                    WriteOffset(writer, big, 0);
                }

                long subIfdValue = reduced[0];
                if (reduced.Length > 1)
                {
                    subIfdValue = AlignEnd(stream, big);
                    foreach (long offset in reduced)
                        WriteOffset(writer, big, offset);
                }
                ReplacePyramidEntry(reader, writer, fields, big, reduced.Length, subIfdValue);

                if (!basesFirst || page == pages - 1)
                {
                    stream.Position = fields.NextPointer;
                    WriteOffset(writer, big, basesFirst ? 0 : next);
                }
                pageIndexed?.Invoke(1);
            }
            if (next != 0)
                throw new InvalidDataException("The staged TIFF contains unexpected image directories.");
        }

        private static void ReplacePyramidEntry(BinaryReader reader, BinaryWriter writer, DirectoryFields fields,
            bool big, int count, long value)
        {
            if (fields.PyramidSlot == 0 || fields.PyramidSlot >= fields.SubIfdInsertion)
                throw new InvalidDataException("A staged TIFF page has no reserved pyramid entry.");

            var stream = reader.BaseStream;
            stream.Position = fields.PyramidSlot + 2;
            if ((TiffType)reader.ReadUInt16() != TiffType.LONG || ReadOffset(reader, big) != 1 || reader.ReadUInt32() != 0)
                throw new InvalidDataException("The reserved TIFF pyramid entry is invalid.");

            // Move the intervening entries to keep the tags sorted without changing the directory size.
            int entryBytes = big ? 20 : 12;
            stream.Position = fields.PyramidSlot + entryBytes;
            var entries = new byte[checked((int)(fields.SubIfdInsertion - stream.Position))];
            stream.ReadExactly(entries);
            if (fields.SubIfdInsertion < fields.NextPointer && (TiffTag)reader.ReadUInt16() == TiffTag.SUBIFD)
                throw new InvalidDataException("A staged TIFF page already has a SubIFD entry.");

            stream.Position = fields.PyramidSlot;
            writer.Write(entries);
            writer.Write((ushort)TiffTag.SUBIFD);
            writer.Write((ushort)(big ? TiffType.IFD8 : TiffType.LONG));
            WriteOffset(writer, big, count);
            WriteOffset(writer, big, value);
        }

        private static void WriteDescription(BinaryWriter writer, long entry, bool big, string description)
        {
            if (entry == 0)
                throw new InvalidDataException("The staged TIFF has no image-description entry.");
            long xmlOffset = AlignEnd(writer.BaseStream, big);
            byte[] xml = Encoding.UTF8.GetBytes(description);
            writer.Write(xml);
            writer.Write((byte)0);
            WriteEntry(writer, entry, big, xml.LongLength + 1, xmlOffset);
        }

        private static long AlignEnd(Stream stream, bool big)
        {
            int offsetBytes = big ? 8 : 4;
            long aligned = AlignedOffset(stream.Length, offsetBytes);
            stream.Position = aligned;
            return aligned;
        }

        private static long AlignedOffset(long length, int offsetBytes) => checked((length + offsetBytes - 1) & ~(offsetBytes - 1L));

        private static void WriteEntry(BinaryWriter writer, long entry, bool big, long count, long value)
        {
            writer.BaseStream.Position = entry + 4; // Tag and type precede count and value.
            WriteOffset(writer, big, count);
            WriteOffset(writer, big, value);
        }

        private static bool ReadHeader(BinaryReader reader, bool bigEndian = false)
        {
            if (reader.ReadUInt16() != (bigEndian ? 0x4D4D : 0x4949))
                throw new InvalidDataException("The TIFF byte order is invalid or unexpected.");
            bool big = ReadUInt16(reader, bigEndian) switch
            {
                42 => false,
                43 => true,
                _ => throw new InvalidDataException("The staged file has an invalid TIFF header.")
            };
            if (big && (ReadUInt16(reader, bigEndian) != 8 || reader.ReadUInt16() != 0))
                throw new InvalidDataException("The staged file has an invalid BigTIFF offset size.");
            return big;
        }

        private static ushort ReadUInt16(BinaryReader reader, bool bigEndian)
        {
            ushort value = reader.ReadUInt16();
            return bigEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        }

        private static long ReadOffset(BinaryReader reader, bool big, bool bigEndian = false)
        {
            if (big)
            {
                long offset = reader.ReadInt64();
                return bigEndian ? BinaryPrimitives.ReverseEndianness(offset) : offset;
            }

            uint offset32 = reader.ReadUInt32();
            return bigEndian ? BinaryPrimitives.ReverseEndianness(offset32) : offset32;
        }

        private static void WriteOffset(BinaryWriter writer, bool big, long value)
        {
            if (big)
                writer.Write(value);
            else
                writer.Write(checked((uint)value));
        }

        private static DirectoryFields ReadDirectory(BinaryReader reader, long offset, long limit, bool big, bool inspectTags,
            bool bigEndian = false)
        {
            var stream = reader.BaseStream;
            int offsetBytes = big ? 8 : 4;
            int countBytes = big ? 8 : 2;
            int entryBytes = 4 + 2 * offsetBytes;
            if (offset <= 0 || offset > limit - countBytes - offsetBytes)
                throw new InvalidDataException("A staged TIFF directory offset is out of bounds.");
            stream.Position = offset;
            long count = big ? ReadOffset(reader, big, bigEndian) : ReadUInt16(reader, bigEndian);
            long entries = offset + countBytes;
            if (count < 1 || count > (limit - entries - offsetBytes) / entryBytes)
                throw new InvalidDataException("A staged TIFF directory has an invalid entry count.");
            long nextPointer = entries + count * entryBytes;
            long pyramidSlot = 0, subIfdInsertion = nextPointer, imageDescription = 0;
            if (inspectTags)
            {
                for (long entry = entries; entry < nextPointer; entry += entryBytes)
                {
                    stream.Position = entry;
                    var tag = (TiffTag)ReadUInt16(reader, bigEndian);
                    if (tag == TiffTag.SUBFILETYPE)
                        pyramidSlot = entry;
                    else if (tag == TiffTag.IMAGEDESCRIPTION)
                        imageDescription = entry;
                    if (subIfdInsertion == nextPointer && tag >= TiffTag.SUBIFD)
                        subIfdInsertion = entry;
                }
            }
            return new DirectoryFields(nextPointer, pyramidSlot, subIfdInsertion, imageDescription);
        }
    }
}
