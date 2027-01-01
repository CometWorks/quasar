using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Quasar.Models;
using Quasar.Services;
using Quasar.Host.Contract.V1;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterCatalogTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), $"quasar-cluster-catalog-{Guid.NewGuid():N}");

    [Fact]
    public void LoadsAndNormalizesClusterDefinitions()
    {
        string definitionDirectory = Path.Combine(_directory, "demo");
        Directory.CreateDirectory(definitionDirectory);
        File.WriteAllText(Path.Combine(definitionDirectory, "cluster.json"), """
        {
          "uniqueName": " demo ",
          "displayName": "",
          "gatewayUrl": "https://gateway.test/",
          "gatewayAdminTokenEnvironmentVariable": null,
          "hostCommandUrl": "http://host.test:28400/",
          "hostCommandTokenEnvironmentVariable": " HOST_TOKEN ",
          "configProfileId": " survival ",
          "worldTemplateId": null
        }
        """);
        using ClusterCatalog catalog = CreateCatalog();

        ClusterDefinition cluster = Assert.Single(catalog.GetClusters());

        Assert.Equal("demo", cluster.UniqueName);
        Assert.Equal("demo", cluster.DisplayName);
        Assert.Equal("https://gateway.test", cluster.GatewayUrl);
        Assert.Equal(string.Empty, cluster.GatewayAdminTokenEnvironmentVariable);
        Assert.Equal("http://host.test:28400", cluster.HostCommandUrl);
        Assert.Equal("HOST_TOKEN", cluster.HostCommandTokenEnvironmentVariable);
        Assert.Equal("survival", cluster.ConfigProfileId);
        Assert.Equal(string.Empty, cluster.WorldTemplateId);
    }

    [Fact]
    public void SkipsInvalidDefinitionsWithoutDroppingValidOnes()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "valid"));
        Directory.CreateDirectory(Path.Combine(_directory, "invalid"));
        File.WriteAllText(Path.Combine(_directory, "valid", "cluster.json"), """
        { "uniqueName": "valid", "gatewayUrl": "http://gateway.test" }
        """);
        File.WriteAllText(Path.Combine(_directory, "invalid", "cluster.json"), """
        { "uniqueName": "invalid", "gatewayUrl": "file:///tmp/gateway" }
        """);
        using ClusterCatalog catalog = CreateCatalog();

        Assert.Equal("valid", Assert.Single(catalog.GetClusters()).UniqueName);
    }

    [Fact]
    public async Task PersistsClusterGoalAndGatewaySpecAtomically()
    {
        string definitionDirectory = Path.Combine(_directory, "demo");
        Directory.CreateDirectory(definitionDirectory);
        string path = Path.Combine(definitionDirectory, "cluster.json");
        File.WriteAllText(path, """
        { "uniqueName": "demo", "gatewayUrl": "http://gateway.test" }
        """);
        using ClusterCatalog catalog = CreateCatalog();
        var gateway = new GatewaySpec("demo", GatewayGoal.Off, "/bundle/manifest.json",
            new string('a', 64), "r1", [28000, 28016], "/runs/demo");

        await catalog.SetGatewayAsync("demo", gateway);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);

        using ClusterCatalog recovered = CreateCatalog();
        ClusterDefinition cluster = Assert.Single(recovered.GetClusters());
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);
        GatewaySpec persisted = Assert.IsType<GatewaySpec>(cluster.Gateway);
        Assert.Equal(GatewayGoal.On, persisted.Goal);
        Assert.Equal([28000, 28016], persisted.Ports);
        Assert.Contains("\"goalState\": \"On\"", File.ReadAllText(path));
    }

    [Fact]
    public async Task AdministrationSettingsKeepCleanShutdownProofAndProfile()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(Path.Combine(_directory, "demo", "cluster.json"), """
        { "uniqueName": "demo", "gatewayUrl": "http://gateway.test",
          "configProfileId": "old", "updatedAtUtc": "2026-09-19T12:00:00Z" }
        """);
        using var catalog = CreateCatalog();
        var before = catalog.GetCluster("demo")!;
        var proof = new ClusterShutdownProof(before.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow));
        await catalog.RecordShutdownProofAsync(before, proof, default);

        var updated = await catalog.UpdateAdministrationAsync("demo", new("New name", 120));

        Assert.Equal("New name", updated.DisplayName);
        Assert.Equal("old", updated.ConfigProfileId);
        Assert.Equal(120, updated.ShutdownGracePeriodSeconds);
        Assert.Equal(updated.GetLifecycleId(), updated.ShutdownProof?.LifecycleId);
        Assert.Equal(proof.StopFence, updated.ShutdownProof?.StopFence);
        var repeated = await catalog.UpdateAdministrationAsync("demo", new("New name", 120));
        Assert.Equal(updated.UpdatedAtUtc, repeated.UpdatedAtUtc);
        using var reloaded = CreateCatalog();
        Assert.Equal("old", reloaded.GetCluster("demo")!.ConfigProfileId);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            catalog.UpdateAdministrationAsync("demo", new("", 120)));
    }

    [Fact]
    public async Task AdministrationSettingsKeepActivationProof()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(
            Path.Combine(_directory, "demo", "cluster.json"),
            """
            { "uniqueName": "demo", "gatewayUrl": "http://gateway.test", "updatedAtUtc": "2026-09-19T12:00:00Z" }
            """
        );
        using var catalog = CreateCatalog();
        await catalog.RecordActiveDeploymentAsync(
            catalog.GetCluster("demo")!,
            Revision("first"),
            default
        );

        var updated = await catalog.UpdateAdministrationAsync("demo", new("New name", 120));

        Assert.True(updated.HasActivationProof());
        using var reloaded = CreateCatalog();
        Assert.True(reloaded.GetCluster("demo")!.IsProvenStopped());
        Assert.False(reloaded.GetCluster("demo")!.IsProvenStopped(requireRun: true));
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("unproven")]
    public async Task ActivationWithoutAProvenStopRecordsNoProof(string before)
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(
            Path.Combine(_directory, "demo", "cluster.json"),
            """
            { "uniqueName": "demo", "gatewayUrl": "http://gateway.test" }
            """
        );
        using var catalog = CreateCatalog();
        await catalog.RecordActiveDeploymentAsync(
            catalog.GetCluster("demo")!,
            Revision("first"),
            default
        );
        if (before == "restore")
            await catalog.RecordPendingDeploymentAsync(
                catalog.GetCluster("demo")!,
                "restore-hash",
                default,
                restore: true
            );
        else
        {
            // Started and stopped without a recorded clean Down.
            await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
            await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        }

        var activated = await catalog.RecordActiveDeploymentAsync(
            catalog.GetCluster("demo")!,
            Revision("second"),
            default
        );

        Assert.Null(activated.ActivationProof);
        Assert.False(activated.IsProvenStopped());
    }

    // SE-799: the names are in the active deployment now, or gone with a rollback or restore.
    [Fact]
    public async Task ActivationEndsStagedNames()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(
            Path.Combine(_directory, "demo", "cluster.json"),
            """
            { "uniqueName": "demo", "gatewayUrl": "http://gateway.test", "updatedAtUtc": "2026-09-19T12:00:00Z",
              "stagedNames": { "worldName": "Renamed" }, "stagedRevision": "staged" }
            """
        );
        using var catalog = CreateCatalog();
        Assert.Equal("Renamed", catalog.GetCluster("demo")!.StagedNames?.WorldName);
        Assert.Equal("staged", catalog.GetCluster("demo")!.StagedRevision);

        var activated = await catalog.RecordActiveDeploymentAsync(
            catalog.GetCluster("demo")!,
            Revision("first"),
            default
        );

        Assert.Null(activated.StagedNames);
        Assert.Null(activated.StagedRevision);
    }

    // SE-822: a dependency selection keeps Quasar's staging as the next base, and so does a package selection, so a
    // release staged after a profile carries it. A new preparation or an activation end it.
    [Fact]
    public async Task StagedRevisionOutlivesADependencyAndAPackageSelection()
    {
        var selection = new ClusterPackageSelection(1, "1.0.3", new string('a', 64), new string('b', 40), "select");
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(
            Path.Combine(_directory, "demo", "cluster.json"),
            JsonSerializer.Serialize(new ClusterDefinition { UniqueName = "demo", GatewayUrl = "http://gateway.test",
                PackageSelection = selection, DependencyManifestSha256 = new string('c', 64) },
                new JsonSerializerOptions(JsonSerializerDefaults.Web))
        );
        using var catalog = CreateCatalog();
        var preparation = new ClusterPreparationRequest(new string('a', 64), "{}", "http://gateway.test", []);
        async Task StageAsync(string revision)
        {
            var deployment = new ClusterDeploymentRequest(null, revision, []);
            await catalog.RecordPreparationAsync(catalog.GetCluster("demo")!, preparation, deployment, default);
            Assert.Null(catalog.GetCluster("demo")!.StagedRevision);
            await catalog.RecordSelectedReleasePreparationAsync(catalog.GetCluster("demo")!, deployment, default);
            Assert.Equal(revision, catalog.GetCluster("demo")!.StagedRevision);
        }

        await StageAsync("staged");
        await catalog.SelectDependenciesAsync("demo", new(new string('d', 64), 1, new string('c', 64)), default);
        var selected = catalog.GetCluster("demo")!;
        Assert.Null(selected.PreparedDeployment);
        Assert.False(selected.PreparedForSelectedRelease);
        Assert.Equal("staged", selected.StagedRevision);
        Assert.Equal("staged", selected.Clone().StagedRevision);

        await StageAsync("staged");
        await catalog.SelectPackageAsync("demo", 1, new ClusterPackageInstallation(new("1.0.4", 1, 0, 4, new string('e', 64)),
            new string('f', 40), "/staged", []), "select-2", default);
        Assert.Equal("staged", catalog.GetCluster("demo")!.StagedRevision);
    }

    [Fact]
    public async Task RestoreUsesSavedActiveProvenanceAfterCandidateStaging()
    {
        string directory = Path.Combine(_directory, "demo");
        Directory.CreateDirectory(directory);
        var oldPreparation = new ClusterPreparationRequest("old-inputs", "{\"adminTokenEnvironmentVariable\":\"OLD_ADMIN\"}", "http://gateway.test", []);
        var restorePreparation = oldPreparation with { SpecificationJson = "{\"adminTokenEnvironmentVariable\":\"NEW_ADMIN\"}" };
        var selected = new ClusterPackageSelection(1, "1.1.10", new string('a', 64), new string('b', 40), "old");
        var candidate = selected with { Revision = 2, Version = "0.1.0" };
        string oldRevision = ClusterDependencyService.DeploymentRevision(oldPreparation);
        string restoredRevision = ClusterDependencyService.DeploymentRevision(restorePreparation);
        var saved = new ClusterDefinition
        {
            UniqueName = "demo", GatewayUrl = "http://gateway.test", ConfigProfileId = "old-profile",
            WorldTemplateId = "old-world", PackageSelection = candidate, DependencyManifestSha256 = new string('c', 64),
            Preparation = restorePreparation,
            ActiveDeployment = new ClusterActiveRevision(oldRevision, [], DateTimeOffset.UtcNow)
            { Provenance = new(selected, new string('d', 64), oldPreparation) }
        };
        var current = saved.Clone();
        current.ActiveDeployment = new ClusterActiveRevision(restoredRevision, [], DateTimeOffset.UtcNow);
        current.Preparation = restorePreparation;
        await File.WriteAllTextAsync(Path.Combine(directory, "cluster.json"),
            JsonSerializer.Serialize(current, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        using var catalog = CreateCatalog();

        var restored = await catalog.RecordRestoredProvenanceAsync("demo", restoredRevision, saved, "old-profile", null, default);

        Assert.Equal(selected, restored.PackageSelection);
        Assert.Equal(new string('d', 64), restored.DependencyManifestSha256);
        Assert.Equal(restorePreparation.SpecificationJson, restored.ActiveDeployment!.Provenance!.Preparation.SpecificationJson);
        Assert.Equal("old-profile", restored.ConfigProfileId);
        Assert.Equal("old-world", restored.WorldTemplateId);
    }

    [Fact]
    public async Task ActiveProvenanceBackfillPreservesStoppedLifecycle()
    {
        string directory = Path.Combine(_directory, "demo");
        Directory.CreateDirectory(directory);
        var preparation = new ClusterPreparationRequest("inputs", "{}", "http://gateway.test", []);
        var current = new ClusterDefinition
        {
            UniqueName = "demo", GatewayUrl = "http://gateway.test",
            PackageSelection = new(1, "0.1.0", new string('a', 64), new string('b', 40), "selection"),
            DependencyManifestSha256 = new string('c', 64), Preparation = preparation,
            ActiveDeployment = new(ClusterDependencyService.DeploymentRevision(preparation), [], DateTimeOffset.UtcNow)
        };
        current.ShutdownProof = new(current.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow));
        await File.WriteAllTextAsync(Path.Combine(directory, "cluster.json"),
            JsonSerializer.Serialize(current, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        using var catalog = CreateCatalog();
        var before = catalog.GetCluster("demo")!;

        await catalog.RecordActiveProvenanceAsync(before, default);

        var after = catalog.GetCluster("demo")!;
        Assert.Equal(before.UpdatedAtUtc, after.UpdatedAtUtc);
        Assert.Equal(before.GetLifecycleId(), after.GetLifecycleId());
        Assert.Equal(before.ShutdownProof, after.ShutdownProof);
        Assert.Equal(preparation.SpecificationJson, after.ActiveDeployment!.Provenance!.Preparation.SpecificationJson);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            TestDirectory.Delete(_directory);
    }

    [Fact]
    public async Task PackageSelectionSurvivesRestartAndInterruptedReplayWithoutChangingLifecycle()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(Path.Combine(_directory, "demo", "cluster.json"), """
        { "uniqueName": "demo", "gatewayUrl": "http://gateway.test", "goalState": "On",
          "updatedAtUtc": "2026-09-19T12:00:00Z" }
        """);
        using ClusterCatalog catalog = CreateCatalog();
        var installation = new ClusterPackageInstallation(new("1.0.3", 1, 2, 3, new string('a', 64)),
            new string('b', 40), "/staged", []);
        var before = catalog.GetCluster("demo")!;
        var selected = await catalog.SelectPackageAsync("demo", 0, installation, "select-1", default);

        using ClusterCatalog recovered = CreateCatalog();
        Assert.Equal(selected, recovered.GetCluster("demo")!.PackageSelection);
        Assert.Equal(selected, await recovered.SelectPackageAsync("demo", 0, installation, "select-1", default));
        Assert.Equal(before.GoalState, recovered.GetCluster("demo")!.GoalState);
        Assert.Equal(before.Gateway, recovered.GetCluster("demo")!.Gateway);
        Assert.Equal(before.UpdatedAtUtc, recovered.GetCluster("demo")!.UpdatedAtUtc);
        var conflict = await Assert.ThrowsAsync<ClusterOperationConflictException>(() =>
            recovered.SelectPackageAsync("demo", 0, installation, "competing-key", default));
        Assert.Equal("package_selection_conflict", conflict.Code);

        var next = await recovered.SelectPackageAsync("demo", 1, installation, "select-2", default);
        Assert.Equal(2, next.Revision);
        await Assert.ThrowsAsync<ClusterOperationConflictException>(() =>
            recovered.SelectPackageAsync("demo", 0, installation, "select-1", default));
        await recovered.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        Assert.Equal(next, recovered.GetCluster("demo")!.PackageSelection);
    }

    [Fact]
    public async Task ConcurrentPackageSelectionsCannotOverwriteEachOther()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(Path.Combine(_directory, "demo", "cluster.json"), """
        { "uniqueName": "demo", "gatewayUrl": "http://gateway.test" }
        """);
        using ClusterCatalog catalog = CreateCatalog();
        var installation = new ClusterPackageInstallation(new("1.0.3", 1, 2, 3, new string('a', 64)),
            new string('b', 40), "/staged", []);
        var attempts = Enumerable.Range(0, 10).Select(async i =>
        {
            try { await catalog.SelectPackageAsync("demo", 0, installation, "select-" + i, default); return true; }
            catch (ClusterOperationConflictException) { return false; }
        });
        Assert.Single(await Task.WhenAll(attempts), succeeded => succeeded);
        Assert.Equal(1, catalog.GetCluster("demo")!.PackageSelection!.Revision);
    }

    [Fact]
    public async Task CreateIsDurableAndCannotReplaceAnExistingCluster()
    {
        using var catalog = CreateCatalog();
        var request = new ClusterCreateRequest("new_cluster", "Cluster", "http://gateway.test", "GATEWAY_TOKEN");
        await catalog.CreateAsync(request, default);
        Assert.Single(catalog.GetClusters());
        await catalog.CreateAsync(request, default);
        using var reloaded = CreateCatalog();
        Assert.Equal(DedicatedServerGoalState.Off, reloaded.GetCluster("new_cluster")!.GoalState);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.CreateAsync(request with { GatewayUrl = "http://another" }, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.CreateAsync(request with { UniqueName = "../escape" }, default));
    }

    // SE-2097: a confirmed roll leaves the live Gateway on the bundle it was launched from (the Host still accepts
    // that spec, so the cluster stops); its next start takes the confirmed bundle.
    [Fact]
    public async Task TheGatewayStartsOnTheConfirmedBundleAfterAnOnlineRoll()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(Path.Combine(_directory, "demo", "cluster.json"),
            """{ "uniqueName": "demo", "gatewayUrl": "http://gateway.test" }""");
        using var catalog = CreateCatalog();
        await catalog.RecordActiveDeploymentAsync(catalog.GetCluster("demo")!, Bundle("first", 'a'), default);
        GatewaySpec running = (await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On)).Gateway!;

        await catalog.RecordRollConfirmedAsync("demo", Bundle("second", 'b'), default);
        Assert.Equal("first", catalog.GetCluster("demo")!.Gateway!.ConfigRevision);
        Assert.Equal(running.StartGeneration, catalog.GetCluster("demo")!.Gateway!.StartGeneration);

        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        GatewaySpec started = (await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On)).Gateway!;
        Assert.Equal("second", started.ConfigRevision);
        Assert.Equal("/second/bundle.json", started.BundleManifestPath);
        Assert.Equal(new string('b', 64), started.BundleManifestSha256);
        Assert.NotEqual(running.StartGeneration, started.StartGeneration);
        Assert.Equal(running.Ports, started.Ports);
    }

    // SE-3067: a roll of Octahedron alone is confirmed while the Gateway stays on the bundle before it. The next Gateway
    // swap goes back, and a refused Gateway falls back, onto the confirmed bundle, not onto the old one under its revision.
    [Fact]
    public async Task AGatewaySwapAfterAConfirmedRollGoesBackOntoTheConfirmedBundle()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(Path.Combine(_directory, "demo", "cluster.json"),
            """{ "uniqueName": "demo", "gatewayUrl": "http://gateway.test" }""");
        using var catalog = CreateCatalog();
        await catalog.RecordActiveDeploymentAsync(catalog.GetCluster("demo")!, Bundle("first", 'a'), default);
        GatewaySpec running = (await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On)).Gateway!;

        // The Host answers the promotion with the spec of the live Gateway, still on the old bundle.
        ClusterActiveRevision second = Bundle("second", 'b');
        await catalog.RecordRollConfirmedAsync("demo", second with
        {
            Hosts = [.. second.Hosts.Select(host => host with { Deployment = host.Deployment with { Gateway = running } })],
        }, default);
        GatewaySpec swapped = running with
        {
            BundleManifestPath = "/third/bundle.json", BundleManifestSha256 = new string('c', 64), ConfigRevision = "third",
        };

        GatewaySpec back = ClusterGatewaySwapService.SpecFor(catalog.GetCluster("demo")!, swapped, "second")!;
        Assert.Equal("second", back.ConfigRevision);
        Assert.Equal("/second/bundle.json", back.BundleManifestPath);
        Assert.Equal(new string('b', 64), back.BundleManifestSha256);
        Assert.Equal(running.StartGeneration, back.StartGeneration);
    }

    // SE-3036: so does the relay, the main one beside the Gateway and a region's.
    [Fact]
    public async Task TheRelaysStartOnTheConfirmedBundleAfterAnOnlineRoll()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(Path.Combine(_directory, "demo", "cluster.json"),
            """{ "uniqueName": "demo", "gatewayUrl": "http://gateway.test" }""");
        using var catalog = CreateCatalog();
        GatewaySpec relay = new("demo", GatewayGoal.Off, "/first/bundle.json", new string('a', 64), "first", [27016],
            "/runs/one/relay", StartGeneration: Guid.NewGuid());
        ClusterActiveRevision WithRelay(ClusterActiveRevision active) => active with
        {
            Hosts = [.. active.Hosts.Select(host => host with { Deployment = host.Deployment with { Relay = relay } })],
        };
        await catalog.RecordActiveDeploymentAsync(catalog.GetCluster("demo")!, WithRelay(Bundle("first", 'a')), default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        GatewaySpec Relay() => catalog.GetCluster("demo")!.ActiveDeployment!.Hosts.Single().Deployment.Relay!;

        // The Hosts answer the promotion with the spec of the live relay, still on the old bundle.
        await catalog.RecordRollConfirmedAsync("demo", WithRelay(Bundle("second", 'b')), default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        Assert.Equal("first", Relay().ConfigRevision);

        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        Assert.Equal("second", Relay().ConfigRevision);
        Assert.Equal("/second/bundle.json", Relay().BundleManifestPath);
        Assert.Equal(new string('b', 64), Relay().BundleManifestSha256);
        Assert.Equal(relay.Ports, Relay().Ports);
    }

    [Fact]
    public async Task ANewGenerationAfterAGatewaySwapStartsOnTheActiveBundleAndEndsTheRoll()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "demo"));
        File.WriteAllText(Path.Combine(_directory, "demo", "cluster.json"),
            """{ "uniqueName": "demo", "gatewayUrl": "http://gateway.test" }""");
        using var catalog = CreateCatalog();
        await catalog.RecordActiveDeploymentAsync(catalog.GetCluster("demo")!, Bundle("first", 'a'), default);
        GatewaySpec running = (await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On)).Gateway!;
        // SE-2104: a Gateway swap (deploy.py --online --hold, or a Gateway-only swap) records the candidate bundle and
        // the roll that names it; the roll is not confirmed.
        GatewaySpec swapped = running with
        {
            BundleManifestPath = "/second/bundle.json", BundleManifestSha256 = new string('b', 64), ConfigRevision = "second",
        };
        var roll = new ClusterRoll(Guid.NewGuid(), "second", new("first", "second", []), ["cluster"], DateTimeOffset.UtcNow, "test");
        await catalog.RecordGatewaySwapAsync("demo", swapped, roll, default);

        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        ClusterDefinition started = await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);

        Assert.Equal("first", started.Gateway!.ConfigRevision);
        Assert.Equal("/first/bundle.json", started.Gateway.BundleManifestPath);
        Assert.Equal(new string('a', 64), started.Gateway.BundleManifestSha256);
        Assert.NotEqual(running.StartGeneration, started.Gateway.StartGeneration);
        Assert.Null(started.Roll);
    }

    private static ClusterActiveRevision Bundle(string revision, char hash) => new(revision,
    [
        new("one", "http://one", "TOKEN", new HostActiveDeployment("demo", revision, new string(hash, 64),
            new("demo", "http://gateway.test", "TOKEN", $"/{revision}/bundle.json", new string(hash, 64), "/runs/one"),
            new("demo", GatewayGoal.Off, $"/{revision}/bundle.json", new string(hash, 64), revision, [29416],
                "/runs/one/gateway", StartGeneration: Guid.NewGuid()))),
    ], DateTimeOffset.UtcNow);

    private static ClusterActiveRevision Revision(string revision) => new(revision,
    [
        new("one", "http://one", "TOKEN", new HostActiveDeployment("demo", revision, new string('a', 64),
            new("demo", "http://gateway.test", "TOKEN", "/one/bundle.json", new string('a', 64), "/runs/one"),
            new("demo", GatewayGoal.Off, "/one/bundle.json", new string('a', 64), revision, [29416], "/runs/one/gateway",
                StartGeneration: Guid.NewGuid()))),
    ], DateTimeOffset.UtcNow);

    private ClusterCatalog CreateCatalog()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Quasar:ClusterCatalogPath"] = _directory,
            })
            .Build();
        return new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, configuration);
    }
}
