extern alias Host;
using System.Security.Cryptography;
using System.Text.Json;
using Quasar.ClusterDeployment;
using Quasar.Host.Contract.V1;
using Quasar.Services;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2873: the update backup of a 70 GB live runtime wrote all of it into a tar and read that back several times,
// 13 minutes with the cluster down, to store 370 MB that were new. An incremental snapshot is streamed from the
// runtime, a file the store has is never read, and the store seals the archive once from what it holds.
public sealed partial class IncrementalSnapshotTests : IDisposable
{
    private string _root = Path.Combine(
        Path.GetTempPath(),
        "incremental-snapshot-" + Guid.NewGuid().ToString("N")
    );
    private readonly string _variable = "QUASAR_TEST_INCREMENTAL_" + Guid.NewGuid().ToString("N");
    private readonly string _restoredVariable =
        "QUASAR_TEST_INCREMENTAL_RESTORED_" + Guid.NewGuid().ToString("N");

    public IncrementalSnapshotTests()
    {
        Environment.SetEnvironmentVariable(_variable, "fixture-token");
        Environment.SetEnvironmentVariable(_restoredVariable, "restored-token");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_variable, null);
        Environment.SetEnvironmentVariable(_restoredVariable, null);
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private string Runtime => Path.Combine(_root, "runtime");
    private string Store => Path.Combine(_root, "backups");
    private string Bundle => Path.Combine(_root, "config/bundle.json");

    private void Write(string relative, int bytes, int seed)
    {
        string path = Path.Combine(Runtime, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] data = new byte[bytes];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
    }

    private (HostApp.DeploymentSnapshots Snapshots, string Hash) CreateHost(TimeSpan settle)
    {
        for (int i = 0; i < 12; i++)
            Write($"nodes/one/data/cluster/voxel/base/planet-{i}.vx2", 200_000, i);
        Write("nodes/one/data/premade-world/SANDBOX_0_0_0_.sbs", 300_000, 100);
        Write("nodes/one/data/cluster/saves/P-1/g1-s1.mps", 150_000, 200);
        Write("nodes/one/data/cluster/saves/P-1/" + new string('n', 120) + ".mps", 150_000, 201); // a pax long name
        Write("nodes/one/config/small.cfg", 200, 300);
        Write("nodes/one/data/empty.txt", 0, 301);
        Write("gateway/gateway.log", 50_000, 302); // left out: the Gateway writes it again
        string state = Path.Combine(_root, "state");
        Directory.CreateDirectory(Store);
        string hash = WriteBundle(Bundle, "revision-1");
        var attachments = new HostApp.AttachmentStore(
            state,
            [new("cluster", "http://127.0.0.1:29417", _variable, Bundle, hash, Runtime)]
        );
        return (
            new HostApp.DeploymentSnapshots(
                state,
                "us",
                attachments,
                new HostApp.NodeActualizer(state, "us"),
                new HostApp.GatewayActualizer(state, "us")
            )
            {
                CacheSettle = settle,
            },
            hash
        );
    }

    private string WriteBundle(string path, string revision)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(
                new HostApp.BundleManifest(
                    1,
                    revision,
                    [],
                    [],
                    RuntimeRoot: Runtime,
                    ClusterId: "cluster",
                    HostId: "us",
                    StorageFormats: new()
                    {
                        ["world"] = "se1-sandbox-v1",
                        ["registry"] = "registry-v1",
                        ["plugins"] = "plugins-v1",
                    }
                ),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
            )
        );
        return HostApp.ExecutionBundle.Hash(File.ReadAllBytes(path));
    }

    // What ClusterBackupService.StoreArchiveAsync does with an incremental snapshot, without the HTTP between.
    private (HostSnapshot Snapshot, long Transferred, string Path) Backup(
        HostApp.DeploymentSnapshots snapshots,
        string hash,
        Action? beforeStream = null
    )
    {
        var planned = snapshots.Capture(
            new("cluster", Guid.NewGuid(), hash, new string('a', 64), Incremental: true)
        );
        Assert.Equal(("", 0L), (planned.ArchiveSha256, planned.ArchiveBytes));
        using var index = new MemoryStream();
        snapshots.WriteSparseIndex("cluster", planned.SnapshotId, index);
        byte[] omit = SparseArchive.Omit(
            SparseArchive.ReadIndex(index.ToArray()),
            sha => ClusterBackupStore.HasObject(Store, sha)
        );
        beforeStream?.Invoke();
        using var frames = new MemoryStream();
        snapshots.WriteSparse("cluster", planned.SnapshotId, omit, frames);
        frames.Position = 0;
        string directory = Path.Combine(Store, planned.SnapshotId.ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "us.tar");
        using var reader = new SparseArchive.Reader(
            frames,
            sha => ClusterBackupStore.OpenObject(Store, sha)
        );
        long written = ClusterBackupStore.WriteFrames(Store, path, reader);
        var (bytes, sha256) = ClusterBackupStore.Seal(Store, path);
        Assert.Equal(written, bytes);
        snapshots.Release("cluster", planned.SnapshotId, sha256);
        return (
            planned with
            {
                ArchiveSha256 = sha256,
                ArchiveBytes = bytes,
            },
            index.Length + omit.Length + frames.Length,
            path
        );
    }

    // The stored archive goes back to the Host, which checks it and restores it as the runtime.
    private async Task RestoreAsync(
        HostApp.DeploymentSnapshots snapshots,
        HostSnapshot snapshot,
        string path,
        string revision
    )
    {
        using (var archive = ClusterBackupStore.Open(Store, path))
            await snapshots.ReceiveAsync(
                "cluster",
                snapshot.SnapshotId,
                snapshot.ArchiveSha256,
                archive,
                default
            );
        string candidate = Path.Combine(_root, "config", revision + ".json");
        snapshots.Restore(
            new(
                "cluster",
                Guid.NewGuid(),
                snapshot.SnapshotId,
                snapshot.ArchiveSha256,
                candidate,
                WriteBundle(candidate, revision),
                _restoredVariable
            )
        );
    }

    private Dictionary<string, string> Contents() =>
        Directory
            .EnumerateFiles(Runtime, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".quasar-restore.json", StringComparison.Ordinal))
            .ToDictionary(
                f => Path.GetRelativePath(Runtime, f),
                f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))
            );

    [Fact]
    public async Task ARestoreOfAnIncrementalBackupBringsBackTheRuntime()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost(TimeSpan.Zero);
        Write("nodes/one/data/cluster/voxel/base/planet-large.vx2", 5_000_000, 700); // streamed by the seal
        var first = Backup(snapshots, hash);
        var expected = Contents();
        expected.Remove("gateway/gateway.log");

        // The cluster ran on: a new save, a rewritten one; then the backup of before is restored.
        Write("nodes/one/data/cluster/saves/P-1/g1-s2.mps", 150_000, 400);
        Write("nodes/one/data/cluster/saves/P-1/g1-s1.mps", 150_000, 401);
        var second = Backup(snapshots, hash);
        await RestoreAsync(snapshots, first.Snapshot, first.Path, "revision-2");
        Assert.Equal(expected, Contents());

        // And the one after, though it never read the files that the first one stored.
        await RestoreAsync(snapshots, second.Snapshot, second.Path, "revision-3");
        Assert.Equal(16 + 3, Contents().Count);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(BytesOf(150_000, 401))),
            Contents()["nodes/one/data/cluster/saves/P-1/g1-s1.mps"]
        );
    }

    private static byte[] BytesOf(int count, int seed)
    {
        byte[] data = new byte[count];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Fact]
    public void ASecondBackupReadsOnlyTheFilesThatChanged()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost(TimeSpan.Zero);
        var first = Backup(snapshots, hash);
        // Hashed while planning, then sent, since the store had none of them.
        Assert.Equal(2 * 3_000_000 + 200, snapshots.LastReadBytes);
        Assert.True(first.Transferred > 2_900_000, $"the first backup sent {first.Transferred} bytes");

        Write("nodes/one/data/cluster/saves/P-1/g1-s2.mps", 150_000, 400);
        var second = Backup(snapshots, hash);

        // The new save, hashed and then sent, and the small files, which the skeleton holds inline. No file the
        // store has was read.
        Assert.Equal(2 * 150_000 + 200, snapshots.LastReadBytes);
        Assert.True(second.Transferred < 200_000, $"the second backup sent {second.Transferred} bytes");
    }

    [Fact]
    public async Task ARewriteThatKeepsTheSizeAndModifiedTimeIsStillSeen()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost(TimeSpan.Zero);
        Backup(snapshots, hash);
        string save = Path.Combine(Runtime, "nodes/one/data/cluster/saves/P-1/g1-s1.mps");
        var modified = File.GetLastWriteTimeUtc(save);
        File.WriteAllBytes(save, BytesOf(150_000, 500));
        File.SetLastWriteTimeUtc(save, modified); // the change time moves on regardless
        var second = Backup(snapshots, hash);
        Assert.Equal(2 * 150_000 + 200, snapshots.LastReadBytes);
        await RestoreAsync(snapshots, second.Snapshot, second.Path, "revision-2");
        Assert.Equal(BytesOf(150_000, 500), File.ReadAllBytes(save));
    }

    [Fact]
    public void AFileWrittenJustBeforeTheListingIsReadAgainNextTime()
    {
        if (!OperatingSystem.IsLinux())
            return;
        // Every file was just written: within one clock tick a later write could keep all its times.
        var (snapshots, hash) = CreateHost(TimeSpan.FromHours(1));
        Backup(snapshots, hash);
        var second = Backup(snapshots, hash);
        // Every file is hashed again, but the store has them all, so only the tar headers and small files cross.
        Assert.Equal(3_000_000 + 200, snapshots.LastReadBytes);
        Assert.True(second.Transferred < 100_000, $"sent {second.Transferred}");
    }

    [Fact]
    public void ARuntimeThatChangesAfterTheListingFailsTheCapture()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost(TimeSpan.Zero);
        Backup(snapshots, hash);
        var error = Assert.Throws<InvalidOperationException>(() =>
            Backup(
                snapshots,
                hash,
                () => Write("nodes/one/data/cluster/voxel/base/planet-5.vx2", 200_000, 600)
            )
        );
        Assert.Contains("planet-5.vx2", error.Message);
    }

    // A file over 4 MiB is checked as it streams, a smaller one ahead on a worker thread.
    [Theory]
    [InlineData(200_000)]
    [InlineData(5_000_000)]
    public void ADamagedObjectFailsTheSealAndTheNextBackupStoresTheFileAgain(int size)
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost(TimeSpan.Zero);
        if (size > 200_000)
            Write("nodes/one/data/cluster/voxel/base/planet-large.vx2", size, 700);
        Backup(snapshots, hash);
        // An object of the store gets damaged: same length, other bytes.
        string damaged = Directory
            .EnumerateFiles(
                Path.Combine(Store, ClusterBackupStore.Objects),
                "*",
                SearchOption.AllDirectories
            )
            .First(f => new FileInfo(f).Length == size);
        File.SetUnixFileMode(damaged, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllBytes(damaged, new byte[size]);

        Assert.Throws<InvalidDataException>(() => Backup(snapshots, hash));
        Assert.False(File.Exists(damaged));
        var third = Backup(snapshots, hash);
        Assert.Equal(size + 200, snapshots.LastReadBytes); // the cache knew it; the store did not
        Assert.True(File.Exists(damaged));
        using var archive = ClusterBackupStore.Open(Store, third.Path);
        Assert.Equal(
            third.Snapshot.ArchiveSha256,
            Convert.ToHexString(SHA256.HashData(archive)),
            ignoreCase: true
        );
    }

    // The same over the Host's command port, with the client Quasar uses.
    [Fact]
    public async Task QuasarsClientTakesTheStreamThroughTheHostsRoutes()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost(TimeSpan.Zero);
        string state = Path.Combine(_root, "state");
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        var config = new HostApp.HostExecutorConfig("executor", "us", 2, [], state, new(url, _variable));
        using var shutdown = new CancellationTokenSource();
        using var server = new HostApp.HostCommandServer(
            config.Command!,
            config,
            new HostApp.AttachmentStore(
                state,
                [new("cluster", "http://127.0.0.1:29417", _variable, Bundle, hash, Runtime)]
            ),
            new HostApp.GatewaySpecStore(state),
            new HostApp.GatewayActualizer(state, "us")
        );
        server.Start(shutdown.Token);
        try
        {
            var client = new ClusterHostClient(new HttpClient());
            var cluster = new Quasar.Models.ClusterDefinition
            {
                UniqueName = "cluster",
                HostCommandUrl = url,
                HostCommandTokenEnvironmentVariable = _variable,
            };
            Assert.True((await client.GetStatusAsync(cluster, default)).Data.IncrementalSnapshots);
            async Task<(HostSnapshot Snapshot, long Transferred)> BackupAsync()
            {
                var planned = (
                    await client.CaptureSnapshotAsync(
                        cluster,
                        new("cluster", Guid.NewGuid(), hash, new string('a', 64), Incremental: true),
                        default
                    )
                ).Data;
                using var frames = new MemoryStream();
                long transferred = await client.TransferSnapshotFramesAsync(
                    cluster,
                    planned.SnapshotId,
                    sha => ClusterBackupStore.HasObject(Store, sha),
                    frames,
                    default
                );
                frames.Position = 0;
                string directory = Path.Combine(Store, planned.SnapshotId.ToString("N"));
                Directory.CreateDirectory(directory);
                using var reader = new SparseArchive.Reader(
                    frames,
                    sha => ClusterBackupStore.OpenObject(Store, sha)
                );
                ClusterBackupStore.WriteFrames(Store, Path.Combine(directory, "us.tar"), reader);
                var (bytes, sha256) = ClusterBackupStore.Seal(Store, Path.Combine(directory, "us.tar"));
                var snapshot = planned with { ArchiveSha256 = sha256, ArchiveBytes = bytes };
                await client.ReleaseSnapshotAsync(cluster, snapshot, default);
                return (snapshot, transferred);
            }
            var first = await BackupAsync();
            Assert.True(first.Transferred > 2_900_000, $"sent {first.Transferred}");
            Write("nodes/one/data/cluster/saves/P-1/g1-s2.mps", 150_000, 400);
            var second = await BackupAsync();
            Assert.True(second.Transferred < 200_000, $"sent {second.Transferred}");
            Assert.NotEqual(first.Snapshot.ArchiveSha256, second.Snapshot.ArchiveSha256);
        }
        finally
        {
            shutdown.Cancel();
        }
    }

    [Fact]
    public void AnOnlineCaptureCannotBeIncremental()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost(TimeSpan.Zero);
        Assert.Throws<InvalidDataException>(() =>
            snapshots.Capture(
                new(
                    "cluster",
                    Guid.NewGuid(),
                    hash,
                    new string('a', 64),
                    Online: true,
                    BytesPerSecond: 1,
                    Incremental: true
                )
            )
        );
    }
}
