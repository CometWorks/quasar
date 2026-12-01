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
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed record Variant(string Revision, Dictionary<string, string> Installation, Dictionary<string, string> Plugins,
        Dictionary<string, string> Configuration, string[] ModIds, string Gc = "server");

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
            foreach (string mod in variant.ModIds) File($"seed/{slot}/Mods/{mod}.sbm/mod.txt", mod);
            nodes.Add(new(slot, slot == "wa" ? Admin.NodeRole.WorldAuthority : Admin.NodeRole.Regular, slot,
                "Dependencies/payload/Magnetar/MagnetarInterim.bin", "{runDirectory}", ["-config", "/run/" + slot],
                new()
                {
                    ["CLUSTER_CONFIG_HASH"] = variant.Revision,
                    ["CLUSTER_PLUGIN_CONFIGURATION"] = directory + $"/config/{slot}/canonical.json",
                    ["DOTNET_gcServer"] = variant.Gc == "server" ? "1" : "0",
                }, [27000], 600, null, $"config/{slot}"));
        }
        File("managed.json", variant.Revision);
        File("seed/world/Sandbox.sbc", "<settings/>");
        var manifest = new HostApp.BundleManifest(1, variant.Revision,
            [.. variant.Installation.Select(file => new HostApp.BundleFile(file.Key, file.Value)),
                new("inputs.json", variant.Revision)],
            [.. nodes], null, "/artifacts", [.. configFiles], "/run", null, "demo", "host-a", ["host-a"],
            new() { ["world"] = "1", ["registry"] = "1", ["plugins"] = "1" },
            new("seed/world/Sandbox.sbc", variant.ModIds, []));
        string path = System.IO.Path.Combine(directory, "bundle.json");
        System.IO.File.WriteAllText(path, "{}");
        return (manifest, path);
    }

    private Quasar.Host.Contract.V1.HostRollCandidateStatus Classify(Variant candidate)
    {
        var active = Write("active-" + Guid.NewGuid().ToString("N"), Base());
        var staged = Write("candidate-" + Guid.NewGuid().ToString("N"), candidate);
        return HostApp.RollCandidates.Classify("host-a", "demo", active.Manifest, active.Path, staged.Manifest, staged.Path, "sha");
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
            refusal => refusal.StartsWith("the world mods differ", StringComparison.Ordinal));
        Assert.Contains(Classify(Base() with { Revision = "rev-b", Gc = "workstation" }).Refusals,
            refusal => refusal.Contains("environment DOTNET_gcServer", StringComparison.Ordinal));
        Assert.Contains(Classify(Base() with { Revision = "rev-b", Installation = new(Base().Installation)
            { ["Package/registry/ClusterRegistry.dll"] = "registry-2" } }).Refusals,
            refusal => refusal.Contains("SE-2104", StringComparison.Ordinal));
        Assert.Contains("the candidate changes nothing a roll carries", Classify(Base() with { Revision = "rev-b" }).Refusals);
    }
}
