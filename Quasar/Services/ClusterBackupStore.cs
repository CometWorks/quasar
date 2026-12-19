using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using static Quasar.ClusterDeployment.SparseArchive;

namespace Quasar.Services;

// SE-1349: a cluster's backups share one content-addressed object store. A Host archive is kept as a
// skeleton (its tar headers and small files, gzipped) plus the objects its larger files are, so a backup
// adds only the files no other backup of the cluster has. The skeleton turns back into the very bytes the
// Host sent: the archive keeps its SHA-256, and the Host protocol and restore do not change. Bytes that do
// not parse as tar stay in the skeleton as they are; they only miss the deduplication.
internal static class ClusterBackupStore
{
    internal const string Objects = ".objects";
    internal const string SkeletonSuffix = ".skeleton";
    internal const string ReferencesSuffix = ".objects";
    // Smaller files stay in the skeleton: an object costs a file and a disk block.
    internal const int InlineBytes = 4096;
    // Files up to this size are hashed in memory first, so an object the store has is not written again.
    internal const int BufferedBytes = 64 * 1024 * 1024;
    private const byte Raw = 1, Object = 2;
    // SE-1969: an object whose bytes compress is kept gzipped under its name plus this suffix. Its name is still the
    // SHA-256 of the file it holds, so deduplication and the skeleton do not change.
    internal const string PackedSuffix = ".gz";

    internal static string ObjectPath(string clusterRoot, string sha256) => Path.Combine(clusterRoot, Objects, sha256[..2], sha256);

    internal static bool HasObject(string clusterRoot, string sha256) =>
        File.Exists(ObjectPath(clusterRoot, sha256)) || File.Exists(ObjectPath(clusterRoot, sha256) + PackedSuffix);

    /// <summary>The bytes of the file an object holds, unpacked when the store keeps it gzipped.</summary>
    internal static Stream OpenObject(string clusterRoot, string sha256)
    {
        string path = ObjectPath(clusterRoot, sha256);
        return File.Exists(path)
            ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16)
            : new GZipStream(new FileStream(path + PackedSuffix, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), CompressionMode.Decompress);
    }

    /// <summary>Stores the archive read from <paramref name="archive"/> as <paramref name="path"/> plus the
    /// skeleton suffix, and lists the objects it refers to next to it. Returns the archive's length and SHA-256.</summary>
    internal static (long Bytes, string Sha256) Write(string clusterRoot, string path, Stream archive, int buffered = BufferedBytes)
    {
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var input = new HashingReader(archive, whole);
        WriteCore(clusterRoot, path, input, buffered);
        return (input.Total, Convert.ToHexString(whole.GetHashAndReset()).ToLowerInvariant());
    }

    /// <summary>SE-2873: stores a Host's archive from its sparse frames. A file the Host left out becomes a
    /// reference to the object the store has, without reading it, so a capture costs only what changed. Nothing
    /// hashes the whole archive here: <see cref="Seal"/> does, from what was stored. Returns the archive's length.</summary>
    internal static long WriteFrames(string clusterRoot, string path, Reader frames, int buffered = BufferedBytes)
    {
        var input = new HashingReader(frames, null);
        WriteCore(clusterRoot, path, input, buffered);
        return input.Total;
    }

    private static void WriteCore(string clusterRoot, string path, HashingReader input, int buffered)
    {
        var references = new SortedSet<string>(StringComparer.Ordinal);
        using (var objects = new ClusterBackupObjectWriter(clusterRoot))
        {
            using (var file = new FileStream(path + SkeletonSuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var skeleton = new BinaryWriter(new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true)))
                    WriteEntries(clusterRoot, input, skeleton, references, buffered, objects);
                file.Flush(true);
            }
            objects.Complete(); // The references name only objects that are complete.
        }
        File.WriteAllLines(path + ReferencesSuffix, references);
    }

    /// <summary>SE-2873: reads a stored archive back once, as a restore would get it, and returns its length and
    /// SHA-256. Each object is checked against its name on the way: an object whose bytes went bad is deleted, so the
    /// next capture sends that file again, and the seal fails.</summary>
    internal static (long Bytes, string Sha256) Seal(string clusterRoot, string path)
    {
        // Pieces of up to 4 MiB are read and checked ahead on worker threads, so small objects are not read one at a
        // time; this thread hashes the archive in order. A larger object is read here, its own hash on a second core.
        const int Piece = 4 << 20;
        using var cancel = new CancellationTokenSource();
        using var pieces = new BlockingCollection<Task<(byte[]? Data, int Length, string? Sha, long Size)>>(64);
        var reading = Task.Run(() =>
        {
            try
            {
                using var records = new BinaryReader(new GZipStream(File.OpenRead(path + SkeletonSuffix), CompressionMode.Decompress));
                int kind;
                while ((kind = records.BaseStream.ReadByte()) >= 0)
                {
                    if (kind == Raw)
                    {
                        for (long left = records.ReadInt64(); left > 0;)
                        {
                            int want = (int)Math.Min(Piece, left);
                            byte[] data = ArrayPool<byte>.Shared.Rent(want);
                            int read = records.BaseStream.ReadAtLeast(data.AsSpan(0, want), want, throwOnEndOfStream: false);
                            if (read < want) throw new InvalidDataException("A backup skeleton ends early.");
                            pieces.Add(Task.FromResult<(byte[]?, int, string?, long)>((data, read, null, 0)), cancel.Token);
                            left -= read;
                        }
                        continue;
                    }
                    if (kind != Object) throw new InvalidDataException("Invalid backup skeleton.");
                    string sha = Convert.ToHexString(records.ReadBytes(32)).ToLowerInvariant();
                    long size = records.ReadInt64();
                    if (!HasObject(clusterRoot, sha)) throw new InvalidDataException($"Backup object {sha} is missing.");
                    pieces.Add(size > Piece
                        ? Task.FromResult<(byte[]?, int, string?, long)>((null, 0, sha, size))
                        : Task.Run(() =>
                        {
                            byte[] data = ArrayPool<byte>.Shared.Rent((int)size + 1);
                            int read;
                            using (var file = OpenObject(clusterRoot, sha)) read = file.ReadAtLeast(data, (int)size + 1, throwOnEndOfStream: false);
                            if (read != size || Convert.ToHexString(SHA256.HashData(data.AsSpan(0, read))).ToLowerInvariant() != sha)
                                Damaged(clusterRoot, sha);
                            return ((byte[]?)data, read, (string?)null, 0L);
                        }), cancel.Token);
                }
            }
            finally
            {
                pieces.CompleteAdding();
            }
        });
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        try
        {
            foreach (var next in pieces.GetConsumingEnumerable())
            {
                var (data, length, sha, size) = next.GetAwaiter().GetResult();
                if (data != null)
                {
                    whole.AppendData(data, 0, length);
                    ArrayPool<byte>.Shared.Return(data);
                    total += length;
                }
                else total += Stream(clusterRoot, sha!, size, whole);
            }
        }
        catch
        {
            cancel.Cancel();
            try { reading.Wait(); } catch (AggregateException) { }
            throw;
        }
        reading.GetAwaiter().GetResult();
        return (total, Convert.ToHexString(whole.GetHashAndReset()).ToLowerInvariant());

        static long Stream(string clusterRoot, string sha, long size, IncrementalHash whole)
        {
            using var own = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] current = new byte[Piece], next = new byte[Piece];
            long length = 0;
            using (var data = OpenObject(clusterRoot, sha))
                for (int count = data.ReadAtLeast(current, Piece, throwOnEndOfStream: false); count > 0;)
                {
                    length += count;
                    byte[] piece = current, spare = next;
                    int got = count;
                    var reading = got < Piece ? Task.FromResult(0) : Task.Run(() => data.ReadAtLeast(spare, Piece, throwOnEndOfStream: false));
                    Parallel.Invoke(() => whole.AppendData(piece, 0, got), () => own.AppendData(piece, 0, got));
                    count = reading.GetAwaiter().GetResult();
                    (current, next) = (next, current);
                }
            if (length != size || Convert.ToHexString(own.GetHashAndReset()).ToLowerInvariant() != sha) Damaged(clusterRoot, sha);
            return length;
        }
    }

    private static void Damaged(string clusterRoot, string sha)
    {
        foreach (string damaged in new[] { ObjectPath(clusterRoot, sha), ObjectPath(clusterRoot, sha) + PackedSuffix })
            File.Delete(damaged);
        throw new InvalidDataException($"Backup object {sha} does not hold the file it names; it was deleted, so the next backup stores that file again.");
    }

    private static void WriteEntries(string clusterRoot, HashingReader input, BinaryWriter skeleton, SortedSet<string> references, int buffered,
        ClusterBackupObjectWriter objects)
    {
        byte[] header = new byte[512];
        long? paxSize = null;
        string? paxPath = null;
        while (true)
        {
            int got = input.Read(header);
            WriteRaw(skeleton, header.AsSpan(0, got));
            if (got < header.Length) return;
            if (header.All(b => b == 0) || !TryParse(header, out char type, out long size))
            {
                input.CopyRest(skeleton); // The end blocks, or no tar after all.
                return;
            }
            size = paxSize ?? size;
            string name = paxPath ?? EntryName(header);
            paxSize = null;
            paxPath = null;
            long padded = (size + 511) / 512 * 512;
            if (type is 'x' or 'g' or 'L' or 'K')
            {
                if (padded > BufferedBytes || !WriteBuffered(input, skeleton, padded, out byte[] data)) { input.CopyRest(skeleton); return; }
                if (type == 'x') (paxSize, paxPath) = (PaxSize(data.AsSpan(0, (int)size)), PaxRecord(data.AsSpan(0, (int)size), "path"));
                continue;
            }
            // The Host's snapshot.json differs in every backup; in the skeleton it is at least compressed.
            if (type is '0' or '\0' or '7' && size >= InlineBytes && !IsManifest(header))
            {
                string? sha = input.TakeObject(size) ?? StoreObject(clusterRoot, input, skeleton, size, buffered, objects, Compressible(name));
                if (sha is null) return; // The archive ended inside the file; its bytes are in the skeleton.
                references.Add(sha);
                skeleton.Write(Object);
                skeleton.Write(Convert.FromHexString(sha));
                skeleton.Write(size);
                if (!WriteBuffered(input, skeleton, padded - size, out _)) return;
            }
            else if (padded > BufferedBytes || !WriteBuffered(input, skeleton, padded, out _)) { input.CopyRest(skeleton); return; }
        }
    }

    /// <summary>The archive's bytes: the Host's tar file when it is kept whole (backups before SE-1349),
    /// else the skeleton with its objects.</summary>
    internal static Stream Open(string clusterRoot, string path) =>
        File.Exists(path) ? File.OpenRead(path) : new SkeletonReader(clusterRoot, path + SkeletonSuffix);

    internal static bool Exists(string path) => File.Exists(path) || File.Exists(path + SkeletonSuffix);

    // Removes the objects no backup of the cluster refers to, the staging copy of a running capture included.
    // Callers hold the cluster's store lock, so no capture adds a reference meanwhile. Returns the bytes freed.
    internal static long Collect(string clusterRoot)
    {
        string objects = Path.Combine(clusterRoot, Objects);
        if (!Directory.Exists(objects)) return 0;
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (string backup in Directory.EnumerateDirectories(clusterRoot))
            if (backup != objects)
                foreach (string list in Directory.EnumerateFiles(backup, "*" + ReferencesSuffix))
                    referenced.UnionWith(File.ReadLines(list));
        long freed = 0;
        foreach (string file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
            if (!referenced.Contains(Path.GetFileName(file) is var name && name.EndsWith(PackedSuffix, StringComparison.Ordinal)
                    ? name[..^PackedSuffix.Length] : name))
            {
                freed += new FileInfo(file).Length;
                File.Delete(file);
            }
        return freed;
    }

    // Null when the archive ends inside the file: what was read is then in the skeleton as raw bytes.
    private static string? StoreObject(string clusterRoot, HashingReader input, BinaryWriter skeleton, long size, int buffered,
        ClusterBackupObjectWriter objects, bool compress)
    {
        if (size <= buffered)
        {
            byte[] data = new byte[size];
            int got = input.Read(data);
            if (got < data.Length) { WriteRaw(skeleton, data.AsSpan(0, got)); return null; }
            string sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            objects.Add(sha, data, null, compress);
            return sha;
        }
        string directory = Path.Combine(clusterRoot, Objects);
        Directory.CreateDirectory(directory);
        string? incoming = Path.Combine(directory, "incoming-" + Guid.NewGuid().ToString("N"));
        try
        {
            long left = size;
            string sha;
            using (var output = new FileStream(incoming, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[1024 * 1024];
                while (left > 0)
                {
                    int got = input.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, left)));
                    if (got == 0) break;
                    hash.AppendData(buffer, 0, got);
                    output.Write(buffer, 0, got);
                    left -= got;
                }
                if (left > 0)
                {
                    output.Position = 0;
                    while (output.Read(buffer) is var count and > 0) WriteRaw(skeleton, buffer.AsSpan(0, count));
                    return null;
                }
                sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            if (objects.Add(sha, null, incoming, compress)) incoming = null; // The writer owns it now.
            return sha;
        }
        finally { if (incoming is not null && File.Exists(incoming)) File.Delete(incoming); }
    }

    // An object appears under its name only once it is complete and read-only. A write that returns false keeps it out.
    internal static void Publish(string target, Action<string> write) => Publish(target, temporary => { write(temporary); return true; });

    internal static bool Publish(string target, Func<string, bool> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temporary = target + ".incoming-" + Guid.NewGuid().ToString("N");
        try
        {
            if (!write(temporary)) return false;
            using (var file = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite)) file.Flush(true);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead);
            File.Move(temporary, target);
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // False when the archive ended first; what was read is in the skeleton either way.
    private static bool WriteBuffered(HashingReader input, BinaryWriter skeleton, long count, out byte[] data)
    {
        data = new byte[count];
        int got = input.Read(data);
        WriteRaw(skeleton, data.AsSpan(0, got));
        return got == data.Length;
    }

    private static void WriteRaw(BinaryWriter skeleton, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;
        skeleton.Write(Raw);
        skeleton.Write((long)data.Length);
        skeleton.Write(data);
    }

    private static bool IsManifest(byte[] header) =>
        header.AsSpan(0, 14).SequenceEqual("snapshot.json\0"u8) && header[345] == 0;

    // SE-1969: what gzip would only spend time on. Partition saves (.mps) are most of a cluster's bytes and are
    // compressed already; so are the game's binary saves (B5), voxel files and images. Other files are compressed
    // and kept as they are when that saves less than a tenth.
    private static readonly HashSet<string> Compressed = new(StringComparer.OrdinalIgnoreCase)
        { ".mps", ".gz", ".zip", ".7z", ".zst", ".br", ".png", ".jpg", ".jpeg", ".dds", ".vx2", ".sbcB5", ".sbsB5" };

    internal static bool Compressible(string name) => !Compressed.Contains(Path.GetExtension(name));

    // Reads the archive once, hashing every byte that passes, unless the whole archive is sealed afterward.
    private sealed class HashingReader(Stream source, IncrementalHash? hash)
    {
        internal long Total { get; private set; }

        // Fills the buffer unless the archive ends first; returns how much it read.
        internal int Read(Span<byte> buffer)
        {
            int at = 0;
            while (at < buffer.Length && source.Read(buffer[at..]) is var read and > 0) at += read;
            hash?.AppendData(buffer[..at]);
            Total += at;
            return at;
        }

        // SE-2873: a file the Host left out, taken as the store's object without reading it.
        internal string? TakeObject(long size)
        {
            if (hash is not null || source is not Reader frames || frames.TakeObject(size) is not { } sha) return null;
            Total += size;
            return sha;
        }

        internal void CopyRest(BinaryWriter skeleton)
        {
            byte[] buffer = new byte[1024 * 1024];
            while (Read(buffer) is var read and > 0) WriteRaw(skeleton, buffer.AsSpan(0, read));
        }
    }

    // Reads a skeleton back as the archive's bytes, one record at a time.
    private sealed class SkeletonReader(string clusterRoot, string path) : Stream
    {
        private readonly BinaryReader _records = new(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
        private Stream? _object;
        private long _left;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            while (_left == 0)
            {
                if (_object is not null && _object.ReadByte() != -1) throw new InvalidDataException("A backup object is longer than its record.");
                _object?.Dispose();
                _object = null;
                int kind = _records.BaseStream.ReadByte();
                if (kind < 0) return 0;
                if (kind == Object)
                {
                    string sha = Convert.ToHexString(_records.ReadBytes(32)).ToLowerInvariant();
                    _left = _records.ReadInt64();
                    string path = ObjectPath(clusterRoot, sha);
                    if (File.Exists(path))
                    {
                        _object = File.OpenRead(path);
                        if (_object.Length != _left) throw new InvalidDataException($"Backup object {sha} has the wrong size.");
                    }
                    else if (File.Exists(path + PackedSuffix))
                        _object = new GZipStream(new FileStream(path + PackedSuffix, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), CompressionMode.Decompress);
                    else throw new InvalidDataException($"Backup object {sha} is missing.");
                }
                else if (kind == Raw) _left = _records.ReadInt64();
                else throw new InvalidDataException("Invalid backup skeleton.");
            }
            var wanted = buffer[..(int)Math.Min(buffer.Length, _left)];
            int read = _object is null ? _records.BaseStream.Read(wanted) : _object.Read(wanted);
            if (read == 0) throw new InvalidDataException("A backup skeleton or object ends early.");
            _left -= read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _object?.Dispose(); _records.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
