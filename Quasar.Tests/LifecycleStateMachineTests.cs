using Bunit;
using Quasar.Client.Clusters;
using Quasar.Client.Lifecycle;
using Quasar.Models;
using Xunit;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Tests;

public sealed class LifecycleStateMachineTests
{
    [Fact]
    public void ServerMachineCoversEveryProcessStateAndConnectsOnlyKnownStates()
    {
        foreach (var state in Enum.GetNames<DedicatedServerProcessState>())
        {
            var snapshot = ServerLifecycle.Snapshot(state, canControl: true);
            Assert.Equal(state, snapshot.Current);
            Assert.NotEmpty(snapshot.Machine.From(state));
        }
        AssertConnected(ServerLifecycle.Snapshot("Stopped", true).Machine);
        Assert.Null(ServerLifecycle.Snapshot("Sleeping", true).Current);
    }

    [Theory]
    [InlineData("Stopped", "servers.start")]
    [InlineData("Starting", "fleet.kill")]
    [InlineData("Running", "servers.restart,servers.stop")]
    [InlineData("Stopping", "fleet.kill")]
    [InlineData("Restarting", "fleet.kill")]
    [InlineData("Crashed", "fleet.clear,servers.start")]
    [InlineData("Faulted", "fleet.clear,servers.start")]
    public void ServerControlsMatchTheFleetPageActions(string state, string operations)
    {
        var snapshot = ServerLifecycle.Snapshot(state, canControl: true);
        Assert.Equal(operations, string.Join(",", snapshot.Machine.From(state)
            .Select(t => t.Action?.Operation).OfType<string>().Distinct().Order()));
        Assert.All(ServerLifecycle.Snapshot(state, canControl: false).Machine.Transitions, t => Assert.Null(t.Action));
    }

    [Fact]
    public void ServerStartControlIsHiddenWhenTheServerCannotLaunch()
    {
        var snapshot = ServerLifecycle.Snapshot("Stopped", canControl: true, canStart: false);
        Assert.DoesNotContain(snapshot.Machine.Transitions, t => t.Action?.Operation == "servers.start");
        Assert.Contains(snapshot.Machine.Transitions, t => t.Action?.Operation == "fleet.clear");
    }

    public static TheoryData<bool, bool, string?, string, Admin.ClusterPhase?, bool, string?> ClusterStates => new()
    {
        { false, false, null, "Pending", null, false, ClusterLifecycle.NotDeployed },
        { true, true, "Starting", "Converging", Admin.ClusterPhase.Bootstrapping, false, ClusterLifecycle.Updating },
        { true, false, null, "Converged", Admin.ClusterPhase.Down, true, ClusterLifecycle.Stopped },
        { true, false, null, "Converging", Admin.ClusterPhase.Draining, false, ClusterLifecycle.Stopping },
        { true, true, null, "Converging", null, false, ClusterLifecycle.Starting },
        { true, true, null, "Converging", Admin.ClusterPhase.Bootstrapping, false, ClusterLifecycle.Starting },
        { true, true, null, "Converged", Admin.ClusterPhase.Serving, false, ClusterLifecycle.Serving },
        { true, true, null, "Converging", Admin.ClusterPhase.Degraded, false, ClusterLifecycle.Degraded },
        { true, true, null, "ConfigurationRequired", Admin.ClusterPhase.Down, false, ClusterLifecycle.RecoveryRequired },
        { true, false, null, "ConfigurationRequired", null, false, ClusterLifecycle.RecoveryRequired },
        { true, true, null, "Failed", Admin.ClusterPhase.Serving, false, ClusterLifecycle.NeedsAttention },
        { true, false, null, "Pending", null, false, null },
    };

    [Theory]
    [MemberData(nameof(ClusterStates))]
    public void ClusterStateFoldsGoalReconcileAndGatewayPhase(bool deployed, bool goalOn, string? updatePhase,
        string reconcile, Admin.ClusterPhase? phase, bool stopped, string? expected)
    {
        var snapshot = ClusterLifecycle.Snapshot(Dashboard(goalOn, deployed, updatePhase), Runtime(reconcile, phase, stopped));
        Assert.Equal(expected, snapshot.Current);
        AssertConnected(snapshot.Machine);
    }

    [Fact]
    public void ClusterControlsFollowPermissionGoalAndManagedLifecycle()
    {
        var running = ClusterLifecycle.Snapshot(Dashboard(goalOn: true), Runtime("Converged", Admin.ClusterPhase.Serving));
        Assert.Equal(["cluster.restart", "cluster.stop"], running.Machine.From(ClusterLifecycle.Serving)
            .Select(t => t.Action?.Operation).OfType<string>().Order());
        Assert.Contains(running.Machine.From(ClusterLifecycle.Serving), t => t.Action?.Href == "clusters/alpha%20one#cluster-configuration");
        var stopped = ClusterLifecycle.Snapshot(Dashboard(goalOn: false), Runtime("Converged", Admin.ClusterPhase.Down, stopped: true));
        Assert.Contains(stopped.Machine.From(ClusterLifecycle.Stopped), t => t.Action?.Operation == "cluster.start");
        // Recovery wants the goal Off first: Stop while it is On, the Recovery screen once it is Off.
        Assert.Null(stopped.Machine.From(ClusterLifecycle.RecoveryRequired).Single(t => t.To == ClusterLifecycle.Stopping).Action);
        Assert.NotNull(stopped.Machine.From(ClusterLifecycle.RecoveryRequired).Single(t => t.To == ClusterLifecycle.Stopped).Action);
        Assert.All(ClusterLifecycle.Snapshot(Dashboard(goalOn: true) with { CanManage = false }, null).Machine.Transitions,
            t => Assert.Null(t.Action));
        var observed = ClusterLifecycle.Snapshot(Dashboard(goalOn: true) with { ManagedLifecycle = false }, Runtime("Observing", Admin.ClusterPhase.Serving));
        Assert.Equal(ClusterLifecycle.Serving, observed.Current);
        Assert.DoesNotContain(observed.Machine.Transitions, t => t.Action?.Operation is not null);
    }

    [Fact]
    public void ClusterStopDurationFollowsTheShutdownGracePeriod()
    {
        var snapshot = ClusterLifecycle.Snapshot(Dashboard(goalOn: false) with { ShutdownGracePeriodSeconds = 240 }, null);
        Assert.Equal(TimeSpan.FromMinutes(5), snapshot.Machine.From(ClusterLifecycle.Stopping).Single(t => t.To == ClusterLifecycle.Stopped).ExpectedDuration);
        Assert.Null(snapshot.Current);
        Assert.Equal("Reading the cluster status.", snapshot.Note);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(5, "a few seconds")]
    [InlineData(45, "about 45 s")]
    [InlineData(180, "about 3 min")]
    [InlineData(10800, "about 3 h")]
    public void DurationText(int? seconds, string? expected) =>
        Assert.Equal(expected, LifecycleDuration.Text(seconds is { } s ? TimeSpan.FromSeconds(s) : null));

    [Fact]
    public async Task ViewHighlightsTheCurrentStateAndRunsTheChosenArrow()
    {
        await using var context = new QuasarBunitContext();
        LifecycleAction? ran = null;
        var view = context.Render<LifecycleView>(p => p
            .Add(v => v.Snapshot, ServerLifecycle.Snapshot("Running", canControl: true))
            .Add(v => v.OnAction, action => ran = action));
        var current = view.Find("[aria-current=true]");
        Assert.Contains("Running", current.TextContent);
        var next = view.FindAll(".quasar-lifecycle-next li");
        Assert.Equal(4, next.Count);
        Assert.Equal(4, view.FindAll("path.quasar-lifecycle-edge-next").Count);
        Assert.Equal(4, view.FindAll(".quasar-lifecycle-badge").Count);
        Assert.Contains("Expected: a few seconds", next[0].TextContent);
        Assert.Contains("No fixed time", next[2].TextContent);
        Assert.Contains("Automatic", next[2].TextContent);
        next.Single(li => li.TextContent.Contains("Restart") && li.QuerySelector("button") is not null).QuerySelector("button")!.Click();
        Assert.Equal("servers.restart", ran?.Operation);

        view.Render(p => p.Add(v => v.Busy, true));
        Assert.All(view.FindAll(".quasar-lifecycle-next button"), button => Assert.True(button.HasAttribute("disabled")));
    }

    [Fact]
    public async Task ViewRendersLinksForScreensAndAnUnknownState()
    {
        await using var context = new QuasarBunitContext();
        var view = context.Render<LifecycleView>(p => p
            .Add(v => v.Snapshot, ClusterLifecycle.Snapshot(Dashboard(goalOn: true), Runtime("Converged", Admin.ClusterPhase.Serving)))
            .Add(v => v.Kind, "cluster"));
        Assert.Equal("clusters/alpha%20one#cluster-configuration", view.Find(".quasar-lifecycle-next a").GetAttribute("href"));
        Assert.Contains("not measurements from this cluster", view.Markup);

        view.Render(p => p.Add(v => v.Snapshot, ClusterLifecycle.Snapshot(Dashboard(goalOn: true), null, "Gateway unreachable.")));
        Assert.Contains("Current state unknown.", view.Markup);
        Assert.Contains("Gateway unreachable.", view.Markup);
        Assert.Empty(view.FindAll("[aria-current=true]"));
        Assert.Empty(view.FindAll(".quasar-lifecycle-next"));
    }

    private static void AssertConnected(LifecycleMachine machine)
    {
        var ids = machine.States.Select(s => s.Id).ToHashSet();
        Assert.Equal(machine.States.Length, ids.Count);
        Assert.Equal(machine.States.Length, machine.States.Select(s => (s.Column, s.Row)).Distinct().Count());
        Assert.All(machine.Transitions, t => Assert.True(ids.Contains(t.From) && ids.Contains(t.To), $"{t.From} → {t.To}"));
        Assert.All(machine.States, s => Assert.Contains(machine.Transitions, t => t.To == s.Id || t.From == s.Id));
    }

    private static ClusterDashboard Dashboard(bool goalOn, bool deployed = true, string? updatePhase = null) =>
        new("alpha one", "Alpha", goalOn, true, true, deployed, "1.0", "1.0", false, null, null, null, null,
            true, true, true, "profile", null, 60, 1, [], [], "Profile", "World", updatePhase);

    private static ClusterRuntime Runtime(string reconcile, Admin.ClusterPhase? phase, bool stopped = false) =>
        new(phase is { } value ? Status(value) : null, DateTimeOffset.UtcNow, null, [], null, [], [], [], false, null, null,
            reconcile, $"{reconcile} message", null, null, stopped, "Host", "Gateway", null, null, null);

    private static Admin.ClusterStatus Status(Admin.ClusterPhase phase) =>
        System.Text.Json.JsonSerializer.Deserialize<Admin.ClusterStatus>(
            $$"""{"phase":"{{phase}}","health":"Healthy"}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
}
