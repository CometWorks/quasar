using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

/// <summary>
/// Defects the QuasarLifecycle model (Docs/StateMachines/models/QuasarLifecycle) found in the
/// supervisor's start, restart and reconcile paths, replayed on a supervisor with an adopted server.
/// </summary>
[Collection("Exact server creation")]
public sealed class ServerRestartLifecycleTests
{
    // A start that gets as far as StartProcessAsync ends there with this message when the
    // world name is empty, so a test can see that a start was attempted without launching one.
    private const string StartAttempted = "World save required.";

    // SE-2355: the relaunch of a crash restart calls StartServerAsync once. A world backup
    // holding the slot defers it, and reconcile only started Stopped servers, so the server
    // stayed Restarting with no process until an admin pressed Kill and Start.
    [Fact]
    public Task CrashRestartDeferredByABackupStartsOnceTheBackupEnds() => RunningServer.Run(async server =>
    {
        Assert.True(server.Coordinator.TryBeginBackup("live", out var backup));
        await server.CrashAsync();
        await RunningServer.WaitUntilAsync(() => server.Snapshot().LastMessage.StartsWith("Start deferred"));

        backup.Dispose();
        server.Definition.WorldSaveName = string.Empty;
        await server.ReconcileAsync();

        Assert.Equal(StartAttempted, server.Snapshot().LastMessage);
    }, definition =>
    {
        definition.RestartOnCrash = true;
        definition.RestartDelaySeconds = 0;
        definition.MaxRestartAttempts = 3;
    });

    // SE-2356: reconcile decides a health, uptime or scheduled restart and runs it after the
    // other actions of its pass. The restart wrote goal On from the definition it had read,
    // so an admin's Off in between was lost and the server came back.
    [Fact]
    public Task AutomaticRestartKeepsAGoalSetOffAfterItWasQueued() => RunningServer.Run(async server =>
    {
        server.DetachCatalogReconcile();
        await server.Catalog.SetGoalStateAsync("live", DedicatedServerGoalState.Off);
        server.Invoke("SyncDefinitions");

        await server.RestartAsync(DedicatedServerRestartCause.HealthPolicy);
        Assert.Equal(DedicatedServerGoalState.Off, server.Catalog.GetServer("live")!.GoalState);

        // The pass then waits up to 30 s for the stop, which has no agent to deliver it.
        _ = server.Invoke("ReconcileAsync", CancellationToken.None);
        await RunningServer.WaitUntilAsync(() => server.Snapshot().State == DedicatedServerProcessState.Stopping);
    });

    // SE-2361, reconcile: "Restart cancelled" turned a relaunch still in launch preparation
    // into Stopped without cancelling it. A restore or import then passed its checks and wrote
    // the world under the server that launched moments later.
    [Fact]
    public Task GoalOffCancelsARelaunchInPreparationInsteadOfMarkingItStopped() => RunningServer.Run(async server =>
    {
        await server.CrashAsync();
        using var launch = server.ClaimStart(DedicatedServerProcessState.Restarting);
        server.DetachCatalogReconcile();
        await server.Catalog.SetGoalStateAsync("live", DedicatedServerGoalState.Off);
        server.Invoke("SyncDefinitions");

        await server.ReconcileAsync();

        Assert.True(server.Supervisor.IsServerProcessActive("live"));
        Assert.True(launch.IsCancellationRequested);
        Assert.Equal(DedicatedServerProcessState.Stopping, server.Snapshot().State);
    }, definition => definition.RestartOnCrash = false);

    // SE-2361, exit handler: the old process's exit handled after a new start was claimed set
    // Crashed ("Start failed") for the start in flight, so the server looked inactive.
    [Fact]
    public Task LateExitOfTheOldProcessLeavesAClaimedStartAlone() => RunningServer.Run(async server =>
    {
        using var launch = server.ClaimStart(DedicatedServerProcessState.Starting);
        await server.CrashAsync();

        Assert.Equal(DedicatedServerProcessState.Starting, server.Snapshot().State);
        Assert.True(server.Supervisor.IsServerProcessActive("live"));
    }, definition => definition.RestartOnCrash = false);

    // SE-2359: Quasar died after launching the server and before saving its pid. The next
    // worker found no process to adopt and started a second copy on the same world and port.
    [Fact]
    public Task ProcessLaunchedBeforeQuasarDiedIsAdoptedNotStartedAgain() => RunningServer.Run(async server =>
    {
        server.Definition.WorldSaveName = string.Empty;
        await server.ReconcileAsync();
        Assert.NotEqual(StartAttempted, server.Snapshot().LastMessage);
        Assert.Null(server.Get("Process"));

        server.ConnectAgent(server.Child.Id);
        await server.ReconcileAsync();

        Assert.Equal(server.Child.Id, server.Get("ProcessId"));
        Assert.Equal(DedicatedServerProcessState.Starting, server.Snapshot().State);
    }, pidSaved: false);

    // SE-2359: with no agent within the window there is no such process to wait for.
    [Fact]
    public Task WithoutAnAgentTheStartWaitsOnlyForTheWindow() => RunningServer.Run(async server =>
    {
        server.Definition.WorldSaveName = string.Empty;
        server.Set("OrphanWatchUntilAwake", AwakeClock.Now - TimeSpan.FromSeconds(1));

        await server.ReconcileAsync();

        Assert.Equal(StartAttempted, server.Snapshot().LastMessage);
    }, pidSaved: false);

    // SE-2359: the stop watch sent save and stop to whatever agent held the server's
    // connection, which could be another process of the server than the one being stopped.
    [Fact]
    public Task StopGoesOnlyToTheAgentOfTheProcessBeingStopped() => RunningServer.Run(async server =>
    {
        var foreign = server.ConnectAgent(server.Child.Id + 100_000);
        await server.Supervisor.StopServerAsync("live", TimeSpan.FromSeconds(2));
        lock (foreign) Assert.Empty(foreign);

        var own = server.ConnectAgent(server.Child.Id);
        await RunningServer.WaitUntilAsync(() => { lock (own) return own.Count > 0; });
    }, definition => definition.AutoRestartOnUnhealthy = false);
}
