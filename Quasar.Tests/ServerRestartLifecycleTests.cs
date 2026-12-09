using Quasar.Models;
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
}
