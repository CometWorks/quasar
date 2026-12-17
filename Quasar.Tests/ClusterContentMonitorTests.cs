using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.Updates;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterContentMonitorTests
{
    [Fact]
    public async Task BaselinesAndPendingChangesSurviveRestartAndFailedChecks()
    {
        using var fixture = new Fixture();
        using (var monitor = fixture.Create())
        {
            await monitor.CheckCoreAsync(default);
            Assert.All(monitor.GetSnapshot(fixture.Cluster).Items, row => Assert.False(row.HasUpdate));
        }
        fixture.Timestamp++;
        fixture.Commit = new('b', 40);
        using var restarted = fixture.Create();
        await restarted.CheckCoreAsync(default);
        var changed = restarted.GetSnapshot(fixture.Cluster);
        Assert.Equal(2, changed.Items.Count(row => row.HasUpdate));
        var mod = Assert.Single(changed.Items, row => row.Kind == "mod");
        Assert.Null(mod.PinnedVersion);
        Assert.Equal("1700000000", mod.BaselineVersion);
        Assert.Equal("1700000001", mod.LatestVersion);
        Assert.Equal(1, fixture.PinReads);
        fixture.Offline = true;
        await restarted.CheckCoreAsync(default);
        var offline = restarted.GetSnapshot(fixture.Cluster);
        Assert.All(offline.Items, row => { Assert.True(row.HasUpdate); Assert.NotNull(row.Error); });
        Assert.Equal(changed.Items.Select(row => row.ObservedAt), offline.Items.Select(row => row.ObservedAt));
        using var again = fixture.Create();
        Assert.Equal(2, again.GetSnapshot(fixture.Cluster).Items.Count(row => row.HasUpdate));
    }

    [Fact]
    public async Task ScheduledUpdatesCompareTheDeployedReleaseAndRefreshContentIndependently()
    {
        using var fixture = new Fixture();
        var profile = new QuasarConfigProfile { ConfigProfileId = "profile" };
        var cluster = fixture.Cluster;
        cluster.ActiveDeployment = cluster.ActiveDeployment! with
        {
            PackageVersion = "1.2.9", ProfileSha256 = ClusterUpdatePreparationService.ProfileHash(profile)
        };
        var release = new ClusterPackageRelease("1.2.9", 1, 1, 100, new string('b', 64));
        Assert.False(ClusterUpdatePreparationService.NewerRelease(cluster, release));
        Assert.False(ClusterUpdatePreparationService.NewerRelease(cluster, release with { Version = "1.2.8" }));
        Assert.True(ClusterUpdatePreparationService.NewerRelease(cluster, release with { Version = "1.2.10" }));
        Assert.False(ClusterUpdatePreparationService.NewerRelease(cluster, null));
        var prepared = cluster.Clone();
        prepared.PreparedDeployment = new(cluster.ActiveDeployment.Revision, "prepared", []);
        prepared.PackageSelection = new(3, "1.2.11", "digest", "commit", "key");
        Assert.False(ClusterUpdatePreparationService.NewerRelease(prepared, release with { Version = "1.2.10" }));
        Assert.True(ClusterUpdatePreparationService.NewerRelease(prepared, release with { Version = "1.2.12" }));

        using var monitor = fixture.Create();
        ClusterContentUpdateQueue? Changes(ClusterContentSnapshot snapshot) =>
            ClusterUpdatePreparationService.ScheduledContent(cluster, profile, snapshot);
        await monitor.CheckCoreAsync(default);
        Assert.Null(Changes(monitor.GetSnapshot(cluster)));
        fixture.Timestamp++;
        await monitor.CheckCoreAsync(default);
        var modUpdate = Changes(monitor.GetSnapshot(cluster))!;
        Assert.Equal(fixture.Timestamp.ToString(), Assert.Single(modUpdate.Items, item => item.Kind == "mod").TargetVersion);
        Assert.Equal(fixture.PinCommit, Assert.Single(modUpdate.Items, item => item.Kind == "plugin").TargetVersion);
        fixture.Commit = new string('b', 40);
        await monitor.CheckCoreAsync(default);
        var both = monitor.GetSnapshot(cluster);
        Assert.Equal([fixture.Timestamp.ToString(), fixture.Commit], Changes(both)!.Items.Select(i => i.TargetVersion));
        Assert.Null(Changes(both with { DeploymentRevision = "stale" }));
        Assert.Null(Changes(both with { InventoryError = "unverified" }));
        Assert.Null(Changes(both with { CheckError = "unavailable" }));
        fixture.Offline = true;
        await monitor.CheckCoreAsync(default);
        Assert.Null(Changes(monitor.GetSnapshot(cluster)));

        profile.SessionSettings.MaxPlayers++;
        Assert.Null(Changes(both));
        cluster.ActiveDeployment = cluster.ActiveDeployment with { ProfileSha256 = null };
        profile.UpdatedAtUtc = cluster.ActiveDeployment.ActivatedAt.AddSeconds(1);
        Assert.Null(Changes(both));
    }

    [Fact]
    public async Task ScheduledRefreshPrefersANewerVerifiedHubCommitAndKeepsUnverifiedPins()
    {
        using var fixture = new Fixture();
        using var monitor = fixture.Create();
        await monitor.CheckCoreAsync(default);
        fixture.Commit = new string('b', 40);
        await monitor.CheckCoreAsync(default);
        var cluster = fixture.Cluster;
        var profile = new QuasarConfigProfile { UpdatedAtUtc = cluster.ActiveDeployment!.ActivatedAt };
        ClusterContentUpdateQueue? Changes(ClusterContentSnapshot snapshot) =>
            ClusterUpdatePreparationService.ScheduledContent(cluster, profile, snapshot);
        Assert.Equal("plugin", Assert.Single(Changes(monitor.GetSnapshot(cluster))!.Items).Kind);
        profile.Plugins = [new() { PluginId = "plugin", SelectedVersion = fixture.PinCommit }];
        var upgrade = Changes(monitor.GetSnapshot(cluster))!;
        Assert.Equal(fixture.Commit, Assert.Single(upgrade.Items).TargetVersion);
        ClusterUpdatePreparationService.UseRestartPluginVersions(profile, monitor.GetSnapshot(cluster));
        Assert.Empty(Assert.Single(profile.Plugins).SelectedVersion);
        fixture.Timestamp++;
        await monitor.CheckCoreAsync(default);
        var both = monitor.GetSnapshot(cluster);
        Assert.Equal(fixture.Commit, Assert.Single(Changes(both)!.Items, i => i.Kind == "plugin").TargetVersion);
        profile.Plugins[0].SelectedVersion = "known-good";
        var unverified = both with { Items = both.Items.Select(item =>
            item.Kind == "plugin" ? item with { Error = "Hub failed" } : item).ToArray() };
        Assert.Equal(fixture.PinCommit, Assert.Single(Changes(unverified)!.Items, i => i.Kind == "plugin").TargetVersion);
        ClusterUpdatePreparationService.UseRestartPluginVersions(profile, unverified);
        Assert.Equal("known-good", profile.Plugins[0].SelectedVersion);
    }

    [Fact]
    public async Task RestartChecksTheStagedProfileAndNewContentSupersedesBothPreparedAndQueuedVersions()
    {
        using var fixture = new Fixture();
        using var monitor = fixture.Create();
        await monitor.CheckCoreAsync(default);
        var cluster = fixture.Cluster;
        var active = monitor.GetSnapshot(cluster);
        var staged = new QuasarConfigProfile { ConfigProfileId = "event", Name = "Event" };
        cluster.PreparedProfile = new("event", "prepared", ClusterUpdatePreparationService.ProfileHash(staged));
        cluster.PreparedDeployment = new("revision", "prepared", []);
        cluster.Preparation = new("inputs", """{"modVersions":{"123456":1700000001}}""", "http://gateway", []);
        cluster.QueuedContentUpdates = new("revision", DateTimeOffset.UtcNow,
            [new("mod", "123456", "Mod", "1700000001", DateTimeOffset.UtcNow),
             new("plugin", "plugin", "Plugin", new string('b', 40), DateTimeOffset.UtcNow)]);
        fixture.Timestamp += 2;
        fixture.Commit = new string('c', 40);
        var snapshot = await monitor.CheckPreparedAsync(cluster,
            [new("plugin", "Plugin", "CometWorks/plugin", new string('b', 40))], default);
        Assert.Same(active, monitor.GetSnapshot(cluster));
        Assert.Equal("prepared", snapshot.DeploymentRevision);
        Assert.Equal("1700000001", Assert.Single(snapshot.Items, i => i.Kind == "mod").PinnedVersion);
        Assert.Null(ClusterUpdatePreparationService.ScheduledContent(cluster, staged, active));
        var merged = ClusterUpdatePreparationService.ScheduledContent(cluster, staged, snapshot)!;
        Assert.Equal("revision", merged.DeploymentRevision);
        Assert.Equal(["1700000002", fixture.Commit], merged.Items.Select(item => item.TargetVersion));
        ClusterUpdatePreparationService.ValidateRestartMods(merged, new Dictionary<string, long> { ["123456"] = 1700000003 });
        Assert.Throws<InvalidOperationException>(() => ClusterUpdatePreparationService.ValidateRestartMods(merged,
            new Dictionary<string, long> { ["123456"] = 1700000001 }));
        Assert.Equal("1700000001", cluster.QueuedContentUpdates.Items[0].TargetVersion);
        cluster.QueuedContentUpdates = null;
        var older = snapshot with { Items = snapshot.Items.Select(i =>
            i.Kind == "mod" ? i with { LatestVersion = "1700000000" } : i).ToArray() };
        Assert.Throws<InvalidOperationException>(() => ClusterUpdatePreparationService.ScheduledContent(cluster, staged, older));
        staged.SessionSettings.MaxPlayers++;
        Assert.Null(ClusterUpdatePreparationService.ScheduledContent(cluster, staged, snapshot));
    }

    [Fact]
    public async Task WorkshopUpdatesFollowTheActivatedVersionAcrossRestarts()
    {
        using var fixture = new Fixture();
        var active = fixture.Cluster.ActiveDeployment!;
        ClusterActiveRevision Deployment(string revision, long version) => active with
        {
            Revision = revision,
            Provenance = new(new(1, "0.3.50", "digest", "commit", "key"), "deps",
                new("inputs", JsonSerializer.Serialize(new { modVersions = new Dictionary<string, long> { ["123456"] = version } }), "gateway", []))
        };
        var old = Deployment("old", fixture.Timestamp - 1);
        var candidate = Deployment("updated", fixture.Timestamp);
        fixture.Cluster.Preparation = candidate.Provenance!.Preparation;
        fixture.Cluster.ActiveDeployment = old;
        using (var monitor = fixture.Create())
        {
            await monitor.CheckCoreAsync(default);
            Assert.True(Assert.Single(monitor.GetSnapshot(fixture.Cluster).Items, i => i.Kind == "mod").HasUpdate);
        }

        // An older installation can prove its active version from a matching retained preparation.
        fixture.Cluster.ActiveDeployment = candidate with
        {
            Revision = ClusterDependencyService.DeploymentRevision(fixture.Cluster.Preparation), Provenance = null
        };
        using var restarted = fixture.Create();
        await restarted.CheckCoreAsync(default);
        var item = Assert.Single(restarted.GetSnapshot(fixture.Cluster).Items, i => i.Kind == "mod");
        Assert.Equal(item.LatestVersion, item.PinnedVersion);
        Assert.False(item.HasUpdate);
        fixture.Timestamp++;
        await restarted.CheckCoreAsync(default);
        Assert.True(Assert.Single(restarted.GetSnapshot(fixture.Cluster).Items, i => i.Kind == "mod").HasUpdate);
    }

    [Fact]
    public async Task CandidatePinsNeverReplaceActiveInventoryAndActivationInvalidatesIt()
    {
        using var fixture = new Fixture();
        using var monitor = fixture.Create();
        await monitor.CheckCoreAsync(default);
        fixture.PinCommit = new('c', 40); // Newly selected candidate, not deployed.
        fixture.Cluster.DependencyManifestSha256 = new('d', 64);
        await monitor.CheckCoreAsync(default);
        Assert.Equal(new string('a', 40), Assert.Single(monitor.GetSnapshot(fixture.Cluster).Items, i => i.Kind == "plugin").PinnedVersion);
        fixture.Cluster.ActiveDeployment = fixture.Cluster.ActiveDeployment! with { Revision = "new-revision" };
        Assert.Empty(monitor.GetSnapshot(fixture.Cluster).Items);
        await monitor.CheckCoreAsync(default);
        Assert.Equal(new string('c', 40), Assert.Single(monitor.GetSnapshot(fixture.Cluster).Items, i => i.Kind == "plugin").PinnedVersion);
        Assert.Equal(2, fixture.PinReads);
    }

    [Fact]
    public async Task MissingInventoryOrProfileDoesNotPretendContentIsCurrent()
    {
        using var fixture = new Fixture();
        using var monitor = fixture.Create();
        await monitor.CheckCoreAsync(default);
        fixture.MissingProfile = true;
        await monitor.CheckCoreAsync(default);
        Assert.NotNull(monitor.GetSnapshot(fixture.Cluster).CheckError);
        Assert.NotNull(Assert.Single(monitor.GetSnapshot(fixture.Cluster).Items, i => i.Kind == "mod").Error);
        fixture.MissingProfile = false;
        fixture.Timestamp++;
        fixture.Cluster.ActiveDeployment = fixture.Cluster.ActiveDeployment! with { Revision = "imported" };
        fixture.MissingPins = true;
        await monitor.CheckCoreAsync(default);
        var snapshot = monitor.GetSnapshot(fixture.Cluster);
        Assert.NotNull(snapshot.InventoryError);
        Assert.True(Assert.Single(snapshot.Items).HasUpdate);
    }

    [Fact]
    public async Task ConcurrentChecksShareOneSweepAndWorkshopIdsAreBatchedAcrossClusters()
    {
        using var fixture = new Fixture();
        fixture.Clusters.Add(fixture.Cluster.Clone());
        fixture.Clusters[1].UniqueName = "beta";
        using var monitor = fixture.Create();
        await Task.WhenAll(monitor.CheckNowAsync(), monitor.CheckNowAsync(), monitor.CheckNowAsync());
        Assert.Equal(1, fixture.WorkshopReads);
        Assert.Equal(1, fixture.HubReads);
        Assert.Equal(new long[] { 123456 }, fixture.RequestedIds);
    }

    [Fact]
    public async Task DamagedStateDoesNotOverwriteBaselinesOrPreventUiFromLoading()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.Path, "broken json");
        using var monitor = fixture.Create();
        Assert.NotNull(monitor.GetSnapshot(fixture.Cluster).CheckError);
        await Assert.ThrowsAsync<InvalidOperationException>(() => monitor.CheckNowAsync());
        Assert.Equal("broken json", File.ReadAllText(fixture.Path));
    }

    [Fact]
    public void PluginVersionIsDeclaredCommitAndRepositoryMustMatch()
    {
        var pin = new ClusterPluginPin("test", "Test", "CometWorks/test", new('a', 40));
        var hub = new QuasarPluginCatalogEntry { PluginId = pin.Id, SourceRepo = pin.Repository,
            SourceCommit = pin.Commit, Description = "Metadata changed", ManifestFile = "Plugins/Renamed.xml" };
        Assert.False(ClusterContentMonitor.ObservePlugin(pin, hub, null, null, DateTimeOffset.UtcNow).HasUpdate);
        hub.SourceCommit = new('b', 40);
        var changed = ClusterContentMonitor.ObservePlugin(pin, hub, null, null, DateTimeOffset.UtcNow);
        Assert.True(changed.HasUpdate);
        Assert.EndsWith(pin.Commit + "..." + hub.SourceCommit, changed.DetailsUrl);
        hub.SourceRepo = "another/repository";
        var mismatch = ClusterContentMonitor.ObservePlugin(pin, hub, null, null, DateTimeOffset.UtcNow);
        Assert.NotNull(mismatch.Error);
        Assert.Null(mismatch.LatestVersion);
    }

    [Fact]
    public void TheAgentIsOfferedTheRunningQuasarsCommit()
    {
        var pin = new ClusterPluginPin(ClusterContentMonitor.AgentPluginId, "Quasar Agent", "CometWorks/quasar", new('a', 40));
        string running = new('b', 40);
        Assert.Equal(running, ClusterSetupService.AgentCommit("1.8.7+" + running));
        Assert.Null(ClusterSetupService.AgentCommit("1.8.7"));
        var update = ClusterContentMonitor.ObservePlugin(pin, ClusterContentMonitor.AgentEntry(running), null, null, DateTimeOffset.UtcNow);
        Assert.Null(update.Error);
        Assert.True(update.HasUpdate);
        Assert.EndsWith(pin.Commit + "..." + running, update.DetailsUrl);
        Assert.False(ClusterContentMonitor.ObservePlugin(pin, ClusterContentMonitor.AgentEntry(pin.Commit), null, null,
            DateTimeOffset.UtcNow).HasUpdate);
        Assert.NotNull(ClusterContentMonitor.ObservePlugin(pin, ClusterContentMonitor.AgentEntry(null), null, null,
            DateTimeOffset.UtcNow).Error);
    }

    [Fact]
    public void AReleaseThatLeftTheAgentAloneOffersNoAgentUpdate()
    {
        string pinned = new('a', 40), running = new('b', 40), older = new('c', 40);
        var same = ClusterSetupService.AgentSourceCommits($"{older} {pinned.ToUpperInvariant()} {running} not-a-commit");
        Assert.Equal(3, same.Count);
        Assert.Equal(pinned, ClusterContentMonitor.AgentLatest(pinned, running, same));
        Assert.Equal(running, ClusterContentMonitor.AgentLatest(new('d', 40), running, same));
        // A build without git history knows only its own commit, as before.
        Assert.Equal(running, ClusterContentMonitor.AgentLatest(pinned, running, ClusterSetupService.AgentSourceCommits("")));
        Assert.Null(ClusterContentMonitor.AgentLatest(pinned, null, same));
    }

    [Fact]
    public void ThisBuildRecordsTheCommitsSharingItsAgentSource()
    {
        // Tests run from a git checkout, so the build step must have recorded at least the last Agent change.
        Assert.NotEmpty(ClusterSetupService.AgentSourceCommits());
    }

    [Fact]
    public void DevOverrideIsNamedAndNeverOffersTheHubBuildAsUpdate()
    {
        var pin = new ClusterPluginPin("linux-compat", "LinuxCompat", "CometWorks/linux-compat", new('a', 40));
        var hub = new QuasarPluginCatalogEntry { PluginId = pin.Id, SourceRepo = pin.Repository, SourceCommit = new('b', 40) };
        var prior = new ClusterContentItem("plugin", pin.Id, pin.Name, pin.Commit, null, hub.SourceCommit, DateTimeOffset.UtcNow, null, null);
        Assert.True(ClusterContentMonitor.ObservePlugin(pin, hub, prior, null, DateTimeOffset.UtcNow).HasUpdate);
        var item = ClusterContentMonitor.ObservePlugin(pin, hub, prior, null, DateTimeOffset.UtcNow, "/src/linux-compat");
        Assert.False(item.HasUpdate);
        Assert.Equal(pin.Commit, item.PinnedVersion);
        Assert.Null(item.Error);
        Assert.StartsWith("Dev override: ", item.Note);
        Assert.Contains("/src/linux-compat", item.Note);
    }

    // SE-2820: a dev override, a UI-plugin companion and a prebuilt plugin are information, not failed checks, so a night
    // with nothing to update says so, while a real check error still shows the warning.
    [Fact]
    public async Task PluginNotesDoNotTurnNoUpdatesIntoFailedChecks()
    {
        using var fixture = new Fixture();
        fixture.ExtraPins.Add(new("dev-plugin", "Dev plugin", "CometWorks/dev-plugin", new('c', 40)));
        fixture.ExtraPins.Add(new("cometworks.entityviewer", "Entity Viewer (Magnetar companion)", "CometWorks/viewer", new('d', 40)));
        fixture.ExtraPins.Add(new("prebuilt", "Prebuilt plugin", "", "", new('f', 64)));
        fixture.DevFolders = [new() { Name = "Dev plugin", FolderPath = "/src/dev-plugin", PluginId = "dev-plugin" }];
        fixture.Companions = ["cometworks.entityviewer"];
        fixture.ExtraHubEntries.Add(new() { PluginId = "dev-plugin", SourceRepo = "CometWorks/dev-plugin", SourceCommit = new('e', 40) });
        using var monitor = fixture.Create();
        await monitor.CheckCoreAsync(default);
        var snapshot = monitor.GetSnapshot(fixture.Cluster);
        var dev = snapshot.Items.Single(i => i.Id == "dev-plugin");
        var viewer = snapshot.Items.Single(i => i.Id == "cometworks.entityviewer");
        var prebuilt = snapshot.Items.Single(i => i.Id == "prebuilt");
        Assert.All(new[] { dev, viewer, prebuilt }, item => { Assert.Null(item.Error); Assert.False(item.HasUpdate); Assert.NotNull(item.Note); });
        Assert.StartsWith("Dev override: ", dev.Note);
        Assert.Contains("not on a Magnetar plugin hub", viewer.Note);
        Assert.StartsWith("Prebuilt plugin: ", prebuilt.Note);
        var release = new ClusterReleaseSnapshot(null, DateTimeOffset.UtcNow, null);
        Assert.Equal("No updates found.", Quasar.Services.Restart.ClusterRestartUpdates.NothingStagedMessage(fixture.Cluster, release, snapshot));

        // Without the companion registration the same pin is a real failed check again.
        fixture.Companions = [];
        await monitor.CheckCoreAsync(default);
        snapshot = monitor.GetSnapshot(fixture.Cluster);
        Assert.Equal("Plugin manifest is unavailable or has no exact commit.",
            snapshot.Items.Single(i => i.Id == "cometworks.entityviewer").Error);
        Assert.Equal("Some updates could not be checked or staged. See Maintenance.",
            Quasar.Services.Restart.ClusterRestartUpdates.NothingStagedMessage(fixture.Cluster, release, snapshot));
    }

    [Fact]
    public async Task NoticesIncludeContentAlongsideWebAndRespectClusterScope()
    {
        using var fixture = new Fixture();
        using var monitor = fixture.Create();
        await monitor.CheckCoreAsync(default);
        fixture.Timestamp++;
        await monitor.CheckCoreAsync(default);
        var web = new QuasarUpdateSnapshot { WebReleases = [new() { Version = "2.0", IsNewer = true }] };
        var user = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(QuasarClaimTypes.Provider, QuasarAuthSchemes.ServicePrincipal),
            new Claim(QuasarClaimTypes.Cluster, "alpha")], "service"));
        var notices = UpdateNotices.All(web, new(null, null, null), [fixture.Cluster], user, monitor.GetSnapshot).ToArray();
        Assert.Equal(2, notices.Length);
        Assert.Equal("/clusters/alpha#cluster-configuration", notices[1].Url);
        var denied = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(QuasarClaimTypes.Provider, QuasarAuthSchemes.ServicePrincipal),
            new Claim(QuasarClaimTypes.Cluster, "beta")], "service"));
        Assert.Single(UpdateNotices.All(web, new(null, null, null), [fixture.Cluster], denied, monitor.GetSnapshot));
        var receipt = new PushNotificationService.StoredSubscription("steam", "user", "endpoint", "key", "auth",
            notices[0].Key, [notices[0].Key]);
        Assert.Equal(notices[1], Assert.Single(PushNotificationService.PendingNotices(notices, receipt)));
        receipt = receipt with { DeliveredNoticeKeys = notices.Select(n => n.Key).ToArray() };
        receipt = JsonSerializer.Deserialize<PushNotificationService.StoredSubscription>(JsonSerializer.Serialize(receipt))!;
        Assert.Empty(PushNotificationService.PendingNotices(notices, receipt));
        Assert.Equal(2, PushNotificationService.PendingNotices(notices, receipt with { LastNoticeKey = null, DeliveredNoticeKeys = null }).Length);
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "content-monitor-" + Guid.NewGuid());
        public string Path => System.IO.Path.Combine(_root, "observations.json");
        public ClusterDefinition Cluster => Clusters[0];
        public List<ClusterDefinition> Clusters { get; } = [new() { UniqueName = "alpha", DisplayName = "Alpha",
            ConfigProfileId = "profile", ActiveDeployment = new("revision", [], DateTimeOffset.UtcNow) }];
        public string Commit = new('a', 40), PinCommit = new('a', 40);
        public long Timestamp = 1700000000;
        public bool Offline, MissingPins, MissingProfile;
        public int PinReads, WorkshopReads, HubReads;
        public long[] RequestedIds = [];
        public List<ClusterPluginPin> ExtraPins = [];
        public List<QuasarPluginCatalogEntry> ExtraHubEntries = [];
        public QuasarDevFolderSelection[] DevFolders = [];
        public string[] Companions = [];
        public Fixture() => Directory.CreateDirectory(_root);
        public ClusterContentMonitor Create() => new(() => Clusters,
            _ => MissingProfile ? null : new QuasarModSelection[] { new() { WorkshopId = 123456, DisplayName = "Example mod" } },
            (_, _) =>
            {
                PinReads++;
                if (MissingPins) throw new InvalidDataException("No active pins");
                return Task.FromResult(new[] { new ClusterPluginPin("plugin", "Example plugin", "CometWorks/plugin", PinCommit) }
                    .Concat(ExtraPins).ToArray());
            },
            (ids, _) =>
            {
                WorkshopReads++; RequestedIds = ids.ToArray();
                if (Offline) throw new HttpRequestException("offline");
                return Task.FromResult<IReadOnlyDictionary<long, WorkshopUpdateObservation>>(new Dictionary<long, WorkshopUpdateObservation>
                    { [123456] = new(123456, "Example mod", Timestamp, null) });
            },
            _ =>
            {
                HubReads++;
                if (Offline) throw new HttpRequestException("offline");
                return Task.FromResult<IReadOnlyList<QuasarPluginCatalogEntry>>(new[] { new QuasarPluginCatalogEntry
                    { PluginId = "plugin", SourceRepo = "CometWorks/plugin", SourceCommit = Commit } }.Concat(ExtraHubEntries).ToArray());
            }, Path, new QuasarUpdateOptions(), NullLogger<ClusterContentMonitor>.Instance, () => DevFolders, () => Companions);
        public void Dispose() => Directory.Delete(_root, true);
    }
}
