using System.Reflection;
using System.Text.Json;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Runtime;
using Magnetar.Protocol.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Agent;
using Quasar.Services;
using Quasar.Services.Analytics;
using Xunit;

namespace Quasar.Tests;

// SE-2038: a Quasar restart (an update, say) must not leave a hole in the nodes' charts. The agent keeps its
// recent chart metrics and hands them over with the first snapshot of the next connection.
[Collection("Exact server creation")]
public sealed class MetricsBacklogTests
{
    private const string Slot = "local-node-1";

    private static AgentSnapshot Snapshot(
        long unix,
        float simSpeed = 1f,
        bool paused = false,
        string slot = Slot
    ) =>
        new()
        {
            AgentId = "agent",
            UniqueName = "slot-server",
            HostId = "host",
            ClusterMode = true,
            ClusterId = "cluster-a",
            ClusterSlot = slot,
            ClusterNodeId = "node-a",
            ClusterEpoch = 300,
            IsRunning = true,
            TelemetryPaused = paused,
            CapturedAtUtc = DateTimeOffset.FromUnixTimeSeconds(unix),
            Metrics = new ServerMetrics { SimSpeed = simSpeed },
        };

    [Fact]
    public void KeepsOneSampleEveryTwoSecondsOfTheLastHalfHour()
    {
        var backlog = new MetricsBacklog();
        // The game thread refreshes the snapshot every second.
        for (var second = 0; second < 2400; second++)
            backlog.Record(Snapshot(1_000_000 + second));

        var kept = backlog.Before(Snapshot(1_000_000 + 2400));
        Assert.Equal(MetricsBacklog.Capacity, kept.Count);
        Assert.Equal(1_000_000 + 2398, kept[^1].CapturedAtUtc.ToUnixTimeSeconds());
        Assert.Equal(
            1_000_000 + 2398 - 2 * (MetricsBacklog.Capacity - 1),
            kept[0].CapturedAtUtc.ToUnixTimeSeconds()
        );
        Assert.All(
            kept.Zip(kept.Skip(1)),
            pair =>
                Assert.Equal(2, (pair.Second.CapturedAtUtc - pair.First.CapturedAtUtc).TotalSeconds)
        );
    }

    [Fact]
    public void LeavesOutPausedTimeAnotherSlotAndWhatIsNotOlderThanTheSnapshot()
    {
        var backlog = new MetricsBacklog();
        backlog.Record(Snapshot(100, slot: "local-node-2")); // Served another slot then.
        backlog.Record(Snapshot(110));
        backlog.Record(Snapshot(120, paused: true)); // A hot spare has no chart.
        backlog.Record(Snapshot(130));
        backlog.Record(Snapshot(140));

        var kept = backlog.Before(Snapshot(140));
        Assert.Equal([110L, 130L], kept.Select(entry => entry.CapturedAtUtc.ToUnixTimeSeconds()));
    }

    [Fact]
    public void TheBacklogTravelsWithTheSnapshotMessage()
    {
        var bytes = AgentConnection.SerializeMessage(
            new AgentWireMessage
            {
                Kind = WireMessageKind.Snapshot,
                Snapshot = Snapshot(200),
                MetricsBacklog =
                [
                    new MetricsBacklogEntry
                    {
                        CapturedAtUtc = DateTimeOffset.FromUnixTimeSeconds(190),
                        Metrics = new ServerMetrics { SimSpeed = 0.75f, UsedPcu = 42 },
                    },
                ],
            }
        );
        var message = JsonSerializer.Deserialize<AgentWireMessage>(
            bytes,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
        )!;

        var entry = Assert.Single(message.MetricsBacklog!);
        Assert.Equal(190, entry.CapturedAtUtc.ToUnixTimeSeconds());
        Assert.Equal(0.75f, entry.Metrics.SimSpeed);
        Assert.Equal(42, entry.Metrics.UsedPcu);

        // Later snapshots of the connection carry none.
        var plain = AgentConnection.SerializeMessage(
            new AgentWireMessage { Kind = WireMessageKind.Snapshot, Snapshot = Snapshot(202) }
        );
        Assert.DoesNotContain("metricsBacklog", System.Text.Encoding.UTF8.GetString(plain));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 9)] // The same run without the backlog: the chart has the hole Viktor saw on live.
    public async Task AQuasarRestartLeavesNoHoleInTheChart(
        bool agentSendsBacklog,
        int expectedEmptyBuckets
    )
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "quasar-metrics-backlog-" + Guid.NewGuid().ToString("N")
        );
        var cache = typeof(MagnetarPaths).GetField(
            "_cachedQuasarDirectory",
            BindingFlags.NonPublic | BindingFlags.Static
        )!;
        var oldRoot = cache.GetValue(null);
        cache.SetValue(null, root);
        try
        {
            var start = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 10 * 10 - 600;
            var agent = new MetricsBacklog();
            string slotKey;

            // Quasar serves for a minute, then stops for an update. The node keeps running.
            using (
                var catalog = new DedicatedServerCatalog(
                    NullLogger<DedicatedServerCatalog>.Instance
                )
            )
            using (
                var metrics = new MetricsStoreService(
                    catalog,
                    new AnalyticsStoreOptions(),
                    NullLogger<MetricsStoreService>.Instance
                )
            )
            {
                await metrics.StartAsync(default);
                var registry = Connect(metrics);
                for (var second = 0; second < 60; second++)
                {
                    var snapshot = Snapshot(start + second);
                    agent.Record(snapshot);
                    if (second % 2 == 0)
                        registry.UpdateSnapshot(snapshot, "agent");
                }
                slotKey = registry.GetAgents()[0].AnalyticsKey;
                await WaitForSampleAsync(metrics, slotKey, start + 58);
                await metrics.StopAsync(default);
            }

            // 90 seconds without Quasar.
            for (var second = 60; second < 150; second++)
                agent.Record(Snapshot(start + second, simSpeed: 0.5f));

            // Quasar is back and the agent reconnects.
            using (
                var catalog = new DedicatedServerCatalog(
                    NullLogger<DedicatedServerCatalog>.Instance
                )
            )
            using (
                var metrics = new MetricsStoreService(
                    catalog,
                    new AnalyticsStoreOptions(),
                    NullLogger<MetricsStoreService>.Instance
                )
            )
            {
                await metrics.StartAsync(default);
                var registry = Connect(metrics);
                for (var second = 150; second < 180; second++)
                {
                    var snapshot = Snapshot(start + second);
                    agent.Record(snapshot);
                    if (second % 2 == 0)
                        registry.UpdateSnapshot(
                            snapshot,
                            "agent",
                            second == 150 && agentSendsBacklog ? agent.Before(snapshot) : null
                        );
                }
                await WaitForSampleAsync(metrics, slotKey, start + 178);

                // The dashboard's chart: 10 second buckets.
                var chart = Assert.Single(
                    new AnalyticsSeriesService(metrics, new(), new(), registry)
                        .Build(start, start + 180, [slotKey], ["simspeed"], 18)
                        .Charts
                );
                var series = Assert.Single(chart.Series);
                Assert.Equal(expectedEmptyBuckets, series.Y.Count(value => value is null));
                if (agentSendsBacklog)
                {
                    // The outage shows what the node did then, and nothing was stored twice.
                    Assert.Contains(series.Y, value => value == 0.5);
                    var raw = metrics.GetStore(slotKey)!.Raw.ReadAll();
                    Assert.Equal(
                        raw.Select(sample => sample.TimestampUnixSeconds).Distinct().Count(),
                        raw.Length
                    );
                    Assert.Equal(90, raw.Length);
                }
                await metrics.StopAsync(default);
            }
        }
        finally
        {
            cache.SetValue(null, oldRoot);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static AgentRegistry Connect(MetricsStoreService metrics)
    {
        var registry = new AgentRegistry(
            null!,
            metrics,
            new ProfilerStoreService(),
            new PluginStatsStoreService()
        );
        registry.UpsertHello(
            new AgentHello
            {
                AgentId = "agent",
                UniqueName = "slot-server",
                HostId = "host",
                ClusterMode = true,
                ClusterId = "cluster-a",
                ClusterSlot = Slot,
                ClusterNodeId = "node-a",
                ClusterEpoch = 300,
            },
            "agent",
            (_, _) => Task.CompletedTask
        );
        return registry;
    }

    private static async Task WaitForSampleAsync(MetricsStoreService metrics, string key, long unix)
    {
        for (var i = 0; i < 500; i++)
        {
            var raw = metrics.GetStore(key)?.Raw.ReadAll();
            if (raw is { Length: > 0 } && raw[^1].TimestampUnixSeconds >= unix)
                return;
            await Task.Delay(10);
        }
        Assert.Fail("The metrics store did not take the samples.");
    }
}
