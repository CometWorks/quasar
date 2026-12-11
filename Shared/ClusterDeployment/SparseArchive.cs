using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Quasar.ClusterDeployment;

/// <summary>SE-2651: a Host snapshot archive sent without the files the receiver already has. A backup keeps every
/// file of a cluster once, by its SHA-256, and most files of a runtime are the same from one backup to the next, so
/// sending the whole archive each time costs an hour over a slow link to a region host.
/// <para>The Host lists the archive's larger files in archive order (<see cref="WriteIndex"/>: SHA-256 and size
/// each, from the snapshot's manifest). The receiver answers with one bit per file, set for those it has
/// (<see cref="Omit"/>). The Host then sends the archive as frames (<see cref="WriteSparse"/>): the bytes as they are,
/// and for each omitted file only its SHA-256 and size. <see cref="Reader"/> puts the receiver's copies back in, so what
/// comes out is the archive byte for byte, and its SHA-256 is checked as for a whole download.</para></summary>
internal static class SparseArchive
{
    /// <summary>Smaller files are sent as they are: the backup store keeps them inside the archive's skeleton.</summary>
    internal const int InlineBytes = 4096;
    internal const int IndexRecordBytes = 40;
    private const byte Raw = 1,
        Object = 2,
        Deflated = 3;

    /// <summary>A file of the archive that may be left out: where its bytes are, and what they are.</summary>
    internal readonly record struct Candidate(long DataOffset, long Size, string Sha256);

    /// <summary>The archive's regular files of at least <see cref="InlineBytes"/> whose hash
    /// <paramref name="hashOf"/> knows by entry name, in archive order. Stops at the first block that is no tar
    /// header: what follows is sent as it is.</summary>
    internal static List<Candidate> Candidates(Stream archive, Func<string, string?> hashOf)
    {
        var found = new List<Candidate>();
        byte[] header = new byte[512];
        long position = 0;
        long? paxSize = null;
        string? paxPath = null;
        while (true)
        {
            archive.Position = position;
            if (
                archive.ReadAtLeast(header, header.Length, throwOnEndOfStream: false)
                < header.Length
            )
                break;
            if (header.All(b => b == 0) || !TryParse(header, out char type, out long size))
                break;
            size = paxSize ?? size;
            string name = paxPath ?? EntryName(header);
            paxSize = null;
            paxPath = null;
            long data = position + header.Length;
            position = data + (size + 511) / 512 * 512;
            if (type is 'x' or 'g' or 'L' or 'K')
            {
                if (type == 'x' && size <= 1 << 20)
                {
                    byte[] records = new byte[size];
                    archive.ReadExactly(records);
                    (paxSize, paxPath) = (PaxSize(records), PaxRecord(records, "path"));
                }
                continue;
            }
            if (
                type is '0' or '\0' or '7'
                && size >= InlineBytes
                && hashOf(name) is { Length: 64 } sha
                && data + size <= archive.Length
            )
                found.Add(new(data, size, sha.ToLowerInvariant()));
        }
        return found;
    }

    internal static void WriteIndex(IReadOnlyList<Candidate> candidates, Stream output)
    {
        byte[] record = new byte[IndexRecordBytes];
        foreach (var candidate in candidates)
        {
            Convert.FromHexString(candidate.Sha256, record, out _, out _);
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(32), candidate.Size);
            output.Write(record);
        }
    }

    internal static (string Sha256, long Size)[] ReadIndex(ReadOnlySpan<byte> index)
    {
        if (index.Length % IndexRecordBytes != 0)
            throw new InvalidDataException("The snapshot index is cut off.");
        var files = new (string, long)[index.Length / IndexRecordBytes];
        for (int i = 0; i < files.Length; i++)
        {
            var record = index.Slice(i * IndexRecordBytes, IndexRecordBytes);
            files[i] = (
                Convert.ToHexString(record[..32]).ToLowerInvariant(),
                BinaryPrimitives.ReadInt64LittleEndian(record[32..])
            );
        }
        return files;
    }

    /// <summary>One bit per file of the index, set for those <paramref name="has"/> says the receiver holds.</summary>
    internal static byte[] Omit((string Sha256, long Size)[] index, Func<string, bool> has)
    {
        byte[] bits = new byte[(index.Length + 7) / 8];
        for (int i = 0; i < index.Length; i++)
            if (has(index[i].Sha256))
                bits[i / 8] |= (byte)(1 << (i % 8));
        return bits;
    }

    /// <summary>The archive as frames, without the bytes of the candidates whose bit is set in
    /// <paramref name="omit"/>. What lies between the candidates (tar headers, small files, padding) is sent
    /// deflated: it is most of what is left of an archive whose files the receiver has, and it shrinks to a tenth.
    /// A candidate that is sent goes as it is; saves and voxel files are compressed already.</summary>
    internal static void WriteSparse(
        Stream archive,
        IReadOnlyList<Candidate> candidates,
        ReadOnlySpan<byte> omit,
        Stream output
    )
    {
        if (omit.Length != (candidates.Count + 7) / 8)
            throw new InvalidDataException(
                "The list of files to leave out does not fit the snapshot index."
            );
        byte[] head = new byte[41],
            buffer = new byte[1 << 20];
        using var packed = new MemoryStream();
        long cursor = 0;
        int Fill(long until)
        {
            archive.Position = cursor;
            int read = archive.Read(buffer, 0, (int)Math.Min(buffer.Length, until - cursor));
            if (read == 0)
                throw new EndOfStreamException("The snapshot archive ended early.");
            cursor += read;
            return read;
        }
        void Between(long until)
        {
            while (cursor < until)
            {
                int read = Fill(until);
                packed.SetLength(0);
                using (
                    var deflate = new DeflateStream(
                        packed,
                        CompressionLevel.Fastest,
                        leaveOpen: true
                    )
                )
                    deflate.Write(buffer, 0, read);
                head[0] = Deflated;
                BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(1), read);
                BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(9), packed.Length);
                output.Write(head, 0, 17);
                output.Write(packed.GetBuffer(), 0, (int)packed.Length);
            }
        }
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            Between(candidate.DataOffset);
            long end = candidate.DataOffset + candidate.Size;
            if ((omit[i / 8] >> (i % 8) & 1) != 0)
            {
                head[0] = Object;
                Convert.FromHexString(candidate.Sha256, head.AsSpan(1, 32), out _, out _);
                BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(33), candidate.Size);
                output.Write(head, 0, 41);
                cursor = end;
                continue;
            }
            head[0] = Raw;
            BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(1), candidate.Size);
            output.Write(head, 0, 9);
            while (cursor < end)
                output.Write(buffer, 0, Fill(end));
        }
        Between(archive.Length);
    }

    /// <summary>The archive's bytes from its frames; <c>open</c> gives the receiver's copy of a file left out.</summary>
    internal sealed class Reader(Stream frames, Func<string, Stream> open) : Stream
    {
        private Stream? _object;
        private long _left;

        /// <summary>Bytes of the archive that came from the receiver's own copies, and how many files.</summary>
        internal long ReusedBytes { get; private set; }
        internal int ReusedFiles { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            Span<byte> head = stackalloc byte[40];
            while (_left == 0)
            {
                _object?.Dispose();
                _object = null;
                if (frames.ReadAtLeast(head[..1], 1, throwOnEndOfStream: false) == 0)
                    return 0;
                byte kind = head[0];
                if (kind == Raw)
                {
                    frames.ReadExactly(head[..8]);
                    _left = BinaryPrimitives.ReadInt64LittleEndian(head);
                }
                else if (kind == Object)
                {
                    frames.ReadExactly(head);
                    _left = BinaryPrimitives.ReadInt64LittleEndian(head[32..]);
                    _object = open(Convert.ToHexString(head[..32]).ToLowerInvariant());
                    ReusedBytes += _left;
                    ReusedFiles++;
                }
                else if (kind == Deflated)
                {
                    frames.ReadExactly(head[..16]);
                    _left = BinaryPrimitives.ReadInt64LittleEndian(head);
                    long packed = BinaryPrimitives.ReadInt64LittleEndian(head[8..]);
                    if (_left is < 0 or > 1 << 20 || packed is < 0 or > 2 << 20)
                        throw new InvalidDataException(
                            "Invalid frame length in the snapshot transfer."
                        );
                    byte[] data = new byte[packed];
                    frames.ReadExactly(data);
                    _object = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
                }
                else
                    throw new InvalidDataException("Unknown frame in the snapshot transfer.");
                if (_left < 0)
                    throw new InvalidDataException(
                        "Invalid frame length in the snapshot transfer."
                    );
            }
            int read = (_object ?? frames).Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
            if (read == 0)
                throw new EndOfStreamException(
                    _object is null
                        ? "The snapshot transfer ended early."
                        : "A stored backup file is shorter than the snapshot's."
                );
            _left -= read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _object?.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    // A ustar or GNU header whose checksum holds. Size is octal, or base-256 when the field's top bit is set.
    internal static bool TryParse(byte[] header, out char type, out long size)
    {
        type = (char)header[156];
        size = 0;
        long sum = 0;
        for (int i = 0; i < header.Length; i++)
            sum += i is >= 148 and < 156 ? ' ' : header[i];
        if (!TryOctal(header.AsSpan(148, 8), out long recorded) || recorded != sum)
            return false;
        var field = header.AsSpan(124, 12);
        if ((field[0] & 0x80) == 0)
            return TryOctal(field, out size);
        if ((field[0] & 0x7f) != 0)
            return false;
        foreach (byte b in field[1..])
        {
            if (size > long.MaxValue >> 8)
                return false;
            size = size << 8 | b;
        }
        return true;
    }

    private static bool TryOctal(ReadOnlySpan<byte> field, out long value)
    {
        value = 0;
        int i = 0;
        while (i < field.Length && field[i] == ' ')
            i++;
        int digits = 0;
        for (; i < field.Length && field[i] is >= (byte)'0' and <= (byte)'7'; i++, digits++)
        {
            if (value > long.MaxValue >> 3)
                return false;
            value = value << 3 | (long)(field[i] - '0');
        }
        for (; i < field.Length; i++)
            if (field[i] is not (0 or (byte)' '))
                return false;
        return digits > 0;
    }

    // A pax header's "size" record overrides the next entry's size field (files of 8 GiB and more).
    internal static long? PaxSize(ReadOnlySpan<byte> records) =>
        long.TryParse(PaxRecord(records, "size"), out long size) && size >= 0 ? size : null;

    // A pax header's "path" record overrides the next entry's name (names of more than 100 bytes).
    internal static string? PaxRecord(ReadOnlySpan<byte> records, string key)
    {
        foreach (
            string record in Encoding
                .UTF8.GetString(records)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        )
        {
            int space = record.IndexOf(' ');
            if (
                space > 0
                && record.AsSpan(space + 1).StartsWith(key + "=", StringComparison.Ordinal)
            )
                return record[(space + 2 + key.Length)..];
        }
        return null;
    }

    // A ustar header's name, with its prefix field when it has one.
    internal static string EntryName(byte[] header)
    {
        static string Field(ReadOnlySpan<byte> field) =>
            Encoding.UTF8.GetString(
                field[..(field.IndexOf((byte)0) is var end and >= 0 ? end : field.Length)]
            );
        string name = Field(header.AsSpan(0, 100));
        string prefix = header.AsSpan(257, 5).SequenceEqual("ustar"u8)
            ? Field(header.AsSpan(345, 155))
            : "";
        return prefix.Length == 0 ? name : prefix + "/" + name;
    }
}
