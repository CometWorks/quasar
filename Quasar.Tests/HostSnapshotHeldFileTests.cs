extern alias Host;
using System.Formats.Tar;
using System.Text.Json;
using Quasar.Host.Contract.V1;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2915: an online snapshot copies a running cluster, whose processes hold some of its files open. The Gateway's
// storage keeps runtime/plugin-shared/.storage.lock under an exclusive flock for as long as it runs, and .NET's
// File.OpenRead takes a shared flock on Linux, so the first online backup after the storage came failed on it.
// On Windows a writer that lets others read blocks File.OpenRead the same way, because that one denies writers.
public sealed class HostSnapshotHeldFileTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "host-snapshot-held-" + Guid.NewGuid().ToString("N")
    );
    private readonly string _variable =
        "QUASAR_TEST_SNAPSHOT_EXECUTOR_" + Guid.NewGuid().ToString("N");

    public HostSnapshotHeldFileTests() =>
        Environment.SetEnvironmentVariable(_variable, "fixture-token");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_variable, null);
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private (HostApp.DeploymentSnapshots Snapshots, string Hash) Create(string runtime)
    {
        string state = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        string path = Path.Combine(_root, "config/bundle.json");
        var manifest = new HostApp.BundleManifest(
            1,
            "revision-1",
            [],
            [],
            new HostApp.GatewaySpawnSpec("gateway", "{runRoot}", [], []),
            RuntimeRoot: runtime,
            ClusterId: "cluster",
            HostId: "host"
        );
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
            )
        );
        string hash = HostApp.ExecutionBundle.Hash(File.ReadAllBytes(path));
        var attachments = new HostApp.AttachmentStore(
            state,
            [new("cluster", "http://127.0.0.1:29416", _variable, path, hash, runtime)]
        );
        return (
            new HostApp.DeploymentSnapshots(
                state,
                "host",
                attachments,
                new HostApp.NodeActualizer(state, "host"),
                new HostApp.GatewayActualizer(state, "host")
            ),
            hash
        );
    }

    // On Linux FileShare.None is the exclusive flock the storage takes; on Windows a writer that shares everything,
    // as Rust opens files there.
    private static FileStream Hold(string path) =>
        new(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            OperatingSystem.IsWindows() ? FileShare.ReadWrite | FileShare.Delete : FileShare.None
        );

    [Fact]
    public void AnOnlineSnapshotCopiesFilesThatRunningProcessesHold()
    {
        string runtime = Path.Combine(_root, "runtime");
        Directory.CreateDirectory(Path.Combine(runtime, "plugin-shared/blobs"));
        Directory.CreateDirectory(Path.Combine(runtime, "gateway/exports/registry-op1"));
        File.WriteAllText(
            Path.Combine(runtime, "gateway/exports/registry-op1/registry.db"),
            "copy"
        );
        File.WriteAllText(Path.Combine(runtime, "plugin-shared/blobs/one"), "blob");
        var (snapshots, hash) = Create(runtime);
        using var storageLock = Hold(Path.Combine(runtime, "plugin-shared/.storage.lock"));
        using var log = Hold(Path.Combine(runtime, "plugin-shared/storage.log"));
        log.Write("written"u8);
        log.Flush();

        HostSnapshot saved = snapshots.Capture(
            new(
                "cluster",
                Guid.NewGuid(),
                hash,
                new string('f', 64),
                Online: true,
                RegistryArtifactId: "registry-op1",
                RegistrySha256: HostApp.ExecutionBundle.Hash("copy"u8.ToArray()),
                BytesPerSecond: 1 << 30
            )
        );

        var contents = new Dictionary<string, string>();
        using (
            var reader = new TarReader(
                File.OpenRead(snapshots.ArchivePath("cluster", saved.SnapshotId))
            )
        )
            while (reader.GetNextEntry() is { } entry)
                if (entry.EntryType == TarEntryType.RegularFile)
                    contents[entry.Name] = entry.DataStream is { } data
                        ? new StreamReader(data).ReadToEnd()
                        : "";
        Assert.Equal("", contents["runtime/plugin-shared/.storage.lock"]);
        Assert.Equal("written", contents["runtime/plugin-shared/storage.log"]);
        Assert.Equal("blob", contents["runtime/plugin-shared/blobs/one"]);
        // The holders still have their files: the copy took no lock of its own that they would notice.
        storageLock.Write("x"u8);
        log.Write("x"u8);
    }

    // The online walk skips what retention deleted after it listed the runtime; it knows those by this exception.
    [Fact]
    public void AFileThatVanishedStillReadsAsNotFound()
    {
        Directory.CreateDirectory(_root);
        Assert.Throws<FileNotFoundException>(() =>
            HostApp.DeploymentSnapshots.OpenHeld(Path.Combine(_root, "gone"))
        );
    }
}
