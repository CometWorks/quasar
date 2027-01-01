using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Client;
using Quasar.Client.Clusters;
using Quasar.Models;
using Quasar.Services.Plugins;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterMaintenanceProgressTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APackageFromAnArchiveIsNotCalledTheLatestRelease(bool archive)
    {
        using var context = new QuasarBunitContext();
        context.Services.AddScoped<DashboardSdk>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<ClusterMaintenance>("quasarSdk.readJson", call => Equals(call.Arguments[1], "cluster.maintenance.status"))
            .SetResult(new("old", false, "1.0.3", true, true, true, null, null, false, false,
                true, false, false, false, false, null, null, [], null, FromArchive: archive));
        var panel = context.Render<ClusterDeploymentPanel>(p => p.Add(c => c.UniqueName, "cluster"));
        Assert.Equal(!archive, panel.Markup.Contains("latest release", StringComparison.OrdinalIgnoreCase));
        Assert.Contains((archive ? "Package set by QUASAR_CLUSTER_ARCHIVE_URL" : "Latest release") + ": 1.0.3", panel.Markup);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, 4)]
    public void MaintenanceFollowsTheDurableUpdateAfterTheSubmissionJobFinishes(bool restart, int total)
    {
        using var context = new QuasarBunitContext();
        context.Services.AddScoped<DashboardSdk>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        var cluster = new ClusterDefinition();
        var now = DateTimeOffset.UtcNow;
        var update = new ClusterUpdate(Guid.NewGuid(), new("old", "new", []), new("old", [], now),
            false, ClusterUpdatePhase.Stopping, now, now, BackupRequired: true, GoalBefore: restart ? DedicatedServerGoalState.On : DedicatedServerGoalState.Off);
        var job = new MaintenanceJob(Guid.NewGuid(), "apply", "Checking the candidate deployment", false, false, Stage: 1, StageCount: total);
        var snapshot = new ClusterMaintenance("old", true, null, true, true, true, null, null, false, false,
            true, false, false, false, false, null, null, [], job);
        int version = 0;
        void Respond(ClusterMaintenance state)
        {
            int readVersion = version;
            context.JSInterop.Setup<ClusterMaintenance>("quasarSdk.readJson",
                call => version == readVersion && Equals(call.Arguments[1], "cluster.maintenance.status")).SetResult(state);
        }
        Respond(snapshot);
        var panel = context.Render<ClusterDeploymentPanel>(p => p.Add(c => c.UniqueName, "cluster"));
        void Check(int stage, int value)
        {
            Assert.Contains($"Stage {stage} of {total}", panel.Find("[role=status]").TextContent);
            Assert.Equal(value.ToString(), Assert.Single(panel.FindAll("progress")).GetAttribute("value"));
        }
        Check(1, 0);
        snapshot = snapshot with { Job = job with { Complete = true, Message = "Completed." },
            Stopped = true, Prepared = true, CleanStop = false };
        void Refresh()
        {
            version++;
            Respond(snapshot with { Update = QuasarClusterDetailOperations.UpdateStatus(cluster, update) });
            panel.Render(p => p.Add(c => c.RefreshVersion, version));
        }

        Refresh();
        Check(2, 100 / total);
        Assert.DoesNotContain("Completed.", panel.Markup);
        Assert.DoesNotContain("Apply pending update", panel.Markup);
        Assert.DoesNotContain("no clean shutdown proof", panel.Markup);
        Assert.DoesNotContain("Pre-update backup ID", panel.Markup);
        update = update with { FencedStop = true };
        Refresh();
        Check(3, 200 / total);
        update = update with { Phase = ClusterUpdatePhase.Activating };
        Refresh();
        Check(4, 300 / total);
        if (restart)
        {
            update = update with { Phase = ClusterUpdatePhase.Starting };
            Refresh();
            Check(5, 80);
        }
        snapshot = snapshot with { ActiveRevision = "new", Prepared = false, Stopped = !restart, PendingActivation = false };
        update = update with { Phase = ClusterUpdatePhase.Complete };
        Refresh();
        Assert.Contains("Active revision: new", panel.Markup);
        Assert.Contains(restart ? "reached Serving" : "left stopped", panel.Markup);
        // A finished update stays as its status line; no progress bar is left behind.
        Assert.Contains($"Stage {total} of {total}", panel.Find("[role=status]").TextContent);
        Assert.Empty(panel.FindAll("progress"));
        update = update with { LastError = "Update abandoned" };
        Refresh();
        Assert.Empty(panel.FindAll("progress"));
        Assert.Contains("Update abandoned", panel.Markup);
    }

    private static ClusterMaintenance Idle(MaintenanceJob? job = null, MaintenanceUpdate? update = null) =>
        new("old", false, "0.3.57", true, true, true, null, null, Prepared: true, false, true, false, false, false, false,
            null, update, [], job);

    private static IRenderedComponent<ClusterDeploymentPanel> Render(QuasarBunitContext context, ClusterMaintenance state)
    {
        context.Services.AddScoped<DashboardSdk>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<ClusterMaintenance>("quasarSdk.readJson",
            call => Equals(call.Arguments[1], "cluster.maintenance.status")).SetResult(state);
        return context.Render<ClusterDeploymentPanel>(p => p.Add(c => c.UniqueName, "cluster"));
    }

    [Fact]
    public void FinishedMaintenanceAndUpdateLeaveNoProgressBars()
    {
        using var context = new QuasarBunitContext();
        var job = new MaintenanceJob(Guid.NewGuid(), "stage-latest", "Completed.", true, false, Stage: 7, StageCount: 7);
        var update = new MaintenanceUpdate(Guid.NewGuid(), "Complete", true, null, 5, 5, "Update complete. The updated cluster reached Serving.");
        var panel = Render(context, Idle(job, update));
        Assert.Empty(panel.FindAll("progress"));
        Assert.Contains("Cluster maintenance · Stage 7 of 7 · Completed.", panel.Markup);
        Assert.Contains("reached Serving", panel.Markup);
    }

    // A daily restart's update job shares its id with the cluster update it starts. Both cards are drawn while the job
    // runs, and the finished job gives way to the update's card, so the panel never renders two siblings with one key.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AScheduledUpdateJobAndItsUpdateShareAnIdWithoutBreakingTheRender(bool jobComplete)
    {
        using var context = new QuasarBunitContext();
        var id = Guid.NewGuid();
        var job = new MaintenanceJob(id, "scheduled-update", jobComplete ? "Completed." : "Starting the cluster update…", jobComplete, false,
            Stage: jobComplete ? 5 : 4, StageCount: 5);
        var update = new MaintenanceUpdate(id, "Complete", true, null, 5, 5, "Update complete. The updated cluster reached Serving.");
        // Blazor checks sibling keys when it compares a render with the one before, so the panel draws twice.
        var panel = Render(context, Idle(job with { Id = Guid.NewGuid() }, update));
        context.JSInterop.Setup<ClusterMaintenance>("quasarSdk.readJson",
            call => Equals(call.Arguments[1], "cluster.maintenance.status")).SetResult(Idle(job, update));
        panel.Render(p => p.Add(c => c.RefreshVersion, 1));
        Assert.Contains("reached Serving", panel.Markup);
        Assert.Equal(!jobComplete, panel.Markup.Contains("Starting the cluster update…"));
        Assert.DoesNotContain("Completed.", panel.Markup);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void StagingTheLatestReleaseIsOfferedOnlyUntilItIsStaged(bool latestSelected, bool offered)
    {
        using var context = new QuasarBunitContext();
        var panel = Render(context, Idle() with { LatestSelected = latestSelected });
        Assert.Equal(offered, panel.Markup.Contains("Stage latest release"));
        Assert.Contains("Apply pending update", panel.Markup);
    }

    // A release and a profile staged together are listed, and a profile edited after staging blocks applying.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingUpdateListsTheStagedReleaseAndProfile(bool stale)
    {
        using var context = new QuasarBunitContext();
        var panel = Render(context, Idle() with { StagedRelease = "0.3.57", StagedProfile = "Survival", StagedProfileStale = stale });
        Assert.Contains("Cluster release 0.3.57", panel.Markup);
        Assert.Contains("Configuration profile Survival", panel.Markup);
        Assert.Equal(stale, panel.Markup.Contains("was edited or deleted after it was staged"));
        var apply = panel.FindAll("button").Single(b => b.TextContent.Contains("Apply pending update"));
        Assert.Equal(stale, apply.HasAttribute("disabled"));
    }

    [Fact]
    public void OnlyTheFirstReadOfAVisitAsksForAFreshReleaseCheck()
    {
        using var context = new QuasarBunitContext();
        var panel = Render(context, Idle());
        panel.Render(p => p.Add(c => c.RefreshVersion, 1));
        var reads = context.JSInterop.Invocations.Where(i => i.Identifier == "quasarSdk.readJson").ToArray();
        Assert.Equal(2, reads.Length);
        static bool Refresh(object? input) => (bool)input!.GetType().GetProperty("RefreshRelease")!.GetValue(input)!;
        Assert.True(Refresh(reads[0].Arguments[2]));
        Assert.False(Refresh(reads[1].Arguments[2]));
    }
}
