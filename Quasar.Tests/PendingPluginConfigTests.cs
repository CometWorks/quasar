using System.Text.Json;
using System.Text.Json.Nodes;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Agent;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Analytics;
using Quasar.Services.PluginSdk;
using Xunit;

namespace Quasar.Tests;

/// <summary>Plugin settings saved while a server is stopped, and how its next start applies them.</summary>
public sealed class PendingPluginConfigTests : IDisposable
{
    private const string Values = """{"rate":60,"name":"old","tags":["a","b"]}""";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "quasar-pending-config-" + Guid.NewGuid().ToString("N"));
    private readonly MetricsStoreService _metrics = new(null!, new AnalyticsStoreOptions(), NullLogger<MetricsStoreService>.Instance);
    private readonly AgentRegistry _registry;
    private readonly List<PluginConfigUpdateRequest> _sent = [];
    private PluginConfigService _service;
    private string[] _selected = [];

    public PendingPluginConfigTests()
    {
        _registry = new(null!, _metrics, new ProfilerStoreService(), new PluginStatsStoreService());
        _service = NewService();
    }

    private PluginConfigService NewService()
    {
        var service = new PluginConfigService(_registry, NullLogger<PluginConfigService>.Instance, _directory, _ => _selected);
        service.StartAsync(default).GetAwaiter().GetResult();
        return service;
    }

    private void RestartQuasar()
    {
        _service.StopAsync(default).GetAwaiter().GetResult();
        _service = NewService();
    }

    private void Connect(string connection) => _registry.UpsertHello(new() { AgentId = "agent", UniqueName = "server" }, connection,
        (message, _) =>
        {
            if (message.PluginConfigUpdateRequest is { } request) _sent.Add(request);
            return Task.CompletedTask;
        });

    private static PluginConfigData Plugin(string values = Values, string id = "plugin", string rateType = "int", bool readOnly = false,
        string type = "Example.Settings") => new()
    {
        PluginId = id, DisplayName = "Example", ConfigType = type, ReadOnly = readOnly,
        ConfigJson = $$"""
            {"schema":{"properties":[{"name":"Rate","type":"{{rateType}}"},{"name":"Name","type":"string"},
            {"name":"Tags","type":"list","elementType":"string"}]},"defaults":{},"values":{{values}}}
            """,
    };

    private void Report(string connection, string run, bool? complete = true, params PluginConfigData[] plugins) =>
        _service.IngestSnapshot(new() { AgentId = "agent", RunId = run, Complete = complete, Plugins = [.. plugins] }, connection);

    /// <summary>One run that reported <paramref name="plugins"/> and ended.</summary>
    private void RanWith(params PluginConfigData[] plugins)
    {
        Connect("first");
        Report("first", "run-1", true, plugins);
        _registry.MarkDisconnected("first");
    }

    private void Save(string values, string plugin = "plugin") => _service.SavePending("server", plugin,
        _service.GetStoppedConfig("server", plugin).Revision, JsonNode.Parse(values)!.AsObject(), "admin");

    private PendingPluginConfig Pending => Assert.Single(_service.GetEdits("server").Pending);
    private PluginConfigEditResult Result => Assert.Single(_service.GetEdits("server").Results);

    private static void AssertJson(string expected, string? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), actual);

    [Fact]
    public void AnEditIsSentOnceAfterTheNextStartAndClearedByTheResult()
    {
        RanWith(Plugin());
        Save("""{"rate":30,"name":"old","tags":["a"]}""");
        Assert.Equal(["rate", "tags"], Pending.Options.Keys);
        RestartQuasar();
        AssertJson("""{"rate":30,"name":"old","tags":["a"]}""",
            JsonNode.Parse(_service.GetStoppedConfig("server", "plugin").ConfigJson)!["values"]!.ToJsonString());

        Connect("second");
        Report("second", "run-2", false, Plugin());
        Assert.Empty(_sent);
        // An option nobody edited in Quasar keeps the value the server has now.
        Report("second", "run-2", true, Plugin("""{"rate":60,"name":"by hand","tags":["a","b"]}"""));
        var request = Assert.Single(_sent);
        Assert.Equal(("plugin", Pending.Revision), (request.PluginId, request.RequestId));
        AssertJson("""{"rate":30,"name":"by hand","tags":["a"]}""", request.ValuesJson);

        Report("second", "run-2", true, Plugin("""{"rate":30,"name":"by hand","tags":["a"]}"""));
        Assert.Single(_sent);
        Assert.Equal("The server is applying these settings right now.",
            Assert.Throws<InvalidOperationException>(() => _service.Discard("server", "plugin")).Message);
        _service.IngestUpdateResult(new() { RequestId = request.RequestId, PluginId = "plugin", Success = true }, "second");
        Assert.Empty(_service.GetEdits("server").Pending);
        Assert.Equal(["rate", "tags"], Result.Applied);
        Assert.Empty(Result.Replaced);
        RestartQuasar();
        Assert.Equal(["rate", "tags"], Result.Applied);
        _service.Discard("server", "plugin");
        Assert.Empty(Directory.GetFiles(Path.Combine(_directory, "Edits")));
    }

    [Fact]
    public void AReconnectInTheSameRunAsksAgainWithTheSameRequestId()
    {
        RanWith(Plugin());
        Save("""{"rate":30}""");
        Connect("second");
        Report("second", "run-2", true, Plugin());
        RestartQuasar();
        Connect("third");
        // Changed in game after the edit was applied: the agent knows the ID and only answers.
        Report("third", "run-2", true, Plugin("""{"rate":45}"""));
        Assert.Equal(2, _sent.Count);
        Assert.Equal(_sent[0].RequestId, _sent[1].RequestId);
    }

    [Theory]
    [InlineData(30, 1, "rate", null)] // Applied, only the answer was lost.
    [InlineData(60, 2, null, null)]   // Never arrived.
    [InlineData(45, 1, null, "rate")] // Applied and then changed on the server.
    public void ALaterRunOnlySendsAnUnansweredEditThatLeftNoTrace(int live, int sent, string? applied, string? kept)
    {
        RanWith(Plugin());
        Save("""{"rate":30}""");
        Connect("second");
        Report("second", "run-2", true, Plugin());
        _registry.MarkDisconnected("second");
        Connect("third");
        Report("third", "run-3", true, Plugin($$"""{"rate":{{live}},"name":"old","tags":["a","b"]}"""));
        Assert.Equal(sent, _sent.Count);
        if (sent == 2) { Assert.Equal("run-3", Pending.SentToRun); return; }
        Assert.Empty(_service.GetEdits("server").Pending);
        Assert.Equal(applied is null ? [] : [applied], Result.Applied);
        Assert.Equal(kept is null ? [] : [kept], Result.Kept);
    }

    [Fact]
    public void AnEditWinsOverAChangeOfTheFileAndReportsTheReplacedValue()
    {
        RanWith(Plugin());
        Save("""{"rate":30}""");
        Connect("second");
        Report("second", "run-2", true, Plugin("""{"rate":45}"""));
        _service.IngestUpdateResult(new() { RequestId = Assert.Single(_sent).RequestId, Success = true }, "second");
        Assert.Equal("45", Assert.Single(Result.Replaced).Value!.ToJsonString());
    }

    [Fact]
    public void OptionsThePluginNoLongerHasAreSkipped()
    {
        RanWith(Plugin());
        Save("""{"rate":30,"name":"new"}""");
        Connect("second");
        Report("second", "run-2", true, Plugin(rateType: "string"));
        AssertJson("""{"rate":60,"name":"new","tags":["a","b"]}""", Assert.Single(_sent).ValuesJson);
        _service.IngestUpdateResult(new() { RequestId = _sent[0].RequestId, Success = true }, "second");
        Assert.Equal(["rate"], Result.Skipped);
        Assert.Equal(["name"], Result.Applied);
    }

    [Fact]
    public void ARefusedEditStaysWithItsReasonUntilTheNextRun()
    {
        RanWith(Plugin());
        Save("""{"rate":30}""");
        Connect("second");
        Report("second", "run-2", true, Plugin());
        _service.IngestUpdateResult(new() { RequestId = _sent[0].RequestId, Message = "refused" }, "second");
        Report("second", "run-2", true, Plugin());
        Assert.Single(_sent);
        Assert.Equal("refused", Pending.Error);
        _registry.MarkDisconnected("second");
        Connect("third");
        Report("third", "run-3", true, Plugin());
        Assert.Equal(2, _sent.Count);
        Assert.Null(Pending.Error);
    }

    [Fact]
    public void AMissingPluginAndAnAgentWithoutResultsLeaveTheEditPending()
    {
        _selected = ["plugin"];
        RanWith(Plugin());
        Save("""{"rate":30}""");
        Connect("second");
        Report("second", "run-2", true);
        Report("second", "", null, Plugin());
        Assert.Empty(_sent);
        Assert.Null(Pending.SentToRun);
    }

    [Fact]
    public void SavingChecksTheRevisionAndTheOptions()
    {
        RanWith(Plugin());
        string revision = _service.GetStoppedConfig("server", "plugin").Revision;
        Save("""{"rate":30}""");
        Assert.Throws<InvalidOperationException>(() => _service.SavePending("server", "plugin", revision, new() { ["rate"] = 10 }, "other"));
        Assert.Throws<ArgumentException>(() => Save("""{"unknown":1}"""));
        Assert.Throws<KeyNotFoundException>(() => Save("{}", "missing"));
        Assert.Equal("30", Pending.Options["rate"].Value!.ToJsonString());
        Save("""{"rate":60.0}""");
        Assert.Empty(_service.GetEdits("server").Pending);
    }

    [Fact]
    public void ConfigurationsThatCannotBeWrittenBackAreNotOffered()
    {
        RanWith(Plugin(), Plugin(id: "private", readOnly: true), Plugin(id: "aliases", type: QuasarCommandAliases.ConfigType));
        Assert.Equal("plugin", Assert.Single(_service.GetStored("server").Plugins).PluginId);
        Assert.Equal(3, _service.GetLastKnownConfigsForServer("server")!.Plugins.Length);
    }

    [Fact]
    public void AnIncompleteSnapshotRemovesNothingAndACompleteOneOnlyUnselectedPlugins()
    {
        string[] Stored() => _service.GetLastKnownConfigsForServer("server")!.Plugins.Select(p => p.PluginId).ToArray();
        RanWith(Plugin(), Plugin(id: "broken"), Plugin(id: "removed"));
        Connect("second");
        Report("second", "run-2", false, Plugin("""{"rate":1}"""));
        Assert.Equal(["plugin", "broken", "removed"], Stored());
        Assert.Contains("\"rate\":1", _service.GetStoppedConfig("server", "plugin").ConfigJson);
        _selected = ["plugin", "broken"];
        Report("second", "run-2", true, Plugin());
        Assert.Equal(["plugin", "broken"], Stored());
        Report("second", "", null, Plugin());
        Assert.Equal(["plugin"], Stored());
    }

    [Fact]
    public void DeletingAServerForgetsItAndARestoreOnlyDropsTheEdits()
    {
        RanWith(Plugin());
        Save("""{"rate":30}""");
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Assert.Single(Directory.GetFiles(Path.Combine(_directory, "Edits")))));
        _service.DiscardAll("server");
        Assert.Empty(_service.GetEdits("server").Pending);
        Assert.Single(_service.GetStored("server").Plugins);
        Save("""{"rate":30}""");
        _service.Forget("server");
        RestartQuasar();
        Assert.Empty(_service.GetStored("server").Plugins);
        Assert.Empty(_service.GetEdits("server").Pending);
        _service.Forget("never-ran");
    }

    [Fact]
    public void ADamagedFileDoesNotStopTheAgentOrThePage()
    {
        RanWith(Plugin());
        Save("""{"rate":30}""");
        foreach (var file in Directory.GetFiles(_directory, "*.json", SearchOption.AllDirectories)) File.WriteAllText(file, "{");
        RestartQuasar();
        Assert.Empty(_service.GetStored("server").Plugins);
        Assert.Empty(_service.GetEdits("server").Pending);
        Connect("second");
        Report("second", "run-2", true, Plugin());
        Assert.Single(_service.GetStored("server").Plugins);
    }

    [Fact]
    public async Task ALiveUpdateReportsWhatThePluginAnswered()
    {
        Connect("live");
        Report("live", "run", true, Plugin());
        Task Update() => _service.UpdatePluginConfigAsync("agent", "plugin", Values, "live");

        var accepted = Update();
        Assert.False(accepted.IsCompleted);
        _service.IngestUpdateResult(new() { RequestId = _sent[^1].RequestId, Success = true }, "other");
        Assert.False(accepted.IsCompleted);
        _service.IngestUpdateResult(new() { RequestId = _sent[^1].RequestId, Success = true }, "live");
        await accepted;

        var refused = Update();
        _service.IngestUpdateResult(new() { RequestId = _sent[^1].RequestId, Message = "refused" }, "live");
        Assert.Equal("refused", (await Assert.ThrowsAsync<InvalidOperationException>(() => refused)).Message);

        var lost = Update();
        _registry.MarkDisconnected("live");
        Assert.Contains("lost", (await Assert.ThrowsAsync<InvalidOperationException>(() => lost)).Message);

        // An older agent never answers.
        Connect("old");
        Report("old", "", null, Plugin());
        await _service.UpdatePluginConfigAsync("agent", "plugin", Values, "old");
    }

    [Fact]
    public async Task TheAgentAppliesARequestOnce()
    {
        var updates = new PluginConfigUpdates();
        var answer = new TaskCompletionSource<PluginConfigUpdateResult>();
        int applied = 0;
        Task<PluginConfigUpdateResult> Apply(PluginConfigUpdateRequest _) { applied++; return answer.Task; }
        var first = updates.Apply(new() { RequestId = "one" }, Apply);
        var repeated = updates.Apply(new() { RequestId = "one" }, Apply);
        Assert.Equal(1, applied);
        answer.SetResult(new() { RequestId = "one", Success = true });
        Assert.Same(await first, await repeated);
        _ = updates.Apply(new() { RequestId = "two" }, Apply);
        // An older Quasar sends no ID.
        _ = updates.Apply(new(), Apply);
        _ = updates.Apply(new(), Apply);
        Assert.Equal(4, applied);
    }

    public void Dispose()
    {
        _service.StopAsync(default).GetAwaiter().GetResult();
        _metrics.Dispose();
        TestDirectory.Delete(_directory);
    }
}

[Collection("Exact server creation")]
public sealed class PendingPluginConfigStartRaceTests
{
    [Fact]
    public Task AnEditCannotBeSavedWhileTheServerRunsOrStarts() => RunningServer.Run(async server =>
    {
        bool saved = false;
        Assert.False(server.Supervisor.TryWhileInactive("live", () => saved = true));
        await server.CrashAsync();
        using var launch = server.ClaimStart(DedicatedServerProcessState.Starting);
        Assert.False(server.Supervisor.TryWhileInactive("live", () => saved = true));
        Assert.False(saved);
        server.Set("StartInProgress", false);
        server.Set("State", DedicatedServerProcessState.Crashed);
        Assert.True(server.Supervisor.TryWhileInactive("live", () => saved = true));
        Assert.True(saved);
    });
}
