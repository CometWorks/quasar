using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Host;

// Callers hold the execution gate, except for an online capture (see Capture). Snapshots never stop a process or infer a clean shutdown.
internal sealed partial class DeploymentSnapshots(
    string stateDirectory,
    string hostId,
    AttachmentStore attachments,
    NodeActualizer nodes,
    GatewayActualizer gateway
)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record SnapshotManifest(
        int SchemaVersion,
        string ClusterId,
        string HostId,
        Guid SnapshotId,
        string Revision,
        string BundleManifestSha256,
        Dictionary<string, string> Files,
        string[] CredentialHashes,
        Dictionary<string, string>? StorageFormats,
        string CaptureFence,
        Dictionary<string, int> Modes,
        Dictionary<string, int> Directories,
        string[]? RebuiltMods = null,
        string[]? ReseededMods = null,
        string[]? PinnedConfig = null,
        string[]? Regenerated = null
    );

    private string Root(string clusterId) =>
        Path.Combine(
            stateDirectory,
            "snapshots",
            ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(clusterId))
        );

    internal string ArchivePath(string clusterId, Guid id) =>
        Path.Combine(Root(clusterId), id.ToString("N") + ".tar");

    internal void Release(string clusterId, Guid id, string hash)
    {
        ForgetPlan(clusterId, id);
        string archive = ArchivePath(clusterId, id);
        if (!File.Exists(archive))
            return;
        if (HashFile(archive) != hash)
            throw new InvalidDataException("Snapshot release checksum mismatch.");
        if (Journaled(id))
            throw new InvalidOperationException("Snapshot is required by an interrupted restore.");
        File.Delete(archive);
    }

    private bool Journaled(Guid id)
    {
        string journals = Path.Combine(stateDirectory, "restores");
        return Directory.Exists(journals)
            && Directory
                .EnumerateFiles(journals, "*.json")
                .Any(path =>
                    JsonSerializer
                        .Deserialize<HostContract.HostSnapshotRestore>(
                            File.ReadAllBytes(path),
                            Json
                        )
                        ?.SnapshotId == id
                );
    }

    // A backup that failed never releases the archives it captured, and a restore keeps the one it received
    // (SE-217). Nothing needs them later: a retried backup captures again and a restore uploads its own.
    internal void CollectArchives(TimeSpan minimumAge)
    {
        string directory = Path.Combine(stateDirectory, "snapshots");
        if (!Directory.Exists(directory))
            return;
        foreach (
            string archive in Directory.EnumerateFiles(
                directory,
                "*.tar",
                SearchOption.AllDirectories
            )
        )
            if (
                DateTime.UtcNow - File.GetLastWriteTimeUtc(archive) >= minimumAge
                && Guid.TryParseExact(Path.GetFileNameWithoutExtension(archive), "N", out Guid id)
                && !Journaled(id)
            )
                File.Delete(archive);
    }

    internal void ExportArtifact(string clusterId, string artifactId, Stream output)
    {
        ValidArtifactId(artifactId);
        var attachment = attachments.GetAll().Single(a => a.ClusterId == clusterId);
        var manifest = ExecutionBundle.ReadManifest(
            attachment.BundleManifestPath!,
            attachment.BundleManifestSha256!
        );
        if (manifest.Gateway is null || manifest.RuntimeRoot is null)
            throw new InvalidOperationException("This Host does not own the Gateway.");
        string root = Path.Combine(manifest.RuntimeRoot, "gateway", "exports", artifactId);
        var files = ExecutionBundle.RefuseTree(root);
        using var writer = new TarWriter(output, leaveOpen: true);
        foreach (string file in files.Order(StringComparer.Ordinal))
        {
            using var input = File.OpenRead(file);
            writer.WriteEntry(
                new PaxTarEntry(
                    TarEntryType.RegularFile,
                    Path.GetRelativePath(root, file).Replace('\\', '/')
                )
                {
                    DataStream = input,
                }
            );
        }
    }

    internal void Recover()
    {
        string directory = Path.Combine(stateDirectory, "restores");
        if (!Directory.Exists(directory))
            return;
        foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
        {
            string? clusterId = null;
            try
            {
                var request =
                    JsonSerializer.Deserialize<HostContract.HostSnapshotRestore>(
                        File.ReadAllBytes(path),
                        Json
                    ) ?? throw new InvalidDataException("Restore journal is empty.");
                clusterId = request.ClusterId;
                Restore(request);
            }
            // One cluster's unrecoverable restore must not take the Host and its other clusters down.
            catch (Exception exception)
                when (exception
                        is IOException
                            or InvalidDataException
                            or InvalidOperationException
                            or UnauthorizedAccessException
                            or JsonException
                            or ArgumentException
                            or System.Security.Cryptography.CryptographicException
                )
            {
                if (clusterId is null)
                    Console.Error.WriteLine(
                        $"Restore journal {path} is unreadable and was ignored: {exception.Message}"
                    );
                else
                    PausedClusters.Pause(
                        clusterId,
                        $"interrupted restore {path} could not be recovered: {exception.Message}"
                    );
            }
        }
    }

    internal async Task ReceiveAsync(
        string clusterId,
        Guid id,
        string hash,
        Stream source,
        CancellationToken token
    )
    {
        if (id == Guid.Empty || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid snapshot identity.");
        string archive = ArchivePath(clusterId, id),
            temporary = archive + ".upload-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Root(clusterId));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(
                Root(clusterId),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        try
        {
            using (
                var output = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                byte[] buffer = new byte[1024 * 1024];
                long total = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > 1024L * 1024 * 1024 * 1024)
                        throw new InvalidDataException("Snapshot exceeds 1 TiB.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
                output.Flush(true);
            }
            if (!HashFile(temporary).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Snapshot upload checksum mismatch.");
            Describe(temporary, clusterId, id);
            if (File.Exists(archive))
            {
                if (!HashFile(archive).Equals(hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        "Snapshot ID already identifies different bytes."
                    );
            }
            else
                File.Move(temporary, archive);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    // Online captures copy a running cluster outside the execution gate, so Host supervision keeps going.
    // While one runs, nothing else may move or rewrite that cluster's runtime.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _online = new(
        StringComparer.OrdinalIgnoreCase
    );

    internal void RefuseDuringOnlineCapture(string clusterId)
    {
        if (_online.ContainsKey(clusterId))
            throw new InvalidOperationException(
                "An online backup is copying this cluster's runtime; retry when it completes."
            );
    }

    internal void RefuseDuringRestore(string clusterId)
    {
        string directory = Path.Combine(stateDirectory, "restores");
        if (
            Directory.Exists(directory)
            && Directory
                .EnumerateFiles(directory, "*.json")
                .Any(path =>
                    JsonSerializer
                        .Deserialize<HostContract.HostSnapshotRestore>(
                            File.ReadAllBytes(path),
                            Json
                        )
                        ?.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase) != false
                )
        )
            throw new InvalidOperationException(
                "A restore of this cluster has not completed; finish it first."
            );
    }

    internal HostContract.HostSnapshot Capture(HostContract.HostSnapshotRequest request)
    {
        if (
            request.SnapshotId == Guid.Empty
            || request.CaptureFence.Length != 64
            || !request.CaptureFence.All(Uri.IsHexDigit)
        )
            throw new InvalidDataException("Snapshot ID is required.");
        if (request.Online != request.BytesPerSecond > 0)
            throw new InvalidDataException(
                "An online snapshot needs a byte rate, an offline one none."
            );
        var attachment = attachments.GetAll().Single(a => a.ClusterId == request.ClusterId);
        if (attachment.BundleManifestSha256 != request.ExpectedBundleManifestSha256)
            throw new InvalidOperationException("Active deployment changed before snapshot.");
        if (request.Incremental && request.Online)
            throw new InvalidDataException("Only a stopped snapshot can be incremental.");
        if (!request.Online)
        {
            RefuseDuringOnlineCapture(request.ClusterId);
            nodes.EnsureStopped(request.ClusterId);
            gateway.EnsureStopped(request.ClusterId);
            return request.Incremental ? Plan(request, attachment) : CaptureCore(request, attachment);
        }
        if (!_online.TryAdd(request.ClusterId, true))
            throw new InvalidOperationException(
                "An online backup of this cluster is already running."
            );
        try
        {
            return CaptureCore(request, attachment);
        }
        finally
        {
            _online.TryRemove(request.ClusterId, out _);
        }
    }

    // One pass from the runtime into the archive, hashing on the way; the manifest goes last (schema 3).
    private HostContract.HostSnapshot CaptureCore(
        HostContract.HostSnapshotRequest request,
        HostContract.HostAttachmentSpec attachment
    )
    {
        string archive = ArchivePath(request.ClusterId, request.SnapshotId);
        if (File.Exists(archive))
        {
            try
            {
                return Describe(
                    archive,
                    request.ClusterId,
                    request.SnapshotId,
                    request.ExpectedBundleManifestSha256,
                    request.CaptureFence
                );
            }
            // QSR-26: an archive this Host can no longer read would fail every retry of its capture; take it again.
            catch (Exception error)
                when (error is InvalidDataException or EndOfStreamException
                    && error.Message != ProvenanceMismatch
                )
            {
                Console.Error.WriteLine(
                    $"snapshot: {archive} is unreadable ({error.Message}); capturing it again."
                );
                File.Delete(archive);
            }
        }
        var bundle = ExecutionBundle.Load(
            attachment.BundleManifestPath!,
            attachment.BundleManifestSha256!
        );
        string runtime =
            bundle.Manifest.RuntimeRoot
            ?? throw new InvalidDataException("Snapshot requires a managed runtime root.");
        if (
            request.Online
            && (bundle.Manifest.Gateway is null) != (request.RegistryArtifactId is null)
        )
            throw new InvalidDataException(
                "An online snapshot takes the Gateway's registry copy on the Gateway Host, and only there."
            );
        string? registry = request.RegistryArtifactId is { } artifactId
            ? Path.Combine(runtime, "gateway", "exports", ValidArtifactId(artifactId), RegistryFile)
            : null;
        Directory.CreateDirectory(Root(request.ClusterId));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(
                Root(request.ClusterId),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        string temporary = archive + ".tmp";
        try
        {
            var (directories, sources) = Walk(runtime, request.Online);
            string[] rebuilt = RebuiltMods(bundle.Manifest),
                reseeded = ReseededMods(bundle.Manifest, rebuilt);
            var pinned = PinnedConfigFiles(bundle.Manifest);
            bool Skip(string relative) =>
                request.Online && LeftOutOnline(relative)
                || LeftOut(relative, rebuilt)
                || LeftOut(relative, reseeded)
                || pinned.Contains(relative)
                || Regenerated(relative);
            // SE-2035: refuse before the archive is written, not after tens of GB on every retry of the capture
            int counted = sources.Count(source =>
                !Skip(Path.GetRelativePath(runtime, source).Replace('\\', '/'))
            );
            if (counted > MaxManifestFiles)
                throw new InvalidDataException(TooManyFiles(counted));
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            var modes = new Dictionary<string, int>(StringComparer.Ordinal);
            var directoryModes = new Dictionary<string, int>(StringComparer.Ordinal);
            using (
                var output = new FileStream(
                    temporary,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                Stream archiveOutput = request.Online
                    ? new PacedArchiveStream(output, request.BytesPerSecond)
                    : output;
                using (var writer = new TarWriter(archiveOutput, leaveOpen: true))
                {
                    foreach (string source in directories.Order(StringComparer.Ordinal))
                    {
                        string relative = Path.GetRelativePath(runtime, source).Replace('\\', '/');
                        if (Skip(relative))
                            continue;
                        int mode;
                        try
                        {
                            mode = Mode(source);
                        }
                        catch (Exception error)
                            when (request.Online
                                && error is FileNotFoundException or DirectoryNotFoundException
                            )
                        {
                            continue;
                        }
                        writer.WriteEntry(
                            new PaxTarEntry(TarEntryType.Directory, "runtime/" + relative + "/")
                            {
                                Mode = (UnixFileMode)mode,
                            }
                        );
                        directoryModes.Add("runtime/" + relative + "/", mode);
                    }
                    foreach (string source in sources.Order(StringComparer.Ordinal))
                    {
                        string relative = Path.GetRelativePath(runtime, source).Replace('\\', '/');
                        if (Skip(relative))
                            continue;
                        WriteFile(
                            writer,
                            source,
                            "runtime/" + relative,
                            request.Online,
                            files,
                            modes
                        );
                    }
                    if (registry is not null)
                    {
                        string name = "runtime/gateway/registry/" + RegistryFile;
                        if (
                            !WriteFile(writer, registry, name, false, files, modes)
                            || !files[name]
                                .Equals(request.RegistrySha256, StringComparison.OrdinalIgnoreCase)
                        )
                            throw new InvalidDataException(
                                "The Gateway's registry copy does not match its checksum."
                            );
                    }
                    if (files.Count == 0)
                        throw new InvalidDataException("Runtime data is empty.");
                    string[] configs = PinnedConfig(bundle.Manifest);
                    var manifest = new SnapshotManifest(
                        4,
                        request.ClusterId,
                        hostId,
                        request.SnapshotId,
                        bundle.Manifest.Revision,
                        request.ExpectedBundleManifestSha256,
                        files,
                        Credentials(bundle.Manifest, attachment.TokenEnvironmentVariable),
                        bundle.Manifest.StorageFormats,
                        request.CaptureFence,
                        modes,
                        directoryModes,
                        rebuilt.Length == 0 ? null : rebuilt,
                        reseeded.Length == 0 ? null : reseeded,
                        configs.Length == 0 ? null : configs,
                        RegeneratedRules
                    );
                    WriteManifest(writer, temporary + ".manifest", manifest);
                }
                output.Flush(true);
            }
            File.Move(temporary, archive);
            return Describe(
                archive,
                request.ClusterId,
                request.SnapshotId,
                request.ExpectedBundleManifestSha256,
                request.CaptureFence
            );
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    // SE-2035: the manifest goes through a file, not a byte array and a copy of it (180 MB each at 500,000 files)
    private static void WriteManifest(TarWriter writer, string scratch, SnapshotManifest manifest)
    {
        using var metadata = new FileStream(
            scratch,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            1 << 16,
            FileOptions.DeleteOnClose
        );
        JsonSerializer.Serialize(metadata, manifest, Json);
        if (manifest.Files.Count > MaxManifestFiles || metadata.Length > MaxManifestBytes)
            throw new InvalidDataException(
                TooManyFiles(manifest.Files.Count) + $" The manifest is {metadata.Length} bytes."
            );
        metadata.Position = 0;
        writer.WriteEntry(
            new PaxTarEntry(TarEntryType.RegularFile, ManifestEntry) { DataStream = metadata }
        );
    }

    private const string RegistryFile = "registry.db";

    // #1397: what no snapshot copies. Each node's profile-pinned mods: every restore activates a newly prepared
    // revision, whose profile migration writes them again from the bundle (they were 16 of a 36 GB backup).
    // The round-trip gate's handover-diff dumps: diagnostics, not world state (15 of those 36 GB).
    internal static bool LeftOut(string relative, string[] rebuiltMods)
    {
        string[] parts = relative.Split('/');
        return parts.Length >= 5
                && parts[0] == "nodes"
                && parts[2] == "data"
                && parts[3] == "cluster"
                && parts[4] == "handover-diff"
            || rebuiltMods.Any(mods =>
                relative == mods || relative.StartsWith(mods + "/", StringComparison.Ordinal)
            );
    }

    // The runtime-relative Mods directory of every node whose mods the bundle's profile pins.
    internal static string[] RebuiltMods(BundleManifest manifest) =>
        manifest.ProfileContent is not { } profile
            ? []
            : manifest
                .Nodes.Where(node => profile.NodeModSeeds.ContainsKey(node.SlotKey))
                .Select(node => NodeDirectory(node.SlotKey) + "/data/Mods")
                .Order(StringComparer.Ordinal)
                .ToArray();

    // SE-1348: a restore re-seeds these Mods folders from the candidate's pinned seed (the world's Workshop
    // mods, 2 GB of a real backup). Seeds are written once, so nothing else would bring them back.
    internal static string[] ReseededMods(BundleManifest manifest, string[] rebuiltMods) =>
        (manifest.InitialDirectories ?? [])
            .Where(seed =>
                (manifest.ConfigFiles ?? []).Any(file =>
                    file.Path.StartsWith(seed.Value + "/Mods/", StringComparison.Ordinal)
                )
            )
            .Select(seed => seed.Key + "/Mods")
            .Except(rebuiltMods, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    // SE-1348: each node's configuration files that its seed pins, plugins included. PrepareNodeConfiguration
    // writes them again before every start, so a copy in the snapshot is never used.
    private static HashSet<string> PinnedConfigFiles(BundleManifest manifest)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in manifest.Nodes)
        {
            if (node.ConfigurationSeed is not { } seed)
                continue;
            string target = NodeDirectory(node.SlotKey) + "/config/";
            foreach (var file in manifest.ConfigFiles ?? [])
                if (file.Path.StartsWith(seed + "/", StringComparison.Ordinal))
                    files.Add(target + file.Path[(seed.Length + 1)..]);
        }
        return files;
    }

    // The node configuration directories whose pinned files a snapshot leaves out.
    internal static string[] PinnedConfig(BundleManifest manifest) =>
        manifest
            .Nodes.Where(node => node.ConfigurationSeed is not null)
            .Select(node => NodeDirectory(node.SlotKey) + "/config")
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string NodeDirectory(string slotKey) =>
        "nodes/" + ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(slotKey))[..24];

    // SE-1348: what a process writes again on its own: patched game assemblies (Magnetar's Preloader writes
    // them on every start), native wrapper and compile caches, and logs. SE-1969: the Gateway's rotated logs too
    // (200 MB of a live backup).
    private static readonly string[] RegeneratedRules =
    [
        "nodes/*/config/Preloader",
        "nodes/*/data/NativeWrapperCache",
        "nodes/*/data/Performance/Cache",
        "nodes/*/config/*.log",
        "nodes/*/data/*.log",
        "gateway/gateway.log",
        "gateway/gateway.log.<n>",
        "storage/storage.log",
        "storage/storage.log.<n>",
        "plugin-shared/.uploads",
    ];

    internal static bool Regenerated(string relative)
    {
        // SE-2296: the storage service's log, like the Gateway's.
        foreach (string log in new[] { "gateway/gateway.log", "storage/storage.log" })
            if (
                relative == log
                || relative.StartsWith(log + ".", StringComparison.Ordinal)
                    && relative[(log.Length + 1)..] is { Length: > 0 } rotation
                    && rotation.All(char.IsAsciiDigit)
            )
                return true;
        // SE-2296: uploads to the shared storage service that did not finish; the service purges them after an hour and
        // makes the directory again at its start. Deleted entries (plugin-shared/.trash) stay: they undo a removal.
        if (
            relative == "plugin-shared/.uploads"
            || relative.StartsWith("plugin-shared/.uploads/", StringComparison.Ordinal)
        )
            return true;
        string[] parts = relative.Split('/');
        if (parts.Length < 3 || parts[0] != "nodes")
            return false;
        return parts[2] == "config" && parts.Length >= 4 && parts[3] == "Preloader"
            || parts[2] == "data" && parts.Length >= 4 && parts[3] == "NativeWrapperCache"
            || parts[2] == "data"
                && parts.Length >= 5
                && parts[3] == "Performance"
                && parts[4] == "Cache"
            || parts.Length == 4
                && parts[2] is "config" or "data"
                && parts[3].EndsWith(".log", StringComparison.Ordinal);
    }

    // Writes the left-out Mods folders from the candidate's pinned seed, as InitializeData does: read-only
    // store objects are linked, anything else is copied, and every file is checked against its pin.
    private static void Reseed(
        string staging,
        BundleManifest candidate,
        string configRoot,
        string[] mods
    )
    {
        foreach (string relative in mods)
        {
            string destination = relative[..^"/Mods".Length];
            string target = Path.Combine(staging, relative);
            // Data that was never seeded is seeded whole, Mods included, before its first start.
            if (!Directory.Exists(Path.Combine(staging, destination)))
                continue;
            string source = candidate.InitialDirectories![destination] + "/Mods/";
            foreach (
                var pin in candidate.ConfigFiles!.Where(file =>
                    file.Path.StartsWith(source, StringComparison.Ordinal)
                )
            )
            {
                string copy = Path.Combine(target, pin.Path[source.Length..]);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                string file = Path.Combine(configRoot, pin.Path);
                if (!Quasar.ClusterDeployment.ClusterContentStore.TryLinkReadOnly(file, copy))
                {
                    using var input = File.OpenRead(file);
                    using var output = new FileStream(copy, FileMode.CreateNew);
                    input.CopyTo(output);
                    output.Flush(true);
                }
                if (HashFile(copy) != pin.Sha256.ToLowerInvariant())
                    throw new InvalidDataException("Mod seed changed during restore.");
            }
        }
    }

    // A stopped runtime must be complete and free of links. A live one changes under the walk: entries that
    // vanish (retention deletes old saves) are skipped, and files written after the walk are not copied.
    // SE-2650: neither kind takes what is no regular file. Sockets, pipes and device nodes hold no data, opening
    // one fails or blocks, and a restore could not make it again; the process that owns one makes it at its start.
    // The region relay on the main host leaves its socket at runtime/gateway-relay.sock, also when it has stopped.
    // Symbolic links are still refused: a link can point out of the runtime, so a snapshot that skipped it would
    // look complete without being it.
    private static (string[] Directories, string[] Files) Walk(string runtime, bool online)
    {
        if (!online)
        {
            string[] files = ExecutionBundle.RefuseTree(runtime);
            return (
                Directory.EnumerateDirectories(runtime, "*", SearchOption.AllDirectories).ToArray(),
                files.Where(IsRegularFile).ToArray()
            );
        }
        var entries = new DirectoryInfo(runtime)
            .EnumerateFileSystemInfos(
                "*",
                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }
            )
            .ToArray();
        if (
            (File.GetAttributes(runtime) & FileAttributes.ReparsePoint) != 0
            || entries.Any(entry => (entry.Attributes & FileAttributes.ReparsePoint) != 0)
        )
            throw new InvalidDataException("Runtime paths must not contain symbolic links.");
        return (
            entries.OfType<DirectoryInfo>().Select(entry => entry.FullName).ToArray(),
            entries.OfType<FileInfo>().Select(entry => entry.FullName).Where(IsRegularFile).ToArray()
        );
    }

    /// <summary>False for a socket, a pipe or a device node. True for a regular file, and for a path that has vanished
    /// meanwhile or cannot be asked about: the copy then reports it as before.</summary>
    internal static bool IsRegularFile(string path)
    {
        if (!OperatingSystem.IsLinux())
            return true;
        // struct statx has the same layout on every architecture: stx_mode is the 16-bit field at offset 28.
        Span<byte> buffer = stackalloc byte[256];
        const int currentDirectory = -100,
            noFollow = 0x100,
            typeOnly = 0x1;
        try
        {
            if (statx(currentDirectory, path, noFollow, typeOnly, ref buffer[0]) != 0)
                return true;
        }
        catch (EntryPointNotFoundException)
        {
            return true;
        }
        return (BitConverter.ToUInt16(buffer[28..]) & 0xF000) == 0x8000;
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int statx(int directory, string path, int flags, uint mask, ref byte buffer);

    // What an online copy leaves out: the live registry database, which the Gateway's consistent copy
    // replaces; the export area, which holds that copy; temporary names of writes still in flight; sockets.
    // A restore is a crash at the registry copy time, and none of these survive a crash usefully.
    internal static bool LeftOutOnline(string relative)
    {
        string name = Path.GetFileName(relative);
        return relative.StartsWith("gateway/exports/", StringComparison.Ordinal)
            || relative.StartsWith("gateway/registry/" + RegistryFile, StringComparison.Ordinal)
            || name.EndsWith(".tmp", StringComparison.Ordinal)
            || name.Contains(".tmp-", StringComparison.Ordinal)
            || name.EndsWith(".part", StringComparison.Ordinal)
            || name.EndsWith(".partial", StringComparison.Ordinal)
            || name.EndsWith(".sock", StringComparison.Ordinal);
    }

    // False when an online source vanished before it was opened.
    private static bool WriteFile(
        TarWriter writer,
        string source,
        string name,
        bool online,
        Dictionary<string, string> files,
        Dictionary<string, int> modes
    )
    {
        FileStream input;
        try
        {
            input = online ? OpenHeld(source) : File.OpenRead(source);
        }
        catch (Exception error)
            when (online && error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        using (input)
        {
            int mode = OperatingSystem.IsWindows()
                ? 448
                : (int)File.GetUnixFileMode(input.SafeFileHandle) & 511;
            using var data = new SnapshotFileStream(input);
            writer.WriteEntry(
                new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = data,
                    Mode = (UnixFileMode)mode,
                }
            );
            if (data.Shrunk)
                Console.Error.WriteLine(
                    $"snapshot: {name} shrank while it was copied; its end is zero-filled."
                );
            files.Add(name, data.Sha256());
            modes.Add(name, mode);
        }
        return true;
    }

    // SE-2915: running processes hold some runtime files, like the Gateway storage's .storage.lock under an exclusive
    // flock. File.OpenRead takes a shared flock on Linux and denies writers on Windows, so either holder failed the
    // capture. Reading under someone else's lock is the crash-consistent copy every online file gets anyway.
    internal static FileStream OpenHeld(string path)
    {
        if (!OperatingSystem.IsLinux())
            return new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
        const int readOnlyCloseOnExec = 0x80000;
        var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
            Open(path, readOnlyCloseOnExec),
            ownsHandle: true
        );
        if (handle.IsInvalid)
        {
            int errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            string message =
                $"{path}: {System.Runtime.InteropServices.Marshal.GetPInvokeErrorMessage(errno)}";
            const int noEntry = 2;
            throw errno == noEntry
                ? new FileNotFoundException(message, path)
                : new IOException(message);
        }
        return new FileStream(handle, FileAccess.Read);
    }

    /// <summary>SE-2651: the archive's larger files in archive order, SHA-256 and size each, for a receiver that
    /// then asks only for the ones it lacks (<see cref="Quasar.ClusterDeployment.SparseArchive"/>).</summary>
    internal void WriteSparseIndex(string clusterId, Guid id, Stream output)
    {
        if (PlanOf(clusterId, id) is { } plan)
        {
            Quasar.ClusterDeployment.SparseArchive.WriteIndex(plan.Index, output);
            return;
        }
        string archive = ArchivePath(clusterId, id);
        Describe(archive, clusterId, id);
        using var input = File.OpenRead(archive);
        Quasar.ClusterDeployment.SparseArchive.WriteIndex(SparseCandidates(input), output);
    }

    /// <summary>SE-2651: the archive without the files whose bit is set in <paramref name="omit"/>, one bit per file
    /// of the index. The receiver puts its own copies back and checks the archive's SHA-256.</summary>
    internal void WriteSparse(string clusterId, Guid id, byte[] omit, Stream output)
    {
        if (PlanOf(clusterId, id) is { } plan)
        {
            StreamPlan(plan, omit, output);
            return;
        }
        using var input = File.OpenRead(ArchivePath(clusterId, id));
        Quasar.ClusterDeployment.SparseArchive.WriteSparse(
            input,
            SparseCandidates(input),
            omit,
            output
        );
    }

    // The manifest has every file's SHA-256 from the capture, so listing them reads no file data.
    private static List<Quasar.ClusterDeployment.SparseArchive.Candidate> SparseCandidates(
        FileStream archive
    )
    {
        var manifest = ReadManifest(archive);
        return Quasar.ClusterDeployment.SparseArchive.Candidates(
            archive,
            name => manifest.Files.GetValueOrDefault(name)
        );
    }

    private static string ValidArtifactId(string artifactId) =>
        artifactId.Length is < 1 or > 128
        || artifactId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')
            ? throw new InvalidDataException("Invalid artifact ID.")
            : artifactId;

    internal HostContract.HostSnapshot Describe(
        string archive,
        string clusterId,
        Guid id,
        string? expectedBundle = null,
        string? expectedFence = null
    )
    {
        using var input = File.OpenRead(archive);
        var manifest = ReadManifest(input);
        using var reader = new TarReader(input);
        if (
            manifest.ClusterId != clusterId
            || manifest.HostId != hostId
            || manifest.SnapshotId != id
            || expectedBundle is not null && manifest.BundleManifestSha256 != expectedBundle
            || expectedFence is not null && manifest.CaptureFence != expectedFence
        )
            throw new InvalidDataException(ProvenanceMismatch);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.Name == ManifestEntry)
                continue;
            ValidateEntryPath(entry.Name);
            if (
                entry.EntryType == TarEntryType.Directory
                && manifest.Directories.TryGetValue(entry.Name, out int mode)
                && (int)entry.Mode == mode
                && seen.Add(entry.Name)
            )
                continue;
            if (
                !manifest.Modes.TryGetValue(entry.Name, out int fileMode)
                || (int)entry.Mode != fileMode
            )
                throw new InvalidDataException("Snapshot permissions mismatch.");
            if (
                entry.EntryType != TarEntryType.RegularFile
                || !manifest.Files.TryGetValue(entry.Name, out var hash)
                || !seen.Add(entry.Name)
            )
                throw new InvalidDataException("Unexpected snapshot file.");
            string actual = entry.DataStream is null
                ? ExecutionBundle.Hash([])
                : Convert.ToHexString(SHA256.HashData(entry.DataStream)).ToLowerInvariant();
            if (actual != hash)
                throw new InvalidDataException("Snapshot file checksum mismatch.");
        }
        if (seen.Count != manifest.Files.Count + manifest.Directories.Count)
            throw new InvalidDataException("Incomplete snapshot.");
        return new(
            clusterId,
            hostId,
            id,
            manifest.Revision,
            manifest.BundleManifestSha256,
            HashFile(archive),
            new FileInfo(archive).Length
        );
    }

    internal void Restore(HostContract.HostSnapshotRestore request, bool preview = false)
    {
        if (request.RestoreId == Guid.Empty)
            throw new InvalidDataException("Restore ID is required.");
        RefuseDuringOnlineCapture(request.ClusterId);
        nodes.EnsureStopped(request.ClusterId);
        gateway.EnsureStopped(request.ClusterId);
        var attachment = attachments.GetAll().Single(a => a.ClusterId == request.ClusterId);
        var candidate = ExecutionBundle.Load(
            request.CandidateManifestPath,
            request.CandidateManifestSha256
        );
        var current = ExecutionBundle.Load(
            attachment.BundleManifestPath!,
            attachment.BundleManifestSha256!
        );
        if (
            candidate.Manifest.ClusterId != request.ClusterId
            || candidate.Manifest.HostId != hostId
            || candidate.Manifest.RuntimeRoot != current.Manifest.RuntimeRoot
        )
            throw new InvalidDataException(
                "Restore requires a verified candidate for the same Host and runtime root."
            );
        string runtime = candidate.Manifest.RuntimeRoot!;
        string archive = ArchivePath(request.ClusterId, request.SnapshotId);
        if (HashFile(archive) != request.ArchiveSha256)
            throw new InvalidDataException("Snapshot archive hash mismatch.");
        string parent = Path.GetDirectoryName(runtime)!;
        string staging = Path.Combine(parent, ".restore-" + request.RestoreId.ToString("N"));
        string previous = runtime + ".before-restore-" + request.RestoreId.ToString("N");
        string marker = Path.Combine(runtime, ".quasar-restore.json");
        string journal = Path.Combine(
            stateDirectory,
            "restores",
            request.RestoreId.ToString("N") + ".json"
        );
        var identity = new
        {
            request.RestoreId,
            request.SnapshotId,
            request.ArchiveSha256,
            request.CandidateManifestSha256,
            revision = candidate.Manifest.Revision,
            activated = false,
        };
        byte[] identityBytes = JsonSerializer.SerializeToUtf8Bytes(identity, Json);
        if (File.Exists(marker))
        {
            using var recorded = JsonDocument.Parse(File.ReadAllBytes(marker));
            if (recorded.RootElement.GetProperty("restoreId").GetGuid() == request.RestoreId)
            {
                if (
                    recorded.RootElement.GetProperty("archiveSha256").GetString()
                        != request.ArchiveSha256
                    || recorded.RootElement.GetProperty("candidateManifestSha256").GetString()
                        != request.CandidateManifestSha256
                )
                    throw new InvalidOperationException("Restore ID is bound to different input.");
                if (File.Exists(journal))
                    File.Delete(journal);
                if (!preview)
                    PausedClusters.Resume(request.ClusterId);
                return;
            }
        }
        if (candidate.Manifest.Revision == current.Manifest.Revision)
            throw new InvalidDataException(
                "Restore requires a newly prepared deployment with fresh node/admin/executor credential environment references; credential rotation produces a new revision."
            );
        if (!Directory.Exists(runtime) && Directory.Exists(previous))
            Directory.Move(previous, runtime);
        // SE-2027: a preview extracts and verifies the whole snapshot, then leaves it in place for the restore
        // that follows with the same identity. Extracting a live-sized snapshot takes far longer than the rest.
        string previewed = staging + ".preview.json";
        bool reuse =
            Directory.Exists(staging)
            && File.Exists(previewed)
            && File.ReadAllBytes(previewed).AsSpan().SequenceEqual(identityBytes);
        bool keep = false;
        if (!reuse)
        {
            File.Delete(previewed);
            if (Directory.Exists(staging))
            {
                ExecutionBundle.RefuseTree(staging);
                Directory.Delete(staging, true);
            }
            Directory.CreateDirectory(staging);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    staging,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
        }
        try
        {
            using var input = File.OpenRead(archive);
            var manifest = ReadManifest(input);
            using var reader = new TarReader(input);
            if (
                manifest.ClusterId != request.ClusterId
                || manifest.HostId != hostId
                || manifest.SnapshotId != request.SnapshotId
            )
                throw new InvalidDataException("Snapshot belongs to a different cluster or Host.");
            ExecutionBundle.RequireCompatibleStorage(
                candidate.Manifest.StorageFormats,
                manifest.StorageFormats
            );
            if (
                (manifest.RebuiltMods ?? [])
                    .Except(RebuiltMods(candidate.Manifest), StringComparer.Ordinal)
                    .Any()
            )
                throw new InvalidDataException(
                    "The snapshot left out node mods that the candidate deployment does not pin; prepare it from a profile with its mods."
                );
            if (
                (manifest.ReseededMods ?? [])
                    .Except(
                        ReseededMods(candidate.Manifest, RebuiltMods(candidate.Manifest)),
                        StringComparer.Ordinal
                    )
                    .Any()
                || (manifest.PinnedConfig ?? [])
                    .Except(PinnedConfig(candidate.Manifest), StringComparer.Ordinal)
                    .Any()
            )
                throw new InvalidDataException(
                    "The snapshot left out mods or node configuration that the candidate deployment does not seed."
                );
            var credentials = Credentials(
                candidate.Manifest,
                request.CandidateExecutorTokenEnvironmentVariable
            );
            if (
                credentials.Length == 0
                || credentials.Intersect(manifest.CredentialHashes).Any()
                || credentials
                    .Intersect(Credentials(current.Manifest, attachment.TokenEnvironmentVariable))
                    .Any()
            )
                throw new InvalidDataException(
                    "Restore requires new runtime credentials; use new environment references and rotate every node/admin/executor token."
                );
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (!reuse)
                Extract(
                    request.ClusterId,
                    reader,
                    manifest,
                    staging,
                    seen,
                    candidate.Manifest,
                    Path.GetDirectoryName(Path.GetFullPath(request.CandidateManifestPath))!
                );
            if (preview)
            {
                // One sync before the marker: a marker that survives a crash vouches for data on disk.
                SyncTree(staging);
                File.WriteAllBytes(previewed, identityBytes);
                keep = true;
                return;
            }
            File.Delete(previewed);
            SyncTree(staging);
            File.WriteAllBytes(Path.Combine(staging, ".quasar-restore.json"), identityBytes);
            if (candidate.Manifest.Gateway is not null)
            {
                string registry = Path.Combine(staging, "gateway/registry");
                if (!Directory.Exists(registry))
                    throw new InvalidDataException("Snapshot has no Gateway Registry.");
                File.WriteAllBytes(
                    Path.Combine(registry, "managed-restore.json"),
                    JsonSerializer.SerializeToUtf8Bytes(
                        new
                        {
                            restoreId = request.RestoreId,
                            revision = candidate.Manifest.Revision,
                        },
                        Json
                    )
                );
            }
            if (Directory.Exists(previous))
                throw new InvalidOperationException(
                    "Previous restore data exists; reconcile it before another restore."
                );
            Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
            using (
                var file = new FileStream(
                    journal + ".tmp",
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                file.Write(JsonSerializer.SerializeToUtf8Bytes(request, Json));
                file.Flush(true);
            }
            File.Move(journal + ".tmp", journal, true);
            if (Directory.Exists(runtime))
                Directory.Move(runtime, previous);
            Directory.Move(staging, runtime); // Keep previous data for explicit recovery.
            File.Delete(journal);
            PausedClusters.Resume(request.ClusterId);
            // One full runtime per restore adds up; only the newest is a useful way back (SE-217).
            foreach (
                string older in Directory
                    .EnumerateDirectories(parent, Path.GetFileName(runtime) + ".before-restore-*")
                    .Where(p => p != previous)
            )
                try
                {
                    Quasar.ClusterDeployment.ClusterStagingSweep.DeleteTree(older);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine(
                        $"cluster={request.ClusterId} older runtime {older} not removed: {error.Message}"
                    );
                }
        }
        finally
        {
            if (!keep && Directory.Exists(staging))
                Directory.Delete(staging, true);
        }
    }

    private static void Extract(
        string clusterId,
        TarReader reader,
        SnapshotManifest manifest,
        string staging,
        HashSet<string> seen,
        BundleManifest candidate,
        string configRoot
    )
    {
        long files = 0,
            bytes = 0;
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.Name == ManifestEntry)
                continue;
            ValidateEntryPath(entry.Name);
            if (
                entry.EntryType == TarEntryType.Directory
                && manifest.Directories.TryGetValue(entry.Name, out int mode)
                && (int)entry.Mode == mode
                && seen.Add(entry.Name)
            )
            {
                Directory.CreateDirectory(Path.Combine(staging, entry.Name["runtime/".Length..]));
                continue;
            }
            if (
                !manifest.Modes.TryGetValue(entry.Name, out int fileMode)
                || (int)entry.Mode != fileMode
            )
                throw new InvalidDataException("Snapshot permissions mismatch.");
            if (
                entry.EntryType != TarEntryType.RegularFile
                || !manifest.Files.TryGetValue(entry.Name, out string? hash)
                || !entry.Name.StartsWith("runtime/", StringComparison.Ordinal)
                || !seen.Add(entry.Name)
            )
                throw new InvalidDataException("Unexpected snapshot entry.");
            string relative = entry.Name["runtime/".Length..];
            if (
                relative.Split('/').Any(p => p is "" or "." or "..")
                || relative.Contains('\\')
                || Path.IsPathRooted(relative)
            )
                throw new InvalidDataException("Snapshot entry escapes runtime root.");
            string path = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var output = new FileStream(path, FileMode.CreateNew))
                entry.DataStream?.CopyTo(output); // No fsync per file: SyncTree once covers them all (SE-2027).
            if (HashFile(path) != hash)
                throw new InvalidDataException("Snapshot file checksum mismatch.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, (UnixFileMode)fileMode);
            bytes += entry.Length;
            if (++files % 50_000 == 0)
                Console.Error.WriteLine(
                    $"cluster={clusterId} restore extracted {files} of {manifest.Files.Count} files, "
                        + $"{bytes / (1024 * 1024)} MB, in {started.Elapsed.TotalSeconds:F0} s"
                );
        }
        if (seen.Count != manifest.Files.Count + manifest.Directories.Count)
            throw new InvalidDataException("Snapshot is incomplete.");
        Reseed(staging, candidate, configRoot, manifest.ReseededMods ?? []);
        if (!OperatingSystem.IsWindows())
            foreach (var (name, mode) in manifest.Directories.OrderByDescending(d => d.Key.Length))
                File.SetUnixFileMode(
                    Path.Combine(staging, name["runtime/".Length..]),
                    (UnixFileMode)mode
                );
        Console.Error.WriteLine(
            $"cluster={clusterId} restore extracted {files} files, {bytes / (1024 * 1024)} MB, "
                + $"in {started.Elapsed.TotalSeconds:F0} s"
        );
    }

    // Flushes everything under root to disk at once. On Linux one syncfs replaces an fsync per file,
    // which cost hours on a snapshot of 670,000 files (SE-2027).
    private static void SyncTree(string root)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        if (OperatingSystem.IsLinux())
        {
            int fd = Open(root, 0);
            if (fd < 0)
                throw new IOException(
                    $"Cannot open {root} to sync it (errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})."
                );
            try
            {
                if (SyncFs(fd) != 0)
                    throw new IOException(
                        $"syncfs failed for {root} (errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})."
                    );
            }
            finally
            {
                Close(fd);
            }
        }
        else
            foreach (
                string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            )
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite))
                    stream.Flush(true);
        Console.Error.WriteLine($"restore sync of {root} took {started.Elapsed.TotalSeconds:F1} s");
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "syncfs", SetLastError = true)]
    private static extern int SyncFs(int fd);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);

    private const string ManifestEntry = "snapshot.json";
    private const string ProvenanceMismatch = "Snapshot provenance mismatch.";

    private static string TooManyFiles(int count) =>
        $"The runtime has too many files for one snapshot: {count}, at most {MaxManifestFiles}. Something in it is producing too many files; "
        + "find and remove them. maxSnapshotFiles in host.json raises the cap.";

    // QSR-26: the manifest holds a path, hash and mode per file, about 250 bytes each; a 273,000 file runtime
    // outgrew the earlier 64 MiB cap. SE-2035: a runtime past the file cap means something writes too many files,
    // which has to be fixed there. maxSnapshotFiles in host.json raises it up to MaxManifestFilesLimit: reading a
    // manifest holds its path and hash tables, about 1 KB per file. SE-2054: the default is 1,000,000 for now,
    // because Quasar rewrites the local Host's host.json and the live runtime is close to 500,000 files. Set it
    // back to 500,000 once SE-2054 is fixed.
    internal static int MaxManifestFiles = 1_000_000;
    internal const int MaxManifestFilesLimit = 2_000_000;

    // At least 512 MiB, about 1 KB per file above that.
    internal static long MaxManifestBytes => Math.Max(512L * 1024 * 1024, MaxManifestFiles * 1024L);

    // Schema 2 archives start with the manifest. Schema 3 archives are written in one pass and end with it.
    // Schema 4 is schema 3 with content left out that a restore or a start writes again (SE-1348); a Host
    // that cannot do that refuses it.
    // Leaves the stream at the start for the caller's own pass.
    private static SnapshotManifest ReadManifest(Stream archive)
    {
        SnapshotManifest? manifest = null;
        bool first = false,
            last = false;
        using (var reader = new TarReader(archive, leaveOpen: true))
            for (int index = 0; reader.GetNextEntry() is { } entry; index++)
            {
                last = false;
                if (entry.Name != ManifestEntry)
                    continue;
                if (
                    manifest is not null
                    || entry.EntryType != TarEntryType.RegularFile
                    || entry.Length <= 0
                    || entry.DataStream is null
                )
                    throw new InvalidDataException("Invalid snapshot manifest.");
                if (entry.Length > MaxManifestBytes)
                    throw new InvalidDataException(
                        $"Snapshot manifest exceeds {MaxManifestBytes} bytes."
                    );
                manifest =
                    JsonSerializer.Deserialize<SnapshotManifest>(entry.DataStream, Json)
                    ?? throw new InvalidDataException("Missing snapshot manifest.");
                first = index == 0;
                last = true;
            }
        archive.Position = 0;
        if (manifest?.Files is { Count: var count } && count > MaxManifestFiles)
            throw new InvalidDataException(
                $"The snapshot has {count} files, more than the {MaxManifestFiles} this Host allows. "
                    + "Set maxSnapshotFiles in host.json to the value of the Host that took it."
            );
        if (
            manifest is null
            || !(manifest.SchemaVersion == 2 && first || manifest.SchemaVersion is 3 or 4 && last)
            || manifest.Files.Count < 1
            || manifest.Files.Count > MaxManifestFiles
            || manifest.Directories is null
            || manifest.Modes is null
            || manifest.Directories.Count > MaxManifestFiles
            || manifest.Modes.Count != manifest.Files.Count
            || manifest.Modes.Values.Concat(manifest.Directories.Values).Any(m => m < 0 || m > 511)
        )
            throw new InvalidDataException("Unsupported snapshot schema or file count.");
        return manifest;
    }

    private static int Mode(string path) =>
        OperatingSystem.IsWindows() ? 448 : (int)File.GetUnixFileMode(path) & 511;

    private static void ValidateEntryPath(string name)
    {
        if (!name.StartsWith("runtime/", StringComparison.Ordinal))
            throw new InvalidDataException("Snapshot entry is outside runtime.");
        string relative = name["runtime/".Length..].TrimEnd('/');
        if (
            relative.Split('/').Any(p => p is "" or "." or "..")
            || relative.Contains('\\')
            || Path.IsPathRooted(relative)
        )
            throw new InvalidDataException("Snapshot entry escapes runtime root.");
    }

    private static string[] Credentials(BundleManifest manifest, string executorVariable)
    {
        var variables = manifest
            .Nodes.SelectMany(n => n.SecretEnvironment ?? [])
            .Concat(manifest.Gateway?.SecretEnvironment ?? [])
            .Append(new("executor", executorVariable))
            .Distinct();
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, name) in variables)
        {
            string value =
                Environment.GetEnvironmentVariable(name)
                ?? throw new InvalidOperationException("Missing runtime credential: " + name);
            if (key == "CLUSTER_ADMIN_TOKENS")
            {
                using var tokens = JsonDocument.Parse(File.ReadAllBytes(value));
                foreach (var entry in tokens.RootElement.GetProperty("tokens").EnumerateArray())
                foreach (string field in new[] { "sha256", "previousSha256" })
                    if (
                        entry.TryGetProperty(field, out var hash)
                        && hash.ValueKind == JsonValueKind.String
                    )
                    {
                        string text = hash.GetString()!;
                        if (text.Length != 64 || !text.All(Uri.IsHexDigit))
                            throw new InvalidDataException("Invalid scoped token hash.");
                        hashes.Add(text.ToLowerInvariant());
                    }
            }
            else
                hashes.Add(ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(value)));
        }
        return hashes.ToArray();
    }

    private static string HashFile(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }
}

// A source file read once into the archive. Its length is fixed when it is opened: a file that keeps
// growing is cut there, and one that shrinks is zero-filled to keep the archive valid. The bytes are
// hashed as they pass.
internal sealed class SnapshotFileStream(FileStream source) : Stream
{
    private readonly long _length = source.Length;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _position;
    internal bool Shrunk { get; private set; }
    public override bool CanRead => true;
    public override bool CanSeek => true; // TarWriter reads the entry size from Length.
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int wanted = (int)Math.Min(buffer.Length, _length - _position);
        if (wanted == 0)
            return 0;
        int read = Shrunk ? 0 : source.Read(buffer[..wanted]);
        if (read == 0)
        {
            Shrunk = true;
            buffer[..wanted].Clear();
            read = wanted;
        }
        _hash.AppendData(buffer[..read]);
        _position += read;
        return read;
    }

    internal string Sha256() => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _hash.Dispose();
        base.Dispose(disposing);
    }
}
