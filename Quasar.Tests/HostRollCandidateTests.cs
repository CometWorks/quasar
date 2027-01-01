extern alias Host;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2095: what a Host says differs between its active bundle and a roll candidate. A roll carries one plugin (code or
// configuration) or the cluster package; anything the running Gateway, World Authority or a respawned node's data
// would not pick up is refused.
public sealed class HostRollCandidateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "host-roll-candidate-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TestDirectory.Delete(_root);
    }

    private sealed record Variant(string Revision, Dictionary<string, string> Installation, Dictionary<string, string> Plugins,
        Dictionary<string, string> Configuration, string[] ModIds, string Gc = "server",
        Dictionary<string, string>? ModFiles = null, string ArtifactRoot = "/artifacts", string? RegistrySeed = null);

    // What every mod of a variant holds, by path inside its folder.
    private static readonly Dictionary<string, string> ModFiles = new()
    {
        ["Data/Scripts/Main/Session.cs"] = "script-1",
        ["Data/Blocks.sbc"] = "blocks-1",
        ["Models/Block.mwm"] = "model-1",
        ["Textures/Block.dds"] = "texture-1",
        ["Data/PlanetDataFiles/Moon/front.png"] = "map-1",
        ["metadata.mod"] = "meta-1",
    };

    private static Variant Base() => new("rev-a",
        new()
        {
            ["Package/registry/ClusterRegistry.dll"] = "registry-1",
            ["Package/plugins/ClusterNode/ClusterNode.dll"] = "cluster-1",
            ["Dependencies/payload/DedicatedServer/DedicatedServer64/Sandbox.Game.dll"] = "ds-1",
            ["Dependencies/payload/Magnetar/MagnetarInterim.bin"] = "magnetar-1",
            ["Dependencies/payload/CommonPlugins/Octahedron/Octahedron.dll"] = "oct-1",
        },
        new() { ["ClusterNode"] = "cluster-1", ["Octahedron"] = "oct-1", ["Hangar"] = "hangar-1" },
        new() { ["Octahedron"] = "{\"speed\":100}", ["Hangar"] = "{\"slots\":3}" },
        ["111"]);

    private (HostApp.BundleManifest Manifest, string Path) Write(string name, Variant variant)
    {
        string directory = System.IO.Path.Combine(_root, name);
        var configFiles = new List<HostApp.BundleFile>();
        void File(string relative, string content)
        {
            string full = System.IO.Path.Combine(directory, relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            System.IO.File.WriteAllText(full, content);
            configFiles.Add(new(relative, Convert.ToHexString(SHA256.HashData(System.IO.File.ReadAllBytes(full))).ToLowerInvariant()));
        }
        var nodes = new List<HostApp.NodeSpawnSpec>();
        foreach (string slot in new[] { "node-1", "wa" })
        {
            foreach ((string folder, string dll) in variant.Plugins)
            {
                File($"config/{slot}/Local/{folder}/{folder}.dll", dll);
                // The manifest names absolute bundle paths, so it differs between any two bundles.
                File($"config/{slot}/Local/{folder}/{folder}.xml",
                    $"<PluginData><Id>id.{folder}</Id><Path>{directory}</Path></PluginData>");
            }
            File($"config/{slot}/canonical.json", JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                revision = variant.Revision,
                plugins = variant.Plugins.Select(plugin => new Dictionary<string, object>
                {
                    ["id"] = "id." + plugin.Key,
                    ["assemblySha256"] = plugin.Value,
                    ["configuration"] = JsonDocument.Parse(variant.Configuration.GetValueOrDefault(plugin.Key, "{}")).RootElement,
                }),
            }));
            File($"seed/{slot}/Mods/.quasar-profile-mods", variant.Revision);
            foreach (string mod in variant.ModIds)
                foreach ((string file, string content) in variant.ModFiles ?? ModFiles)
                    File($"seed/{slot}/Mods/{mod}.sbm/{file}", mod + content);
            nodes.Add(new(slot, slot == "wa" ? Admin.NodeRole.WorldAuthority : Admin.NodeRole.Regular, slot,
                "Dependencies/payload/Magnetar/MagnetarInterim.bin", "{runDirectory}",
                ["-config", "/run/" + slot, "-ds64", variant.ArtifactRoot + "/Dependencies/payload/DedicatedServer/DedicatedServer64"],
                new()
                {
                    ["SPACE_ENGINEERS_ROOT"] = variant.ArtifactRoot + "/Dependencies/payload/DedicatedServer",
                    ["CLUSTER_CONFIG_HASH"] = variant.Revision,
                    ["CLUSTER_PLUGIN_CONFIGURATION"] = directory + $"/config/{slot}/canonical.json",
                    ["DOTNET_gcServer"] = variant.Gc == "server" ? "1" : "0",
                }, [27000], 600, null, $"config/{slot}"));
        }
        File("managed.json", variant.Revision);
        foreach (string mod in variant.ModIds)
            foreach ((string file, string content) in variant.ModFiles ?? ModFiles)
                File($"seed/world/Mods/{mod}.sbm/{file}", mod + content);
        File("seed/world/Sandbox.sbc", "<settings/>");
        if (variant.RegistrySeed is { } registry)
            File("seed/registry/registry.db", registry);
        var manifest = new HostApp.BundleManifest(1, variant.Revision,
            [.. variant.Installation.Select(file => new HostApp.BundleFile(file.Key, file.Value)),
                new("inputs.json", variant.Revision)],
            [.. nodes], null, variant.ArtifactRoot, [.. configFiles], "/run", null, "demo", "host-a", ["host-a"],
            new() { ["world"] = "1", ["registry"] = "1", ["plugins"] = "1" },
            new("seed/world/Sandbox.sbc", variant.ModIds,
                new[] { "node-1", "wa" }.ToDictionary(slot => slot, slot => $"seed/{slot}/Mods")));
        string path = System.IO.Path.Combine(directory, "bundle.json");
        System.IO.File.WriteAllText(path, "{}");
        return (manifest, path);
    }

    private Quasar.Host.Contract.V1.HostRollCandidateStatus Classify(Variant candidate, Variant? running = null)
    {
        var active = Write("active-" + Guid.NewGuid().ToString("N"), running ?? Base());
        var staged = Write("candidate-" + Guid.NewGuid().ToString("N"), candidate);
        return HostApp.RollCandidates.Classify("host-a", "demo", active.Manifest, active.Path, staged.Manifest, staged.Path, "sha");
    }

    [Fact]
    public void ConfirmNeedsTheExactPairOnTheExpectedHost()
    {
        var attachment = new Quasar.Host.Contract.V1.HostAttachmentStatus(
            "demo",
            "gateway",
            true,
            "old",
            "run",
            "new"
        );
        void Check(string host, string current, string next) =>
            Quasar.Services.ClusterRollService.RequireStaged(
                new("executor", "us", [attachment]),
                "demo",
                host,
                current,
                next
            );
        Check("us", "old", "new");
        Assert.Throws<InvalidOperationException>(() => Check("eu", "old", "new"));
        Assert.Throws<InvalidOperationException>(() => Check("us", "other", "new"));
        Assert.Throws<InvalidOperationException>(() => Check("us", "old", "other"));
        attachment = attachment with { CandidateBundleManifestSha256 = null };
        Assert.Throws<InvalidOperationException>(() => Check("us", "old", "new"));
    }

    [Fact]
    public void UnchangedServicesCanRollButTopologyChangesNeedAStop()
    {
        var a = Write("a", Base());
        var b = Write(
            "b",
            Base() with
            {
                Revision = "rev-b",
                Plugins = new(Base().Plugins) { ["Hangar"] = "new" },
            }
        );
        HostApp.GatewaySpawnSpec Relay(int port) =>
            new("relay", "run", ["--region", "us"], new(), null, [port]);
        var active = a.Manifest with { Relay = Relay(27016) };
        var next = b.Manifest with { Relay = Relay(27016) };
        string[] Reasons(HostApp.BundleManifest manifest) =>
            HostApp
                .RollCandidates.Classify("host-a", "demo", active, a.Path, manifest, b.Path, "sha")
                .Refusals;
        Assert.Empty(Reasons(next));
        Assert.Contains(
            "the relay launch settings differ",
            Reasons(next with { Relay = Relay(27017) })
        );
        Assert.Contains("the relay launch settings differ", Reasons(next with { Relay = null }));
        Assert.Contains(
            "the storage service launch settings differ",
            Reasons(next with { Storage = Relay(27316) })
        );
        Assert.Contains(
            "the required Host inventory differs",
            Reasons(next with { RequiredHosts = ["host-a", "host-b"] })
        );
    }

    [Fact]
    public void OnePluginBuildIsOneComponent()
    {
        var status = Classify(Base() with { Revision = "rev-b", Plugins = new(Base().Plugins) { ["Octahedron"] = "oct-2" },
            Installation = new(Base().Installation) { ["Dependencies/payload/CommonPlugins/Octahedron/Octahedron.dll"] = "oct-2" } });
        Assert.Empty(status.Refusals);
        Assert.Equal(["plugin:id.Octahedron"], status.Components);
        Assert.Equal("rev-b", status.CandidateRevision);
    }

    [Fact]
    public void OnePluginConfigurationIsOneComponent()
    {
        var status = Classify(Base() with { Revision = "rev-b",
            Configuration = new(Base().Configuration) { ["Hangar"] = "{\"slots\":4}" } });
        Assert.Empty(status.Refusals);
        Assert.Equal(["plugin:id.Hangar"], status.Components);
    }

    [Fact]
    public void ClusterReleaseIsOneComponentWithItsPackage()
    {
        var status = Classify(Base() with { Revision = "rev-b", Plugins = new(Base().Plugins) { ["ClusterNode"] = "cluster-2" },
            Installation = new(Base().Installation)
            {
                ["Package/plugins/ClusterNode/ClusterNode.dll"] = "cluster-2",
                ["Package/registry/ClusterRegistry.dll"] = "registry-2",
            } });
        Assert.Empty(status.Refusals);
        Assert.Equal(["cluster"], status.Components);
    }

    // SE-2428: a new cluster package is a new installation folder; the slots name it and the dependency manifest changes.
    [Fact]
    public void ClusterReleaseInANewInstallationIsOneComponent()
    {
        static Dictionary<string, string> Installation(string package) => new(Base().Installation)
        {
            ["Package/plugins/ClusterNode/ClusterNode.dll"] = "cluster-" + package,
            ["Package/registry/ClusterRegistry.dll"] = "registry-" + package,
            ["Dependencies/manifest.json"] = "{\"packageVersion\":\"0.3." + package + "\"}",
        };
        var active = Write("active-installation", Base() with { Installation = Installation("54"),
            ArtifactRoot = "/state/installations/35397cbd" });
        var staged = Write("candidate-installation", Base() with { Revision = "rev-b", Installation = Installation("57"),
            Plugins = new(Base().Plugins) { ["ClusterNode"] = "cluster-57" }, ArtifactRoot = "/state/installations/72eaa7c1" });
        var status = HostApp.RollCandidates.Classify("host-a", "demo", active.Manifest, active.Path, staged.Manifest,
            staged.Path, "sha");
        Assert.Empty(status.Refusals);
        Assert.Equal(["cluster"], status.Components);
    }

    [Fact]
    public void ANewInstallationStillRefusesADifferentLaunch()
    {
        var staged = Base() with { Revision = "rev-b", ArtifactRoot = "/state/installations/72eaa7c1",
            Plugins = new(Base().Plugins) { ["ClusterNode"] = "cluster-2" },
            Installation = new(Base().Installation) { ["Package/plugins/ClusterNode/ClusterNode.dll"] = "cluster-2" } };
        var active = Write("active-launch", Base());
        var candidate = Write("candidate-launch", staged);
        var node = candidate.Manifest.Nodes[0];
        var changed = candidate.Manifest with { Nodes = [node with { Arguments = [.. node.Arguments, "-noconsole"] },
            .. candidate.Manifest.Nodes[1..]] };
        Assert.Contains("slot node-1: arguments differs", HostApp.RollCandidates.Classify("host-a", "demo",
            active.Manifest, active.Path, changed, candidate.Path, "sha").Refusals);
    }

    // SE-2104: the Gateway is swapped onto the candidate, no node restarts.
    [Fact]
    public void GatewayOnlyPackageIsTheGatewayComponent()
    {
        var status = Classify(Base() with { Revision = "rev-b", Installation = new(Base().Installation)
            { ["Package/registry/ClusterRegistry.dll"] = "registry-2" } });
        Assert.Empty(status.Refusals);
        Assert.Equal(["gateway"], status.Components);
    }

    [Fact]
    public void CandidateContractComesFromItsPackage()
    {
        string root = Path.Combine(_root, "artifacts");
        Directory.CreateDirectory(Path.Combine(root, "Package/cli"));
        File.WriteAllText(Path.Combine(root, "Package/cli/deployment-capabilities.json"),
            """{"compatibility":{"component":"cluster","version":"0.3.60","surfaces":{"node-link":{"writes":2,"reads":[2,2]},"gateway-swap":{"writes":0,"reads":[1,1]}}}}""");
        var manifest = Write("contract", Base()).Manifest with { ArtifactRoot = root };
        Assert.Equal("node-link=2:2-2;gateway-swap=0:1-1", HostApp.RollCandidates.CandidateContract(manifest));
        Assert.Null(HostApp.RollCandidates.CandidateContract(manifest with { ArtifactRoot = Path.Combine(_root, "none") }));
    }

    [Fact]
    public void TwoPluginsAreTwoComponents()
    {
        var status = Classify(Base() with { Revision = "rev-b", Plugins = new(Base().Plugins) { ["Octahedron"] = "oct-2" },
            Configuration = new(Base().Configuration) { ["Hangar"] = "{\"slots\":4}" } });
        Assert.Empty(status.Refusals);
        Assert.Equal(["plugin:id.Hangar", "plugin:id.Octahedron"], status.Components);
    }

    [Fact]
    public void WhatARollCannotCarryIsRefused()
    {
        Assert.Contains("the Dedicated Server differs", Classify(Base() with { Revision = "rev-b",
            Installation = new(Base().Installation)
                { ["Dependencies/payload/DedicatedServer/DedicatedServer64/Sandbox.Game.dll"] = "ds-2" } }).Refusals);
        Assert.Contains("Magnetar differs", Classify(Base() with { Revision = "rev-b",
            Installation = new(Base().Installation) { ["Dependencies/payload/Magnetar/MagnetarInterim.bin"] = "magnetar-2" } }).Refusals);
        Assert.Contains(Classify(Base() with { Revision = "rev-b", ModIds = ["111", "222"] }).Refusals,
            refusal => refusal.StartsWith("the world mod list differs (the candidate adds 222)", StringComparison.Ordinal));
        Assert.Contains(Classify(Base() with { Revision = "rev-b", Gc = "workstation" }).Refusals,
            refusal => refusal.Contains("environment DOTNET_gcServer", StringComparison.Ordinal));
        Assert.Contains("the candidate changes nothing a roll carries", Classify(Base() with { Revision = "rev-b" }).Refusals);
    }

    // SE-2154: a new build of one mod rolls when it changes only scripts and client assets.
    private static Variant ModBuild(params (string File, string Content)[] changes)
    {
        var files = new Dictionary<string, string>(ModFiles);
        foreach ((string file, string content) in changes) files[file] = content;
        return Base() with { Revision = "rev-b", ModFiles = files };
    }

    [Theory]
    [InlineData("Data/Scripts/Main/Session.cs")]
    [InlineData("Data/Scripts/Main/Added.cs")]
    [InlineData("Textures/Block.dds")]
    [InlineData("metadata.mod")]
    public void AModBuildOfScriptsAndAssetsIsOneComponent(string file)
    {
        var status = Classify(ModBuild((file, "changed")));
        Assert.Empty(status.Refusals);
        Assert.Equal(["mod:111"], status.Components);
    }

    [Theory]
    [InlineData("Data/Blocks.sbc", "changes definitions")]
    [InlineData("Data/Scripts/Main/Hidden.sbc", "changes definitions")]
    [InlineData("Models/Block.mwm", "changes a model")]
    [InlineData("Data/PlanetDataFiles/Moon/front.png", "is neither a script nor a client asset")]
    public void AModBuildThatNodesWouldDisagreeOnIsRefusedWithItsReason(string file, string reason)
    {
        var status = Classify(ModBuild(("Data/Scripts/Main/Session.cs", "changed"), (file, "changed")));
        Assert.StartsWith($"mod 111: {file} {reason}", Assert.Single(status.Refusals), StringComparison.Ordinal);
    }

    [Fact]
    public void ARemovedOrReorderedModIsRefused()
    {
        var two = Base() with { ModIds = ["111", "222"] };
        Assert.Contains(Classify(Base() with { Revision = "rev-b", ModIds = [] }).Refusals,
            refusal => refusal.StartsWith("the world mod list differs (the candidate removes 111)", StringComparison.Ordinal));
        var active = Write("active-two", two);
        var staged = Write("candidate-two", two with { Revision = "rev-b", ModIds = ["222", "111"] });
        Assert.Contains(HostApp.RollCandidates.Classify("host-a", "demo", active.Manifest, active.Path, staged.Manifest,
                staged.Path, "sha").Refusals,
            refusal => refusal.StartsWith("the world mod list differs (the candidate reorders them)", StringComparison.Ordinal));
    }

    [Fact]
    public void ASlotSpawningOnAnotherRevisionTakesItsModsAndKeepsItsWorld()
    {
        var candidate = Write("candidate-refresh", ModBuild(("Data/Scripts/Main/Session.cs", "script-2")));
        string runtime = System.IO.Path.Combine(_root, "run");
        var manifest = candidate.Manifest with { RuntimeRoot = runtime };
        HostApp.NodeSpawnSpec node = manifest.Nodes.Single(n => n.SlotKey == "node-1");
        string data = System.IO.Path.Combine(runtime, "nodes",
            HostApp.ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes("node-1"))[..24], "data");
        string script = System.IO.Path.Combine(data, "Mods", "111.sbm", "Data", "Scripts", "Main", "Session.cs");
        string save = System.IO.Path.Combine(data, "Saves", "world", "Sandbox.sbc");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(script)!);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(save)!);
        System.IO.File.WriteAllText(script, "111script-1");
        System.IO.File.WriteAllText(System.IO.Path.Combine(data, "Mods", ".quasar-profile-mods"), "rev-a");
        System.IO.File.WriteAllText(save, "<running world/>");

        Assert.True(HostApp.ProfileContentMigration.RefreshNodeMods(candidate.Path, manifest, node));
        Assert.Equal("111script-2", System.IO.File.ReadAllText(script));
        Assert.Equal("rev-b", System.IO.File.ReadAllText(System.IO.Path.Combine(data, "Mods", ".quasar-profile-mods")));
        Assert.Equal("<running world/>", System.IO.File.ReadAllText(save));
        Assert.False(HostApp.ProfileContentMigration.RefreshNodeMods(candidate.Path, manifest, node)); // Already there.

        // Back on the active bundle after a rollback: its own mods again.
        var activeBundle = Write("active-refresh", Base());
        Assert.True(HostApp.ProfileContentMigration.RefreshNodeMods(activeBundle.Path,
            activeBundle.Manifest with { RuntimeRoot = runtime }, node));
        Assert.Equal("111script-1", System.IO.File.ReadAllText(script));
    }

    // SE-3346: the cluster package ships Concealment, so a new build of it is part of the package's change.
    [Theory]
    [InlineData("cluster-2", "conceal-2", "{}")]
    [InlineData("cluster-1", "conceal-2", "{}")]
    [InlineData("cluster-2", "conceal-1", "{\"on\":true}")]
    public void ConcealmentIsPartOfTheClusterPackage(string cluster, string concealment, string configuration)
    {
        Variant With(string node, string dll, string settings) => Base() with
        {
            Installation = new(Base().Installation)
            {
                ["Package/plugins/ClusterNode/ClusterNode.dll"] = node,
                ["Package/plugins/Concealment/Concealment.dll"] = dll,
            },
            Plugins = new(Base().Plugins) { ["ClusterNode"] = node, ["Concealment"] = dll },
            Configuration = new(Base().Configuration) { ["Concealment"] = settings },
        };
        var running = With("cluster-1", "conceal-1", "{}");
        var status = Classify(With(cluster, concealment, configuration) with { Revision = "rev-b" }, running);
        Assert.Empty(status.Refusals);
        Assert.Equal(["cluster"], status.Components);

        // A hub plugin that changed with it is still a component of its own.
        var both = With(cluster, concealment, configuration) with { Revision = "rev-c" };
        both.Plugins["Hangar"] = "hangar-2";
        Assert.Equal(["cluster", "plugin:id.Hangar"], Classify(both, running).Components);
    }

    // SE-3328: only the deployment prepared before the first start holds the registry's seed.
    [Fact]
    public void ARegistrySeedTheCandidateNoLongerHasIsNoChange()
    {
        var next = Base() with { Revision = "rev-b", Plugins = new(Base().Plugins) { ["ClusterNode"] = "cluster-2" } };
        var status = Classify(next, Base() with { RegistrySeed = "units-1" });
        Assert.Empty(status.Refusals);
        Assert.Equal(["cluster"], status.Components);

        string[] refused = ["configuration file seed/registry/registry.db differs"];
        Assert.Equal(refused, Classify(next with { RegistrySeed = "units-2" }, Base() with { RegistrySeed = "units-1" }).Refusals);
        Assert.Equal(refused, Classify(next with { RegistrySeed = "units-1" }).Refusals);
    }
}
