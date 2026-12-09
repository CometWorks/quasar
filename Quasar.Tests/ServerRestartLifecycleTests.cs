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
}
