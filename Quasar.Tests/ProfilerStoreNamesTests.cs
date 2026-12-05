using Magnetar.Protocol.Model;
using Quasar.Services.Analytics;
using Xunit;

namespace Quasar.Tests;

public sealed class ProfilerStoreNamesTests
{
    // SE-2229: every stored snapshot held its own copy of each grid, block and method name.
    [Fact]
    public void StoredSnapshotsShareTheirNames()
    {
        var store = new ProfilerStoreService();
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        for (int i = 0; i < 2; i++)
            store.Enqueue(
                "node",
                new ProfilerSnapshot
                {
                    CapturedAtUtc = start.AddSeconds(i),
                    FrameCount = 60,
                    TopGrids =
                    [
                        new()
                        {
                            Key = new string('k', 8),
                            GridName = " " + new string('g', 300),
                            TotalMs = 1,
                        },
                    ],
                }
            );

        var samples = store
            .Build(start.ToUnixTimeSeconds() - 1, start.ToUnixTimeSeconds() + 10, ["node"])
            .Servers.Single()
            .Samples;
        Assert.Equal(2, samples.Count);
        Assert.Equal(new string('g', 240), samples[0].TopGrids[0].GridName);
        Assert.Same(samples[0].TopGrids[0].GridName, samples[1].TopGrids[0].GridName);
        Assert.Same(samples[0].TopGrids[0].Key, samples[1].TopGrids[0].Key);
    }
}
