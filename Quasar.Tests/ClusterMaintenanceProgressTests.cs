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
        Check(total, 100);
        update = update with { LastError = "Update abandoned" };
        Refresh();
        Assert.Empty(panel.FindAll("progress"));
        Assert.Contains("Update abandoned", panel.Markup);
    }
}
