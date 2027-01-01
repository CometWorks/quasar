using System.Collections;
using System.Reflection;
using Magnetar.Protocol.Model;
using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

/// <summary>
/// DIS-0277: after the host wakes, time it slept must not count as agent silence, missing frames
/// or a slow start. A server that hangs must still be caught, counted in time awake.
/// </summary>
[Collection("Exact server creation")]
public sealed class HostSleepHealthTests
{
    private static readonly TimeSpan Night = TimeSpan.FromSeconds(37576);

    [Fact]
    public async Task AwakeClockRunsAtWallClockSpeedWhileAwake()
    {
        var start = AwakeClock.Now;
        await Task.Delay(300);
        Assert.InRange((AwakeClock.Now - start).TotalSeconds, 0.2, 10);
    }

    // The supervisor checks before the first heartbeat after the wake arrives.
    [Fact]
    public Task SleepIsNotAgentSilence() => RunningServer.Run(async server =>
    {
        var agent = Online(server);
        await server.ReconcileAsync();

        Elapse(server, agent, awake: TimeSpan.FromSeconds(3), asleep: Night);
        await server.ReconcileAsync();

        AssertLeftAlone(server);
        Assert.NotEqual(DedicatedServerHealthState.Unhealthy, server.Snapshot().HealthState);
    });

    [Fact]
    public Task AgentSilentWhileAwakeIsUnhealthyAlsoAcrossASleep() => RunningServer.Run(async server =>
    {
        var agent = Online(server);
        await server.ReconcileAsync();

        Elapse(server, agent, awake: TimeSpan.FromSeconds(21), asleep: Night);
        await server.ReconcileAsync();

        Assert.Equal(DedicatedServerHealthState.Unhealthy, server.Snapshot().HealthState);
        Assert.Contains("heartbeat stale beyond 20s", server.Snapshot().HealthSummary);
    }, definition => definition.AutoRestartOnUnhealthy = false);

    // The reporter's numbers: 1904 frames in 37608.2 s, of which the host was awake for 32.3 s.
    [Theory]
    [InlineData(1904, DedicatedServerHealthState.Healthy)]
    [InlineData(0, DedicatedServerHealthState.Unhealthy)]
    public Task FrameProgressCountsOnlyTimeAwake(int framesAdvanced, DedicatedServerHealthState expected) =>
        RunningServer.Run(async server =>
        {
            var agent = Online(server);
            await server.ReconcileAsync();

            Elapse(server, agent, awake: TimeSpan.FromSeconds(32.3), asleep: Night);
            Report(agent, 10_000 + (ulong)framesAdvanced);
            await server.ReconcileAsync();

            AssertLeftAlone(server);
            var result = server.Snapshot();
            Assert.Equal(expected, result.HealthState);
            Assert.Equal(framesAdvanced / (32.3 * 60), result.SimulationProgressScore!.Value, 0.03);
            Assert.InRange(result.SimulationProgressWindowSeconds!.Value, 32, 35);
        }, definition => definition.AutoRestartOnUnhealthy = false);

    [Fact]
    public Task AgentThatLostItsConnectionInSleepGetsTheReconnectTime() => RunningServer.Run(async server =>
    {
        var agent = Online(server);
        await server.ReconcileAsync();

        Elapse(server, agent, awake: TimeSpan.FromSeconds(3), asleep: Night);
        agent.IsConnected = false;
        await server.ReconcileAsync();

        AssertLeftAlone(server);
        Assert.Equal(DedicatedServerHealthState.Warning, server.Snapshot().HealthState);
    });

    // An expired startup watch kills the process.
    [Theory]
    [InlineData(30, DedicatedServerHealthState.Warning)]
    [InlineData(61, DedicatedServerHealthState.Unhealthy)]
    public Task StartupTimeoutCountsOnlyTimeAwake(int awakeSeconds, DedicatedServerHealthState expected) =>
        RunningServer.Run(async server =>
        {
            server.Set("State", DedicatedServerProcessState.Starting);
            server.Set("AgentWatchSinceUtc", DateTimeOffset.UtcNow - Night - TimeSpan.FromSeconds(awakeSeconds));
            server.Set("AgentWatchSinceAwake", AwakeClock.Now - TimeSpan.FromSeconds(awakeSeconds));
            await server.ReconcileAsync();

            AssertLeftAlone(server);
            Assert.Equal(expected, server.Snapshot().HealthState);
        }, definition =>
        {
            definition.AutoRestartOnUnhealthy = false;
            definition.AgentStartupGraceSeconds = 60;
        });

    private static void AssertLeftAlone(RunningServer server)
    {
        Assert.False(server.Child.HasExited);
        Assert.Null(server.Snapshot().LastRestart);
    }

    private static AgentRuntimeState Online(RunningServer server)
    {
        server.ConnectAgent(server.Child.Id);
        // The registry hands out copies; the test moves the original's time stamps.
        var agents = (IDictionary)typeof(AgentRegistry)
            .GetField("_agents", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(server.Registry)!;
        var agent = agents.Values.Cast<AgentRuntimeState>().Single();
        Report(agent, 10_000);
        return agent;
    }

    /// <summary>What a snapshot message does to the registry.</summary>
    private static void Report(AgentRuntimeState agent, ulong frames)
    {
        agent.MarkSeen();
        agent.LastSnapshotReceivedUtc = agent.LastSeenUtc;
        agent.LastSnapshotReceivedAwake = agent.LastSeenAwake;
        agent.Snapshot = new AgentSnapshot
        {
            UniqueName = "live", IsRunning = true, CapturedAtUtc = agent.LastSeenUtc,
            Metrics = new() { SimulationFrameCounter = frames },
        };
    }

    /// <summary>
    /// Moves everything recorded so far into the past: by both spans on the wall clock, and only by
    /// the time awake on the AwakeClock.
    /// </summary>
    private static void Elapse(RunningServer server, AgentRuntimeState agent, TimeSpan awake, TimeSpan asleep)
    {
        var wall = awake + asleep;
        agent.LastSeenUtc -= wall;
        agent.LastSnapshotReceivedUtc -= wall;
        agent.Snapshot!.CapturedAtUtc -= wall;
        agent.LastSeenAwake -= awake;
        agent.LastSnapshotReceivedAwake -= awake;
        server.Set("LastSimulationFrameObservedAtUtc",
            (DateTimeOffset)server.Get("LastSimulationFrameObservedAtUtc")! - wall);
        server.Set("LastSimulationFrameReceivedAwake",
            (TimeSpan)server.Get("LastSimulationFrameReceivedAwake")! - awake);
        server.Set("LastAgentTelemetryAwake", (TimeSpan)server.Get("LastAgentTelemetryAwake")! - awake);
    }
}
