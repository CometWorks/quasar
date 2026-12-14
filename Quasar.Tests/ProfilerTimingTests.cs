using Magnetar.Protocol.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Agent;
using Quasar.Services.Analytics;
using Xunit;

namespace Quasar.Tests;

public sealed class ProfilerTimingTests
{
    [Theory]
    [InlineData(AgentProfilerMode.SafeContinuous)]
    [InlineData(AgentProfilerMode.DeepContinuous)]
    public void PhysicsCoversTheStepOnceAndOtherExcludesWorkerTime(AgentProfilerMode mode)
    {
        var entries = PhysicsEntries(12, 10, 2, worker: 3);
        entries.Add(Entry("frame", 40));
        entries.Add(Entry("update", 40));
        entries.Add(Entry("session", 30)); // UpdateComponents contains Simulate.
        entries.Add(Entry("script", 0, 15));
        if (mode == AgentProfilerMode.DeepContinuous)
            entries.Add(Entry("physicsDetail", 8, 24, "ExecuteJobQueue"));

        var loop = AgentProfiler.BuildBreakdown(entries, 2);
        Assert.Equal(12, loop.PhysicsMs);
        Assert.Equal(8, loop.OtherMs);
        var top = AgentProfiler.TopPhysics(entries);
        var step = Assert.Single(top, entry => entry.MethodName.EndsWith("#StepWorldsInternal"));
        Assert.Equal("physicsDetail", step.Category);
        Assert.Equal(20, step.MainThreadMs);
        Assert.Equal(6, step.OffThreadMs);
    }

    [Theory]
    [InlineData(12d, null, 12)]
    [InlineData(null, 10d, 10)]
    [InlineData(null, null, 0)]
    public void UseAvailableHookWithoutPromotingDeepDetails(
        double? simulate,
        double? step,
        double expected
    )
    {
        var entries = PhysicsEntries(simulate, step, 1);
        entries.Add(Entry("update", 20));
        entries.Add(Entry("physicsDetail", 3));
        var loop = AgentProfiler.BuildBreakdown(entries, 1);
        Assert.Equal(expected, loop.PhysicsMs);
        Assert.Equal(20 - expected, loop.OtherMs);
    }

    [Fact]
    public void OtherUsesTheFrameAndSubtractsOnlyMainThreadWork()
    {
        var entries = PhysicsEntries(0, 0, 1, worker: 15);
        entries.Add(Entry("frame", 25));
        entries.Add(Entry("update", 20));
        entries.Add(Entry("network", 2, 8));
        entries.Add(Entry("replication", 3));
        entries.Add(Entry("script", 1));
        entries.Add(Entry("parallelWait", 4));
        var loop = AgentProfiler.BuildBreakdown(entries, 1);
        Assert.Equal(0, loop.PhysicsMs);
        Assert.Equal(15, loop.OtherMs);
        Assert.Equal(10, loop.NetworkMs);
    }

    // Two consecutive captures from the Moon node, December 14, 2026 UTC.
    [Theory]
    [InlineData("05:51:32.7738067", 50, 19.50649836, 8.28983778, 7.31471384)]
    [InlineData("05:51:34.8367656", 13, 77.91064961538461, 63.10358076923077, 60.619540692307694)]
    public void DashboardAgreesWithMethodTimingsInCapturedWindow(
        string time,
        int frames,
        double update,
        double simulate,
        double step
    )
    {
        var profiler = new ProfilerStoreService();
        var captured = DateTimeOffset.Parse($"2026-12-14T{time}Z");
        var entries = PhysicsEntries(simulate, step, frames);
        entries.Add(Entry("update", update * frames));
        profiler.Enqueue(
            "node",
            new ProfilerSnapshot
            {
                CapturedAtUtc = captured,
                FrameCount = frames,
                GameLoop = AgentProfiler.BuildBreakdown(entries, frames),
                TopPhysics = AgentProfiler.TopPhysics(entries),
            }
        );

        using var store = new MetricsStoreService(
            null!,
            new AnalyticsStoreOptions(),
            NullLogger<MetricsStoreService>.Instance
        );
        var charts = new AnalyticsSeriesService(store, profiler, new PluginStatsStoreService());
        var from = captured.ToUnixTimeSeconds();
        var server = Assert.Single(profiler.Build(from, from + 1, ["node"]).Servers);
        var method = Assert.Single(
            Assert.Single(server.Samples).TopPhysics,
            entry => entry.MethodName.EndsWith("#Simulate")
        );
        var chart = Assert.Single(
            charts.Build(from, from + 1, ["node"], ["profiler-physics"], 1000).Charts
        );
        Assert.Equal(from, Assert.Single(chart.X));
        var value = Assert.Single(Assert.Single(chart.Series).Y);
        Assert.Equal(method.MainThreadMsPerFrame, value!.Value, 4);
    }

    private static List<ProfilerEntrySnapshot> PhysicsEntries(
        double? simulate,
        double? step,
        int frames,
        double worker = 0
    )
    {
        var entries = new List<ProfilerEntrySnapshot>();
        var count = AgentProfilerPatches.PatchPhysics(
            (type, method, category) =>
            {
                var time = method == "Simulate" ? simulate : step;
                if (time is null)
                    return false;
                entries.Add(
                    Entry(category, time.Value * frames, worker * frames, $"{type}#{method}")
                );
                return true;
            }
        );
        Assert.Equal(entries.Count, count);
        return entries;
    }

    private static ProfilerEntrySnapshot Entry(
        string category,
        double main,
        double worker = 0,
        string method = ""
    ) =>
        new()
        {
            Category = category,
            MethodName = method,
            MainThreadMs = main,
            OffThreadMs = worker,
            TotalMs = main + worker,
        };
}
