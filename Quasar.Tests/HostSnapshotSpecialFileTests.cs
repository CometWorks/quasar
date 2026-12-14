extern alias Host;
using System.Diagnostics;
using System.Formats.Tar;
using System.Net.Sockets;
using System.Text.Json;
using Quasar.Host.Contract.V1;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2650: a runtime holds files that are no data, such as the Unix socket the main host's region relay leaves at
// runtime/gateway-relay.sock. A snapshot cannot read them and a restore could not make them again, so every snapshot
// kind leaves them out. Before, the stopped-cluster backup opened the socket and failed with ENXIO.
public sealed class HostSnapshotSpecialFileTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "host-snapshot-special-" + Guid.NewGuid().ToString("N")
    );
    private readonly string _variable =
        "QUASAR_TEST_SNAPSHOT_EXECUTOR_" + Guid.NewGuid().ToString("N");

    public HostSnapshotSpecialFileTests() =>
        Environment.SetEnvironmentVariable(_variable, "fixture-token");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_variable, null);
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private (HostApp.DeploymentSnapshots Snapshots, string Hash, Socket Listener) Create()
    {
        string runtime = Path.Combine(_root, "runtime"),
            state = Path.Combine(_root, "state");
        void Write(string relative, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(runtime, relative))!);
            File.WriteAllText(Path.Combine(runtime, relative), text);
        }
        Write("gateway/registry/registry.db", "live");
        Write("gateway/exports/registry-op1/registry.db", "copy");
        Write("nodes/one/data/cluster/saves/P-1/g1-s1.mps", "save");
        // The relay's socket, where the main host of a cluster with regions has it, and one deeper down. Their
        // names do not end in .sock: the file type decides, not the name.
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(runtime, "gateway-relay.sock")));
        listener.Listen();
        using (
            var deeper = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        )
            deeper.Bind(new UnixDomainSocketEndPoint(Path.Combine(runtime, "gateway/control")));
        using (
            Process fifo = Process.Start("mkfifo", [Path.Combine(runtime, "nodes/one/data/pipe")])
        )
            fifo.WaitForExit();
        Assert.True(File.Exists(Path.Combine(runtime, "nodes/one/data/pipe")));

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
            hash,
            listener
        );
    }

    private static string[] Entries(HostApp.DeploymentSnapshots snapshots, HostSnapshot saved)
    {
        var names = new List<string>();
        using var reader = new TarReader(
            File.OpenRead(snapshots.ArchivePath("cluster", saved.SnapshotId))
        );
        while (reader.GetNextEntry() is { } entry)
        {
            Assert.True(
                entry.EntryType is TarEntryType.RegularFile or TarEntryType.Directory,
                $"{entry.Name} is a {entry.EntryType}"
            );
            names.Add(entry.Name);
        }
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void AStoppedSnapshotLeavesOutSocketsAndPipes()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash, listener) = Create();
        using (listener)
        {
            HostSnapshot saved = snapshots.Capture(
                new("cluster", Guid.NewGuid(), hash, new string('f', 64))
            );
            string[] names = Entries(snapshots, saved);
            Assert.Contains("runtime/gateway/registry/registry.db", names);
            Assert.Contains("runtime/gateway/exports/registry-op1/registry.db", names);
            Assert.Contains("runtime/nodes/one/data/cluster/saves/P-1/g1-s1.mps", names);
            Assert.DoesNotContain("runtime/gateway-relay.sock", names);
            Assert.DoesNotContain("runtime/gateway/control", names);
            Assert.DoesNotContain("runtime/nodes/one/data/pipe", names);
        }
    }

    [Fact]
    public void AnOnlineSnapshotLeavesThemOutByTypeNotByName()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash, listener) = Create();
        using (listener)
        {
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
            string[] names = Entries(snapshots, saved);
            Assert.Contains("runtime/gateway/registry/registry.db", names);
            Assert.Contains("runtime/nodes/one/data/cluster/saves/P-1/g1-s1.mps", names);
            Assert.DoesNotContain("runtime/gateway-relay.sock", names);
            Assert.DoesNotContain("runtime/gateway/control", names);
            Assert.DoesNotContain("runtime/nodes/one/data/pipe", names);
        }
    }

    [Fact]
    public void ASymbolicLinkStillFailsTheSnapshot()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (snapshots, hash, listener) = Create();
        using (listener)
        {
            File.CreateSymbolicLink(
                Path.Combine(_root, "runtime/nodes/one/data/link"),
                "/etc/hostname"
            );
            Assert.Throws<InvalidDataException>(() =>
                snapshots.Capture(new("cluster", Guid.NewGuid(), hash, new string('f', 64)))
            );
        }
    }
}
