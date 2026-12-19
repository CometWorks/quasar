using System.Formats.Tar;
using System.Runtime.InteropServices;
using Quasar.ClusterDeployment;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Host;

// SE-2873: a stopped snapshot that is never written to disk. Writing the whole runtime into a tar and reading it
// back four times took 10 minutes of a 70 GB live runtime, while the backup store kept only the 370 MB it did not
// have. Here the capture lists and hashes the runtime (Plan). The caller then asks which files the store has, as for
// any sparse snapshot, and the Host streams the archive straight from the runtime (StreamPlan): a file the store has
// is a reference, and only the others are read. A capture cache tells a file's SHA-256 from its size, times and
// inode, so an unchanged file is not read at all. The others are hashed while planning, so a file the store has
// never crosses the link, even when the cache does not know it. The archive's bytes are the same tar as a written
// snapshot's, so the store, a restore and the Host's checks of a received archive do not change.
internal sealed partial class DeploymentSnapshots
{
    /// <summary>What decides that a file is unchanged since its SHA-256 was taken. A write changes the change time
    /// (ctime), which no process can set back, and a replaced file has another inode.</summary>
    internal readonly record struct FileStat(long Size, long ModifiedNs, long ChangedNs, ulong Inode);

    private sealed record PlannedFile(string Source, string Name, int Mode, FileStat Stat, string? Sha256);

    private sealed record CapturePlan(
        HostContract.HostSnapshotRequest Request,
        string Runtime,
        string Revision,
        string[] Credentials,
        Dictionary<string, string>? StorageFormats,
        string[] Rebuilt,
        string[] Reseeded,
        string[] Configs,
        List<(string Name, int Mode)> Directories,
        List<PlannedFile> Files,
        int[] Candidates,
        long ListedNs
    )
    {
        internal List<SparseArchive.Candidate> Index =>
            Candidates
                .Select(i => new SparseArchive.Candidate(0, Files[i].Stat.Size, Files[i].Sha256!))
                .ToList();
    }

    // One plan per cluster: a newer capture of it replaces the older one.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CapturePlan> _plans = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>A file whose times are this close to the listing may still change within the same clock tick, so its
    /// hash is not cached (git calls such entries racily clean).</summary>
    internal TimeSpan CacheSettle { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The bytes of files the last capture read from the runtime, planning and stream together.</summary>
    internal long LastReadBytes { get; private set; }

    private long _planned;

    private CapturePlan? PlanOf(string clusterId, Guid id) =>
        _plans.TryGetValue(clusterId, out var plan) && plan.Request.SnapshotId == id ? plan : null;

    private void ForgetPlan(string clusterId, Guid id)
    {
        if (PlanOf(clusterId, id) is { } plan)
            _plans.TryRemove(new(clusterId, plan));
    }

    private string CachePath(string clusterId) => Path.Combine(Root(clusterId), "capture-cache.bin");

    private HostContract.HostSnapshot Plan(
        HostContract.HostSnapshotRequest request,
        HostContract.HostAttachmentSpec attachment
    )
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var bundle = ExecutionBundle.Load(
            attachment.BundleManifestPath!,
            attachment.BundleManifestSha256!
        );
        string runtime =
            bundle.Manifest.RuntimeRoot
            ?? throw new InvalidDataException("Snapshot requires a managed runtime root.");
        Directory.CreateDirectory(Root(request.ClusterId));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(
                Root(request.ClusterId),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        long listed = UnixNow();
        var (directories, sources) = Walk(runtime, false);
        string[] rebuilt = RebuiltMods(bundle.Manifest),
            reseeded = ReseededMods(bundle.Manifest, rebuilt);
        var pinned = PinnedConfigFiles(bundle.Manifest);
        bool Skip(string relative) =>
            LeftOut(relative, rebuilt)
            || LeftOut(relative, reseeded)
            || pinned.Contains(relative)
            || Regenerated(relative);
        string Relative(string source) => Path.GetRelativePath(runtime, source).Replace('\\', '/');
        var cache = LoadCache(request.ClusterId, runtime);
        var dirs = new List<(string, int)>();
        foreach (string source in directories.Order(StringComparer.Ordinal))
            if (Relative(source) is var relative && !Skip(relative))
                dirs.Add(("runtime/" + relative + "/", Mode(source)));
        var files = new List<PlannedFile>();
        int cached = 0;
        foreach (string source in sources.Order(StringComparer.Ordinal))
        {
            string relative = Relative(source);
            if (Skip(relative))
                continue;
            // SE-2035: refuse before anything is sent, not after tens of GB.
            if (files.Count == MaxManifestFiles)
                throw new InvalidDataException(TooManyFiles(MaxManifestFiles + 1));
            var stat = Stat(source);
            string name = "runtime/" + relative;
            string? sha =
                cache.TryGetValue(name, out var known) && known.Stat == stat ? known.Sha256 : null;
            if (sha is not null)
                cached++;
            files.Add(new(source, name, Mode(source), stat, sha));
        }
        if (files.Count == 0)
            throw new InvalidDataException("Runtime data is empty.");
        // Small files go inline whatever the store has; the larger ones the cache does not know are hashed here, on
        // several cores, so the store can say whether it has them.
        long hashed = 0;
        var unknown = Enumerable
            .Range(0, files.Count)
            .Where(i => files[i].Sha256 is null && files[i].Stat.Size >= SparseArchive.InlineBytes)
            .ToArray();
        Parallel.ForEach(
            unknown,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) },
            i =>
            {
                using var input = File.OpenRead(files[i].Source);
                files[i] = files[i] with
                {
                    Sha256 = Convert
                        .ToHexString(System.Security.Cryptography.SHA256.HashData(input))
                        .ToLowerInvariant(),
                };
                Interlocked.Add(ref hashed, files[i].Stat.Size);
            }
        );
        int[] candidates = Enumerable
            .Range(0, files.Count)
            .Where(i => files[i].Stat.Size >= SparseArchive.InlineBytes)
            .ToArray();
        _plans[request.ClusterId] = new(
            request,
            runtime,
            bundle.Manifest.Revision,
            Credentials(bundle.Manifest, attachment.TokenEnvironmentVariable),
            bundle.Manifest.StorageFormats,
            rebuilt,
            reseeded,
            PinnedConfig(bundle.Manifest),
            dirs,
            files,
            candidates,
            listed
        );
        _planned = hashed;
        Console.Error.WriteLine(
            $"cluster={request.ClusterId} snapshot {request.SnapshotId:N} planned: {files.Count} files, "
                + $"{files.Sum(f => f.Stat.Size) / (1024 * 1024)} MB, {cached} hashes from the capture cache, "
                + $"{unknown.Length} files ({hashed / (1024 * 1024)} MB) hashed, in {started.Elapsed.TotalSeconds:F1} s"
        );
        return new(
            request.ClusterId,
            hostId,
            request.SnapshotId,
            bundle.Manifest.Revision,
            request.ExpectedBundleManifestSha256,
            "",
            0
        );
    }

    // The planned archive as sparse frames. Every file is checked against its listing, so a runtime that changed
    // since then fails the capture instead of mixing two states. The cache is saved once the whole stream went out.
    private void StreamPlan(CapturePlan plan, byte[] omit, Stream output)
    {
        var request = plan.Request;
        if (omit.Length != (plan.Candidates.Length + 7) / 8)
            throw new InvalidDataException(
                "The list of files to leave out does not fit the snapshot index."
            );
        RefuseDuringOnlineCapture(request.ClusterId);
        nodes.EnsureStopped(request.ClusterId);
        gateway.EnsureStopped(request.ClusterId);
        if (
            attachments.GetAll().Single(a => a.ClusterId == request.ClusterId).BundleManifestSha256
            != request.ExpectedBundleManifestSha256
        )
            throw new InvalidOperationException("Active deployment changed before snapshot.");
        var started = System.Diagnostics.Stopwatch.StartNew();
        var omitted = new HashSet<int>();
        for (int i = 0; i < plan.Candidates.Length; i++)
            if ((omit[i / 8] >> (i % 8) & 1) != 0)
                omitted.Add(plan.Candidates[i]);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var modes = new Dictionary<string, int>(StringComparer.Ordinal);
        var directoryModes = new Dictionary<string, int>(StringComparer.Ordinal);
        long read = 0;
        int changed = 0;
        string Changed(string name) =>
            $"The runtime changed after its snapshot was planned: {name}. Capture it again.";
        using (var frames = new SparseArchive.FrameWriter(output))
        {
            using (var writer = new TarWriter(frames, leaveOpen: true))
            {
                foreach (var (name, mode) in plan.Directories)
                {
                    writer.WriteEntry(
                        new PaxTarEntry(TarEntryType.Directory, name) { Mode = (UnixFileMode)mode }
                    );
                    directoryModes.Add(name, mode);
                }
                for (int i = 0; i < plan.Files.Count; i++)
                {
                    var file = plan.Files[i];
                    if (Stat(file.Source) != file.Stat)
                        throw new InvalidOperationException(Changed(file.Name));
                    long size = file.Stat.Size;
                    string sha;
                    if (omitted.Contains(i))
                    {
                        writer.WriteEntry(
                            new PaxTarEntry(TarEntryType.RegularFile, file.Name)
                            {
                                DataStream = new FrameData(
                                    null,
                                    size,
                                    () => frames.Omit(file.Sha256!, size)
                                ),
                                Mode = (UnixFileMode)file.Mode,
                            }
                        );
                        sha = file.Sha256!;
                    }
                    else
                    {
                        using var input = File.OpenRead(file.Source);
                        using var data = new SnapshotFileStream(input);
                        if (data.Length != size)
                            throw new InvalidOperationException(Changed(file.Name));
                        writer.WriteEntry(
                            new PaxTarEntry(TarEntryType.RegularFile, file.Name)
                            {
                                DataStream =
                                    size >= SparseArchive.InlineBytes
                                        ? new FrameData(data, size, () => frames.Send(size))
                                        : data,
                                Mode = (UnixFileMode)file.Mode,
                            }
                        );
                        if (data.Shrunk)
                            throw new InvalidOperationException(Changed(file.Name));
                        sha = data.Sha256();
                        read += size;
                        if (file.Sha256 is not null && file.Sha256 != sha)
                            changed++;
                    }
                    files.Add(file.Name, sha);
                    modes.Add(file.Name, file.Mode);
                }
                WriteManifest(
                    writer,
                    Path.Combine(
                        Root(request.ClusterId),
                        request.SnapshotId.ToString("N") + ".manifest"
                    ),
                    new SnapshotManifest(
                        4,
                        request.ClusterId,
                        hostId,
                        request.SnapshotId,
                        plan.Revision,
                        request.ExpectedBundleManifestSha256,
                        files,
                        plan.Credentials,
                        plan.StorageFormats,
                        request.CaptureFence,
                        modes,
                        directoryModes,
                        plan.Rebuilt.Length == 0 ? null : plan.Rebuilt,
                        plan.Reseeded.Length == 0 ? null : plan.Reseeded,
                        plan.Configs.Length == 0 ? null : plan.Configs,
                        RegeneratedRules
                    )
                );
            }
            frames.Flush();
        }
        LastReadBytes = _planned + read;
        if (changed > 0)
            Console.Error.WriteLine(
                $"cluster={request.ClusterId} snapshot: {changed} files did not hold what the capture cache said; "
                    + "they were read and sent whole."
            );
        SaveCache(request.ClusterId, plan, files);
        Console.Error.WriteLine(
            $"cluster={request.ClusterId} snapshot {request.SnapshotId:N} streamed: {omitted.Count} files were in "
                + $"the backup store, {read / (1024 * 1024)} MB read, in {started.Elapsed.TotalSeconds:F1} s"
        );
    }

    private static long UnixNow() => (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;

    /// <summary>Size, modification and change time in nanoseconds, inode. Elsewhere than Linux there is no change
    /// time and no inode, and nothing is cached.</summary>
    internal static FileStat Stat(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            var info = new FileInfo(path);
            return new(info.Length, (info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100, 0, 0);
        }
        // struct statx: stx_ino at 32, stx_size at 40, stx_ctime at 96, stx_mtime at 112 (tv_sec 8 bytes, tv_nsec 4).
        Span<byte> buffer = stackalloc byte[256];
        const int currentDirectory = -100,
            noFollow = 0x100,
            basicStats = 0x7ff;
        if (statx(currentDirectory, path, noFollow, basicStats, ref buffer[0]) != 0)
            throw new IOException(
                $"Cannot read the status of {path} (errno {Marshal.GetLastPInvokeError()})."
            );
        static long Time(ReadOnlySpan<byte> field) =>
            BitConverter.ToInt64(field) * 1_000_000_000 + BitConverter.ToUInt32(field[8..]);
        return new(
            BitConverter.ToInt64(buffer[40..]),
            Time(buffer[112..]),
            Time(buffer[96..]),
            BitConverter.ToUInt64(buffer[32..])
        );
    }

    private const int CacheVersion = 1;

    private Dictionary<string, (FileStat Stat, string Sha256)> LoadCache(
        string clusterId,
        string runtime
    )
    {
        var cache = new Dictionary<string, (FileStat, string)>(StringComparer.Ordinal);
        string path = CachePath(clusterId);
        if (!OperatingSystem.IsLinux() || !File.Exists(path))
            return cache;
        try
        {
            using var reader = new BinaryReader(
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16)
            );
            if (reader.ReadInt32() != CacheVersion || reader.ReadString() != runtime)
                return cache;
            for (int count = reader.ReadInt32(); count > 0; count--)
            {
                string name = reader.ReadString();
                var stat = new FileStat(
                    reader.ReadInt64(),
                    reader.ReadInt64(),
                    reader.ReadInt64(),
                    reader.ReadUInt64()
                );
                cache[name] = (stat, Convert.ToHexString(reader.ReadBytes(32)).ToLowerInvariant());
            }
        }
        catch (Exception error) when (error is IOException or FormatException)
        {
            Console.Error.WriteLine(
                $"snapshot: capture cache {path} is unreadable ({error.Message}); every file is read."
            );
            cache.Clear();
        }
        return cache;
    }

    private void SaveCache(string clusterId, CapturePlan plan, Dictionary<string, string> hashes)
    {
        if (!OperatingSystem.IsLinux())
            return;
        long settled = plan.ListedNs - CacheSettle.Ticks * 100;
        var entries = plan
            .Files.Where(file => Math.Max(file.Stat.ModifiedNs, file.Stat.ChangedNs) < settled)
            .ToList();
        string path = CachePath(clusterId),
            temporary = path + ".tmp";
        using (
            var output = new FileStream(
                temporary,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                1 << 16
            )
        )
        using (var writer = new BinaryWriter(output))
        {
            writer.Write(CacheVersion);
            writer.Write(plan.Runtime);
            writer.Write(entries.Count);
            foreach (var file in entries)
            {
                writer.Write(file.Name);
                writer.Write(file.Stat.Size);
                writer.Write(file.Stat.ModifiedNs);
                writer.Write(file.Stat.ChangedNs);
                writer.Write(file.Stat.Inode);
                writer.Write(Convert.FromHexString(hashes[file.Name]));
            }
        }
        File.Move(temporary, path, true);
    }
}

// A file's bytes as TarWriter copies them into a FrameWriter. The first read comes right after the entry's headers,
// so it tells the frames that the file starts. Without a source the bytes are zeros, which the frames discard.
internal sealed class FrameData(Stream? source, long length, Action begin) : Stream
{
    private long _position;
    private bool _begun;
    public override bool CanRead => true;
    public override bool CanSeek => true; // TarWriter reads the entry size from Length.
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (!_begun)
        {
            _begun = true;
            begin();
        }
        int wanted = (int)Math.Min(buffer.Length, length - _position);
        if (wanted == 0)
            return 0;
        int read = wanted;
        if (source is null)
            buffer[..wanted].Clear();
        else
            read = source.Read(buffer[..wanted]);
        _position += read;
        return read;
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
