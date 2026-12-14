using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Client;
using Quasar.Client.Clusters;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Plugins;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterProfileStagingTests
{
    private static QuasarConfigProfile Profile(string name) => new() { ConfigProfileId = "p", Name = name };
    private static string Hash(QuasarConfigProfile profile) => ClusterUpdatePreparationService.ProfileHash(profile);
    private static ClusterActiveRevision Active(string revision, string? profile) =>
        new(revision, [], DateTimeOffset.UtcNow) { ProfileSha256 = profile };

    [Fact]
    public void AnActivatedDeploymentRecordsTheProfileItRuns()
    {
        var cluster = new ClusterDefinition { ActiveDeployment = Active("r1", "active"), PreviousDeployment = Active("r0", "previous") };
        // A release-only update keeps the running profile, a rollback the target's, a staged profile its own.
        Assert.Equal("active", ClusterCatalog.DeployedProfile(cluster, "r2"));
        Assert.Equal("previous", ClusterCatalog.DeployedProfile(cluster, "r0"));
        cluster.PreparedProfile = new("p", "r2", "staged");
        Assert.Equal("staged", ClusterCatalog.DeployedProfile(cluster, "r2"));
        Assert.Null(ClusterCatalog.DeployedProfile(new ClusterDefinition(), "r1"));
    }

    [Fact]
    public void MaintenanceTellsWhetherTheProfileChangedOrIsStaged()
    {
        var before = Profile("before");
        var after = Profile("after");
        var cluster = new ClusterDefinition { ConfigProfileId = "p", ActiveDeployment = Active("r1", Hash(before)) };
        Assert.Equal((false, false), QuasarClusterDetailOperations.ProfileState(cluster, before));
        Assert.Equal((true, false), QuasarClusterDetailOperations.ProfileState(cluster, after));
        Assert.Equal((null, false), QuasarClusterDetailOperations.ProfileState(
            new ClusterDefinition { ActiveDeployment = Active("r1", null) }, after));
        cluster.PreparedDeployment = new(null, "r2", []);
        cluster.PreparedProfile = new("p", "r2", Hash(after));
        Assert.Equal((true, true), QuasarClusterDetailOperations.ProfileState(cluster, after));
        // Edited again after staging: the prepared update no longer carries it.
        Assert.Equal((true, false), QuasarClusterDetailOperations.ProfileState(cluster, Profile("again")));
    }

    private static ClusterMaintenance State(bool? changed, bool staged = false, bool mayEdit = true, string? pending = null) =>
        new("old", true, "0.3.57", true, true, true, "p", null, false, false, true, false, false, false, mayEdit,
            null, null, [], null, ProfileChanged: changed, ProfileStaged: staged,
            Profiles: [new("p", "Public", []), new("q", "Event", ["Essentials"])], PendingProfile: pending);

    private static IRenderedComponent<ClusterDeploymentPanel> Render(QuasarBunitContext context, ClusterMaintenance state)
    {
        context.Services.AddScoped<DashboardSdk>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<ClusterMaintenance>("quasarSdk.readJson",
            call => Equals(call.Arguments[1], "cluster.maintenance.status")).SetResult(state);
        return context.Render<ClusterDeploymentPanel>(p => p.Add(c => c.UniqueName, "cluster"));
    }

    private static string? StagedProfile(QuasarBunitContext context) => context.JSInterop.Invocations
        .Where(i => i.Arguments.Any(a => Equals(a, "cluster.maintenance.stage-content")))
        .SelectMany(i => i.Arguments).OfType<object>()
        .Select(a => a.GetType().GetProperty("profileId")?.GetValue(a) as string).LastOrDefault(id => id is not null);

    [Theory]
    [InlineData(true, false, "changed since the running deployment")]
    [InlineData(false, false, "uses the current configuration profile")]
    [InlineData(null, false, "no record of the profile version")]
    [InlineData(true, true, "pending update carries the current profile")]
    public void MaintenanceStagesTheProfileAndSaysWhetherItChanged(bool? changed, bool staged, string text)
    {
        using var context = new QuasarBunitContext();
        var panel = Render(context, State(changed, staged));
        Assert.Contains(text, panel.Markup);
        panel.FindAll("button").Single(b => b.TextContent.Contains("Stage profile changes")).Click();
        Assert.Equal("p", StagedProfile(context));
    }

    [Fact]
    public void AnotherProfileCanBeChosenAndItsMissingDefaultsAdded()
    {
        using var context = new QuasarBunitContext();
        var panel = Render(context, State(false, pending: "q"));
        // The pending profile is preselected.
        Assert.Contains("switches the cluster to this profile", panel.Markup);
        Assert.Contains("Essentials", panel.Markup);
        panel.FindAll("button").Single(b => b.TextContent.Contains("Add to profile")).Click();
        Assert.Contains(context.JSInterop.Invocations, i => i.Arguments.Any(a => Equals(a, "cluster.settings.defaults")));
        panel.Find("select").Change("p");
        Assert.DoesNotContain("Add to profile", panel.Markup);
        panel.FindAll("button").Single(b => b.TextContent.Contains("Stage profile changes")).Click();
        Assert.Equal("p", StagedProfile(context));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(null, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void TheProfilePanelOpensWhenTheProfileNeedsStaging(bool? changed, bool staged, bool open)
    {
        using var context = new QuasarBunitContext();
        var panel = Render(context, State(changed, staged));
        // Like Mod and plugin updates, the profile has an expansion panel of its own, outside Maintenance.
        var disclosure = panel.FindAll("details").Single(d => d.QuerySelector("summary")?.TextContent.Trim() == "Configuration profile");
        Assert.Equal(open, disclosure.HasAttribute("open"));
        Assert.Null(disclosure.Closest("section.quasar-panel"));
    }

    [Fact]
    public void QueuingAndCancellingUseTheDisplayedRevisionAndLeaveApplyAvailable()
    {
        var prepared = State(false) with { Prepared = true, PreparedActivation = """{"revision":"candidate"}""" };
        foreach (bool queued in new[] { false, true })
        {
            using var context = new QuasarBunitContext();
            var panel = Render(context, prepared with { RestartUpdateQueued = queued ? true : null });
            Assert.Contains("Apply pending update", panel.Markup);
            if (queued) Assert.Contains("Queued for the next", panel.Markup);
            string label = queued ? "Cancel queued update" : "Queue for next restart";
            panel.FindAll("button").Single(b => b.TextContent.Contains(label)).Click();
            string action = queued ? "cancel-restart-update" : "queue-restart";
            var call = Assert.Single(context.JSInterop.Invocations, i =>
                i.Arguments.Any(a => Equals(a, "cluster.maintenance." + action)));
            Assert.Contains(call.Arguments, a => Equals(a?.GetType().GetProperty("revision")?.GetValue(a), "candidate"));
        }
    }

    [Fact]
    public void AStaleProfileBlocksQueueingButAllowsCancellation()
    {
        var stale = State(true) with { Prepared = true, StagedProfileStale = true };
        using var context = new QuasarBunitContext();
        var panel = Render(context, stale);
        Assert.True(panel.FindAll("button").Single(b => b.TextContent.Contains("Queue for next restart")).HasAttribute("disabled"));
        using var other = new QuasarBunitContext();
        var queued = Render(other, stale with { RestartUpdateQueued = true });
        Assert.False(queued.FindAll("button").Single(b => b.TextContent.Contains("Cancel queued update")).HasAttribute("disabled"));
    }

    [Fact]
    public void ProfileStagingNeedsConfigEditing()
    {
        using var context = new QuasarBunitContext();
        Assert.DoesNotContain("Stage profile changes", Render(context, State(true, mayEdit: false)).Markup);
    }
}
