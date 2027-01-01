using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Client;
using Quasar.Client.Clusters;
using Quasar.Client.Ui;
using Quasar.Components.Shared;
using Xunit;

namespace Quasar.Tests;

// How Simple mode shows saved settings a cluster does not run yet.
public sealed class ClusterChangesTests
{
    private const string Activation = """{"revision":"r2"}""";

    private static ClusterMaintenance State(bool? changed = false, bool prepared = false, bool staged = false, bool stopped = false,
        MaintenanceJob? job = null, MaintenanceUpdate? update = null, bool cleanStop = true) =>
        new("r1", true, null, true, true, true, "p", prepared ? Activation : null, prepared, stopped, true, cleanStop, false, false, true,
            null, update, [], job, ProfileChanged: changed, ProfileStaged: staged);

    private static MaintenanceJob Job(string action, bool failed = false) => new(Guid.NewGuid(), action, "Host message", failed, failed);

    private static QuasarBunitContext Context()
    {
        var context = new QuasarBunitContext();
        context.Services.AddQuasarUi();
        context.Services.AddScoped<DashboardSdk>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static IRenderedComponent<ClusterChanges> Render(QuasarBunitContext context, ClusterMaintenance state)
    {
        context.JSInterop.Setup<ClusterMaintenance>("quasarSdk.readJson",
            call => Equals(call.Arguments[1], "cluster.maintenance.status")).SetResult(state);
        return context.Render<ClusterChanges>(p => p.Add(c => c.UniqueName, "cluster").Add(c => c.ProfileId, "p"));
    }

    private static int Calls(QuasarBunitContext context, string operation) =>
        context.JSInterop.Invocations.Count(i => i.Arguments.Any(a => Equals(a, operation)));

    [Fact]
    public async Task ASavePreparesTheChangesAndLeavesTheClusterRunning()
    {
        await using var context = Context();
        var page = Render(context, State(changed: true));
        Assert.Contains("Saved settings are not in use yet", page.Markup);
        await page.InvokeAsync(page.Instance.PrepareAsync);
        Assert.Equal(1, Calls(context, "cluster.maintenance.stage-content"));
        Assert.Equal(0, Calls(context, "cluster.maintenance.apply"));
    }

    [Fact]
    public async Task ASaveThatChangedNothingPreparesNothing()
    {
        await using var context = Context();
        var page = Render(context, State());
        await page.InvokeAsync(page.Instance.PrepareAsync);
        Assert.Equal(0, Calls(context, "cluster.maintenance.stage-content"));
        Assert.Empty(page.FindAll("button"));
    }

    [Fact]
    public async Task ASaveDuringAJobWaitsForIt()
    {
        await using var context = Context();
        var page = Render(context, State(changed: true, job: Job("stage-content")));
        Assert.Contains("Preparing changes", page.Markup);
        await page.InvokeAsync(page.Instance.PrepareAsync);
        Assert.Equal(0, Calls(context, "cluster.maintenance.stage-content"));
        context.JSInterop.Setup<ClusterMaintenance>("quasarSdk.readJson",
            call => Equals(call.Arguments[1], "cluster.maintenance.status")).SetResult(State(changed: true));
        await page.WaitForAssertionAsync(() => Assert.Equal(1, Calls(context, "cluster.maintenance.stage-content")), TimeSpan.FromSeconds(8));
    }

    [Theory]
    [InlineData(true, true, "Apply")]
    [InlineData(false, true, "Apply and restart")]
    [InlineData(true, false, null)]
    public async Task PreparedChangesAreAppliedByTheRevisionTheAdminSaw(bool stopped, bool cleanStop, string? label)
    {
        await using var context = Context();
        var dialogs = context.Render<QuasarDialogHost>();
        var page = Render(context, State(changed: true, prepared: true, staged: true, stopped: stopped, cleanStop: cleanStop));
        Assert.Contains("Changes are ready", page.Markup);
        if (label is null)
        {
            Assert.Contains("did not stop cleanly", page.Markup);
            Assert.Empty(page.FindAll("button"));
            return;
        }
        var click = page.FindAll("button").Single(b => b.TextContent.Trim() == label).ClickAsync(new());
        if (!stopped)
        {
            // A running cluster disconnects its players, so it asks first.
            Assert.Equal(0, Calls(context, "cluster.maintenance.apply"));
            await dialogs.WaitForAssertionAsync(() => Assert.Contains("Players disconnect", dialogs.Markup));
            await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Apply and restart").ClickAsync(new());
        }
        await click;
        var sent = context.JSInterop.Invocations.Single(i => i.Arguments.Any(a => Equals(a, "cluster.maintenance.apply")));
        Assert.Contains(sent.Arguments, a => Equals(a?.GetType().GetProperty("revision")?.GetValue(a), "r2"));
    }

    [Theory]
    [InlineData("stage-content", "The changes were not prepared. The running cluster is unchanged.")]
    [InlineData("apply", "The changes were not applied.")]
    public async Task AFailureSaysWhatItMeansForTheCluster(string action, string text)
    {
        await using var context = Context();
        var page = Render(context, State(changed: true, job: Job(action, failed: true)));
        Assert.Contains(text, page.Markup);
        Assert.Contains("Host message", page.Markup);
        Assert.Contains("Prepare changes", page.Markup);
    }

    [Fact]
    public async Task ARollbackIsNamed()
    {
        await using var context = Context();
        var page = Render(context, State(update: new(Guid.NewGuid(), "Reverting", true, "Node did not start")));
        Assert.Contains("Restoring the previous settings", page.Markup);
        Assert.Contains("Node did not start", page.Markup);
    }
}
