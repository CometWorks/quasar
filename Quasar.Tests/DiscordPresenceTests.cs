using System.Text.Json;
using SimpleDiscordNet.Gateway;
using Magnetar.Protocol.Model;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Discord;
using Xunit;

namespace Quasar.Tests;

public sealed class DiscordPresenceTests
{
    private static readonly DiscordPresenceServer[] Servers =
    [
        new("alpha", "Alpha", true, 3, "Running"),
        new("cluster:beta", "Beta", true, 8, "Serving"),
        new("private", "Private", false, 5, "Faulted", Issue: true),
    ];

    [Fact]
    public void ManagedBioShowsTheStatusAsADotAndTheActivity()
    {
        Assert.Equal("🔴 2/3 servers online, 16 players, 1 issues", DiscordPresence.Bio(DiscordPresence.Build(new(), Servers)));
        Assert.Equal("🟡 Alpha", DiscordPresence.Bio(new(PresenceStatus.Idle, "Alpha", ActivityType.Watching)));
        Assert.Equal("Alpha", DiscordPresence.Bio(new(PresenceStatus.Invisible, "Alpha", ActivityType.Watching)));
        Assert.Null(DiscordPresence.Bio(DiscordPresence.Build(new() { ShowActivity = false }, Servers)));
        var longest = DiscordPresence.Bio(new(PresenceStatus.Online, new string('x', 400), ActivityType.Watching))!;
        Assert.Equal(DiscordPresence.MaxBioLength, longest.Length);
        Assert.EndsWith("…", longest, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectionFiltersCountsNamesHealthAndAutomaticIndicatorTogether()
    {
        var options = new DiscordPresenceOptions { AllServers = false, SelectedTargets = ["ALPHA", "cluster:beta"], ShowServerNames = true };
        var result = DiscordPresence.Build(options, Servers);
        Assert.Equal(PresenceStatus.Online, result.Status);
        Assert.Equal("2/2 servers online, 11 players, Alpha, Beta", result.Activity);
        Assert.DoesNotContain("Private", result.Activity);
    }

    [Fact]
    public void ClusterContributesOneServerAndDeletedSelectionNeverFallsBackToAll()
    {
        var options = new DiscordPresenceOptions { AllServers = false, SelectedTargets = ["cluster:beta"] };
        Assert.Equal("1/1 servers online, 8 players", DiscordPresence.Build(options, Servers).Activity);
        options.SelectedTargets = ["removed"];
        Assert.Null(DiscordPresence.Build(options, Servers).Activity);
        Assert.Equal(PresenceStatus.Idle, DiscordPresence.Build(options, Servers).Status);
    }

    [Fact]
    public void StatesCanBeShownWithoutCountsOrHealth()
    {
        var result = DiscordPresence.Build(new() { ShowServerCount = false, ShowPlayerCount = false,
            ShowHealth = false, ShowServerStates = true }, Servers);
        Assert.Equal("Alpha: Running, Beta: Serving, Private: Faulted", result.Activity);
        Assert.Equal(PresenceStatus.DoNotDisturb, result.Status);
    }

    [Fact]
    public void SimSpeedIsShownAloneForOneServerAndPerServerOtherwise()
    {
        DiscordPresenceServer[] servers =
        [
            new("alpha", "Alpha", true, 3, "Running", SimSpeed: 0.987),
            new("cluster:beta", "Beta", true, 8, "Serving", SimSpeed: 0.75),
            new("private", "Private", false, 5, "Stopped"),
        ];
        var counts = new DiscordPresenceOptions { ShowSimSpeed = true, ShowHealth = false };
        Assert.Equal("1/1 servers online, 3 players, SS 0.99",
            DiscordPresence.Build(new() { AllServers = false, SelectedTargets = ["alpha"], ShowSimSpeed = true }, servers).Activity);
        Assert.Equal("2/3 servers online, 16 players, Alpha SS 0.99, Beta SS 0.75", DiscordPresence.Build(counts, servers).Activity);
        Assert.Equal("Alpha: Running SS 0.99, Beta: Serving SS 0.75, Private: Stopped", DiscordPresence.Build(new() { ShowServerCount = false,
            ShowPlayerCount = false, ShowHealth = false, ShowServerStates = true, ShowSimSpeed = true }, servers).Activity);
        Assert.Equal("Alpha, Beta, Private", DiscordPresence.Build(new() { ShowServerCount = false, ShowPlayerCount = false,
            ShowServerNames = true }, servers).Activity);
        Assert.Null(DiscordPresence.Build(new() { AllServers = false, SelectedTargets = ["private"], ShowServerCount = false,
            ShowPlayerCount = false, ShowSimSpeed = true }, servers).Activity);
        Assert.True(DiscordPresenceOptions.Normalize(new() { ShowSimSpeed = true }).ShowSimSpeed);
    }

    [Theory]
    [InlineData(DiscordPresenceStatus.Online, PresenceStatus.Online)]
    [InlineData(DiscordPresenceStatus.Idle, PresenceStatus.Idle)]
    [InlineData(DiscordPresenceStatus.DoNotDisturb, PresenceStatus.DoNotDisturb)]
    [InlineData(DiscordPresenceStatus.Invisible, PresenceStatus.Invisible)]
    public void FixedIndicatorAndHiddenActivityAreIndependent(DiscordPresenceStatus configured, PresenceStatus expected)
    {
        var result = DiscordPresence.Build(new() { Status = configured, ShowActivity = false,
            ActivityType = DiscordPresenceActivity.Playing }, Servers);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Activity);
        Assert.Equal(ActivityType.Game, result.ActivityType);
    }

    [Fact]
    public void UnavailableTelemetryIsNotReportedAsZeroPlayers()
    {
        var result = DiscordPresence.Build(new(), [new("cluster:x", "X", false, null, "Unavailable", Warning: true)]);
        Assert.Equal("0/1 servers online, player count unavailable, 1 warnings", result.Activity);
    }

    [Fact]
    public void StandaloneTotalsExcludeClusterAgentsAndUnselectedOrStaleAgents()
    {
        var server = new DedicatedServerRuntimeSnapshot { UniqueName = "alpha", State = DedicatedServerProcessState.Running };
        var agent = new AgentRuntimeState { IsConnected = true, LastSnapshotReceivedUtc = DateTimeOffset.UtcNow,
            Snapshot = new AgentSnapshot { UniqueName = "alpha", IsRunning = true, Metrics = new() { PlayersOnline = 3, SimSpeed = 0.875f } } };
        var cluster = new AgentRuntimeState { IsConnected = true, LastSnapshotReceivedUtc = DateTimeOffset.UtcNow,
            Snapshot = new AgentSnapshot { UniqueName = "alpha", ClusterMode = true, Metrics = new() { PlayersOnline = 99 } } };
        var live = DiscordPresence.Standalone([server], [agent, cluster]).Single();
        Assert.Equal(3, live.Players);
        Assert.Equal(0.875, live.SimSpeed);
        agent.LastSnapshotReceivedUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        var stale = DiscordPresence.Standalone([server], [agent, cluster]).Single();
        Assert.Null(stale.Players);
        Assert.Null(stale.SimSpeed);
    }

    [Fact]
    public void OptionsRoundTripAndCloneKeepIndependentSelectionsAndDefaults()
    {
        var old = DiscordOptions.Normalize(JsonSerializer.Deserialize<DiscordOptions>("{}"));
        Assert.True(old.Presence.AllServers);
        Assert.True(old.Presence.ShowActivity);
        Assert.False(old.Presence.ShowSimSpeed);
        var options = new DiscordOptions { Presence = new() { AllServers = false, SelectedTargets = ["alpha", "cluster:beta"],
            Status = DiscordPresenceStatus.Idle, ShowPlayerCount = false, ShowSimSpeed = true } };
        var copy = DiscordOptions.Normalize(JsonSerializer.Deserialize<DiscordOptions>(JsonSerializer.Serialize(options)));
        copy.Presence.SelectedTargets.Clear();
        Assert.Equal(2, options.Presence.SelectedTargets.Count);
        var clone = options.Clone();
        clone.Presence.SelectedTargets.Clear();
        Assert.Equal(2, options.Presence.SelectedTargets.Count);
        Assert.Equal(DiscordPresenceStatus.Idle, copy.Presence.Status);
        Assert.False(copy.Presence.ShowPlayerCount);
        Assert.True(copy.Presence.ShowSimSpeed);
        Assert.True(clone.Presence.ShowSimSpeed);
    }

    [Fact]
    public void LongNamesRespectDiscordLimitWithoutSplittingUnicode()
    {
        var result = DiscordPresence.Build(new() { ShowServerCount = false, ShowPlayerCount = false, ShowHealth = false,
            ShowServerNames = true }, [new("a", new string('x', 126) + "🚀long", true, 0, "Running")]);
        Assert.True(result.Activity!.Length <= 128);
        Assert.Equal(new string('x', 126) + "…", result.Activity);
    }
}
