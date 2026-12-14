extern alias Host;
using System.Security.Cryptography;
using System.Text.Json;
using Quasar.ClusterDeployment;
using Quasar.Host.Contract.V1;
using Quasar.Services;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2651: a backup pulled a Host's whole snapshot archive every time, also the files the backup store had already;
// over the slow link to a region host that took an hour. The Host now lists the archive's files and sends only
// the ones the store lacks. A real Host snapshot on one side, the real backup store on the other.
public sealed class SparseSnapshotTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "sparse-snapshot-" + Guid.NewGuid().ToString("N")
    );
    private readonly string _variable =
        "QUASAR_TEST_SPARSE_EXECUTOR_" + Guid.NewGuid().ToString("N");

    public SparseSnapshotTransferTests() =>
        Environment.SetEnvironmentVariable(_variable, "fixture-token");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_variable, null);
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private string Runtime => Path.Combine(_root, "runtime");

    private void Write(string relative, int bytes, int seed)
    {
        string path = Path.Combine(Runtime, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] data = new byte[bytes];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
    }

    private (HostApp.DeploymentSnapshots Snapshots, string Hash) CreateHost()
    {
        // What a region host's runtime is made of: voxel base files and premade world copies that never change,
        // and the partition saves, of which a stop writes a few new ones.
        for (int i = 0; i < 12; i++)
            Write($"nodes/one/data/cluster/voxel/base/planet-{i}.vx2", 200_000, i);
        Write("nodes/one/data/premade-world/SANDBOX_0_0_0_.sbs", 300_000, 100);
        Write("nodes/one/data/cluster/saves/P-1/g1-s1.mps", 150_000, 200);
        Write("nodes/one/data/cluster/saves/P-1/" + new string('n', 120) + ".mps", 150_000, 201); // a pax long name
        Write("nodes/one/config/small.cfg", 200, 300);
        string state = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        string path = Path.Combine(_root, "config/bundle.json");
        var manifest = new HostApp.BundleManifest(
            1,
            "revision-1",
            [],
            [],
            RuntimeRoot: Runtime,
            ClusterId: "cluster",
            HostId: "us"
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
            [new("cluster", "http://127.0.0.1:29416", _variable, path, hash, Runtime)]
        );
        return (
            new HostApp.DeploymentSnapshots(
                state,
                "us",
                attachments,
                new HostApp.NodeActualizer(state, "us"),
                new HostApp.GatewayActualizer(state, "us")
            ),
            hash
        );
    }

    // What ClusterHostClient.TransferSnapshotSparseAsync does, without the HTTP between the two sides.
    private static (byte[] Archive, long Transferred, int Reused) Transfer(
        HostApp.DeploymentSnapshots snapshots,
        HostSnapshot snapshot,
        string store
    )
    {
        using var index = new MemoryStream();
        snapshots.WriteSparseIndex("cluster", snapshot.SnapshotId, index);
        byte[] omit = SparseArchive.Omit(
            SparseArchive.ReadIndex(index.ToArray()),
            sha => ClusterBackupStore.HasObject(store, sha)
        );
        using var frames = new MemoryStream();
        snapshots.WriteSparse("cluster", snapshot.SnapshotId, omit, frames);
        frames.Position = 0;
        using var reader = new SparseArchive.Reader(
            frames,
            sha => ClusterBackupStore.OpenObject(store, sha)
        );
        using var archive = new MemoryStream();
        reader.CopyTo(archive);
        return (archive.ToArray(), index.Length + omit.Length + frames.Length, reader.ReusedFiles);
    }

    [Fact]
    public void ASecondBackupTransfersOnlyWhatChanged()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost();
        string store = Path.Combine(_root, "backups");
        Directory.CreateDirectory(store);

        // The first backup: the store is empty, everything crosses.
        HostSnapshot first = snapshots.Capture(
            new("cluster", Guid.NewGuid(), hash, new string('a', 64))
        );
        var (bytes, transferred, reused) = Transfer(snapshots, first, store);
        Assert.Equal(
            first.ArchiveSha256,
            Convert.ToHexString(SHA256.HashData(bytes)),
            ignoreCase: true
        );
        Assert.Equal(0, reused);
        // Every file's bytes cross; only the tar headers between them shrink.
        Assert.InRange(transferred, 2_900_000, first.ArchiveBytes + 4096);
        Directory.CreateDirectory(Path.Combine(store, "one"));
        ClusterBackupStore.Write(
            store,
            Path.Combine(store, "one", "us.tar"),
            new MemoryStream(bytes)
        );

        // The cluster ran and stopped again: one new save, one save rewritten, the rest as it was.
        Write("nodes/one/data/cluster/saves/P-1/g1-s2.mps", 150_000, 400);
        Write("nodes/one/data/cluster/saves/P-1/g1-s1.mps", 150_000, 401);
        HostSnapshot second = snapshots.Capture(
            new("cluster", Guid.NewGuid(), hash, new string('b', 64))
        );
        (bytes, transferred, reused) = Transfer(snapshots, second, store);

        // The archive is the Host's, byte for byte, and the store takes it like a whole download.
        Assert.Equal(second.ArchiveBytes, bytes.Length);
        Assert.Equal(
            second.ArchiveSha256,
            Convert.ToHexString(SHA256.HashData(bytes)),
            ignoreCase: true
        );
        Directory.CreateDirectory(Path.Combine(store, "two"));
        var stored = ClusterBackupStore.Write(
            store,
            Path.Combine(store, "two", "us.tar"),
            new MemoryStream(bytes)
        );
        Assert.Equal(second.ArchiveSha256, stored.Sha256, ignoreCase: true);

        // 14 of the 16 larger files were in the store: the 12 voxel files, the premade world and the long-named save.
        Assert.Equal(14, reused);
        Assert.True(second.ArchiveBytes > 3_000_000, $"archive {second.ArchiveBytes}");
        Assert.True(
            transferred < 400_000,
            $"{transferred} of {second.ArchiveBytes} bytes crossed; only the two saves of 150,000 bytes should"
        );
    }

    // The same over the Host's command port, with the client Quasar uses.
    [Fact]
    public async Task QuasarsClientGetsTheArchiveThroughTheHostsRoutes()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost();
        string state = Path.Combine(_root, "state"),
            store = Path.Combine(_root, "backups");
        Directory.CreateDirectory(store);
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        var config = new HostApp.HostExecutorConfig(
            "executor",
            "us",
            2,
            [],
            state,
            new(url, _variable)
        );
        using var shutdown = new CancellationTokenSource();
        using var server = new HostApp.HostCommandServer(
            config.Command!,
            config,
            new HostApp.AttachmentStore(
                state,
                [
                    new(
                        "cluster",
                        "http://127.0.0.1:29416",
                        _variable,
                        Path.Combine(_root, "config/bundle.json"),
                        hash,
                        Runtime
                    ),
                ]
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
            Assert.True((await client.GetStatusAsync(cluster, default)).Data.SparseSnapshots);

            async Task<(byte[] Archive, long Transferred, int Reused)> Download(
                HostSnapshot snapshot
            )
            {
                using var output = new MemoryStream();
                var (transferred, _, reused) = await client.TransferSnapshotSparseAsync(
                    cluster,
                    snapshot,
                    sha => ClusterBackupStore.HasObject(store, sha),
                    sha => ClusterBackupStore.OpenObject(store, sha),
                    output,
                    default
                );
                return (output.ToArray(), transferred, reused);
            }

            HostSnapshot first = snapshots.Capture(
                new("cluster", Guid.NewGuid(), hash, new string('a', 64))
            );
            var whole = await Download(first);
            Assert.Equal(first.ArchiveBytes, whole.Archive.Length);
            Assert.Equal(0, whole.Reused);
            Directory.CreateDirectory(Path.Combine(store, "one"));
            ClusterBackupStore.Write(
                store,
                Path.Combine(store, "one", "us.tar"),
                new MemoryStream(whole.Archive)
            );

            Write("nodes/one/data/cluster/saves/P-1/g1-s2.mps", 150_000, 400);
            HostSnapshot second = snapshots.Capture(
                new("cluster", Guid.NewGuid(), hash, new string('b', 64))
            );
            var sparse = await Download(second);
            Assert.Equal(
                second.ArchiveSha256,
                Convert.ToHexString(SHA256.HashData(sparse.Archive)),
                ignoreCase: true
            );
            Assert.Equal(15, sparse.Reused);
            Assert.True(
                sparse.Transferred < 250_000,
                $"{sparse.Transferred} of {second.ArchiveBytes} bytes crossed"
            );
        }
        finally
        {
            shutdown.Cancel();
        }
    }

    [Fact]
    public void AListThatDoesNotFitTheIndexIsRefused()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost();
        HostSnapshot snapshot = snapshots.Capture(
            new("cluster", Guid.NewGuid(), hash, new string('a', 64))
        );
        Assert.Throws<InvalidDataException>(() =>
            snapshots.WriteSparse("cluster", snapshot.SnapshotId, new byte[1], new MemoryStream())
        );
        Assert.Throws<InvalidDataException>(() => SparseArchive.ReadIndex(new byte[41]));
    }

    [Fact]
    public void ACopyInTheStoreThatIsNotTheHostsFileFailsTheArchiveCheck()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash) = CreateHost();
        string store = Path.Combine(_root, "backups");
        Directory.CreateDirectory(Path.Combine(store, "one"));
        HostSnapshot first = snapshots.Capture(
            new("cluster", Guid.NewGuid(), hash, new string('a', 64))
        );
        ClusterBackupStore.Write(
            store,
            Path.Combine(store, "one", "us.tar"),
            new MemoryStream(Transfer(snapshots, first, store).Archive)
        );
        // An object of the store gets damaged: same length, other bytes.
        string damaged = Directory
            .EnumerateFiles(
                Path.Combine(store, ClusterBackupStore.Objects),
                "*",
                SearchOption.AllDirectories
            )
            .First(f => new FileInfo(f).Length == 200_000);
        File.SetUnixFileMode(damaged, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllBytes(damaged, new byte[200_000]);

        HostSnapshot second = snapshots.Capture(
            new("cluster", Guid.NewGuid(), hash, new string('b', 64))
        );
        byte[] rebuilt = Transfer(snapshots, second, store).Archive;
        // The caller compares this with the Host's SHA-256 and fails the backup, as for a damaged download.
        Assert.NotEqual(
            second.ArchiveSha256.ToLowerInvariant(),
            Convert.ToHexString(SHA256.HashData(rebuilt)).ToLowerInvariant()
        );
    }
}
