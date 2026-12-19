using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Quasar.ClusterDeployment;
using CometWorks.ClusterGateway.AdminContract.V1;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Auth;
using Xunit;

namespace Quasar.Tests;

[Collection("Cluster storage")]
public sealed class ClusterDependencyTests
{
    [Fact]
    public void ProfileSelectionAcceptsSessionAndContentChangesButRejectsRootSettings()
    {
        var current = new QuasarConfigProfile();
        var selected = new QuasarConfigProfile();
        selected.SessionSettings.MaxPlayers = 40;
        ClusterUpdatePreparationService.EnsureCompatibleProfileSelection(current, selected);
        selected.SessionSettings.InventorySizeMultiplier = 10;
        selected.Mods.Add(new QuasarModSelection { WorkshopId = 123456789 });
        selected.Plugins.Add(new QuasarPluginSelection { PluginId = "example", SelectedVersion = new string('a', 40) });
        selected.RootSettings.Administrators.Add("76561198000000000");
        ClusterUpdatePreparationService.EnsureCompatibleProfileSelection(current, selected);
        selected.RootSettings.ServerPassword = "unsupported";
        Assert.Throws<InvalidOperationException>(() =>
            ClusterUpdatePreparationService.EnsureCompatibleProfileSelection(current, selected));
    }

    [Fact]
    public void ModUpdatesAcceptUnchangedNondefaultRootSettings()
    {
        var current = new QuasarConfigProfile();
        current.RootSettings.AutodetectDependencies = false;
        current.RootSettings.ServerDescription = "Existing cluster";
        current.RootSettings.PauseGameWhenEmpty = true;
        current.RootSettings.AutoRestartTimeInMin = 120;
        current.Mods = [new() { WorkshopId = 123 }, new() { WorkshopId = 456 }];
        var selected = JsonSerializer.Deserialize<QuasarConfigProfile>(JsonSerializer.Serialize(current))!;

        // Same-profile content staging uses the existing settings, not factory defaults.
        ClusterUpdatePreparationService.EnsureCompatibleProfileSelection(current, current);
        ClusterUpdatePreparationService.EnsureCompatibleProfileSelection(current, selected);

        selected.RootSettings.Administrators.Add("76561198000000000");
        ClusterUpdatePreparationService.EnsureCompatibleProfileSelection(current, selected);
        selected.RootSettings.NetworkType = QuasarNetworkType.EOS;
        Assert.Throws<InvalidOperationException>(() =>
            ClusterUpdatePreparationService.EnsureCompatibleProfileSelection(current, selected));
        selected.RootSettings.NetworkType = current.RootSettings.NetworkType;
        selected.RootSettings.ServerDescription = "Changed cluster";
        Assert.Throws<InvalidOperationException>(() =>
            ClusterUpdatePreparationService.EnsureCompatibleProfileSelection(current, selected));
    }

    [Fact]
    public void RestartMergeKeepsStagedPluginValuesAndRefusesToDiscardThemOnASchemaChange()
    {
        var staged = JsonNode.Parse("""{"plugin":{"configuration":{"schema":{"type":"number"},"values":{"limit":9}}}}""")!.AsObject();
        var latest = JsonNode.Parse("""{"plugin":{"configuration":{"schema":{"type":"number"},"values":{"limit":1}}}}""")!.AsObject();
        ClusterUpdatePreparationService.PreservePluginValues(staged, latest, requireCompatible: true);
        Assert.Equal(9, latest["plugin"]!["configuration"]!["values"]!["limit"]!.GetValue<int>());
        latest["plugin"]!["configuration"]!["schema"]!["type"] = "string";
        Assert.Throws<InvalidOperationException>(() =>
            ClusterUpdatePreparationService.PreservePluginValues(staged, latest, requireCompatible: true));
    }

    [Fact]
    public void StagedProfileActivationRejectsChangesAndMissingProfiles()
    {
        var selected = new QuasarConfigProfile { ConfigProfileId = "survival" };
        var prepared = new ClusterPreparedProfile("survival", "candidate",
            ClusterUpdatePreparationService.ProfileHash(selected));
        ClusterDeploymentService.EnsurePreparedProfileCurrent(prepared, "candidate", selected);
        selected.SessionSettings.MaxPlayers++;
        Assert.Throws<InvalidOperationException>(() =>
            ClusterDeploymentService.EnsurePreparedProfileCurrent(prepared, "candidate", selected));
        Assert.Throws<InvalidOperationException>(() =>
            ClusterDeploymentService.EnsurePreparedProfileCurrent(prepared, "candidate", null));
        ClusterDeploymentService.EnsurePreparedProfileCurrent(prepared, "another-revision", null);
    }

    // A release staging stages a staged profile (or the cluster's own, for queued content) again on the new release,
    // which takes configuration editing; a release on its own doesn't.
    [Fact]
    public void ReleaseStagingCarriesTheStagedProfile()
    {
        var cluster = new ClusterDefinition { UniqueName = "demo", ConfigProfileId = "active" };
        Assert.Null(ClusterUpdatePreparationService.ProfileToStageWithRelease(cluster));
        ClusterUpdatePreparationService.EnsureMayStageProfileWithRelease(cluster, mayEditConfigs: false);

        cluster.QueuedContentUpdates = new("revision", DateTimeOffset.UtcNow, []);
        Assert.Equal("active", ClusterUpdatePreparationService.ProfileToStageWithRelease(cluster));
        cluster.PreparedProfile = new("staged", "old-revision", new string('e', 64));
        Assert.Equal("staged", ClusterUpdatePreparationService.ProfileToStageWithRelease(cluster));
        cluster.QueuedContentUpdates = null;
        Assert.Equal("staged", ClusterUpdatePreparationService.ProfileToStageWithRelease(cluster));

        Assert.Contains("Configuration editing permission", Assert.Throws<InvalidOperationException>(() =>
            ClusterUpdatePreparationService.EnsureMayStageProfileWithRelease(cluster, mayEditConfigs: false)).Message);
        ClusterUpdatePreparationService.EnsureMayStageProfileWithRelease(cluster, mayEditConfigs: true);
    }

    [Theory]
    [InlineData(1700000010L, null, true)]
    [InlineData(1700000011L, null, false)]
    [InlineData(null, "Workshop unavailable", false)]
    public void QueuedModsRequireTheRequestedTimestamp(long? timestamp, string? error, bool valid)
    {
        var queue = new ClusterContentUpdateQueue("active", DateTimeOffset.UtcNow,
            [new("mod", "123", "Mod", "1700000010", DateTimeOffset.UtcNow)]);
        var mods = new[] { new QuasarModSelection { WorkshopId = 123 } };
        var observations = new Dictionary<long, WorkshopUpdateObservation> { [123] = new(123, "Mod", timestamp, error) };
        if (valid) ClusterUpdatePreparationService.ValidateQueuedMods(queue, mods, observations);
        else Assert.Throws<InvalidOperationException>(() => ClusterUpdatePreparationService.ValidateQueuedMods(queue, mods, observations));
        Assert.Throws<InvalidOperationException>(() => ClusterUpdatePreparationService.ValidateQueuedMods(queue, [], observations));
    }

    [Theory]
    [InlineData('b', true)]
    [InlineData('c', false)]
    public void QueuedPluginsRequireTheExportedCommit(char commit, bool valid)
    {
        var queue = new ClusterContentUpdateQueue("active", DateTimeOffset.UtcNow,
            [new("plugin", "example", "Example", new string('b', 40), DateTimeOffset.UtcNow)]);
        var export = System.Text.Json.Nodes.JsonNode.Parse($$"""{"plugins":[{"id":"example","commit":"{{new string(commit, 40)}}"}]}""")!.AsObject();
        if (valid) ClusterUpdatePreparationService.ValidateQueuedPlugins(queue, export);
        else Assert.Throws<InvalidOperationException>(() => ClusterUpdatePreparationService.ValidateQueuedPlugins(queue, export));
        Assert.Throws<InvalidOperationException>(() => ClusterUpdatePreparationService.ValidateQueuedPlugins(queue,
            System.Text.Json.Nodes.JsonNode.Parse("{\"plugins\":[]}")!.AsObject()));
    }

    // SE-2868: a deploy's plugin configurations go into one preparation, not one each.
    [LinuxFact]
    public async Task StagingChangesSetsSeveralPluginConfigurationsInOnePreparation()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string hash = ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions));
        string credential = "CHANGES_STAGE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "token");
        try
        {
            fixture.Cluster.ActiveDeployment = new("active", [], DateTimeOffset.UtcNow, fixture.Cluster.PackageSelection!.Version);
            fixture.Cluster.Preparation = new(hash, """
                {"clusterId":"demo","hosts":[{"id":"one"},{"id":"two"}],
                "pluginConfigurations":{"plugin":{"configType":"Primary","configuration":{"values":{"limit":1}}},
                "other":{"configType":"Secondary","configuration":{"values":{"on":false}}}}}
                """, "http://gateway.test", new[] { "one", "two" }.Select(id => new ClusterPreparationHost(
                    id, "http://" + id, credential, credential, "/installation", "/world", "/configuration/original")).ToArray());
            string directory = Path.Combine(fixture.Root, "clusters");
            Directory.CreateDirectory(Path.Combine(directory, "demo"));
            File.WriteAllText(Path.Combine(directory, "demo", "cluster.json"), JsonSerializer.Serialize(fixture.Cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = directory }).Build());
            using var handler = new ConfigurationPreparationHandler();
            using var http = new HttpClient(handler);
            var hosts = new ClusterHostClient(http);
            var deployments = new ClusterDeploymentService(catalog, hosts, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")));
            var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, hosts, deployments,
                null!, null!, null!, null!, null!, NullLogger<ClusterUpdatePreparationService>.Instance);
            await Assert.ThrowsAsync<ArgumentException>(() => preparation.StageChangesAsync("demo",
                new Dictionary<string, byte[]>(), [], "test", default));
            var result = await preparation.StageChangesAsync("demo", new Dictionary<string, byte[]>(),
                [("plugin", "Primary", "{\"limit\":9}"), ("other", "Secondary", "{\"on\":true}")], "test", default);
            Assert.Equal(ClusterOperationState.Succeeded, result.State);
            Assert.Equal(new[] { "one", "two" }, handler.Hosts.Order()); // One preparation per Host for both.
            using var spec = JsonDocument.Parse(catalog.GetCluster("demo")!.Preparation!.SpecificationJson);
            var configs = spec.RootElement.GetProperty("pluginConfigurations");
            Assert.Equal(9, configs.GetProperty("plugin").GetProperty("configuration").GetProperty("values").GetProperty("limit").GetInt32());
            Assert.True(configs.GetProperty("other").GetProperty("configuration").GetProperty("values").GetProperty("on").GetBoolean());
        }
        finally { Environment.SetEnvironmentVariable(credential, null); }
    }

    // SE-2872: a Host whose nodes would refuse the plugin configs at Serving fails the staging with the differing
    // path, and the cluster keeps its active deployment and what it had staged.
    [LinuxFact]
    public async Task ACanonicalConfigCheckRefusalFailsTheStagingAndKeepsTheCluster()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string hash = ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions));
        string credential = "CANONICAL_CHECK_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "token");
        try
        {
            fixture.Cluster.ActiveDeployment = new("active", [], DateTimeOffset.UtcNow, fixture.Cluster.PackageSelection!.Version);
            fixture.Cluster.Preparation = new(hash, """
                {"clusterId":"demo","hosts":[{"id":"one"},{"id":"two"}],
                "pluginConfigurations":{"plugin":{"configType":"Primary","configuration":{"values":{"limit":1}}}}}
                """, "http://gateway.test", new[] { "one", "two" }.Select(id => new ClusterPreparationHost(
                    id, "http://" + id, credential, credential, "/installation", "/world", "/configuration/original")).ToArray());
            string directory = Path.Combine(fixture.Root, "clusters");
            Directory.CreateDirectory(Path.Combine(directory, "demo"));
            File.WriteAllText(Path.Combine(directory, "demo", "cluster.json"), JsonSerializer.Serialize(fixture.Cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = directory }).Build());
            string before = JsonSerializer.Serialize(catalog.GetCluster("demo"), ClusterDeploymentFiles.JsonOptions);
            const string refusal = "Plugin configs fail the nodes' canonical config check, so every node would close at Serving."
                + "\nnode-0, node-1:\n  FAIL ServerPlugin.Config.PerformanceConfig\n     /defaults/havokThreadCount: canonical 6, plugin 2";
            using var handler = new ConfigurationPreparationHandler { Refusals = { ["two"] = refusal } };
            using var http = new HttpClient(handler);
            var hosts = new ClusterHostClient(http);
            var deployments = new ClusterDeploymentService(catalog, hosts, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")));
            var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, hosts, deployments,
                null!, null!, null!, null!, null!, NullLogger<ClusterUpdatePreparationService>.Instance);
            var result = await preparation.StageChangesAsync("demo", new Dictionary<string, byte[]>(),
                [("plugin", "Primary", "{\"limit\":9}")], "test", default);
            Assert.Equal(ClusterOperationState.Failed, result.State);
            Assert.Contains("/defaults/havokThreadCount: canonical 6, plugin 2", result.Error!.Message);
            Assert.Equal(before, JsonSerializer.Serialize(catalog.GetCluster("demo"), ClusterDeploymentFiles.JsonOptions));
        }
        finally { Environment.SetEnvironmentVariable(credential, null); }
    }

    [LinuxFact]
    public async Task SavingPluginConfigurationStagesEveryHostAndRetainsActiveRevision()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string hash = ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions));
        string credential = "CONFIG_STAGE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "token");
        try
        {
            fixture.Cluster.ActiveDeployment = new("active", [], DateTimeOffset.UtcNow, fixture.Cluster.PackageSelection!.Version);
            fixture.Cluster.Preparation = new(hash, """
                {"clusterId":"demo","hosts":[{"id":"one"},{"id":"two"}],
                "pluginConfigurations":{"plugin":{"configType":"Primary","configuration":{"values":{"limit":1}}}}}
                """, "http://gateway.test", new[] { "one", "two" }.Select(id => new ClusterPreparationHost(
                    id, "http://" + id, credential, credential, "/installation", "/world", "/configuration/original")).ToArray());
            string directory = Path.Combine(fixture.Root, "clusters");
            Directory.CreateDirectory(Path.Combine(directory, "demo"));
            File.WriteAllText(Path.Combine(directory, "demo", "cluster.json"), JsonSerializer.Serialize(fixture.Cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = directory }).Build());
            using var handler = new ConfigurationPreparationHandler();
            using var http = new HttpClient(handler);
            var hosts = new ClusterHostClient(http);
            var deployments = new ClusterDeploymentService(catalog, hosts, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")));
            var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, hosts, deployments,
                null!, null!, null!, null!, null!, NullLogger<ClusterUpdatePreparationService>.Instance);
            await Assert.ThrowsAsync<InvalidDataException>(() => preparation.StagePluginConfigurationAsync("demo", "other", "Primary", "{}", "test", default));
            var result = await preparation.StagePluginConfigurationAsync("demo", "plugin", "Primary", "{\"limit\":9}", "test", default);
            Assert.Equal(ClusterOperationState.Succeeded, result.State);
            var saved = catalog.GetCluster("demo")!;
            Assert.Equal("active", saved.ActiveDeployment!.Revision);
            Assert.True(saved.HasPreparedUpdate);
            Assert.True(saved.PreparedForSelectedRelease);
            Assert.Equal(new[] { "one", "two" }, handler.Hosts.Order());
            Assert.Equal(2, handler.MostAtOnce); // SE-2868: the Hosts prepare at once.
            Assert.All(saved.Preparation!.Hosts, host => Assert.Contains("config-", host.ConfigurationDirectory));
            using var spec = JsonDocument.Parse(saved.Preparation.SpecificationJson);
            Assert.Equal(9, spec.RootElement.GetProperty("pluginConfigurations").GetProperty("plugin")
                .GetProperty("configuration").GetProperty("values").GetProperty("limit").GetInt32());
        }
        finally { Environment.SetEnvironmentVariable(credential, null); }
    }

    [Fact]
    public void ConfigurationDirectoryIsKeyedOnSpecificationAndInputs()
    {
        // A rebuilt dev-folder plugin changes only the inputs; it must not reuse the active deployment's directory (#1359).
        string a = new('a', 64), b = new('b', 64), spec = "{\"clusterId\":\"demo\"}";
        string active = ClusterUpdatePreparationService.ConfigurationDirectory("/conversions/x/configuration", spec, a);
        Assert.Equal("/conversions/x", Path.GetDirectoryName(active)!.Replace('\\', '/'));
        Assert.StartsWith("config-", Path.GetFileName(active));
        Assert.Equal(active, ClusterUpdatePreparationService.ConfigurationDirectory(active, spec, a));
        Assert.NotEqual(active, ClusterUpdatePreparationService.ConfigurationDirectory(active, spec, b));
        Assert.NotEqual(active, ClusterUpdatePreparationService.ConfigurationDirectory(active, "{\"clusterId\":\"other\"}", a));
    }

    private static ClusterPreparationRequest Preparation(string inputs, string direct, int limit = 1) => new(inputs, $$"""
        {"clusterId":"demo","hosts":[{"id":"one"}],"steamListen":"0.0.0.0:27016","directListen":"{{direct}}",
        "pluginConfigurations":{"plugin":{"configType":"Primary","configuration":{"values":{"limit":{{limit}} } } } } }
        """, "http://gateway.test", [new("one", "http://one", "TOKEN", "TOKEN", "/installation", "/world", "/configuration/original")]);

    [Fact]
    public void ReprepareBuildsOnTheActivePreparationUnlessTheSavedOneIsActiveOrStaged()
    {
        var active = Preparation(new string('a', 64), "192.168.1.80:27116");
        var stale = Preparation(new string('a', 64), "192.168.1.80:8116");
        var selection = new ClusterPackageSelection(1, "0.1.1296", new string('b', 64), new string('c', 40), "package");
        var cluster = new ClusterDefinition { UniqueName = "demo", Preparation = stale,
            ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(active), [], DateTimeOffset.UtcNow)
            { Provenance = new(selection, new string('d', 64), active) } };
        var service = new ClusterUpdatePreparationService(null!, null!, null!, null!, null!, null!, null!, null!, null!,
            NullLogger<ClusterUpdatePreparationService>.Instance);
        var messages = new List<string>();
        var progress = new SynchronousProgress(messages.Add);

        // A failed restore left its backup's specification saved, with its prepared deployment still recorded.
        cluster.PreparedDeployment = new(cluster.ActiveDeployment.Revision, ClusterDependencyService.DeploymentRevision(stale), []);
        Assert.Same(active, service.BasePreparation(cluster, progress));
        Assert.Contains("Direct Transport stays 192.168.1.80:27116 (the saved preparation had 192.168.1.80:8116).", Assert.Single(messages));
        Assert.DoesNotContain("Steam stays", messages[0]);

        // A change staged by Quasar on top of the active deployment stays the base, and so does the active one.
        cluster.PreparedForSelectedRelease = true;
        Assert.Same(stale, service.BasePreparation(cluster, progress));
        cluster.Preparation = active with { Hosts = [.. active.Hosts] };
        cluster.PreparedForSelectedRelease = false;
        Assert.Same(cluster.Preparation, service.BasePreparation(cluster, progress));
        // SE-822: a dependency selection cleared the prepared deployment, and the staged change stays the base.
        cluster.Preparation = stale;
        cluster.PreparedDeployment = null;
        cluster.StagedRevision = ClusterDependencyService.DeploymentRevision(stale);
        Assert.Same(stale, service.BasePreparation(cluster, progress));
        // Another preparation saved since then isn't that staging.
        cluster.Preparation = stale with { InputsSha256 = new string('e', 64) };
        Assert.Same(active, service.BasePreparation(cluster));
        cluster.StagedRevision = null;
        // A catalog from before provenance keeps its saved preparation.
        cluster.Preparation = stale;
        cluster.ActiveDeployment = cluster.ActiveDeployment with { Provenance = null };
        Assert.Same(stale, service.BasePreparation(cluster, progress));
        Assert.Single(messages);
    }

    private const string ProfilePatch = "<MyObjectBuilder_Checkpoint><SessionName>Old</SessionName><Settings><MaxPlayers>7</MaxPlayers></Settings><Mods /></MyObjectBuilder_Checkpoint>";

    // SE-799: a rename reaches the world's SessionName without a profile staging, and nothing else in the patch changes.
    [Fact]
    public void RenamingSetsTheSessionNameInTheProfilePatchOnly()
    {
        var spec = new JsonObject { ["profileSettingsXml"] = ProfilePatch };
        ClusterUpdatePreparationService.SetNames(spec, null, "A & B");
        Assert.Equal("A & B", spec["worldName"]!.GetValue<string>());
        Assert.False(spec.ContainsKey("serverName"));
        Assert.Equal(ProfilePatch.Replace("Old", "A &amp; B"), spec["profileSettingsXml"]!.GetValue<string>());

        ClusterUpdatePreparationService.SetNames(spec, "Server", null);
        Assert.Equal("Server", spec["serverName"]!.GetValue<string>());
        Assert.Contains("A &amp; B", spec["profileSettingsXml"]!.GetValue<string>());

        spec["profileSettingsXml"] = "<MyObjectBuilder_Checkpoint><Settings /><Mods /></MyObjectBuilder_Checkpoint>";
        ClusterUpdatePreparationService.SetNames(spec, null, "New");
        Assert.Equal("<MyObjectBuilder_Checkpoint><SessionName>New</SessionName><Settings /><Mods /></MyObjectBuilder_Checkpoint>",
            spec["profileSettingsXml"]!.GetValue<string>());

        var unpatched = new JsonObject();
        ClusterUpdatePreparationService.SetNames(unpatched, null, "New");
        Assert.False(unpatched.ContainsKey("profileSettingsXml"));
    }

    // SE-799: a package selection or a failed staging falls back to the active preparation, and the rename stays.
    [Fact]
    public void StagedNamesApplyToWhicheverPreparationIsTheBase()
    {
        var active = Preparation(new string('a', 64), "192.168.1.80:27116");
        var activeSpec = JsonNode.Parse(active.SpecificationJson)!.AsObject();
        activeSpec["profileSettingsXml"] = ProfilePatch;
        active = active with { SpecificationJson = activeSpec.ToJsonString() };
        var selection = new ClusterPackageSelection(1, "0.1.1296", new string('b', 64), new string('c', 40), "package");
        var cluster = new ClusterDefinition { UniqueName = "demo", Preparation = Preparation(new string('a', 64), "192.168.1.80:8116"),
            ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(active), [], DateTimeOffset.UtcNow)
            { Provenance = new(selection, new string('d', 64), active) }, StagedNames = new("Server", "World") };
        var service = new ClusterUpdatePreparationService(null!, null!, null!, null!, null!, null!, null!, null!, null!,
            NullLogger<ClusterUpdatePreparationService>.Instance);

        var based = service.BasePreparation(cluster)!;
        var spec = JsonNode.Parse(based.SpecificationJson)!;
        Assert.Equal("192.168.1.80:27116", spec["directListen"]!.GetValue<string>());
        Assert.Equal(("Server", "World"), (spec["serverName"]!.GetValue<string>(), spec["worldName"]!.GetValue<string>()));
        Assert.Contains("<SessionName>World</SessionName>", spec["profileSettingsXml"]!.GetValue<string>());
        // Unchanged bytes when the base has the names already: the same specification keeps its deployment revision.
        cluster.Preparation = based;
        cluster.ActiveDeployment = cluster.ActiveDeployment with { Revision = ClusterDependencyService.DeploymentRevision(based) };
        Assert.Same(based, service.BasePreparation(cluster));
    }

    private sealed class SynchronousProgress(Action<string> report) : IProgress<string>
    { public void Report(string value) => report(value); }

    [LinuxFact]
    public async Task StagingAfterAFailedRestoreKeepsTheActiveFrontends()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string hash = ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions));
        string credential = "CONFIG_STAGE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "token");
        try
        {
            ClusterPreparationRequest Prepared(string direct) => Preparation(hash, direct) with { Hosts =
                [new("one", "http://one", credential, credential, "/installation", "/world", "/configuration/original")] };
            var active = Prepared("192.168.1.80:27116");
            var restore = Prepared("192.168.1.80:8116");
            fixture.Cluster.ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(active), [], DateTimeOffset.UtcNow,
                fixture.Cluster.PackageSelection!.Version)
                { Provenance = new(fixture.Cluster.PackageSelection, candidate.ManifestSha256, active) };
            fixture.Cluster.Preparation = restore;
            fixture.Cluster.PreparedDeployment = new(fixture.Cluster.ActiveDeployment.Revision, ClusterDependencyService.DeploymentRevision(restore), []);
            string directory = Path.Combine(fixture.Root, "clusters");
            Directory.CreateDirectory(Path.Combine(directory, "demo"));
            File.WriteAllText(Path.Combine(directory, "demo", "cluster.json"), JsonSerializer.Serialize(fixture.Cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = directory }).Build());
            using var handler = new ConfigurationPreparationHandler();
            using var http = new HttpClient(handler);
            var hosts = new ClusterHostClient(http);
            var deployments = new ClusterDeploymentService(catalog, hosts, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")));
            var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, hosts, deployments,
                null!, null!, null!, null!, null!, NullLogger<ClusterUpdatePreparationService>.Instance);
            var result = await preparation.StagePluginConfigurationAsync("demo", "plugin", "Primary", "{\"limit\":9}", "test", default);
            Assert.Equal(ClusterOperationState.Succeeded, result.State);
            using var spec = JsonDocument.Parse(catalog.GetCluster("demo")!.Preparation!.SpecificationJson);
            Assert.Equal("192.168.1.80:27116", spec.RootElement.GetProperty("directListen").GetString());
            Assert.Equal(9, spec.RootElement.GetProperty("pluginConfigurations").GetProperty("plugin")
                .GetProperty("configuration").GetProperty("values").GetProperty("limit").GetInt32());
        }
        finally { Environment.SetEnvironmentVariable(credential, null); }
    }

    [LinuxFact]
    public async Task RenamingStagesNewInGameNamesAndKeepsTheIdentity()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string hash = ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions));
        string credential = "CONFIG_STAGE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "token");
        try
        {
            ClusterPreparationRequest Prepared(string direct) => Preparation(hash, direct) with { Hosts =
                [new("one", "http://one", credential, credential, "/installation", "/world", "/configuration/original")] };
            var active = Prepared("192.168.1.80:27116");
            var restore = Prepared("192.168.1.80:8116");
            fixture.Cluster.ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(active), [], DateTimeOffset.UtcNow,
                fixture.Cluster.PackageSelection!.Version)
                { Provenance = new(fixture.Cluster.PackageSelection, candidate.ManifestSha256, active) };
            fixture.Cluster.Preparation = restore;
            fixture.Cluster.PreparedDeployment = new(fixture.Cluster.ActiveDeployment.Revision, ClusterDependencyService.DeploymentRevision(restore), []);
            string directory = Path.Combine(fixture.Root, "clusters");
            Directory.CreateDirectory(Path.Combine(directory, "demo"));
            File.WriteAllText(Path.Combine(directory, "demo", "cluster.json"), JsonSerializer.Serialize(fixture.Cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = directory }).Build());
            using var handler = new ConfigurationPreparationHandler();
            using var http = new HttpClient(handler);
            var hosts = new ClusterHostClient(http);
            var deployments = new ClusterDeploymentService(catalog, hosts, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")));
            var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, hosts, deployments,
                null!, null!, null!, null!, null!, NullLogger<ClusterUpdatePreparationService>.Instance);
            await Assert.ThrowsAsync<ArgumentException>(() => preparation.StageNamesAsync("demo", " ", null, "test", default));
            var result = await preparation.StageNamesAsync("demo", null, " Octahedron ", "test", default);
            Assert.Equal(ClusterOperationState.Succeeded, result.State);
            using var spec = JsonDocument.Parse(catalog.GetCluster("demo")!.Preparation!.SpecificationJson);
            // SE-755: only the names change; a blank server name stays as it was.
            Assert.Equal("Octahedron", spec.RootElement.GetProperty("worldName").GetString());
            Assert.False(spec.RootElement.TryGetProperty("serverName", out _));
            Assert.Equal("demo", spec.RootElement.GetProperty("clusterId").GetString());
            Assert.Equal("192.168.1.80:27116", spec.RootElement.GetProperty("directListen").GetString());
            // SE-799: the names stay staged, and a later rename keeps the other name.
            Assert.Equal(new(null, "Octahedron"), catalog.GetCluster("demo")!.StagedNames);
            await preparation.StageNamesAsync("demo", "Server", null, "test", default);
            Assert.Equal(new("Server", "Octahedron"), catalog.GetCluster("demo")!.StagedNames);
        }
        finally { Environment.SetEnvironmentVariable(credential, null); }
    }

    // A package selection keeps the staged changes, so the next preparation builds on them instead of the active
    // deployment's (SE-845 discarded them, and a release staged after a profile went out without it).
    [LinuxFact]
    public async Task PreparingAfterAPackageSelectionKeepsTheStagedChanges()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string hash = ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions));
        string credential = "PACKAGE_SELECT_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "token");
        try
        {
            ClusterPreparationRequest Selecting(string serverName) => new(hash, $$"""
                {"clusterId":"demo","hosts":[{"id":"one","runRoot":"/run"}],"selectedConfigProfileId":"active","serverName":"{{serverName}}"}
                """, "http://gateway.test", [new("one", "http://one", credential, credential, "/installation", "/world", "/configuration/original")]);
            var active = Selecting("Active");
            var staged = Selecting("Renamed");
            string stagedRevision = ClusterDependencyService.DeploymentRevision(staged);
            fixture.Cluster.ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(active),
                [new("one", "http://one", credential, new("demo", "active", new string('a', 64), null!, null))], DateTimeOffset.UtcNow,
                fixture.Cluster.PackageSelection!.Version)
                { Provenance = new(fixture.Cluster.PackageSelection, candidate.ManifestSha256, active) };
            fixture.Cluster.ConfigProfileId = "active";
            fixture.Cluster.Preparation = staged;
            fixture.Cluster.PreparedDeployment = new(fixture.Cluster.ActiveDeployment.Revision, stagedRevision, []);
            fixture.Cluster.PreparedForSelectedRelease = true;
            fixture.Cluster.StagedRevision = stagedRevision;
            string directory = Path.Combine(fixture.Root, "clusters");
            Directory.CreateDirectory(Path.Combine(directory, "demo"));
            File.WriteAllText(Path.Combine(directory, "demo", "cluster.json"), JsonSerializer.Serialize(fixture.Cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = directory }).Build());
            var installed = await fixture.Packages.Service.GetInstalledAsync(fixture.Packages.Request, default);
            await catalog.SelectPackageAsync("demo", 1, installed, "next-package", default);
            await catalog.SelectDependenciesAsync("demo", new(candidate.ManifestSha256, 2, null), default);

            using var handler = new ReleasePreparationHandler();
            using var http = new HttpClient(handler);
            var hosts = new ClusterHostClient(http);
            var deployments = new ClusterDeploymentService(catalog, hosts, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")));
            var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, hosts, deployments,
                null!, null!, null!, null!, null!, NullLogger<ClusterUpdatePreparationService>.Instance);
            List<(int? Stage, int? Total)> checkpoints = [];
            var progress = new OperationStageProgress((stage, total, _) =>
            {
                if (stage.HasValue) checkpoints.Add((stage, total));
            });
            var result = await preparation.PrepareAsync("demo", "test", default, progress);
            Assert.Equal([(1, 5), (2, 5), (3, 5), (4, 5), (5, 5)], checkpoints);
            Assert.Equal(ClusterOperationState.Succeeded, result.State);
            var saved = catalog.GetCluster("demo")!;
            Assert.True(saved.PreparedForSelectedRelease);
            Assert.Null(saved.PreparedProfile);
            using var spec = JsonDocument.Parse(saved.Preparation!.SpecificationJson);
            Assert.Equal("Renamed", spec.RootElement.GetProperty("serverName").GetString());
        }
        finally { Environment.SetEnvironmentVariable(credential, null); }
    }

    /// <summary>The Host routes of a release preparation, for a Host that retains no earlier inputs.</summary>
    private sealed class ReleasePreparationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string host = request.RequestUri!.Host, path = request.RequestUri.AbsolutePath;
            var response = path.Contains("/deployment-inputs/")
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = System.Net.Http.Json.JsonContent.Create(
                    new Quasar.Host.Contract.V1.HostErrorEnvelope(1, DateTimeOffset.UtcNow, new("not_found", "No inputs."))) }
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create<object>(
                    path.Contains("/conversion-inputs/")
                        ? new Quasar.Host.Contract.V1.HostEnvelope<Quasar.Host.Contract.V1.HostConversionPaths>(1, DateTimeOffset.UtcNow, new(host, "/installation", "/c", "/r"))
                        : new Quasar.Host.Contract.V1.HostEnvelope<Quasar.Host.Contract.V1.HostPreparedConfiguration>(1, DateTimeOffset.UtcNow, new(host, "candidate", "/manifest.json", new string('c', 64)))) };
            response.Headers.Add(Quasar.Host.Contract.V1.HostProtocol.HeaderName, "1");
            return Task.FromResult(response);
        }
    }

    private sealed class ConfigurationPreparationHandler : HttpMessageHandler
    {
        private int inFlight;
        public List<string> Hosts { get; } = [];
        /// <summary>What a Host answers a preparation with instead, as its Host command error.</summary>
        public Dictionary<string, string> Refusals { get; } = [];
        /// <summary>The most Host preparations in flight at once.</summary>
        public int MostAtOnce { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Contains("/deployment-preparations/", request.RequestUri!.AbsolutePath);
            lock (Hosts)
            {
                Hosts.Add(request.RequestUri.Host);
                MostAtOnce = Math.Max(MostAtOnce, ++inFlight);
            }
            await Task.Delay(200, token);
            lock (Hosts) inFlight--;
            if (Refusals.TryGetValue(request.RequestUri.Host, out string? refusal))
            {
                var refused = new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = System.Net.Http.Json.JsonContent.Create(
                    new Quasar.Host.Contract.V1.HostErrorEnvelope(1, DateTimeOffset.UtcNow, new("invalid_host_command", refusal))) };
                refused.Headers.Add(Quasar.Host.Contract.V1.HostProtocol.HeaderName, "1");
                return refused;
            }
            var data = new Quasar.Host.Contract.V1.HostPreparedConfiguration(request.RequestUri.Host, "candidate", "/manifest.json", new string('c', 64));
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(
                new Quasar.Host.Contract.V1.HostEnvelope<Quasar.Host.Contract.V1.HostPreparedConfiguration>(1, DateTimeOffset.UtcNow, data)) };
            response.Headers.Add(Quasar.Host.Contract.V1.HostProtocol.HeaderName, "1");
            return response;
        }
    }

    // #1313: world Storage files staged as a new world seed revision; each Host receives only the changed files.
    [LinuxFact]
    public async Task StagingWorldFilesSendsOnlyChangedFilesAndPinsTheNewSeed()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string hash = ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions));
        const string mes = "Storage/1521905890.sbm_ModularEncountersSystems/Config-General.xml";
        string world = Path.Combine(fixture.Root, "world");
        foreach (var (name, text) in new[] { ("Sandbox.sbc", "<checkpoint/>"), (mes, "<MaxNpcGrids>100</MaxNpcGrids>"),
                     ("Storage/111.sbm_Other/state.dat", "state"), ("SANDBOX_0_0_0_.sbs", "sector") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(world, name))!);
            File.WriteAllText(Path.Combine(world, name), text);
        }
        string seedArchive = Path.Combine(fixture.Root, "seed.tar");
        string seedHash = await ClusterWorldFiles.PackAsync(world, seedArchive, default);
        var seedPins = (await ClusterDeploymentFiles.InspectAsync(world, default)).ToDictionary(p => p.Key, p => p.Value.Sha256);
        using var handler = new WorldFilesHandler(Path.Combine(fixture.Root, "hosts"));
        foreach (string host in new[] { "one", "two" })
            await using (var input = File.OpenRead(seedArchive))
                await ClusterWorldFiles.UnpackAsync(input, seedHash, handler.Worlds(host), default);
        string credential = "WORLD_FILES_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "token");
        try
        {
            var preparationHosts = new[] { "one", "two" }.Select(id => new ClusterPreparationHost(id, "http://" + id, credential, credential,
                "/installation", Path.Combine(handler.Worlds(id), seedHash), "/configuration/original")).ToArray();
            var plugins = new { plugin = new { configType = "Primary", configuration = new { values = new { limit = 1 } } } };
            fixture.Cluster.Preparation = new(hash, JsonSerializer.Serialize(new { clusterId = "demo", hosts = new[] { new { id = "one" }, new { id = "two" } }, worldFiles = seedPins, pluginConfigurations = plugins }),
                "http://gateway.test", preparationHosts);
            fixture.Cluster.ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(fixture.Cluster.Preparation),
                preparationHosts.Select(h => new ClusterHostRevision(h.HostId, h.CommandUrl, credential,
                    new("demo", "active", new string('a', 64), null!, null))).ToArray(), DateTimeOffset.UtcNow, fixture.Cluster.PackageSelection!.Version);
            string directory = Path.Combine(fixture.Root, "clusters");
            Directory.CreateDirectory(Path.Combine(directory, "demo"));
            File.WriteAllText(Path.Combine(directory, "demo", "cluster.json"), JsonSerializer.Serialize(fixture.Cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = directory }).Build());
            using var http = new HttpClient(handler);
            var hosts = new ClusterHostClient(http);
            var deployments = new ClusterDeploymentService(catalog, hosts, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")));
            var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, hosts, deployments,
                null!, null!, null!, null!, null!, NullLogger<ClusterUpdatePreparationService>.Instance);
            Assert.Equal(new[] { mes, "Storage/111.sbm_Other/state.dat" }.Order(StringComparer.Ordinal), preparation.GetWorldFiles("demo").Keys);
            await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.StageWorldFilesAsync("demo",
                new Dictionary<string, byte[]> { [mes] = "<MaxNpcGrids>100</MaxNpcGrids>"u8.ToArray() }, "test", default));

            byte[] updated = "<MaxNpcGrids>40</MaxNpcGrids>"u8.ToArray();
            var result = await preparation.StageWorldFilesAsync("demo", new Dictionary<string, byte[]> { [mes] = updated }, "test", default);
            Assert.Equal(ClusterOperationState.Succeeded, result.State);
            Assert.Equal(new[] { mes, mes }, handler.Transferred); // One changed file per Host, nothing else.
            var saved = catalog.GetCluster("demo")!;
            Assert.True(saved.HasPreparedUpdate);
            using var spec = JsonDocument.Parse(saved.Preparation!.SpecificationJson);
            var pins = spec.RootElement.GetProperty("worldFiles").Deserialize<Dictionary<string, string>>()!;
            Assert.Equal(ClusterDeploymentFiles.Hash(updated), pins[mes]);
            Assert.Equal(seedPins.Keys.Order(), pins.Keys.Order());
            foreach (var host in saved.Preparation.Hosts)
            {
                // The Host's new seed is the old one plus the file, exactly as the spec pins it.
                var actual = await ClusterDeploymentFiles.InspectAsync(host.WorldDirectory, default);
                Assert.Equal(pins, actual.ToDictionary(p => p.Key, p => p.Value.Sha256));
                Assert.Equal("<MaxNpcGrids>40</MaxNpcGrids>", File.ReadAllText(Path.Combine(host.WorldDirectory, mes)));
                Assert.Contains("config-", host.ConfigurationDirectory);
            }
            Assert.Equal(preparation.GetWorldFiles("demo")[mes], ClusterDeploymentFiles.Hash(updated));

            // SE-2868: a world file and a plugin configuration in one preparation.
            int prepared = handler.Prepared;
            byte[] again = "<MaxNpcGrids>30</MaxNpcGrids>"u8.ToArray();
            result = await preparation.StageChangesAsync("demo", new Dictionary<string, byte[]> { [mes] = again },
                [("plugin", "Primary", "{\"limit\":9}")], "test", default);
            Assert.Equal(ClusterOperationState.Succeeded, result.State);
            Assert.Equal(prepared + 2, handler.Prepared); // Once per Host.
            using var both = JsonDocument.Parse(catalog.GetCluster("demo")!.Preparation!.SpecificationJson);
            Assert.Equal(ClusterDeploymentFiles.Hash(again), both.RootElement.GetProperty("worldFiles").GetProperty(mes).GetString());
            Assert.Equal(9, both.RootElement.GetProperty("pluginConfigurations").GetProperty("plugin")
                .GetProperty("configuration").GetProperty("values").GetProperty("limit").GetInt32());
        }
        finally { Environment.SetEnvironmentVariable(credential, null); }
    }

    [Theory]
    [InlineData("Storage/1521905890.sbm_ModularEncountersSystems/Config-General.xml", true)]
    [InlineData("Storage/mod/sub/file.txt", true)]
    [InlineData("Sandbox.sbc", false)]
    [InlineData("Storage/file.txt", false)]
    [InlineData("Storage/../Sandbox.sbc", false)]
    [InlineData("Storage//file.txt", false)]
    [InlineData("/Storage/mod/file.txt", false)]
    [InlineData("Storage\\mod\\file.txt", false)]
    [InlineData("Mods/123.sbm/file.txt", false)]
    public void WorldFilesMustBeModWorldStorage(string path, bool valid)
    {
        var files = new Dictionary<string, byte[]> { [path] = [1] };
        if (valid) ClusterUpdatePreparationService.ValidateWorldFiles(files);
        else Assert.Throws<ArgumentException>(() => ClusterUpdatePreparationService.ValidateWorldFiles(files));
    }

    [Fact]
    public void WorldFilesHaveSizeLimits()
    {
        Assert.Throws<ArgumentException>(() => ClusterUpdatePreparationService.ValidateWorldFiles(new Dictionary<string, byte[]>()));
        Assert.Throws<ArgumentException>(() => ClusterUpdatePreparationService.ValidateWorldFiles(new Dictionary<string, byte[]>
            { ["Storage/mod/big.bin"] = new byte[ClusterUpdatePreparationService.MaxWorldFileBytes + 1] }));
    }

    /// <summary>A Host's world input routes, backed by the real archive code.</summary>
    private sealed class WorldFilesHandler(string root) : HttpMessageHandler
    {
        public List<string> Transferred { get; } = [];
        private int prepared;
        public int Prepared => prepared;
        public string Worlds(string host) => Path.Combine(root, host, "worlds");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string host = request.RequestUri!.Host, path = request.RequestUri.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            object data;
            if (path.Contains("/deployment-worlds/"))
                data = await ClusterWorldFiles.ReadPinsAsync(Worlds(host), path.Split('/')[^1], token);
            else if (path.Contains("/conversion-inputs/") && path.EndsWith("/world"))
            {
                using var buffer = new MemoryStream();
                await request.Content!.CopyToAsync(buffer, token);
                buffer.Position = 0;
                using (var reader = new System.Formats.Tar.TarReader(buffer, leaveOpen: true))
                    while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
                        if (entry.Name != "world-files.json") Transferred.Add(entry.Name);
                buffer.Position = 0;
                string directory = await ClusterWorldFiles.UnpackAsync(buffer, query["sha256"]!, Worlds(host), token,
                    baseHash: query["baseInputsSha256"]);
                data = new Quasar.Host.Contract.V1.HostConversionPaths(host, directory, "/c", "/r");
            }
            else if (path.Contains("/deployment-preparations/"))
            {
                Interlocked.Increment(ref prepared);
                data = new Quasar.Host.Contract.V1.HostPreparedConfiguration(host, "candidate", "/manifest.json", new string('c', 64));
            }
            else throw new InvalidOperationException("Unexpected Host route " + path);
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(
                new Quasar.Host.Contract.V1.HostEnvelope<object>(1, DateTimeOffset.UtcNow, data)) };
            response.Headers.Add(Quasar.Host.Contract.V1.HostProtocol.HeaderName, "1");
            return response;
        }
    }

    [LinuxFact]
    public async Task ContentInventoryMustMatchActivePreparationAndVerifiedDependencies()
    {
        using var fixture = await Fixture.CreateAsync();
        string prebuilt = Path.Combine(fixture.Sources["CommonPlugins"], "example");
        string assembly = ClusterDeploymentFiles.Hash("fixture"u8.ToArray());
        Directory.CreateDirectory(prebuilt);
        File.WriteAllText(Path.Combine(prebuilt, "example.dll"), "fixture");
        File.WriteAllText(Path.Combine(prebuilt, "example.xml"), ExportedPrebuilt(assembly));
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string hash = ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions));
        fixture.Cluster.Preparation = new(hash, "{}", "http://gateway.test", []);
        fixture.Cluster.ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(fixture.Cluster.Preparation), [], DateTimeOffset.UtcNow);
        var pins = await fixture.Service.ReadActivePluginPinsAsync(fixture.Cluster, default);
        Assert.Equal(4, pins.Length);
        Assert.Equal(new string('c', 40), Assert.Single(pins, p => p.Id == "direct-transport").Commit);
        Assert.Equal(new ClusterPluginPin("example", "Example", "", "", assembly), Assert.Single(pins, p => p.Id == "example"));
        Assert.Null(Assert.Single(pins, p => p.Id == "linux-compat").AssemblySha256);
        fixture.Cluster.Preparation = fixture.Cluster.Preparation with { SpecificationJson = "{\"candidate\":true}" };
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.ReadActivePluginPinsAsync(fixture.Cluster, default));
        fixture.Cluster.Preparation = fixture.Cluster.Preparation with { SpecificationJson = "{}" };
        string metadata = Path.Combine(inputs.DependencyDirectory, "payload/CommonPlugins/linux-compat/linux-compat.xml");
        File.SetUnixFileMode(metadata, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.AppendAllText(metadata, "changed");
        // DIS-0190: the input it was frozen from still has the pinned bytes, so verification restores them.
        Assert.Equal(3, (await fixture.Service.ReadActivePluginPinsAsync(fixture.Cluster, default)).Length);
        Assert.DoesNotContain("changed", File.ReadAllText(metadata));
        Directory.Delete(Path.Combine(fixture.Root, "inputs"), true);
        File.SetUnixFileMode(metadata, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.AppendAllText(metadata, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.ReadActivePluginPinsAsync(fixture.Cluster, default));
    }

    // Verbatim from Pulsar's XmlSerializer, which Magnetar's -prepareManaged uses for CommonPlugins/<id>/<id>.xml.
    // GitHubPlugin.RepoId falls back to the Id, so a prebuilt manifest comes out with a RepoId and without its pin.
    private const string ExportedFromSource = """
        <?xml version="1.0" encoding="utf-8"?>
        <PluginData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema" xsi:type="GitHubPlugin">
          <Id>sample</Id>
          <FriendlyName>Sample</FriendlyName>
          <Hidden>false</Hidden>
          <Runtimes>CoreCLR</Runtimes>
          <Platforms>Linux</Platforms>
          <Commit>0123456789abcdef0123456789abcdef01234567</Commit>
          <RepoId>Owner/sample</RepoId>
        </PluginData>
        """;
    private const string ExportedPrebuiltUnpinned = """
        <?xml version="1.0" encoding="utf-8"?>
        <PluginData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema" xsi:type="GitHubPlugin">
          <Id>example</Id>
          <FriendlyName>Example</FriendlyName>
          <Hidden>false</Hidden>
          <Runtimes>CoreCLR</Runtimes>
          <Platforms>Linux</Platforms>
          <RepoId>example</RepoId>
        </PluginData>
        """;

    // What CometWorks/magnetar#134 (ManagedPreparation.WriteMetadata, merged as c315738) writes for a pinned plugin: the
    // serializer's output without RepoId and Commit, and the pin as 64 lowercase hexadecimal characters.
    private static string ExportedPrebuilt(string pin) =>
        ExportedPrebuiltUnpinned.Replace("<RepoId>example</RepoId>", $"<AssemblySha256>{pin}</AssemblySha256>");

    [Fact]
    public void CommonPluginMetadataNeedsExactlyOneOfTheTwoPins()
    {
        string built = ClusterDeploymentFiles.Hash("built"u8.ToArray());
        static bool Pinned(string xml, string assembly) =>
            ClusterPluginBundles.IsPinned(System.Xml.Linq.XDocument.Parse(xml).Root!, () => assembly);
        static string WithPin(string xml, string pin) => xml.Replace("<Hidden>", $"<AssemblySha256>{pin}</AssemblySha256><Hidden>");

        Assert.True(Pinned(ExportedFromSource, built));
        Assert.True(Pinned(ExportedPrebuilt(built), built));
        // An export that does not pin the plugin: its RepoId is only the plugin id, and nothing names the build.
        Assert.False(Pinned(ExportedPrebuiltUnpinned, built));
        Assert.False(Pinned(ExportedPrebuilt(built), ClusterDeploymentFiles.Hash("rebuilt"u8.ToArray())));
        Assert.False(Pinned(ExportedPrebuilt(built.ToUpperInvariant()), built));
        Assert.False(Pinned(WithPin(ExportedPrebuilt(built), built), built));
        Assert.False(Pinned(WithPin(ExportedFromSource, built), built));
        Assert.False(Pinned(WithPin(ExportedPrebuiltUnpinned, built), built));
        Assert.False(Pinned(ExportedFromSource.Replace("<RepoId>Owner/sample</RepoId>", ""), built));
        Assert.False(Pinned(ExportedFromSource.Replace("0123456789abcdef0123456789abcdef01234567", "0123456"), built));
    }

    // QSR-27: cluster 0.3.20 was built for 1.211.017, the frozen server was 1.210.014, and every node failed on its patches.
    [Fact]
    public void ClusterReleaseForAnotherGameVersionIsRefused()
    {
        string root = Path.Combine(Path.GetTempPath(), "cluster-game-version-" + Guid.NewGuid());
        string cli = Path.Combine(root, "cli");
        Directory.CreateDirectory(cli);
        string capability = Path.Combine(cli, "deployment-capabilities.json");
        try
        {
            File.WriteAllText(capability, """{"schemaVersion":1,"spaceEngineersVersion":"1.211.017"}""");
            Assert.Null(ClusterDeploymentFiles.GameVersionMismatch(root, "1.211.017 b6"));
            Assert.Null(ClusterDeploymentFiles.GameVersionMismatch(root, "1.211.017"));
            Assert.Contains("built for Space Engineers 1.211.017, but the Dedicated Server is 1.210.014",
                ClusterDeploymentFiles.GameVersionMismatch(root, "1.210.014 b1"));
            // An unknown version on either side can't be compared and is not refused.
            Assert.Null(ClusterDeploymentFiles.GameVersionMismatch(root, ""));
            File.WriteAllText(capability, """{"schemaVersion":1}""");
            Assert.Null(ClusterDeploymentFiles.GameVersionMismatch(root, "1.210.014"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FrozenGameVersionIsReadFromTheGameAssemblyConstants()
    {
        string root = Path.Combine(Path.GetTempPath(), "cluster-game-assembly-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        string assembly = Path.Combine(root, "SpaceEngineers.Game.dll");
        try
        {
            WriteGameAssembly(assembly, 1211018, serverBuild: 6);
            Assert.Equal("1.211.018 b6", SpaceEngineersGameVersion.Read(root));
            WriteGameAssembly(assembly, 1210014);
            Assert.Equal("1.210.014", SpaceEngineersGameVersion.Read(root));
            File.WriteAllText(assembly, "fixture");
            Assert.Equal("", SpaceEngineersGameVersion.Read(root));
            Assert.Equal("", SpaceEngineersGameVersion.Read(Path.Combine(root, "missing")));
        }
        finally { Directory.Delete(root, true); }
    }

    // SE-1992: a restore put back a freeze of DS 1.211.018 under a release built for 1.211.019, and nothing refused it.
    [LinuxTheory]
    [InlineData("1.211.019", 1211018, true)]
    [InlineData("1.211.019", 1211019, false)]
    [InlineData(null, 1211018, false)]
    public async Task ReleaseForAnotherGameVersionThanTheFrozenServerIsRefused(string? declared, int frozen, bool refused)
    {
        const string message = "built for Space Engineers 1.211.019, but the Dedicated Server is 1.211.018";
        string capabilities = declared is null ? """{"schemaVersion":1,"frozenPluginBundles":true}"""
            : $$"""{"schemaVersion":1,"frozenPluginBundles":true,"spaceEngineersVersion":"{{declared}}"}""";
        using var fixture = await Fixture.CreateAsync(capabilities, frozen);
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        // The freeze a restore would put back, read without the check to build the rest of the scenario.
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default, refuseGameVersionMismatch: false);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions);
        string hash = ClusterDeploymentFiles.Hash(bytes);

        // Deploy: the Host refuses to prepare the installation.
        string host = Path.Combine(fixture.Root, "host");
        if (refused)
            Assert.Contains("The frozen Dedicated Server cannot run this cluster release: it is " + message,
                (await Assert.ThrowsAsync<InvalidDataException>(() => ClusterDeploymentFiles.PrepareAsync(bytes, hash, host, default))).Message);
        else
            await ClusterDeploymentFiles.PrepareAsync(bytes, hash, host, default);

        // Update preparation and restore read the inputs through the checked path.
        if (refused)
            Assert.Contains(message, (await Assert.ThrowsAsync<InvalidOperationException>(
                () => fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default))).Message);

        string credential = "GAME_VERSION_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "token");
        try
        {
            var active = new ClusterPreparationRequest(hash, """{"clusterId":"demo","hosts":[{"id":"one","runRoot":"/run"}]}""",
                "http://gateway.test", [new("one", "http://one", credential, credential, "/installation", "/world", "/configuration/original")]);
            fixture.Cluster.ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(active),
                [new("one", "http://one", credential, new("demo", "active", new string('a', 64), null!, null))], DateTimeOffset.UtcNow,
                fixture.Cluster.PackageSelection!.Version)
                { Provenance = new(fixture.Cluster.PackageSelection, candidate.ManifestSha256, active) };
            fixture.Cluster.Preparation = active;
            string directory = Path.Combine(fixture.Root, "clusters");
            Directory.CreateDirectory(Path.Combine(directory, "demo"));
            File.WriteAllText(Path.Combine(directory, "demo", "cluster.json"), JsonSerializer.Serialize(fixture.Cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = directory }).Build());
            using var handler = new ReleasePreparationHandler();
            using var http = new HttpClient(handler);
            var hosts = new ClusterHostClient(http);
            var deployments = new ClusterDeploymentService(catalog, hosts, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")));
            var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, hosts, deployments,
                null!, null!, null!, null!, null!, NullLogger<ClusterUpdatePreparationService>.Instance);
            if (refused)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => preparation.PrepareAsync("demo", "test", default));
                Assert.Contains(message, error.Message);
                Assert.Contains("freeze the selected dependencies again", error.Message);
            }
            else Assert.Equal(ClusterOperationState.Succeeded, (await preparation.PrepareAsync("demo", "test", default)).State);
        }
        finally { Environment.SetEnvironmentVariable(credential, null); }
    }

    /// <summary>A SpaceEngineers.Game.dll stand-in that declares only the version constants Quasar reads.</summary>
    internal static void WriteGameAssembly(string path, int version, int serverBuild = 0)
    {
        var builder = new System.Reflection.Emit.PersistedAssemblyBuilder(
            new System.Reflection.AssemblyName("SpaceEngineers.Game"), typeof(object).Assembly);
        var type = builder.DefineDynamicModule("SpaceEngineers.Game").DefineType("SpaceEngineers.Game.SpaceEngineersGame",
            System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Class);
        const System.Reflection.FieldAttributes constant = System.Reflection.FieldAttributes.Public
            | System.Reflection.FieldAttributes.Static | System.Reflection.FieldAttributes.Literal;
        type.DefineField("SE_VERSION", typeof(int), constant).SetConstant(version);
        if (serverBuild > 0) type.DefineField("SERVER_BUILD_NUMBER", typeof(int), constant).SetConstant(serverBuild);
        type.CreateType();
        builder.Save(path);
    }

    [Fact]
    public void ClusterSdkPinRejectsMalformedReleaseMetadata()
    {
        string root = Path.Combine(Path.GetTempPath(), "cluster-sdk-pin-" + Guid.NewGuid());
        string cli = Path.Combine(root, "cli");
        Directory.CreateDirectory(cli);
        string capability = Path.Combine(cli, "deployment-capabilities.json");
        try
        {
            string hash = new('a', 64);
            File.WriteAllText(capability, $$"""{"pluginServices":1,"pluginSdkSha256":"{{hash}}"}""");
            Assert.Equal((null, hash), ClusterDeploymentFiles.GetPluginSdkPin(root));
            File.WriteAllText(capability, """{"pluginServices":1,"pluginSdkSha256":"latest"}""");
            Assert.Throws<InvalidDataException>(() => ClusterDeploymentFiles.GetPluginSdkPin(root));
            File.WriteAllText(capability, """{"pluginServices":1}""");
            Assert.Throws<InvalidDataException>(() => ClusterDeploymentFiles.GetPluginSdkPin(root));
            File.WriteAllText(capability, $$"""{"pluginServices":1,"pluginSdkContract":"1","pluginSdkSha256":"{{hash}}"}""");
            Assert.Throws<InvalidDataException>(() => ClusterDeploymentFiles.GetPluginSdkPin(root));
            File.WriteAllText(capability, """{"pluginServices":1,"pluginSdkContract":1.2}""");
            Assert.Throws<InvalidDataException>(() => ClusterDeploymentFiles.GetPluginSdkPin(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [LinuxFact]
    public async Task SteamNativeLibraryBelongsToMagnetarRelease()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.False(File.Exists(Path.Combine(fixture.Sources["CommonPlugins"], "linux-compat/libsteam_api.so")));
        await fixture.Service.InspectAsync(fixture.Cluster, default);
        File.Delete(Path.Combine(fixture.Sources["Magnetar"], "Libraries/MagnetarInterim/libsteam_api.so"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.InspectAsync(fixture.Cluster, default));
    }

    [LinuxFact]
    public async Task CopiesApprovedBytesAndReusesThemOfflineAfterSourcesChangeOrDisappear()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        var request = new ClusterDependencyRequest(candidate.ManifestSha256, 1, null);
        var copies = await Task.WhenAll(fixture.Service.StageAsync(fixture.Cluster, request, default),
            fixture.Service.StageAsync(fixture.Cluster, request, default));
        Assert.All(copies, copy => Assert.Equal(candidate, copy));
        string payload = Path.Combine(fixture.Store, candidate.ManifestSha256, "payload");
        string ds = Path.Combine(payload, "DedicatedServer/DedicatedServer64/SpaceEngineers.Game.dll");
        Assert.Equal("fixture", File.ReadAllText(ds));
        File.WriteAllText(Path.Combine(fixture.Sources["DedicatedServer/DedicatedServer64"], "SpaceEngineers.Game.dll"), "updated");
        Assert.Equal("fixture", File.ReadAllText(ds));
        Directory.Delete(Path.Combine(fixture.Root, "inputs"), true);
        Assert.Equal(candidate, await fixture.Service.StageAsync(fixture.Cluster, request, default));
        Assert.Equal(candidate, await fixture.Service.VerifyAsync(fixture.Cluster, candidate.ManifestSha256, default));
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var reused = await fixture.Service.ReusableSourcesAsync(fixture.Cluster, default);
        Assert.Equal(candidate, await fixture.Service.InspectAsync(fixture.Cluster, reused, default));
        Assert.Empty(Directory.GetDirectories(fixture.Store, ".stage-*"));
        File.SetUnixFileMode(ds, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(ds, "tampered");
        // DIS-0190: no intact copy is left (the inputs are gone and the store object is the same file), so it names them.
        string pinned = ClusterDeploymentFiles.Hash("fixture"u8.ToArray()), tampered = ClusterDeploymentFiles.Hash("tampered"u8.ToArray());
        foreach (var error in new[] {
            await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.VerifyAsync(fixture.Cluster, candidate.ManifestSha256, default)),
            await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.StageAsync(fixture.Cluster, request, default)) })
        {
            Assert.StartsWith($"Provisioned dependency files changed in snapshot {candidate.ManifestSha256}: ", error.Message);
            Assert.Contains($"changed DedicatedServer/DedicatedServer64/SpaceEngineers.Game.dll (pinned SHA-256 {pinned}, 7 bytes, found SHA-256 {tampered}, 8 bytes)", error.Message);
            Assert.Contains(" No verified copy is left of ", error.Message);
        }
        Assert.Equal("tampered", File.ReadAllText(ds));
    }

    // DIS-0190: every cluster whose runtime hashes the same freezes into the same snapshot directory, so a damaged
    // snapshot failed every setup, resume, staging and content check for good. It is repaired from intact copies.
    [LinuxFact]
    public async Task ADamagedSnapshotIsRepairedFromIntactCopies()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        var request = new ClusterDependencyRequest(candidate.ManifestSha256, 1, null);
        await fixture.Service.StageAsync(fixture.Cluster, request, default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        string payload = Path.Combine(fixture.Store, candidate.ManifestSha256, "payload");
        string ds = Path.Combine(payload, "DedicatedServer/DedicatedServer64/SpaceEngineers.Game.dll");
        string vrage = Path.Combine(payload, "DedicatedServer/DedicatedServer64/VRage.dll");
        string transport = Path.Combine(payload, "DirectTransport/DirectTransport.xml");
        string written = Path.Combine(payload, "DedicatedServer/DedicatedServer64/ProfileOptimization/Startup.profile");
        const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

        // Only the mode changed: a chmod through any link of the shared object changes all of them.
        File.SetUnixFileMode(vrage, readOnly | UnixFileMode.UserExecute);
        Assert.Equal(JsonSerializer.Serialize(inputs), JsonSerializer.Serialize(await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default)));
        Assert.Equal(readOnly, File.GetUnixFileMode(vrage));

        // Bytes rewritten in place (every file sharing that object), a file missing and one the manifest does not list.
        File.SetUnixFileMode(ds, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(ds, "tampered");
        File.Delete(transport);
        Directory.CreateDirectory(Path.GetDirectoryName(written)!);
        File.WriteAllText(written, "written at exit");
        Assert.Equal(candidate, await fixture.Service.StageAsync(fixture.Cluster, request, default));
        Assert.Equal("fixture", File.ReadAllText(ds));
        Assert.Equal("fixture", File.ReadAllText(vrage));
        Assert.Equal(readOnly, File.GetUnixFileMode(ds));
        Assert.True(File.Exists(transport));
        Assert.False(File.Exists(written));
        Assert.Empty(Directory.GetFiles(payload, "*.repair-*", SearchOption.AllDirectories));
        Assert.Equal(JsonSerializer.Serialize(inputs), JsonSerializer.Serialize(await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default)));

        // The repaired object is what later freezes link, and the inputs may go now.
        Directory.Delete(Path.Combine(fixture.Root, "inputs"), true);
        Assert.Equal(candidate, await fixture.Service.VerifyAsync(fixture.Cluster, candidate.ManifestSha256, default));
    }

    // SE-820: a DS running from the installed folder rewrites its JIT profile at exit, mid-freeze on a shared install.
    [LinuxFact]
    public async Task WhatARunningServerWritesIsNotFrozenAndAnOldSnapshotPinningItStillVerifies()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        string ds = fixture.Sources["DedicatedServer/DedicatedServer64"], content = fixture.Sources["DedicatedServer/Content"];
        string profile = Path.Combine(ds, "ProfileOptimization/Startup.profile"), workshop = Path.Combine(content, "Workshop/appworkshop_244850.acf");
        Directory.CreateDirectory(Path.GetDirectoryName(profile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(workshop)!);
        File.WriteAllText(profile, "written at exit");
        File.WriteAllText(workshop, "downloaded");
        Assert.Equal(candidate, await fixture.Service.InspectAsync(fixture.Cluster, default));
        var request = new ClusterDependencyRequest(candidate.ManifestSha256, 1, null);
        Assert.Equal(candidate, await fixture.Service.StageAsync(fixture.Cluster, request, default));
        string payload = Path.Combine(fixture.Store, candidate.ManifestSha256, "payload");
        Assert.False(Directory.Exists(Path.Combine(payload, "DedicatedServer/DedicatedServer64/ProfileOptimization")));
        Assert.False(Directory.Exists(Path.Combine(payload, "DedicatedServer/Content/Workshop")));

        // Only those exact folders: the same names elsewhere in the release are still pinned.
        string kept = Path.Combine(content, "ProfileOptimization/data.sbc");
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        File.WriteAllText(kept, "game content");
        Assert.NotEqual(candidate.ManifestSha256, (await fixture.Service.InspectAsync(fixture.Cluster, default)).ManifestSha256);
        File.Delete(kept);

        // A snapshot frozen before this rule pinned the profile, and it stays valid until an update replaces it.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var manifest = JsonSerializer.Deserialize<ClusterDependencyManifest>(
            File.ReadAllBytes(Path.Combine(fixture.Store, candidate.ManifestSha256, "manifest.json")), options)!;
        manifest.Files["DedicatedServer/DedicatedServer64/ProfileOptimization/Startup.profile"] =
            new(ClusterDeploymentFiles.Hash("written at exit"u8.ToArray()), 15, false);
        byte[] oldBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, options);
        string oldHash = ClusterDeploymentFiles.Hash(oldBytes);
        string old = Path.Combine(fixture.Store, oldHash);
        foreach (string file in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(old, "payload", Path.GetRelativePath(payload, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        Directory.CreateDirectory(Path.Combine(old, "payload/DedicatedServer/DedicatedServer64/ProfileOptimization"));
        File.WriteAllText(Path.Combine(old, "payload/DedicatedServer/DedicatedServer64/ProfileOptimization/Startup.profile"), "written at exit");
        File.WriteAllBytes(Path.Combine(old, "manifest.json"), oldBytes);
        Assert.Equal(oldHash, (await fixture.Service.VerifyAsync(fixture.Cluster, oldHash, default)).ManifestSha256);
        fixture.Cluster.DependencyManifestSha256 = oldHash;
        var reused = await fixture.Service.ReusableSourcesAsync(fixture.Cluster, default);
        Assert.Equal(candidate, await fixture.Service.InspectAsync(fixture.Cluster, reused, default));
    }

    // SE-2423: a Wine-style "C:" folder in the DS install was pinned, then collection refused its name with the
    // archive path rule and was deferred every minute for weeks, keeping unreferenced snapshots.
    [LinuxFact]
    public async Task CollectionKeepsASnapshotWithAColonInAPathAndPrunesTheUnreferencedOnes()
    {
        using var fixture = await Fixture.CreateAsync();
        string stray = Path.Combine(fixture.Sources["DedicatedServer/DedicatedServer64"], "C:/users/steamuser/x.sbc");
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        File.WriteAllText(stray, "world settings");
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        string unreferenced = Path.Combine(fixture.Store, new string('a', 64));
        Directory.CreateDirectory(Path.Combine(unreferenced, "payload"));

        await fixture.Service.CollectAsync(new HashSet<string> { candidate.ManifestSha256 }, default);

        Assert.False(Directory.Exists(unreferenced));
        Assert.True(File.Exists(Path.Combine(fixture.Store, candidate.ManifestSha256,
            "payload/DedicatedServer/DedicatedServer64/C:/users/steamuser/x.sbc")));
        Assert.Equal(candidate, await fixture.Service.VerifyAsync(fixture.Cluster, candidate.ManifestSha256, default));
    }

    // SE-2429: staging a new release reads the dev-folder builds the cluster runs from the active deployment's snapshot.
    // The selection names the new release by then; verifying against it refused the staging of every package roll.
    [LinuxFact]
    public async Task TheRunningSnapshotVerifiesAgainstItsOwnPackageAfterTheSelectionMoved()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        var running = new ClusterDeploymentProvenance(fixture.Cluster.PackageSelection!, candidate.ManifestSha256, null!);
        fixture.Cluster.PackageSelection = fixture.Cluster.PackageSelection! with { Version = "0.3.57", Sha256 = new string('e', 64) };
        // The selected release's view refuses it: the snapshot belongs to another package.
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Service.VerifyAsync(fixture.Cluster, candidate.ManifestSha256, default));
        var sources = await fixture.Service.RunningSourcesAsync(running, default);
        Assert.True(Directory.Exists(sources["CommonPlugins"]));
        File.WriteAllText(Path.Combine(fixture.Store, candidate.ManifestSha256, "manifest.json"), "{}");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.RunningSourcesAsync(running, default));
    }

    [LinuxFact]
    public async Task ChangedInputsCannotBeProvisionedUnderAnOldApproval()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        File.WriteAllText(Path.Combine(fixture.Sources["DedicatedServer/Content"], "world.sbc"), "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.StageAsync(fixture.Cluster,
            new(candidate.ManifestSha256, 1, null), default));
        Assert.False(Directory.Exists(Path.Combine(fixture.Store, candidate.ManifestSha256)));
        Assert.NotEqual(candidate.ManifestSha256, (await fixture.Service.InspectAsync(fixture.Cluster, default)).ManifestSha256);
    }

    [LinuxFact]
    public async Task IncompleteUnpinnedAndLinkedInputsFailClosed()
    {
        using var fixture = await Fixture.CreateAsync();
        string metadata = Path.Combine(fixture.Sources["DirectTransport"], "DirectTransport.xml");
        File.WriteAllText(metadata, "<PluginData><Id>direct-transport</Id><Commit>TODO</Commit></PluginData>");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.InspectAsync(fixture.Cluster, default));
        File.Copy(metadata + ".original", metadata, true);
        File.WriteAllText(metadata, File.ReadAllText(metadata).Replace("CoreCLR", "NETCoreApp"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.InspectAsync(fixture.Cluster, default));
        File.Copy(metadata + ".original", metadata, true);
        string extra = Path.Combine(fixture.Sources["DirectTransport"], "linked.dll");
        File.CreateSymbolicLink(extra, metadata);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.InspectAsync(fixture.Cluster, default));
        File.Delete(extra);
        File.Delete(Path.Combine(fixture.Sources["DirectTransport"], "LiteNetLib.dll"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.InspectAsync(fixture.Cluster, default));
    }

    [LinuxFact]
    public async Task ProvisioningPersistsFencedSelectionWithoutActivatingAndReportsTampering()
    {
        using var fixture = await Fixture.CreateAsync();
        string catalogPath = Path.Combine(fixture.Root, "catalog");
        Directory.CreateDirectory(Path.Combine(catalogPath, "demo"));
        File.WriteAllText(Path.Combine(catalogPath, "demo", "cluster.json"), """
        {"uniqueName":"demo","gatewayUrl":"http://gateway.test","goalState":"On","updatedAtUtc":"2026-09-19T12:00:00Z"}
        """);
        using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Quasar:ClusterCatalogPath"] = catalogPath }).Build());
        var installed = await fixture.Packages.Service.GetInstalledAsync(fixture.Packages.Request, default);
        await catalog.SelectPackageAsync("demo", 0, installed, "package", default);
        var before = catalog.GetCluster("demo")!;
        var context = new DefaultHttpContext();
        context.Request.Headers["Idempotency-Key"] = "deps-1";
        var operations = new ClusterOperationStore(Path.Combine(fixture.Root, "operations"));
        var candidate = Data<ClusterDependencyCandidate>(await ClusterApi.GetDependencyCandidate(
            "demo", context, catalog, fixture.Service, default));
        var request = new ClusterDependencyRequest(candidate.ManifestSha256, 1, null);
        var op = Data<ClusterOperation>(await ClusterApi.StageDependencies("demo", request,
            context, catalog, fixture.Service, operations, default));
        Assert.Equal(ClusterOperationState.Succeeded, op.State);
        Assert.Equal(candidate.ManifestSha256, catalog.GetCluster("demo")!.DependencyManifestSha256);
        Assert.Equal(before.UpdatedAtUtc, catalog.GetCluster("demo")!.UpdatedAtUtc);
        Assert.Equal(before.GoalState, catalog.GetCluster("demo")!.GoalState);
        Assert.True(Data<ClusterDependencyStatus>(await ClusterApi.GetDependencies(
            "demo", context, catalog, fixture.Service, default)).Verified);
        await catalog.SelectDependenciesAsync("demo", request, default); // interrupted result persistence

        var alternative = request with { ManifestSha256 = new string('a', 64) };
        await Assert.ThrowsAsync<ClusterOperationConflictException>(() => catalog.SelectDependenciesAsync("demo", alternative, default));
        await catalog.SelectDependenciesAsync("demo", alternative with { ExpectedDependencySha256 = candidate.ManifestSha256 }, default);
        await Assert.ThrowsAsync<ClusterOperationConflictException>(() => catalog.SelectDependenciesAsync("demo", request, default));
        await catalog.SelectDependenciesAsync("demo", request with { ExpectedDependencySha256 = alternative.ManifestSha256 }, default);

        File.AppendAllText(Path.Combine(fixture.Store, candidate.ManifestSha256, "manifest.json"), " ");
        Assert.False(Data<ClusterDependencyStatus>(await ClusterApi.GetDependencies(
            "demo", context, catalog, fixture.Service, default)).Verified);
        var replay = Data<ClusterOperation>(await ClusterApi.StageDependencies("demo", request,
            context, catalog, fixture.Service, new ClusterOperationStore(Path.Combine(fixture.Root, "operations")), default));
        Assert.Equal(op.OperationId, replay.OperationId);
        await catalog.SelectPackageAsync("demo", 1, installed, "next-package", default);
        Assert.Null(catalog.GetCluster("demo")!.DependencyManifestSha256);
        await Assert.ThrowsAsync<ClusterOperationConflictException>(() => catalog.SelectDependenciesAsync("demo", request, default));

        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(QuasarClaimTypes.Provider, QuasarAuthSchemes.ServicePrincipal),
            new Claim(QuasarClaimTypes.Cluster, "other")], "test"));
        Assert.Equal(403, ((IStatusCodeHttpResult)await ClusterApi.StageDependencies("demo", request,
            context, catalog, fixture.Service, operations, default)).StatusCode);
        Assert.Equal(403, ((IStatusCodeHttpResult)await ClusterApi.GetDependencyCandidate(
            "demo", context, catalog, fixture.Service, default)).StatusCode);
    }

    private static T Data<T>(IResult result) => Assert.IsType<AdminEnvelope<T>>(((IValueHttpResult)result).Value).Data;

    [LinuxFact]
    public async Task DeploymentMismatchReportsPathsPinsAndAllKindsOfChanges()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions);
        string hash = ClusterDeploymentFiles.Hash(bytes), destination = Path.Combine(fixture.Root, "host");
        var installed = await ClusterDeploymentFiles.PrepareAsync(bytes, hash, destination, default);
        const string changed = "Package/README.md", missing = "Package/cli/cluster.py", mode = "Package/cli/cluster";
        // Replace a reference instead of changing the content object shared with the source.
        File.Delete(Path.Combine(installed.Directory, changed));
        File.WriteAllText(Path.Combine(installed.Directory, changed), "different bytes");
        File.Delete(Path.Combine(installed.Directory, missing));
        byte[] modeBytes = File.ReadAllBytes(Path.Combine(installed.Directory, mode));
        File.Delete(Path.Combine(installed.Directory, mode));
        File.WriteAllBytes(Path.Combine(installed.Directory, mode), modeBytes);
        File.SetUnixFileMode(Path.Combine(installed.Directory, mode), UnixFileMode.UserRead);
        File.WriteAllText(Path.Combine(installed.Directory, "Package/unexpected.txt"), "extra");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ClusterDeploymentFiles.PrepareAsync(bytes, hash, destination, default));
        Assert.Contains("1 missing, 1 unexpected, 2 changed", error.Message);
        Assert.Contains("Missing: " + missing, error.Message);
        Assert.Contains("Unexpected: Package/unexpected.txt", error.Message);
        Assert.Contains("Changed: " + changed, error.Message);
        Assert.Contains("Changed: " + mode, error.Message);
        Assert.Contains(inputs.Files[changed].Sha256, error.Message);
        Assert.Contains(ClusterDeploymentFiles.Hash("different bytes"u8.ToArray()), error.Message);
        Assert.Contains("executable=True", error.Message);
        Assert.Contains("executable=False", error.Message);
        Assert.Contains(installed.Directory, error.Message);
    }

    [Fact]
    public void DeploymentMismatchDetailsAreBoundedButCountsAreComplete()
    {
        var actual = Enumerable.Range(0, 15).ToDictionary(i => $"Package/{i:D2}.txt",
            _ => new Quasar.Host.Contract.V1.DeploymentFile(new string('a', 64), 1, false));
        var error = Assert.Throws<InvalidDataException>(() => ClusterDeploymentFiles.VerifyFiles([], actual, "/snapshot"));
        Assert.Contains("15 unexpected", error.Message);
        Assert.Contains("5 more mismatches omitted", error.Message);
        Assert.Contains("Package/09.txt", error.Message);
        Assert.DoesNotContain("Package/10.txt", error.Message);
        ClusterDeploymentFiles.VerifyFiles(actual, actual, "/snapshot");
    }

    [LinuxFact]
    public async Task SetupCheckpointResumesOfflineAndRejectsChangedInputsWithoutRestaging()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        var cache = typeof(Magnetar.Protocol.Runtime.MagnetarPaths).GetField("_cachedQuasarDirectory",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var previous = cache.GetValue(null);
        cache.SetValue(null, fixture.Root);
        try
        {
            string work = Path.Combine(fixture.Root, "ClusterSetup/demo"), mods = Path.Combine(work, "mod-stage/mods");
            Directory.CreateDirectory(mods);
            File.WriteAllText(Path.Combine(mods, "mod.sbc"), "pinned mod");
            byte[] profile = JsonSerializer.SerializeToUtf8Bytes(new QuasarConfigProfile(), ClusterDeploymentFiles.JsonOptions);
            File.WriteAllBytes(Path.Combine(work, "profile.json"), profile);
            var prepared = new ClusterSetupService.PreparedSetupInputs(inputs, new(), new() { ["123"] = 42 },
                await ClusterDeploymentFiles.InspectAsync(mods, default), new() { ["plugin"] = new JsonObject() }, ClusterDeploymentFiles.Hash(profile));
            string receipt = Path.Combine(work, "prepared-inputs.json");
            File.WriteAllBytes(receipt, JsonSerializer.SerializeToUtf8Bytes(prepared, ClusterDeploymentFiles.JsonOptions));
            var setup = new ClusterSetupService(null!, null!, null!, null!, null!, fixture.Service,
                null!, null!, null!, null!, null!, null!, null!, null!);
            var request = new ClusterSetupRequest("demo", "Demo", "world", "profile", "one", 28000, [new("one", 2)]);
            // Live runtime, Workshop and plugin exporter are unavailable. Only the frozen inputs may be used.
            Directory.Delete(Path.Combine(fixture.Root, "inputs"), true);
            var resumed = await setup.PrepareInputsAsync(fixture.Cluster, request, work, null, default);
            Assert.Equal(42, resumed.ModVersions["123"]);
            Assert.Equal("Verifying prepared setup inputs", setup.GetStatus("demo")!.Phase);

            fixture.Cluster.PackageSelection = fixture.Cluster.PackageSelection! with { Revision = 2 };
            Assert.Contains("no longer match", (await Assert.ThrowsAsync<InvalidDataException>(() =>
                setup.PrepareInputsAsync(fixture.Cluster, request, work, null, default))).Message);
            fixture.Cluster.PackageSelection = fixture.Cluster.PackageSelection with { Revision = 1 };
            File.AppendAllText(Path.Combine(work, "profile.json"), " ");
            await Assert.ThrowsAsync<InvalidDataException>(() => setup.PrepareInputsAsync(fixture.Cluster, request, work, null, default));
            File.WriteAllBytes(Path.Combine(work, "profile.json"), profile);
            File.WriteAllText(Path.Combine(mods, "mod.sbc"), "changed mod");
            Assert.Contains("Changed: mod.sbc", (await Assert.ThrowsAsync<InvalidDataException>(() =>
                setup.PrepareInputsAsync(fixture.Cluster, request, work, null, default))).Message);
            Assert.True(File.Exists(receipt));
            Assert.Equal("changed mod", File.ReadAllText(Path.Combine(mods, "mod.sbc")));
            ClusterSetupService.CleanupTransferFiles(work);
            Assert.False(File.Exists(receipt));
        }
        finally { cache.SetValue(null, previous); }
    }

    [LinuxFact]
    public async Task HostPreparationCopiesPinnedInputsAndCanVerifyOffline()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions);
        string hash = ClusterDeploymentFiles.Hash(bytes);
        string destination = Path.Combine(fixture.Root, "host-deployments");
        var prepared = await ClusterDeploymentFiles.PrepareAsync(bytes, hash, destination, default);
        Assert.Equal(File.ReadAllBytes(Path.Combine(inputs.PackageDirectory, "plugins/ClusterNode/ClusterNode.dll")),
            File.ReadAllBytes(Path.Combine(prepared.Directory, "Package/plugins/ClusterNode/ClusterNode.dll")));
        var environment = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(prepared.EnvironmentFile))!;
        Assert.Equal(Path.Combine(prepared.Directory, "Dependencies/payload/CommonPlugins"), environment["CLUSTER_COMMON_PLUGINS"]);
        Assert.Equal("", environment["DIRECT_TRANSPORT_SOURCE"]);
        Directory.Delete(inputs.PackageDirectory, true);
        Directory.Delete(inputs.DependencyDirectory, true);
        Assert.Equal(prepared, await ClusterDeploymentFiles.PrepareAsync(bytes, hash, destination, default));
        string native = Path.Combine(prepared.Directory, "Dependencies/payload/CommonPlugins/linux-compat/libHavok.so");
        File.SetUnixFileMode(native, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.AppendAllText(native, "tampered");
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterDeploymentFiles.PrepareAsync(bytes, hash, destination, default));
        Assert.Empty(Directory.GetDirectories(destination, ".stage-*"));
    }

    // SE-2871: two restores of a live update backup failed on a node's core.<pid> in the shared installation.
    [LinuxFact]
    public async Task CoreDumpsInAnInstallationMoveOutInsteadOfFailingItsVerification()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions);
        string hash = ClusterDeploymentFiles.Hash(bytes);
        string installations = Path.Combine(fixture.Root, "conversions/installations");
        var prepared = await ClusterDeploymentFiles.PrepareAsync(bytes, hash, installations, default);
        string ds64 = Path.Combine(prepared.Directory, "Dependencies/payload/DedicatedServer/DedicatedServer64");
        File.WriteAllText(Path.Combine(ds64, "core.705307"), "crash dump of a node");
        File.WriteAllText(Path.Combine(ds64, "core"), "crash dump without a PID");

        Assert.Equal(prepared, await ClusterDeploymentFiles.PrepareAsync(bytes, hash, installations, default));
        string dumps = Path.Combine(fixture.Root, "conversions/core-dumps");
        Assert.Equal("crash dump of a node", File.ReadAllText(Path.Combine(dumps, hash[..12] + "-core.705307")));
        Assert.Equal("crash dump without a PID", File.ReadAllText(Path.Combine(dumps, hash[..12] + "-core")));
        Assert.Empty(Directory.GetFiles(ds64, "core*"));

        // A second dump of the same name keeps the first one.
        File.WriteAllText(Path.Combine(ds64, "core.705307"), "second crash");
        await ClusterDeploymentFiles.PrepareAsync(bytes, hash, installations, default);
        Assert.Equal(3, Directory.GetFiles(dumps).Length);

        // Only crash dump names move: any other unexpected file still fails the verification.
        File.WriteAllText(Path.Combine(ds64, "core.notes"), "not a dump");
        Assert.Contains("1 unexpected", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            ClusterDeploymentFiles.PrepareAsync(bytes, hash, installations, default))).Message);
        Assert.True(File.Exists(Path.Combine(ds64, "core.notes")));
    }

    [LinuxFact]
    public async Task MissingNativeAssetsAndUnsafeAssetPathsCannotBePinned()
    {
        using var fixture = await Fixture.CreateAsync();
        string linux = Path.Combine(fixture.Sources["CommonPlugins"], "linux-compat");
        string manifest = Path.Combine(linux, "linux-compat.xml");
        string original = File.ReadAllText(manifest);
        foreach (string asset in new[] { "<Asset Name=\"bad\" Path=\"../outside\"/>",
                     "<Asset Name=\"bad\" Url=\"https://example.test/latest\"/>",
                     "<DependencyIds><Id>not-in-the-snapshot</Id></DependencyIds>" })
        {
            File.WriteAllText(manifest, original.Replace("</PluginData>", asset + "</PluginData>"));
            await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.InspectAsync(fixture.Cluster, default));
        }
        File.WriteAllText(manifest, original);
        File.Delete(Path.Combine(linux, "libHavok.so"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.InspectAsync(fixture.Cluster, default));
    }

    [LinuxFact]
    public async Task HostRejectsChangedInputsLinksBadApprovalAndUnsupportedPackages()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var inputs = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, ClusterDeploymentFiles.JsonOptions);
        string hash = ClusterDeploymentFiles.Hash(bytes);
        string destination = Path.Combine(fixture.Root, "host");
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterDeploymentFiles.PrepareAsync(bytes, new string('0', 64), destination, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClusterDeploymentFiles.PrepareAsync(bytes, hash, destination, cancelled.Token));
        string native = Path.Combine(inputs.DependencyDirectory, "payload/CommonPlugins/linux-compat/libHavok.so");
        File.Delete(native);
        File.CreateSymbolicLink(native, Path.Combine(fixture.Sources["CommonPlugins"], "linux-compat/libHavok.so"));
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterDeploymentFiles.PrepareAsync(bytes, hash, destination, default));
        File.Delete(native);
        File.WriteAllText(native, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterDeploymentFiles.PrepareAsync(bytes, hash, destination, default));
        Assert.False(Directory.Exists(destination));
        using var package = new ClusterPackageTests.Fixture();
        var old = await package.Service.StageAsync(package.Request, default);
        File.WriteAllText(Path.Combine(old.PackagePath, "cli/deployment-capabilities.json"),
            "{\"schemaVersion\":1,\"frozenPluginBundles\":false}");
        Assert.Throws<InvalidDataException>(() => ClusterDeploymentFiles.ValidateCapabilities(old.PackagePath));
    }

    [LinuxFact]
    public async Task ReleaseSnapshotsShareContentAndSparseHostTransfersVerifyReusedBytes()
    {
        using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(candidate.ManifestSha256, 1, null), default);
        fixture.Cluster.DependencyManifestSha256 = candidate.ManifestSha256;
        var first = await fixture.Service.GetDeploymentInputsAsync(fixture.Cluster, default);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(first, ClusterDeploymentFiles.JsonOptions);
        string originalHash = ClusterDeploymentFiles.Hash(bytes), host = Path.Combine(fixture.Root, "host");
        using var full = new MemoryStream();
        await ClusterDeploymentFiles.ExportInputsAsync(bytes, originalHash, full, default);
        full.Position = 0;
        var original = await ClusterDeploymentFiles.ImportAsync(full, originalHash, host, default);
        var second = first with { PackageSelectionRevision = 2 };
        bytes = JsonSerializer.SerializeToUtf8Bytes(second, ClusterDeploymentFiles.JsonOptions);
        string nextHash = ClusterDeploymentFiles.Hash(bytes);
        using var sparse = new MemoryStream();
        await ClusterDeploymentFiles.ExportInputsAsync(bytes, nextHash, sparse, default, first.Files);
        Assert.True(sparse.Length < full.Length);
        sparse.Position = 0;
        var next = await ClusterDeploymentFiles.ImportAsync(sparse, nextHash, host, default, originalHash);
        string relative = "Dependencies/payload/DedicatedServer/Content/world.sbc";
        Assert.True(ClusterContentStore.ReferenceCount(Path.Combine(next.Directory, relative)) > 2);
        Assert.Equal(1, await ClusterDeploymentFiles.CollectInstallationsAsync(host, fixture.Cluster.UniqueName,
            new HashSet<string> { nextHash }, [], default));
        Assert.False(Directory.Exists(original.Directory));
        Assert.Equal(next, await ClusterDeploymentFiles.PrepareAsync(bytes, nextHash, host, default));
        sparse.Position = 0;
        await Assert.ThrowsAnyAsync<IOException>(() => ClusterDeploymentFiles.ImportAsync(sparse, nextHash, host, default, originalHash));
        string corrupted = Path.Combine(next.Directory, relative);
        File.SetUnixFileMode(corrupted, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(corrupted, "corrupt");
        var third = second with { PackageSelectionRevision = 3 };
        bytes = JsonSerializer.SerializeToUtf8Bytes(third, ClusterDeploymentFiles.JsonOptions);
        using var badBase = new MemoryStream();
        await ClusterDeploymentFiles.ExportInputsAsync(bytes, ClusterDeploymentFiles.Hash(bytes), badBase, default, second.Files);
        badBase.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterDeploymentFiles.ImportAsync(badBase,
            ClusterDeploymentFiles.Hash(bytes), host, default, nextHash));
    }

    [LinuxFact]
    public async Task UncommittedSnapshotIsPrunedWithoutRemovingRetainedContent()
    {
        using var fixture = await Fixture.CreateAsync();
        var first = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(first.ManifestSha256, 1, null), default);
        string changed = Path.Combine(fixture.Sources["DedicatedServer/Content"], "world.sbc");
        File.WriteAllText(changed, "new world content");
        var second = await fixture.Service.InspectAsync(fixture.Cluster, default);
        await fixture.Service.StageAsync(fixture.Cluster, new(second.ManifestSha256, 1, null), default);
        using (await ClusterStorageActivity.CollectAsync(default))
            await fixture.Service.CollectAsync(new HashSet<string> { first.ManifestSha256 }, default);
        Assert.False(Directory.Exists(Path.Combine(fixture.Store, second.ManifestSha256)));
        Assert.Equal(first, await fixture.Service.VerifyAsync(fixture.Cluster, first.ManifestSha256, default));
        string changedHash = ClusterDeploymentFiles.Hash(System.Text.Encoding.UTF8.GetBytes("new world content"));
        Assert.False(File.Exists(Path.Combine(fixture.Store, ".objects", changedHash + "-r")));
    }

    [Fact]
    public async Task ReleaseStagingCannotAcquireConfigPermissionFromAConcurrentContentQueue()
    {
        string root = Path.Combine(Path.GetTempPath(), "cluster-staging-permission-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "demo"));
            var cluster = new ClusterDefinition { UniqueName = "demo", GatewayUrl = "http://gateway.test",
                ActiveDeployment = new("active", [], DateTimeOffset.UtcNow),
                QueuedContentUpdates = new("active", DateTimeOffset.UtcNow, [new("mod", "123", "mod", "42", DateTimeOffset.UtcNow)]) };
            await File.WriteAllTextAsync(Path.Combine(root, "demo/cluster.json"), JsonSerializer.Serialize(cluster, ClusterDeploymentFiles.JsonOptions));
            using var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = root }).Build());
            var service = new ClusterUpdatePreparationService(catalog, null!, null!, null!, null!, null!, null!, null!, null!,
                NullLogger<ClusterUpdatePreparationService>.Instance);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareAsync("demo", "release-manager", default));
            Assert.Contains("Configuration editing permission", error.Message);
            // The API's release update refuses before it contacts GitHub or changes the package selection.
            error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StageLatestReleaseAsync("demo", "release-manager", default));
            Assert.Contains("Configuration editing permission", error.Message);
            Assert.NotNull(catalog.GetCluster("demo")!.QueuedContentUpdates);
        }
        finally { Directory.Delete(root, true); }
    }

    internal sealed class Fixture(string? capabilities = null) : IDisposable
    {
        public ClusterPackageTests.Fixture Packages { get; } = new(capabilities is null
            ? ClusterPackageTests.CreateArchive() : ClusterPackageTests.CreateArchive(capabilities: capabilities));
        public string Root => Packages.Root;
        public string Store => Path.Combine(Root, "dependencies");
        public Dictionary<string, string> Sources { get; } = new();
        public ClusterDependencyService Service { get; private set; } = null!;
        public ClusterDefinition Cluster { get; private set; } = null!;

        /// <param name="capabilities">The release's cli/deployment-capabilities.json.</param>
        /// <param name="gameVersion">SE_VERSION of the frozen SpaceEngineers.Game.dll (1211018 is 1.211.018);
        /// without it the DLL is a placeholder file of unknown version.</param>
        public static async Task<Fixture> CreateAsync(string? capabilities = null, int? gameVersion = null)
        {
            var fixture = new Fixture(capabilities);
            var package = await fixture.Packages.Service.StageAsync(fixture.Packages.Request, default);
            fixture.Packages.Offline = true;
            fixture.Cluster = new() { UniqueName = "demo", GatewayUrl = "http://gateway.test",
                PackageSelection = new(1, package.Release.Version, package.Release.Sha256, package.Commit, "package") };
            foreach (string prefix in new[] { "DedicatedServer/DedicatedServer64", "DedicatedServer/Content", "Magnetar", "DirectTransport", "CommonPlugins" })
            {
                string path = Path.Combine(fixture.Root, "inputs", prefix);
                fixture.Sources.Add(prefix, path);
                Directory.CreateDirectory(path);
            }
            foreach (string file in new[] { "DedicatedServer/DedicatedServer64/SpaceEngineersDedicated.exe",
                "DedicatedServer/DedicatedServer64/SpaceEngineers.Game.dll", "DedicatedServer/DedicatedServer64/Sandbox.Game.dll",
                "DedicatedServer/DedicatedServer64/VRage.dll", "DedicatedServer/Content/world.sbc", "Magnetar/MagnetarInterim.bin",
                "Magnetar/Libraries/MagnetarInterim/PluginSdk.dll", "Magnetar/Libraries/MagnetarInterim/libsteam_api.so",
                "DirectTransport/DirectTransport.dll", "DirectTransport/LiteNetLib.dll" })
            {
                string path = Path.Combine(fixture.Root, "inputs", file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "fixture");
            }
            if (gameVersion is { } version)
                WriteGameAssembly(Path.Combine(fixture.Sources["DedicatedServer/DedicatedServer64"], "SpaceEngineers.Game.dll"), version);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(fixture.Sources["Magnetar"], "MagnetarInterim.bin"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            foreach (string name in new[] { "DirectTransport.xml", "DirectTransport.dll.xml", "DirectTransport.xml.original" })
                File.WriteAllText(Path.Combine(fixture.Sources["DirectTransport"], name),
                    "<PluginData><Id>direct-transport</Id><RepoId>CometWorks/direct-transport</RepoId><Commit>" + new string('c', 40)
                    + "</Commit><Runtimes>CoreCLR</Runtimes><Platforms>Linux</Platforms></PluginData>");
            fixture.Service = new(() => new(fixture.Sources), fixture.Store, fixture.Packages.Service);
            foreach (string id in new[] { "dotnet-compat", "linux-compat" })
            {
                string folder = Path.Combine(fixture.Sources["CommonPlugins"], id);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, id + ".dll"), "fixture");
                File.WriteAllText(Path.Combine(folder, id + ".xml"),
                    "<PluginData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:type=\"GitHubPlugin\">"
                    + "<Id>" + id + "</Id><RepoId>CometWorks/" + id + "</RepoId><Commit>" + new string('d', 40)
                    + "</Commit><Runtimes>CoreCLR</Runtimes><Platforms>Linux</Platforms><Asset Name=\"bundle\" Path=\".\"/></PluginData>");
                if (id == "linux-compat")
                    foreach (string name in new[] { "libHavok.so", "libRecastDetour.so", "libVRageNative.so", "libEOSSDK-Linux-Shipping.so" })
                        File.WriteAllText(Path.Combine(folder, name), "native");
            }
            return fixture;
        }
        public void Dispose() => Packages.Dispose();
    }
}
