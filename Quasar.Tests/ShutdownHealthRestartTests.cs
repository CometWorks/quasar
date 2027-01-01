using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

/// <summary>
/// Quasar's automatic recovery must never cost players progress: no restarts for a brief agent
/// outage or while Quasar shuts down, a cap on health restarts, and no kill without an admin.
/// </summary>
[Collection("Exact server creation")]
public sealed class ShutdownHealthRestartTests
{
    // ApplicationStopping closes every agent socket before the supervisor's StopAsync runs.
    // A reconcile in that gap used to read the disconnect as a failed server and start a
    // health-policy restart of a server Quasar meant to leave running.
    [Fact]
    public Task AgentDisconnectDuringQuasarShutdownDoesNotTriggerHealthRestart() => WithRunningServer(async server =>
    {
        server.Set("LastAgentTelemetryAwake", AwakeClock.Now - TimeSpan.FromMinutes(5));
        server.Lifetime.StopApplication();
        await server.ReconcileAsync();

        Assert.False(server.Child.HasExited);
        var result = server.Snapshot();
        Assert.Equal(DedicatedServerProcessState.Running, result.State);
        Assert.Equal(DedicatedServerHealthState.Unhealthy, result.HealthState);
        Assert.Null(result.LastRestart);
    });

    [Fact]
    public Task BriefAgentDisconnectIsAWarningUntilTheHeartbeatTimeout() => WithRunningServer(async server =>
    {
        server.Set("LastAgentTelemetryAwake", AwakeClock.Now - TimeSpan.FromSeconds(5));
        await server.ReconcileAsync();
        var waiting = server.Snapshot();
        Assert.Equal(DedicatedServerHealthState.Warning, waiting.HealthState);
        Assert.Contains("waiting for it to reconnect", waiting.HealthSummary);
        Assert.Null(waiting.LastRestart);

        server.Set("LastAgentTelemetryAwake", AwakeClock.Now - TimeSpan.FromSeconds(25));
        await server.ReconcileAsync();
        var gone = server.Snapshot();
        Assert.Equal(DedicatedServerHealthState.Unhealthy, gone.HealthState);
        Assert.StartsWith("Quasar.Agent disconnected.", gone.HealthSummary);
    }, autoRestart: false);

    [Fact]
    public Task HealthRestartsPauseAfterTheLimitAndAskForAnAdmin() => WithRunningServer(async server =>
    {
        var times = (List<DateTimeOffset>)server.Get("HealthRestartTimesUtc")!;
        for (var i = 0; i < 3; i++)
            times.Add(DateTimeOffset.UtcNow.AddMinutes(-10 + i));
        server.Set("LastAgentTelemetryAwake", AwakeClock.Now - TimeSpan.FromMinutes(5));

        await server.ReconcileAsync();

        Assert.False(server.Child.HasExited);
        var result = server.Snapshot();
        Assert.Null(result.LastRestart);
        Assert.True((bool)server.Get("HealthRestartsPaused")!);
        Assert.NotNull(result.AttentionAtUtc);
        Assert.Contains("paused automatic health restarts", result.AttentionMessage);

        // Next pass: still paused, and the card says so.
        var raisedAt = result.AttentionAtUtc;
        await server.ReconcileAsync();
        result = server.Snapshot();
        Assert.Equal(raisedAt, result.AttentionAtUtc);
        Assert.Contains("Automatic health restarts are paused", result.HealthSummary);
    });

    [Fact]
    public Task StopWithoutAnAgentWaitsInsteadOfKillingAndOnlyKillEndsIt() => WithRunningServer(async server =>
    {
        await server.Supervisor.StopServerAsync("live", TimeSpan.FromSeconds(1));

        Assert.False(server.Child.HasExited);
        var stopping = server.Snapshot();
        Assert.Equal(DedicatedServerProcessState.Stopping, stopping.State);
        Assert.Equal("Waiting for Quasar.Agent to reconnect to save and stop.", stopping.LastMessage);

        await server.Supervisor.KillServerAsync("live").WaitAsync(TimeSpan.FromSeconds(10));
        await server.Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DedicatedServerGoalState.Off, server.Catalog.GetServer("live")!.GoalState);
    }, autoRestart: false);

    private static Task WithRunningServer(Func<RunningServer, Task> test, bool autoRestart = true) =>
        RunningServer.Run(test, definition => definition.AutoRestartOnUnhealthy = autoRestart);
}
