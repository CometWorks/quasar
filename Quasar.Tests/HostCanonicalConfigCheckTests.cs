extern alias Host;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PluginSdk.Config;
using Xunit;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// A plugin config like Performance 1.24.0's (SE-2866): its default comes from the node's environment, so the
// envelope Quasar records in its own process differs from the one each node computes.
public sealed class EnvironmentDefaultConfig : PluginConfig
{
    private int count = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLUSTER_NODE_ID")) ? 6 : 2;

    [IntOption(2, 64, "Worker threads")]
    public int Count
    {
        get => count;
        set => SetField(ref count, value);
    }
}

// The same config with a constant default, like Performance 1.24.1.
public sealed class ConstantDefaultConfig : PluginConfig
{
    private int count = 6;

    [IntOption(2, 64, "Worker threads")]
    public int Count
    {
        get => count;
        set => SetField(ref count, value);
    }
}

// SE-2872: the Host runs every prepared node's plugin configs through the node's own managed configuration check, in a
// child with that node's launch environment, and fails the preparation with the differing paths.
public sealed class HostCanonicalConfigCheckTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private const string Executable = "Dependencies/payload/Magnetar/MagnetarInterim.bin";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "host-canonical-check-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    /// <summary>A prepared bundle with a Regular node and a World Authority, each holding this test assembly as the
    /// plugin and the envelope of <typeparamref name="T"/> as recorded here, without the node environment.</summary>
    private HostApp.ExecutionBundle Stage<T>(string? pluginHash = null, Func<HostApp.NodeSpawnSpec, HostApp.NodeSpawnSpec>? edit = null)
        where T : PluginConfig, new()
    {
        Assert.Null(Environment.GetEnvironmentVariable("CLUSTER_NODE_ID"));
        string artifacts = Path.Combine(_root, "installation"), configuration = Path.Combine(_root, "configuration");
        string magnetar = Path.Combine(artifacts, Path.GetDirectoryName(Executable)!);
        Directory.CreateDirectory(Path.Combine(magnetar, "Libraries/MagnetarInterim"));
        File.WriteAllText(Path.Combine(artifacts, Executable), "");
        File.Copy(typeof(ConfigStorage).Assembly.Location, Path.Combine(magnetar, "Libraries/MagnetarInterim/PluginSdk.dll"), true);
        string plugin = typeof(EnvironmentDefaultConfig).Assembly.Location;
        string envelope = ConfigStorage.SaveJson(new T());
        var nodes = new List<HostApp.NodeSpawnSpec>();
        foreach (var (slot, role) in new[] { ("node-0", Admin.NodeRole.Regular), ("wa", Admin.NodeRole.WorldAuthority) })
        {
            string seed = Path.Combine(configuration, "config", slot);
            Directory.CreateDirectory(Path.Combine(seed, "Local/fake"));
            File.Copy(plugin, Path.Combine(seed, "Local/fake/Fake.dll"), true);
            string canonical = Path.Combine(seed, "canonical.json");
            File.WriteAllText(canonical, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                revision = "r1",
                plugins = new[]
                {
                    new
                    {
                        id = "fake",
                        assemblySha256 = pluginHash ?? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(plugin))),
                        configType = typeof(T).FullName,
                        configuration = JsonDocument.Parse(envelope).RootElement,
                    },
                },
            }));
            var node = new HostApp.NodeSpawnSpec(slot, role, slot, Executable, "{runDirectory}",
                ["-config", "/unused", "-ds64", AppContext.BaseDirectory],
                new()
                {
                    ["CLUSTER_PLUGIN_CONFIGURATION"] = canonical,
                    ["CLUSTER_PLUGIN_CONFIGURATION_SHA256"] = new string('a', 64),
                    ["CLUSTER_NODE_LOCAL_INDEX"] = "0",
                },
                [], ConfigurationSeed: "config/" + slot);
            nodes.Add(edit?.Invoke(node) ?? node);
        }
        var manifest = new HostApp.BundleManifest(1, "r1", [], [.. nodes], ArtifactRoot: artifacts, ClusterId: "demo", HostId: "one");
        string path = Path.Combine(configuration, "bundle.json");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
        File.WriteAllBytes(path, bytes);
        return HostApp.ExecutionBundle.Load(path, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static string Hashes(string directory) => string.Join("\n", Directory
        .EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(file => file + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))));

    [LinuxFact]
    public async Task ADefaultReadFromTheNodeEnvironmentFailsThePreparationWithTheDifferingPath()
    {
        var bundle = Stage<EnvironmentDefaultConfig>();
        string before = Hashes(_root);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            HostApp.CanonicalConfigCheck.CheckAsync(bundle, "demo", "one", default));
        string[] lines = error.Message.Split('\n');
        // Both nodes find the same difference, so they share its lines.
        Assert.Equal(["node-0, wa:", "  FAIL Quasar.Tests.EnvironmentDefaultConfig", "     /defaults/count: canonical 6, plugin 2"],
            lines[1..]);
        // The check only reads the prepared bundle; nothing of it, or of a running deployment, changes.
        Assert.Equal(before, Hashes(_root));
    }

    [LinuxFact]
    public async Task AConstantDefaultPassesOnEveryNode()
    {
        var bundle = Stage<ConstantDefaultConfig>();
        await HostApp.CanonicalConfigCheck.CheckAsync(bundle, "demo", "one", default);
    }

    [LinuxFact]
    public async Task APluginMissingFromTheBundleFailsThePreparation()
    {
        var bundle = Stage<ConstantDefaultConfig>(pluginHash: new string('0', 64));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            HostApp.CanonicalConfigCheck.CheckAsync(bundle, "demo", "one", default));
        Assert.Contains("\n  ERROR fake: no DLL in ", error.Message);
    }

    [LinuxFact]
    public async Task ABundleWithoutItsPluginSdkFailsThePreparationWithTheReason()
    {
        var bundle = Stage<ConstantDefaultConfig>();
        File.Delete(Path.Combine(_root, "installation/Dependencies/payload/Magnetar/Libraries/MagnetarInterim/PluginSdk.dll"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            HostApp.CanonicalConfigCheck.CheckAsync(bundle, "demo", "one", default));
        Assert.Contains("\n  ERROR ", error.Message);
        Assert.Contains("PluginSdk.dll", error.Message);
    }

    [Fact]
    public void NodesWithDifferentProblemsAreListedApart()
    {
        string message = HostApp.CanonicalConfigCheck.Message([.. Enumerable.Range(0, 7).Select(i => ($"node-{i}", new List<string>
            { "FAIL A", "   /defaults/count: canonical 6, plugin 2" })), ("wa", ["ERROR B: boom"])]);
        Assert.Equal(["node-0, node-1, node-2, node-3, node-4 and 2 more nodes:", "  FAIL A", "     /defaults/count: canonical 6, plugin 2",
            "wa:", "  ERROR B: boom"], message.Split('\n')[1..]);
    }

    [LinuxFact]
    public void TheCheckRunsInTheEnvironmentTheNodeIsLaunchedWith()
    {
        // A credential the Host does not hold yet must not stop the check: a config default can't depend on it.
        var bundle = Stage<ConstantDefaultConfig>(edit: node => node with
            { SecretEnvironment = new() { ["CLUSTER_JOIN_TOKEN"] = "UNSET_" + Guid.NewGuid().ToString("N") } });
        var wa = bundle.Manifest.Nodes[1];
        var start = HostApp.CanonicalConfigCheck.StartInfo(bundle, "demo", "one", wa, Path.Combine(_root, "run"))!;
        Assert.Equal("wa", start.Environment["CLUSTER_NODE_ID"]);
        Assert.Equal("WA", start.Environment["CLUSTER_NODE_ROLE"]);
        Assert.Equal("wa", start.Environment["CLUSTER_SLOT_ID"]);
        Assert.Equal("demo", start.Environment["CLUSTER_ID"]);
        Assert.Equal("1", start.Environment["CLUSTER_LOCAL_WORLD_MODS"]);
        Assert.Equal("0", start.Environment["CLUSTER_NODE_LOCAL_INDEX"]);
        // With the canonical file set, the SDK would install it and wait for the loader.
        Assert.False(start.Environment.ContainsKey("CLUSTER_PLUGIN_CONFIGURATION"));
        Assert.False(start.Environment.ContainsKey("CLUSTER_PLUGIN_CONFIGURATION_SHA256"));
        Assert.False(start.Environment.ContainsKey("CLUSTER_JOIN_TOKEN"));
        string configuration = Path.Combine(_root, "configuration");
        Assert.Equal(["deployment", "canonical-check", Path.Combine(configuration, "config/wa/canonical.json"),
            Path.Combine(_root, "installation/Dependencies/payload/Magnetar/Libraries/MagnetarInterim/PluginSdk.dll"),
            Path.Combine(configuration, "config/wa/Local"), AppContext.BaseDirectory], start.ArgumentList.TakeLast(6));
        Assert.True(Directory.Exists(start.WorkingDirectory));

        // A node without a managed plugin configuration doesn't check it at Serving either.
        var unmanaged = wa with { Environment = [] };
        Assert.Null(HostApp.CanonicalConfigCheck.StartInfo(bundle, "demo", "one", unmanaged, Path.Combine(_root, "run2")));
    }
}
