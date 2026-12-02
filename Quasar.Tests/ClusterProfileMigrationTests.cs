using System.Reflection;
using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class ClusterProfileMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cluster-profile-migration-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previousRoot;

    public ClusterProfileMigrationTests()
    {
        _previousRoot = _cache.GetValue(null);
        _cache.SetValue(null, _root);
    }

    [Fact]
    public async Task DeployedClustersProfilesAreMarkedOnceAndOthersStayStandalone()
    {
        string clustersRoot = Path.Combine(_root, "Clusters");
        Directory.CreateDirectory(Path.Combine(clustersRoot, "deployed"));
        Directory.CreateDirectory(Path.Combine(clustersRoot, "draft"));
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await File.WriteAllTextAsync(Path.Combine(clustersRoot, "deployed", "cluster.json"), JsonSerializer.Serialize(new ClusterDefinition
        {
            UniqueName = "deployed", GatewayUrl = "http://gateway.test", ConfigProfileId = "current",
            PreparedProfile = new("staged", "revision"), ActiveDeployment = new("revision", [], DateTimeOffset.UtcNow),
        }, json));
        await File.WriteAllTextAsync(Path.Combine(clustersRoot, "draft", "cluster.json"), JsonSerializer.Serialize(new ClusterDefinition
        { UniqueName = "draft", GatewayUrl = "http://gateway.test", ConfigProfileId = "undeployed" }, json));
        using var clusters = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = clustersRoot }).Build());
        using var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        foreach (var id in new[] { "current", "staged", "undeployed", "standalone" })
            await profiles.UpsertAsync(new QuasarConfigProfile { ConfigProfileId = id, Name = id });
        var stagedBefore = profiles.GetProfile("staged")!;
        string stagedHash = ClusterUpdatePreparationService.ProfileHash(stagedBefore);

        var migration = new ClusterProfileMigration(clusters, profiles, NullLogger<ClusterProfileMigration>.Instance);
        await migration.StartAsync(default);

        Assert.True(profiles.GetProfile("current")!.ClusterProfile);
        Assert.True(profiles.GetProfile("staged")!.ClusterProfile);
        Assert.False(profiles.GetProfile("undeployed")!.ClusterProfile);
        Assert.False(profiles.GetProfile("standalone")!.ClusterProfile);
        // Marking is not an edit: a staged cluster update keeps its profile hash.
        Assert.Equal(stagedBefore.UpdatedAtUtc, profiles.GetProfile("staged")!.UpdatedAtUtc);
        Assert.Equal(stagedHash, ClusterUpdatePreparationService.ProfileHash(profiles.GetProfile("staged")!));
        Assert.True(File.Exists(ClusterProfileMigration.MarkerPath));

        // A one-off: later starts leave profiles alone.
        await profiles.UpsertAsync(new QuasarConfigProfile { ConfigProfileId = "later", Name = "later" });
        await File.WriteAllTextAsync(Path.Combine(clustersRoot, "deployed", "cluster.json"), JsonSerializer.Serialize(new ClusterDefinition
        {
            UniqueName = "deployed", GatewayUrl = "http://gateway.test", ConfigProfileId = "later",
            ActiveDeployment = new("revision", [], DateTimeOffset.UtcNow),
        }, json));
        using var reloaded = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = clustersRoot }).Build());
        await new ClusterProfileMigration(reloaded, profiles, NullLogger<ClusterProfileMigration>.Instance).StartAsync(default);
        Assert.False(profiles.GetProfile("later")!.ClusterProfile);
    }

    public void Dispose()
    {
        _cache.SetValue(null, _previousRoot);
        TestDirectory.Delete(_root);
    }
}
