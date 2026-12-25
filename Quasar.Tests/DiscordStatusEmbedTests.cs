using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Discord;
using Quasar.Services.ServerList;
using SimpleDiscordNet;
using SimpleDiscordNet.Primitives;
using Xunit;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class DiscordStatusEmbedTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1700000000);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "discord-status-embed-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previous;
    private readonly DedicatedServerCatalog _servers;
    private readonly DedicatedServerSupervisor _supervisor;
    private readonly ClusterCatalog _clusterCatalog;
    private readonly ServerListSettingsCatalog _listings;
    private readonly DiscordStatusEmbedService _service;

    public DiscordStatusEmbedTests()
    {
        _previous = _cache.GetValue(null);
        _cache.SetValue(null, _root);
        Directory.CreateDirectory(_root);
        _servers = new(NullLogger<DedicatedServerCatalog>.Instance);
        var registry = new AgentRegistry(null!, null!, null!, null!);
        _supervisor = new(_servers, registry, null!, null!, null!, new(), null!, NullLogger<DedicatedServerSupervisor>.Instance);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            { ["Quasar:ClusterCatalogPath"] = Path.Combine(_root, "clusters") }).Build();
        _clusterCatalog = new(NullLogger<ClusterCatalog>.Instance, configuration);
        _listings = new(Path.Combine(_root, "server-list.json"), configuration, NullLogger<ServerListSettingsCatalog>.Instance);
        _service = new(_servers, _supervisor, registry,
            new(_clusterCatalog, null!, null!, registry, null!, NullLogger<DiscordClusterBridge>.Instance),
            _listings, UnreadStore(), NullLogger<DiscordStatusEmbedService>.Instance) { StartDelay = TimeSpan.Zero, ChannelRetry = TimeSpan.FromMilliseconds(1) };
    }

    public void Dispose()
    {
        _supervisor.Dispose();
        _clusterCatalog.Dispose();
        _servers.Dispose();
        _cache.SetValue(null, _previous);
        TestDirectory.Delete(_root);
    }

    private DiscordStatusMessageStore UnreadStore() =>
        new(Path.Combine(_root, "messages.json"), NullLogger<DiscordStatusMessageStore>.Instance);

    private async Task<DiscordStatusMessageStore> StoreAsync()
    {
        var store = UnreadStore();
        await store.LoadAsync(CancellationToken.None);
        return store;
    }

    private static DiscordServerOptions Target(ulong? channel = 7) =>
        new() { UniqueName = "survival", StatusEmbed = new() { ChannelId = channel } };

    private Task SaveListingsAsync(bool enabled) => _listings.SaveAsync(new()
    {
        Enabled = enabled, Listings = [new() { UniqueName = "survival", Name = "Survival", PublicHost = "play.example.org" }],
    }, _listings.GetSnapshot().Revision);

    private Task AddServerAsync() => _servers.UpsertAsync(new() { UniqueName = "survival", WorldSaveName = "World" });

    [Fact]
    public void SettingsAreOffByDefaultAndSurviveCloneNormalizationAndLegacyJson()
    {
        var legacy = DiscordServerOptions.Normalize(JsonSerializer.Deserialize<DiscordServerOptions>("""{"UniqueName":"survival","StatusEmbed":null}"""));
        Assert.Null(legacy.StatusEmbed.ChannelId);
        Assert.Equal(60, legacy.StatusEmbed.RefreshSeconds);
        Assert.False(legacy.StatusEmbed.ShowPlayerNames);

        var target = Target();
        target.StatusEmbed.RefreshSeconds = 30;
        target.StatusEmbed.Address = " play.example.org:27016`\n ";
        foreach (var property in typeof(DiscordStatusEmbedOptions).GetProperties().Where(p => p.PropertyType == typeof(bool)))
            property.SetValue(target.StatusEmbed, !(bool)property.GetValue(target.StatusEmbed)!);
        var copy = DiscordServerOptions.Normalize(target.Clone()).StatusEmbed;
        Assert.Equal(7UL, copy.ChannelId);
        Assert.Equal(30, copy.RefreshSeconds);
        Assert.Equal("play.example.org:27016", copy.Address);
        Assert.All(typeof(DiscordStatusEmbedOptions).GetProperties().Where(p => p.PropertyType == typeof(bool)),
            property => Assert.Equal(property.GetValue(target.StatusEmbed), property.GetValue(copy)));
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(1, 15)]
    [InlineData(30, 30)]
    [InlineData(999999, 3600)]
    public void RefreshIntervalStaysWithinItsLimits(int typed, int used) =>
        Assert.Equal(used, DiscordStatusEmbedOptions.Normalize(new() { RefreshSeconds = typed }).RefreshSeconds);

    [Fact]
    public void ALongAddressIsNotCutInsideACharacter()
    {
        static string Kept(int before) => DiscordStatusEmbedOptions.Normalize(new() { Address = new string('a', before) + "😀b" }).Address;
        Assert.Equal(new string('a', DiscordStatusEmbedOptions.MaxAddressLength - 1), Kept(DiscordStatusEmbedOptions.MaxAddressLength - 1));
        Assert.Equal(new string('a', DiscordStatusEmbedOptions.MaxAddressLength - 2) + "😀", Kept(DiscordStatusEmbedOptions.MaxAddressLength - 2));
    }

    private static string[] Card(DiscordStatusEmbedOptions options, DiscordStatusReading reading) =>
        DiscordStatusEmbed.Build(options, reading, At).components.OfType<TextDisplay>().Select(text => text.content).ToArray();

    [Fact]
    public void AnOnlineServerShowsItsStatePlayersSpeedAndAddress()
    {
        var card = DiscordStatusEmbed.Build(new(), Online() with { Address = "play.example.org:27016" }, At);
        Assert.Equal(
        [
            "## Survival\n**Online**  ·  up 1d 2h 3m  ·  healthy",
            "**Players**  2 / 16",
            "**Sim speed**  0.98\n**Address**  `play.example.org:27016`",
            "-# Updated <t:1700000000:R>, refreshes every minute",
        ], card.components.OfType<TextDisplay>().Select(text => text.content), StringComparer.Ordinal);
        // A divider below the heading and one above the small text.
        Assert.Equal([10, 14, 10, 10, 14, 10], card.components.Select(part => part is Separator ? 14 : 10));
        Assert.Equal(DiscordStatusState.Green.Value, card.accent_color);
    }

    [Fact]
    public void EveryReadingCanBeTurnedOnAndOff()
    {
        Assert.Equal(
        [
            "## Survival\n**Online**",
            "**Online now**\nart\\*\\*ur, Bob",
            "-# CPU 1.4 cores  ·  Memory 12.0 GB\n-# PCU 45,000 / 600,000  ·  Grids 120  ·  Entities 3,456\n-# Updated <t:1700000000:R>, refreshes every 45 seconds",
        ], Card(new()
        {
            RefreshSeconds = 45, ShowPlayerCount = false, ShowSimSpeed = false, ShowUptime = false, ShowHealth = false,
            ShowPlayerNames = true, ShowCpu = true, ShowMemory = true, ShowPcu = true, ShowGrids = true, ShowEntities = true,
        }, Online()));
    }

    [Fact]
    public void AStoppedServerShowsWhatHappenedAndNoReadings()
    {
        var crashed = DiscordStatusState.Of(new DedicatedServerRuntimeSnapshot { State = DedicatedServerProcessState.Crashed }, At);
        Assert.Equal(
        [
            "## Survival\n**Crashed**  ·  stopped <t:1699999940:R>\nThe server stopped unexpectedly.",
            "**Address**  `host:1`",
            "-# Updated <t:1700000000:R>, refreshes every minute",
        ], Card(new() { ShowPlayerNames = true, ShowCpu = true }, Online() with { State = crashed, StoppedAt = At.AddMinutes(-1), Address = "host:1" }));
    }

    [Fact]
    public void ReadingsTheAgentDoesNotReportSaySo()
    {
        Assert.Equal(
        [
            "## Survival\n**Online**  ·  uptime not reported",
            "**Players**  not reported",
            "**Sim speed**  not reported",
            "-# CPU not reported  ·  Memory not reported\n-# PCU not reported  ·  Grids not reported  ·  Entities not reported\n-# Updated <t:1700000000:R>, refreshes every minute",
        ], Card(new() { ShowPlayerNames = true, ShowCpu = true, ShowMemory = true, ShowPcu = true, ShowGrids = true, ShowEntities = true },
            new("Survival", Online().State)));
    }

    [Fact]
    public void ACardWithNothingToShowBelowTheHeadingHasOneDivider()
    {
        var card = DiscordStatusEmbed.Build(new() { ShowPlayerCount = false, ShowSimSpeed = false }, Online(), At);
        Assert.Equal([10, 14, 10], card.components.Select(part => part is Separator ? 14 : 10));
    }

    [Theory]
    [InlineData(15, 16, "**Players**  15 / 16")]
    [InlineData(16, 16, "**Players**  16 / 16  ·  full")]
    [InlineData(3, 0, "**Players**  3")]
    [InlineData(3, null, "**Players**  3")]
    public void TheNamesFollowThePlayerCount(int players, int? max, string count)
    {
        var card = Card(new() { ShowPlayerNames = true }, Online() with { Players = players, MaxPlayers = max });
        Assert.Equal(count + "\nart\\*\\*ur, Bob", card[1]);
    }

    [Theory]
    [InlineData("Warning", "health warning")]
    [InlineData("Unhealthy", "unhealthy")]
    public void PoorHealthChangesTheColorOnlyWhenHealthIsShown(string health, string text)
    {
        var unwell = Online() with { Health = health };
        var card = DiscordStatusEmbed.Build(new(), unwell, At);
        Assert.Equal($"## Survival\n**Online**  ·  up 1d 2h 3m  ·  {text}", ((TextDisplay)card.components[0]).content);
        Assert.Equal(DiscordStatusState.Orange.Value, card.accent_color);
        Assert.Equal(DiscordStatusState.Green.Value, DiscordStatusEmbed.Build(new() { ShowHealth = false }, unwell, At).accent_color);
    }

    [Fact]
    public void AnAddressCannotLeaveItsCodeText() =>
        Assert.EndsWith("**Address**  `a'b**c**`", Card(new(), Online() with { Address = "a`b**c**" })[2], StringComparison.Ordinal);

    [Fact]
    public void AServerNameCannotAddItsOwnFormatting()
    {
        var card = Card(new(), Online() with { Name = "**[x](https://example.org)**\n# big" });
        Assert.StartsWith("## \\*\\*\\[x\\]\\(https\\:\\/\\/example\\.org\\)\\*\\*", card[0], StringComparison.Ordinal);
        Assert.Equal(2, card[0].Split('\n').Length);
    }

    [Fact]
    public void TheLongestCardFitsDiscordsLimit()
    {
        var all = new DiscordStatusEmbedOptions();
        foreach (var property in typeof(DiscordStatusEmbedOptions).GetProperties().Where(p => p.PropertyType == typeof(bool)))
            property.SetValue(all, true);
        var card = Card(all, Online() with { Name = new('*', 500), Address = new('a', DiscordStatusEmbedOptions.MaxAddressLength),
            PlayerNames = Enumerable.Repeat(new string('*', 80), 200).ToArray() });
        Assert.InRange(card.Sum(text => text.Length), 1000, 4000);
    }

    [Fact]
    public void ALongPlayerListIsCutAndCountsTheRest()
    {
        var names = Enumerable.Range(0, 200).Select(index => string.Create(CultureInfo.InvariantCulture, $"Player*{index:000}")).ToArray();
        var list = DiscordStatusEmbed.PlayerList(names);
        Assert.InRange(list.Length, 900, 1024);
        var shown = list.Split(" and ")[0].Split(", ").Length;
        Assert.EndsWith(string.Create(CultureInfo.InvariantCulture, $" and {200 - shown} more"), list, StringComparison.Ordinal);
        Assert.Equal("", DiscordStatusEmbed.PlayerList([" ", "\n", "\u202E \u2066"]));
        Assert.Equal("Ann, Bob", DiscordStatusEmbed.PlayerList(["B\u202Eo\u2028b", "A\u2067nn\u2069"]));
    }

    [Theory]
    [InlineData(DedicatedServerProcessState.Running, false, "Online")]
    [InlineData(DedicatedServerProcessState.Running, true, "Online")]
    [InlineData(DedicatedServerProcessState.Stopping, true, "Restarting")]
    [InlineData(DedicatedServerProcessState.Stopping, false, "Stopping")]
    [InlineData(DedicatedServerProcessState.Restarting, false, "Restarting")]
    [InlineData(DedicatedServerProcessState.Crashed, true, "Crashed")]
    [InlineData(DedicatedServerProcessState.Starting, false, "Starting")]
    [InlineData(DedicatedServerProcessState.Starting, true, "Restarting")]
    [InlineData(DedicatedServerProcessState.Stopped, true, "Restarting")]
    [InlineData(DedicatedServerProcessState.Stopped, false, "Offline")]
    [InlineData(DedicatedServerProcessState.Crashed, false, "Crashed")]
    [InlineData(DedicatedServerProcessState.Faulted, false, "Down")]
    public void ARestartShowsAsOneStateUntilTheServerIsBack(DedicatedServerProcessState state, bool restarting, string text) =>
        Assert.Equal(text, DiscordStatusState.Of(new DedicatedServerRuntimeSnapshot
        {
            State = state, GoalState = DedicatedServerGoalState.On,
            LastRestart = new() { RequestedAtUtc = At.AddMinutes(-20), Outcome = restarting ? DedicatedServerRestartOutcome.Pending : DedicatedServerRestartOutcome.Recovered },
        }, At).Text);

    [Fact]
    public void AnOldRestartThatNeverFinishedDoesNotRelabelALaterStart() =>
        Assert.Equal("Starting", DiscordStatusState.Of(new DedicatedServerRuntimeSnapshot
        {
            State = DedicatedServerProcessState.Starting, GoalState = DedicatedServerGoalState.On,
            LastRestart = new() { RequestedAtUtc = At.AddHours(-2), Outcome = DedicatedServerRestartOutcome.Pending },
        }, At).Text);

    [Theory]
    [InlineData(DedicatedServerProcessState.Stopping, "Stopping")]
    [InlineData(DedicatedServerProcessState.Stopped, "Offline")]
    public void StoppingAServerDuringItsRestartEndsTheRestart(DedicatedServerProcessState state, string text) =>
        Assert.Equal(text, DiscordStatusState.Of(new DedicatedServerRuntimeSnapshot
        {
            State = state, GoalState = DedicatedServerGoalState.Off, LastRestart = new() { RequestedAtUtc = At, Outcome = DedicatedServerRestartOutcome.Pending },
        }, At).Text);

    [Fact]
    public void AStandaloneServerIsReadFromItsFreshAgentSnapshot()
    {
        var server = new DedicatedServerDefinition { UniqueName = "survival", DisplayName = "Survival" };
        var runtime = new DedicatedServerRuntimeSnapshot { UniqueName = "survival", State = DedicatedServerProcessState.Running,
            HealthState = DedicatedServerHealthState.Healthy, StartedAtUtc = Now.AddHours(-1) };
        var agent = new AgentRuntimeState { IsConnected = true, LastSnapshotReceivedUtc = Now, Snapshot = new()
        {
            UniqueName = "survival", IsRunning = true,
            Metrics = new() { PlayersOnline = 1, MaxPlayers = 8, SimSpeed = 0.5f, UsedPcu = 10, TotalPcu = 20, ActiveGridCount = 3 },
            Players = [new() { SteamId = 1, DisplayName = "artur" }, new() { SteamId = 0, DisplayName = "server" }],
        } };
        var reading = DiscordStatusEmbedService.ReadServer(server, runtime, [agent], Now);
        Assert.Equal(("Survival", 1, 8, 0.5, 3), (reading.Name, reading.Players, reading.MaxPlayers, reading.SimSpeed, reading.Grids));
        Assert.Equal(["artur"], reading.PlayerNames);
        Assert.Equal(TimeSpan.FromHours(1), reading.Uptime);

        agent.LastSnapshotReceivedUtc = Now.AddMinutes(-1);
        Assert.Null(DiscordStatusEmbedService.ReadServer(server, runtime, [agent], Now).Players);
    }

    [Theory]
    [InlineData(DedicatedServerProcessState.Stopped, true)]
    [InlineData(DedicatedServerProcessState.Crashed, true)]
    [InlineData(DedicatedServerProcessState.Starting, false)]
    [InlineData(DedicatedServerProcessState.Stopping, false)]
    public void TheLastStopShowsOnlyOnceTheServerHasStopped(DedicatedServerProcessState state, bool shown)
    {
        var runtime = new DedicatedServerRuntimeSnapshot { UniqueName = "survival", State = state, StoppedAtUtc = At };
        Assert.Equal(shown ? At : null, DiscordStatusEmbedService.ReadServer(new() { UniqueName = "survival" }, runtime, [], Now).StoppedAt);
    }

    [Fact]
    public void AClusterUsesTheGatewaysCountAndLeavesOutStandaloneReadings()
    {
        var cluster = new ClusterDefinition { UniqueName = "cluster-a", DisplayName = "Sector" };
        var status = new Admin.ClusterStatus("cluster-a", "world", Admin.ClusterPhase.Serving, default, null, null, false, false, [],
            new(12, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), new(null, 0, 0, Now), [], [], true, Admin.AdminHealth.Healthy, [], Now);
        var client = new Admin.ClientSummary(123, "artur", 42, "Admitted", false, "a", 1, Now, Now);
        var reading = DiscordStatusEmbedService.ReadCluster(cluster, status, [client, client with { PlayerName = null }, client with { PlayerName = "queued", AdmissionState = "Connecting" }], default, [], Now);
        var all = new DiscordStatusEmbedOptions { ShowPlayerNames = true, ShowPcu = true, ShowGrids = true, ShowEntities = true };
        Assert.Equal(
        [
            "## Sector\n**Online**  ·  healthy",
            "**Players**  12\nartur",
            "**Sim speed**  not reported",
            "-# Updated <t:1700000000:R>, refreshes every minute",
        ], Card(all, reading));

        var unknown = DiscordStatusEmbedService.ReadCluster(cluster, null, [], default, [], Now);
        Assert.Equal("Unknown", unknown.State.Text);
        Assert.False(unknown.State.Online);

        string State(Admin.ClusterPhase phase) => DiscordStatusState.Of(cluster, status with { Phase = phase }, DiscordClusterTransition.Restarting).Text;
        Assert.Equal("Restarting", State(Admin.ClusterPhase.Draining));
        Assert.Equal("Online", State(Admin.ClusterPhase.Serving));
        Assert.Equal("Restarting", DiscordStatusState.Of(cluster, null, DiscordClusterTransition.Restarting).Text);
        Assert.Equal("Starting", DiscordStatusState.Of(cluster, null, DiscordClusterTransition.Starting).Text);
        Assert.Equal("Starting", DiscordStatusState.Of(cluster, status with { Phase = Admin.ClusterPhase.Down }, DiscordClusterTransition.Starting).Text);
        Assert.Equal("Stopping", DiscordStatusState.Of(cluster, status with { Phase = Admin.ClusterPhase.Draining }, DiscordClusterTransition.Starting).Text);
    }

    [Fact]
    public void AClusterAddsUpItsReportingNodesAndAveragesTheirSpeed()
    {
        static Admin.NodeStatus Node(string name) => new(name, name, 1, Admin.NodeRole.Regular, Admin.NodeState.Active,
            "endpoint", null, Now, Now.AddMinutes(1), 0, 0, "host", true);
        static AgentRuntimeState Agent(string name, float speed, float cpu, long memory, DateTimeOffset received) => new()
        {
            IsConnected = true, LastSnapshotReceivedUtc = received,
            Snapshot = new() { HostId = "host", ClusterMode = true, ClusterId = "cluster-a", ClusterSlot = name, ClusterNodeId = name,
                ClusterEpoch = 1, IsRunning = true, Metrics = new() { SimSpeed = speed, ServerCpuLoadPercent = cpu, MemoryWorkingSetMb = memory } },
        };
        var status = new Admin.ClusterStatus("cluster-a", "world", Admin.ClusterPhase.Serving, default, null, null, false, false, [],
            new(0, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), new(null, 0, 0, Now), [Node("a"), Node("b"), Node("c")], [], true, Admin.AdminHealth.Healthy, [], Now);
        var reading = DiscordStatusEmbedService.ReadCluster(new() { UniqueName = "cluster-a" }, status, [], default,
            [Agent("a", 1f, 150, 2048, Now), Agent("b", 0.5f, 100, 1024, Now), Agent("c", 0f, 900, 9000, Now.AddMinutes(-1))], Now);
        Assert.Equal((0.75, 250, 3072), (reading.SimSpeed, reading.CpuPercent, reading.MemoryMb));
        Assert.StartsWith("-# CPU 2.5 cores  ·  Memory 3.0 GB\n-# Updated", Card(new() { ShowCpu = true, ShowMemory = true }, reading)[^1], StringComparison.Ordinal);
        Assert.Null(DiscordStatusEmbedService.ReadCluster(new() { UniqueName = "cluster-a" }, status, [], default,
            [Agent("a", 1f, float.NaN, 2048, Now)], Now).CpuPercent);
    }

    [Fact]
    public void OnlyAPublishedListingSuppliesTheAddress()
    {
        ServerListEntry[] entries =
        [
            new() { UniqueName = "survival", Kind = "cluster", PublicHost = "cluster.example.org", PublicPort = 28000 },
            new() { UniqueName = "Survival", Kind = "server", PublicHost = "play.example.org", PublicPort = 27016 },
        ];
        Assert.Equal("play.example.org:27016", DiscordStatusEmbedService.ListedAddress(entries, Target()));
        entries[1].PublicHost = "2001:db8::1";
        Assert.Equal("[2001:db8::1]:27016", DiscordStatusEmbedService.ListedAddress(entries, Target()));
        entries[1].PublicHost = "[2001:db8::1]";
        Assert.Equal("[2001:db8::1]:27016", DiscordStatusEmbedService.ListedAddress(entries, Target()));
        entries[1].Enabled = false;
        Assert.Null(DiscordStatusEmbedService.ListedAddress(entries, Target()));
    }

    [Fact]
    public async Task TheSameMessageIsEditedAlsoAfterAQuasarRestart()
    {
        await AddServerAsync();
        var discord = new FakeDiscord();
        await _service.RefreshAsync(discord, Target(), default);
        await _service.RefreshAsync(discord, Target(), default);
        await NewService(await StoreAsync()).RefreshAsync(discord, Target(), default);
        Assert.Equal(["post 7", "edit 7/1", "edit 7/1"], discord.Calls);
        Assert.Equal(new DiscordStatusMessageStore.Entry("survival", 7, 1), (await StoreAsync()).Get("SURVIVAL"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ADeletedMessageOrOneOfAnotherBotIsPostedAgain(HttpStatusCode status)
    {
        await AddServerAsync();
        var discord = new FakeDiscord();
        await _service.RefreshAsync(discord, Target(), default);
        discord.EditFailure = status;
        await _service.RefreshAsync(discord, Target(), default);
        // A refused edit can mean that the message is still there, so it goes once the new one is posted.
        string[] expected = status == HttpStatusCode.Forbidden
            ? ["post 7", "edit 7/1", "post 7", "delete 7/1"] : ["post 7", "edit 7/1", "post 7"];
        Assert.Equal(expected, discord.Calls, StringComparer.Ordinal);
        Assert.Equal(2UL, (await StoreAsync()).Get("survival")!.MessageId);

        foreach (var failure in new[] { HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable })
        {
            discord.DeleteFailure = failure;
            await _service.RefreshAsync(discord, Target(), default);
        }
        Assert.Equal(4UL, (await StoreAsync()).Get("survival")!.MessageId);
    }

    [Fact]
    public async Task AnOutageOrARefusedChannelKeepsTheSavedMessage()
    {
        await AddServerAsync();
        var discord = new FakeDiscord();
        await _service.RefreshAsync(discord, Target(), default);
        discord.EditFailure = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<HttpRequestException>(() => _service.RefreshAsync(discord, Target(), default));
        Assert.Equal(["post 7", "edit 7/1"], discord.Calls);
        discord.EditFailure = discord.PostFailure = HttpStatusCode.Forbidden;
        await Assert.ThrowsAsync<HttpRequestException>(() => _service.RefreshAsync(discord, Target(), default));
        Assert.DoesNotContain("delete 7/1", discord.Calls, StringComparer.Ordinal);
        Assert.Equal(1UL, (await StoreAsync()).Get("survival")!.MessageId);
    }

    [Fact]
    public async Task ASettingsSaveDuringAPostStillRecordsTheMessage()
    {
        await AddServerAsync();
        var discord = new FakeDiscord { PostGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var lifetime = new CancellationTokenSource();
        var refresh = _service.RefreshAsync(discord, Target(), lifetime.Token);
        Assert.Equal(["post 7"], discord.Calls);
        await lifetime.CancelAsync();
        discord.PostGate.SetResult();
        await refresh;
        Assert.Equal(1UL, (await StoreAsync()).Get("survival")!.MessageId);
    }

    [Fact]
    public async Task ClearingTheChannelRemovesTheMessageAndTriesAgainAfterAnOutage()
    {
        await AddServerAsync();
        var discord = new FakeDiscord();
        await _service.RefreshAsync(discord, Target(), default);
        Assert.True(await _service.RemoveObsoleteAsync(discord, new() { Servers = [Target(8)] }, default));
        Assert.Equal(["post 7"], discord.Calls);

        discord.DeleteFailure = HttpStatusCode.ServiceUnavailable;
        Assert.False(await _service.RemoveObsoleteAsync(discord, new() { Servers = [Target(null)] }, default));
        Assert.NotNull((await StoreAsync()).Get("survival"));

        discord.DeleteFailure = null;
        Assert.True(await _service.RemoveObsoleteAsync(discord, new() { Servers = [Target(null)] }, default));
        Assert.Equal(["post 7", "delete 7/1", "delete 7/1"], discord.Calls);
        Assert.Null((await StoreAsync()).Get("survival"));
    }

    [Fact]
    public async Task MovingToAnotherChannelRemovesTheOldMessageBeforePosting()
    {
        await AddServerAsync();
        var discord = new FakeDiscord();
        await _service.RefreshAsync(discord, Target(), default);

        discord.DeleteFailure = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<HttpRequestException>(() => _service.RefreshAsync(discord, Target(8), default));
        Assert.Equal(new DiscordStatusMessageStore.Entry("survival", 7, 1), (await StoreAsync()).Get("survival"));

        // A message the bot may not delete does not hold up the new one.
        discord.DeleteFailure = HttpStatusCode.Forbidden;
        await _service.RefreshAsync(discord, Target(8), default);
        Assert.Equal(["post 7", "delete 7/1", "delete 7/1", "post 8"], discord.Calls);
        Assert.Equal(new DiscordStatusMessageStore.Entry("survival", 8, 2), (await StoreAsync()).Get("survival"));
    }

    [Fact]
    public async Task TheRunningServiceKeepsUpdatingAndReportsWhatItCannotReach()
    {
        await AddServerAsync();
        await _clusterCatalog.CreateAsync(new("sector", "Sector", "http://gateway.test", ""), default);
        var discord = new FakeDiscord { Known = [7] };
        var missing = new DiscordServerOptions { UniqueName = "sector", IsCluster = true, StatusEmbed = new() { ChannelId = 9 } };
        var target = Target();
        target.StatusEmbed.RefreshSeconds = 0;
        using var lifetime = new CancellationTokenSource();
        _service.Start(discord, new() { Servers = [missing, target] }, lifetime.Token);
        for (var waited = 0; (_service.Problems(null).Length == 0 || discord.Calls.Count < 2) && waited < 3000; waited++) await Task.Delay(10, CancellationToken.None);
        await lifetime.CancelAsync();
        await _service.StopAsync();

        Assert.StartsWith("Discord channel 9 for the status embed of sector was not found.", Assert.Single(_service.Problems(null)),
            StringComparison.Ordinal);
        Assert.Empty(_service.Problems(_ => false));
        Assert.Equal(["post 7", "edit 7/1"], discord.Calls.Take(2), StringComparer.Ordinal);
        Assert.NotNull((await StoreAsync()).Get("survival"));
    }

    [Fact]
    public async Task AProblemStaysUntilDiscordShowsItIsOver()
    {
        await _clusterCatalog.CreateAsync(new("sector", "Sector", "http://gateway.test", ""), default);
        await _clusterCatalog.SetGoalStateAsync("sector", DedicatedServerGoalState.On);
        var target = new DiscordServerOptions { UniqueName = "sector", IsCluster = true, StatusEmbed = new() { ChannelId = 7 } };
        var deleted = new DiscordServerOptions { UniqueName = "deleted", IsCluster = true, StatusEmbed = new() { ChannelId = 7 } };
        var discord = new FakeDiscord();
        var progress = new DiscordStatusEmbedService.Progress();
        var absent = new DiscordStatusEmbedService.Progress();
        Task<TimeSpan> PassAsync() => _service.RunPassAsync(discord, target, progress, default);
        string Problem() => Assert.Single(_service.Problems(null));

        // A channel that can't be found, which says nothing about a cluster that was deleted.
        for (var pass = 0; pass < 10; pass++) await _service.RunPassAsync(discord, deleted, absent, default);
        for (var pass = 0; pass < 5; pass++) await PassAsync();
        Assert.Empty(_service.Problems(null));
        await PassAsync();
        Assert.EndsWith("can view the channel.", Problem(), StringComparison.Ordinal);

        // It is found, but Discord fails.
        discord.Known = [7];
        discord.PostFailure = HttpStatusCode.TooManyRequests;
        Assert.Equal(TimeSpan.FromSeconds(60), await PassAsync());
        Assert.Empty(_service.Problems(null));
        await PassAsync();
        await PassAsync();
        Assert.Contains("Discord answered 429", Problem(), StringComparison.Ordinal);
        discord.PostFailure = null;
        Assert.Equal(TimeSpan.FromSeconds(15), await PassAsync());
        Assert.Empty(_service.Problems(null));

        // Passes that hold back an unknown status send nothing, so they don't end a problem.
        await RecordUpdateAsync(ClusterUpdatePhase.Stopping);
        discord.EditFailure = HttpStatusCode.ServiceUnavailable;
        for (var pass = 0; pass < 3; pass++) await PassAsync();
        await RecordUpdateAsync(ClusterUpdatePhase.Complete);
        discord.EditFailure = null;
        discord.Calls.Clear();
        for (var pass = 0; pass < 4; pass++) Assert.Equal(TimeSpan.FromSeconds(15), await PassAsync());
        Assert.Empty(discord.Calls);
        Assert.Contains("Discord answered 503", Problem(), StringComparison.Ordinal);
        await PassAsync();
        Assert.Equal(["edit 7/1"], discord.Calls);
        Assert.Empty(_service.Problems(null));

        // Once the status has stayed unknown for long, it is shown at the normal pace. A cluster deleted then still goes soon.
        var soon = 0;
        while (await PassAsync() == TimeSpan.FromSeconds(15)) Assert.True(++soon < 30);
        await _clusterCatalog.DeleteDefinitionAsync(_clusterCatalog.GetCluster("sector")!, default);
        Assert.Equal(TimeSpan.FromSeconds(15), await PassAsync());

        // Moved to a channel that can't be found.
        var moved = Target(8);
        await AddServerAsync();
        await _service.RefreshAsync(discord, Target(), default);
        for (var pass = 0; pass < 6; pass++) await _service.RunPassAsync(discord, moved, absent, default);
        Assert.EndsWith("The message in the old channel 7 stays until then.", Problem(), StringComparison.Ordinal);
        discord.Known = [7, 8];
        discord.DeleteFailure = HttpStatusCode.ServiceUnavailable;
        for (var pass = 0; pass < 3; pass++) await _service.RunPassAsync(discord, moved, absent, default);
        Assert.Contains("in channel 7 could not be deleted: Discord answered 503.", Problem(), StringComparison.Ordinal);
        discord.DeleteFailure = null;
        discord.Known = [7];

        // A definition that can't be read now and then does not make the server deleted, and says nothing about the channel.
        for (var pass = 0; pass < 6; pass++) await _service.RunPassAsync(discord, moved, absent, default);
        discord.Calls.Clear();
        for (var miss = 0; miss < 4; miss++)
        {
            await _servers.DeleteAsync("survival");
            await _service.RunPassAsync(discord, moved, absent, default);
            Assert.Contains("channel 8 for the status embed of survival was not found.", Problem(), StringComparison.Ordinal);
            await AddServerAsync();
            await _service.RunPassAsync(discord, moved, absent, default);
        }
        Assert.Empty(discord.Calls);

        // Deleted before the new channel is found: the old message goes all the same.
        await _servers.DeleteAsync("survival");
        for (var pass = 0; pass < 3; pass++) await _service.RunPassAsync(discord, moved, absent, default);
        Assert.Equal(["delete 7/2"], discord.Calls);
        Assert.Empty(_service.Problems(null));

        // The message of a deleted server that Discord fails to delete. Its channel no longer matters.
        await AddServerAsync();
        await _service.RefreshAsync(discord, Target(), default);
        discord.Known = [];
        for (var pass = 0; pass < 6; pass++) await _service.RunPassAsync(discord, Target(), absent, default);
        Assert.EndsWith("can view the channel.", Problem(), StringComparison.Ordinal);
        await _servers.DeleteAsync("survival");
        discord.DeleteFailure = HttpStatusCode.ServiceUnavailable;
        for (var pass = 0; pass < 3; pass++) await _service.RunPassAsync(discord, Target(), absent, default);
        Assert.Empty(_service.Problems(null));
        for (var pass = 0; pass < 2; pass++) await _service.RunPassAsync(discord, Target(), absent, default);
        Assert.Contains("in channel 7 could not be deleted: Discord answered 503.", Problem(), StringComparison.Ordinal);
    }

    private Task<ClusterDefinition> RecordUpdateAsync(ClusterUpdatePhase phase) => _clusterCatalog.RecordUpdateAsync(_clusterCatalog.GetCluster("sector")!,
        new(Guid.NewGuid(), null!, null!, false, phase, Now, Now, GoalBefore: DedicatedServerGoalState.On), default);

    [Fact]
    public async Task AChannelWhereEveryEditIsRefusedIsNotFilledWithMessages()
    {
        await AddServerAsync();
        var discord = new FakeDiscord { EditFailure = HttpStatusCode.Forbidden };
        for (var refresh = 0; refresh < 4; refresh++) await _service.RefreshAsync(discord, Target(), default);
        var limit = await Assert.ThrowsAsync<DiscordStatusEmbedService.RepostLimitException>(() => _service.RefreshAsync(discord, Target(), default));
        Assert.Contains("survival in channel 7 was deleted or could not be edited 4 times in a row", limit.Message, StringComparison.Ordinal);
        Assert.Equal(4, discord.Calls.Count(call => call == "post 7"));

        // A successful edit shows that the message is fine again.
        discord.EditFailure = null;
        await _service.RefreshAsync(discord, Target(), default);
        discord.EditFailure = HttpStatusCode.NotFound;
        await _service.RefreshAsync(discord, Target(), default);
        Assert.Equal(5, discord.Calls.Count(call => call == "post 7"));
    }

    [Fact]
    public async Task AnUnknownStatusDoesNotReplaceTheMessageAtOnce()
    {
        await _clusterCatalog.CreateAsync(new("sector", "Sector", "http://gateway.test", ""), default);
        var target = new DiscordServerOptions { UniqueName = "sector", IsCluster = true, StatusEmbed = new() { ChannelId = 7 } };
        await _clusterCatalog.SetGoalStateAsync("sector", DedicatedServerGoalState.On);
        await (await StoreAsync()).SetAsync(new(target.TargetKey, 7, 9));
        var service = NewService(await StoreAsync());
        var discord = new FakeDiscord();
        async Task HeldTwiceAsync()
        {
            discord.Calls.Clear();
            Assert.Equal(DiscordStatusRefresh.Held, await service.RefreshAsync(discord, target, default, showUnknownAt: 3));
            Assert.Equal(DiscordStatusRefresh.Held, await service.RefreshAsync(discord, target, default, showUnknownAt: 3));
            Assert.Empty(discord.Calls);
        }
        await HeldTwiceAsync();
        Assert.Equal(DiscordStatusRefresh.Incomplete, await service.RefreshAsync(discord, target, default, showUnknownAt: 3));
        Assert.Equal(["edit 7/9"], discord.Calls);

        // A known status starts the count again, also when Discord refuses to show it.
        await RecordUpdateAsync(ClusterUpdatePhase.Stopping);
        discord.EditFailure = HttpStatusCode.ServiceUnavailable;
        for (var pass = 0; pass < 3; pass++)
            await Assert.ThrowsAsync<HttpRequestException>(() => service.RefreshAsync(discord, target, default, showUnknownAt: 3));
        await RecordUpdateAsync(ClusterUpdatePhase.Complete);
        discord.EditFailure = null;
        await HeldTwiceAsync();
    }

    [Fact]
    public async Task ADeletedServersMessageGoesLongBeforeTheNextRefresh()
    {
        var target = Target();
        target.StatusEmbed.RefreshSeconds = 3600;
        await (await StoreAsync()).SetAsync(new(target.TargetKey, 7, 9));
        var service = NewService(UnreadStore());
        var discord = new FakeDiscord { Known = [7] };
        using var lifetime = new CancellationTokenSource();
        service.Start(discord, new() { Servers = [target] }, lifetime.Token);
        for (var waited = 0; discord.Calls.Count == 0 && waited < 3000; waited++) await Task.Delay(10, CancellationToken.None);
        await lifetime.CancelAsync();
        await service.StopAsync();
        Assert.Equal(["delete 7/9"], discord.Calls);
        Assert.Null((await StoreAsync()).Get(target.TargetKey));
    }

    [Fact]
    public async Task AMessageFileThatIsInUseHoldsBackTheEmbedsInsteadOfPostingThemAgain()
    {
        await AddServerAsync();
        await (await StoreAsync()).SetAsync(new("survival", 7, 9));
        var service = NewService(UnreadStore());
        var discord = new FakeDiscord { Known = [7] };
        using var lifetime = new CancellationTokenSource();
        await using (new FileStream(Path.Combine(_root, "messages.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            service.Start(discord, new() { Servers = [Target()] }, lifetime.Token);
            for (var waited = 0; service.Problems(null).Length == 0 && waited < 3000; waited++) await Task.Delay(10, CancellationToken.None);
            Assert.Contains("can't read discord-status-messages.json", Assert.Single(service.Problems(null)), StringComparison.Ordinal);
            Assert.Empty(discord.Calls);
        }
        for (var waited = 0; discord.Calls.Count == 0 && waited < 3000; waited++) await Task.Delay(10, CancellationToken.None);
        await lifetime.CancelAsync();
        await service.StopAsync();
        Assert.Equal("edit 7/9", discord.Calls[0]);
        Assert.Empty(service.Problems(null));
        Assert.Equal(9UL, (await StoreAsync()).Get("survival")!.MessageId);
    }

    private DiscordStatusEmbedService NewService(DiscordStatusMessageStore store)
    {
        var registry = new AgentRegistry(null!, null!, null!, null!);
        return new(_servers, _supervisor, registry,
            new(_clusterCatalog, null!, null!, registry, null!, NullLogger<DiscordClusterBridge>.Instance), _listings, store,
            NullLogger<DiscordStatusEmbedService>.Instance) { StartDelay = TimeSpan.Zero, IncompleteRetry = TimeSpan.FromMilliseconds(1) };
    }

    [Fact]
    public async Task PostsWithoutAnAnswerSlowDown()
    {
        await AddServerAsync();
        var target = Target();
        target.StatusEmbed.RefreshSeconds = 0;
        var silent = new FakeDiscord { Known = [7], PostGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        silent.PostGate.SetException(new HttpRequestException("Discord returned no message for the post."));
        var late = new FakeDiscord { Known = [7], PostGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        late.PostGate.SetCanceled(CancellationToken.None);
        var offline = new FakeDiscord { Known = [7], PostGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        offline.PostGate.SetException(new HttpRequestException(HttpRequestError.ConnectionError, "No route to Discord."));
        var progress = new DiscordStatusEmbedService.Progress();
        Task<TimeSpan> PassAsync(FakeDiscord discord) => _service.RunPassAsync(discord, target, progress, default);
        string Problem() => Assert.Single(_service.Problems(null));

        // Without a connection nothing was posted, so Quasar tries on at the normal pace.
        for (var pass = 0; pass < 5; pass++) Assert.Equal(TimeSpan.Zero, await PassAsync(offline));
        Assert.EndsWith("could not be updated: No route to Discord. Quasar keeps trying.", Problem(), StringComparison.Ordinal);
        // A post without an answer may be in the channel all the same, so after a few Quasar slows down.
        Assert.Equal(TimeSpan.Zero, await PassAsync(late));
        Assert.EndsWith("could not be updated: Discord did not answer in time. Quasar keeps trying.", Problem(), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.Zero, await PassAsync(silent));
        Assert.EndsWith("Discord returned no message for the post. Quasar keeps trying.", Problem(), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromHours(1), await PassAsync(new() { Known = [7], PostFailure = HttpStatusCode.BadGateway }));
        Assert.Equal(TimeSpan.FromHours(1), await PassAsync(late));
        Assert.Contains("in channel 7 3 times or more in a row.", Problem(), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.Zero, await PassAsync(offline));
        // A confirmed post starts the count again.
        await PassAsync(new() { Known = [7] });
        Assert.Empty(_service.Problems(null));
        target.StatusEmbed.ChannelId = 8;
        late.Known = [8];
        Assert.Equal(TimeSpan.Zero, await PassAsync(late));

        // So does an edit that works again.
        await PassAsync(new() { Known = [8] });
        var refusing = new FakeDiscord { Known = [8], EditFailure = HttpStatusCode.Forbidden, PostFailure = HttpStatusCode.BadGateway };
        for (var round = 0; round < 2; round++)
        {
            for (var pass = 0; pass < 2; pass++) Assert.Equal(TimeSpan.Zero, await PassAsync(refusing));
            await PassAsync(new() { Known = [8] });
        }
        for (var pass = 0; pass < 2; pass++) await PassAsync(refusing);
        Assert.Equal(TimeSpan.FromHours(1), await PassAsync(refusing));
    }

    [Fact]
    public async Task ARepeatedFailureIsReportedAndStoppingWaitsForAPost()
    {
        await AddServerAsync();
        var target = Target();
        target.StatusEmbed.RefreshSeconds = 0;
        var failing = new FakeDiscord { Known = [7], PostFailure = HttpStatusCode.TooManyRequests };
        using (var lifetime = new CancellationTokenSource())
        {
            _service.Start(failing, new() { Servers = [target] }, lifetime.Token);
            for (var waited = 0; _service.Problems(null).Length == 0 && waited < 3000; waited++) await Task.Delay(10, CancellationToken.None);
            await lifetime.CancelAsync();
            await _service.StopAsync();
        }
        Assert.Contains("could not be updated: Discord answered 429.", Assert.Single(_service.Problems(null)), StringComparison.Ordinal);

        var slow = new FakeDiscord { Known = [7], PostGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var last = new CancellationTokenSource();
        _service.Start(slow, new() { Servers = [target] }, last.Token);
        await slow.PostStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        await last.CancelAsync();
        var stop = _service.StopAsync();
        Assert.False(stop.IsCompleted);
        slow.PostGate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(1UL, (await StoreAsync()).Get("survival")!.MessageId);
    }

    [Fact]
    public async Task SettingsSurviveTheSettingsFileAndThePagesJson()
    {
        var target = Target(1234567890123456789);
        target.StatusEmbed.RefreshSeconds = 30;
        target.StatusEmbed.Address = "play.example.org:27016";
        foreach (var property in typeof(DiscordStatusEmbedOptions).GetProperties().Where(p => p.PropertyType == typeof(bool)))
            property.SetValue(target.StatusEmbed, !(bool)property.GetValue(target.StatusEmbed)!);
        var expected = JsonSerializer.Serialize(target.StatusEmbed);

        var path = Path.Combine(_root, "discord.json");
        using (var catalog = OpenOptions(path)) await catalog.SaveAsync(new() { Servers = [target] }, default);
        using var reopened = OpenOptions(path);
        var page = JsonSerializer.Deserialize<DiscordOptions>(JsonSerializer.Serialize(reopened.GetOptions()))!;
        Assert.Equal(expected, JsonSerializer.Serialize(Assert.Single(page.Servers).StatusEmbed));
        Assert.Contains("1234567890123456789", expected, StringComparison.Ordinal);
    }

    private static DiscordOptionsCatalog OpenOptions(string path) =>
        new(NullLogger<DiscordOptionsCatalog>.Instance, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), path);

    [Fact]
    public async Task TheAddressComesFromListingsOnlyWhileTheyAreOnAndATypedOneWins()
    {
        await AddServerAsync();
        var target = Target();
        await SaveListingsAsync(enabled: false);
        Assert.Null(_service.Read(target)!.Address);
        await SaveListingsAsync(enabled: true);
        Assert.Equal("play.example.org:27016", _service.Read(target)!.Address);
        target.StatusEmbed.Address = "typed:1";
        Assert.Equal("typed:1", _service.Read(target)!.Address);
    }

    [Fact]
    public async Task ADeletedServersEmbedIsRemoved()
    {
        await AddServerAsync();
        var discord = new FakeDiscord();
        await _service.RefreshAsync(discord, Target(), default);
        var gone = Target();
        gone.UniqueName = "gone";
        await (await StoreAsync()).SetAsync(new("gone", 7, 9));
        var service = new DiscordStatusEmbedService(_servers, _supervisor, new(null!, null!, null!, null!), null!,
            _listings, await StoreAsync(), NullLogger<DiscordStatusEmbedService>.Instance);
        await service.RefreshAsync(discord, gone, default);
        await service.RefreshAsync(discord, gone, default);
        // Its definition file may only be unreadable for a moment.
        Assert.NotNull((await StoreAsync()).Get("gone"));
        await service.RefreshAsync(discord, gone, default);
        Assert.Equal(["post 7", "delete 7/9"], discord.Calls);
        Assert.Null((await StoreAsync()).Get("gone"));
    }

    [Fact]
    public async Task ADamagedMessageFileIsIgnored()
    {
        await AtomicFileWriter.WriteTextAsync(Path.Combine(_root, "messages.json"), "{ not json");
        Assert.Empty((await StoreAsync()).GetAll());
    }

    [Fact]
    public async Task TheRealClientEditsInPlaceAndPostsAgainOnceDiscordAnswersNotFound()
    {
        await AddServerAsync();
        await using var api = await FakeDiscordApi.StartAsync();
        await using var bot = DiscordBotService.CreateBot(DiscordOptions.Normalize(new()
        {
            Mode = DiscordBotMode.Managed, ManagedUrl = api.Url, ManagedGuildId = 100, ManagedCredential = "fixture", UseProxy = false,
        }));
        var discord = new DiscordMessenger(bot);
        await _service.RefreshAsync(discord, Target(), default);
        await _service.RefreshAsync(discord, Target(), default);
        api.Messages.Clear();
        await _service.RefreshAsync(discord, Target(), default);
        Assert.Equal(["POST", "PATCH 1", "PATCH 1", "POST"], api.Calls);
        Assert.Equal(2UL, (await StoreAsync()).Get("survival")!.MessageId);
        var body = JsonNode.Parse(api.LastBody)!;
        Assert.Equal(1 << 15, body["flags"]!.GetValue<int>());
        Assert.Equal(17, body["components"]![0]!["type"]!.GetValue<int>());
        Assert.StartsWith("## survival", body["components"]![0]!["components"]![0]!["content"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(body["allowed_mentions"]!["parse"]!.AsArray());
    }

    private static DiscordStatusReading Online() => new("Survival", DiscordStatusState.Of(new DedicatedServerRuntimeSnapshot
        { State = DedicatedServerProcessState.Running, HealthState = DedicatedServerHealthState.Healthy }, At))
    {
        Players = 2, MaxPlayers = 16, PlayerNames = ["Bob", "art**ur"], SimSpeed = 0.98, Health = "Healthy", CpuPercent = 143.2,
        MemoryMb = 12288, Uptime = new TimeSpan(1, 2, 3, 4), UsedPcu = 45000, TotalPcu = 600000, Grids = 120, Entities = 3456,
    };

    private sealed class FakeDiscord() : DiscordMessenger(null)
    {
        private ulong _last;
        public List<string> Calls { get; } = [];
        public HttpStatusCode? PostFailure { get; set; }
        public HttpStatusCode? EditFailure { get; set; }
        public HttpStatusCode? DeleteFailure { get; set; }
        public TaskCompletionSource? PostGate { get; init; }
        public TaskCompletionSource PostStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ulong[] Known { get; set; } = [];

        public override SimpleDiscordNet.Entities.DiscordChannel? Channel(ulong channelId) =>
            Known.Contains(channelId) ? QuasarDiscordChannelsTests.Channel(channelId, 100, 0) : null;

        internal override async Task<ulong> CreateAsync(ulong channelId, MessageBuilder message, CancellationToken token)
        {
            Calls.Add($"post {channelId}");
            PostStarted.TrySetResult();
            if (PostGate is not null) await PostGate.Task.WaitAsync(token);
            await AnswerAsync(PostFailure);
            return ++_last;
        }

        internal override Task EditAsync(ulong channelId, ulong messageId, MessageBuilder message, CancellationToken token)
        {
            Calls.Add($"edit {channelId}/{messageId}");
            return AnswerAsync(EditFailure);
        }

        internal override Task DeleteAsync(ulong channelId, ulong messageId, CancellationToken token)
        {
            Calls.Add($"delete {channelId}/{messageId}");
            return AnswerAsync(DeleteFailure);
        }

        // Takes a moment, so a service without a refresh interval does not spin.
        private static async Task AnswerAsync(HttpStatusCode? status)
        {
            await Task.Delay(1, CancellationToken.None);
            if (status is not null) throw new HttpRequestException("refused", null, status);
        }
    }

    /// <summary>Discord's message routes for channel 7, over HTTP.</summary>
    private sealed class FakeDiscordApi : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private ulong _last;
        public HashSet<ulong> Messages { get; } = [];
        public List<string> Calls { get; } = [];
        public string LastBody { get; private set; } = "";
        public string Url => _app.Urls.First();

        private FakeDiscordApi()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.MapPost("/api/v10/channels/7/messages", async (HttpRequest request) =>
            {
                Calls.Add("POST");
                LastBody = await ReadAsync(request);
                Messages.Add(++_last);
                return Message(_last);
            });
            _app.MapPatch("/api/v10/channels/7/messages/{id}", async (ulong id, HttpRequest request) =>
            {
                Calls.Add($"PATCH {id}");
                LastBody = await ReadAsync(request);
                return Messages.Contains(id) ? Message(id) : Results.Json(new { message = "Unknown Message", code = 10008 }, statusCode: 404);
            });
        }

        private static async Task<string> ReadAsync(HttpRequest request)
        {
            using var reader = new StreamReader(request.Body);
            return await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
        }

        private static IResult Message(ulong id) => Results.Json(new
            { id = id.ToString(CultureInfo.InvariantCulture), channel_id = "7", content = "", author = new { id = "5", username = "bot" } });

        public static async Task<FakeDiscordApi> StartAsync()
        {
            var api = new FakeDiscordApi();
            await api._app.StartAsync();
            return api;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }
}
