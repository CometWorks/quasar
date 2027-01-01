using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Runtime;
using Magnetar.Protocol.Transport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Client.Fleet;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.CentralLogs;
using Quasar.Services.Plugins;
using Quasar.Services.PluginSdk;
using Xunit;
using QuasarPolicyNames = Quasar.Services.Auth.QuasarPolicyNames;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class CentralLogTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 30, 10, 0, 0);

    private readonly TemporaryQuasarDirectory _directory = new();
    private readonly DedicatedServerCatalog _servers = new(NullLogger<DedicatedServerCatalog>.Instance);
    private readonly ClusterCatalog _clusters = new(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder().Build());
    private readonly ClusterPlayerTests.Gateway _gateway = new();
    private readonly PluginLogStream _plugins = new();
    private readonly AgentRegistry _agents = new(null!, null!, null!, null!);
    private readonly Policies _policies = new();
    private readonly ServiceProvider _services;

    public CentralLogTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_servers);
        services.AddSingleton(_clusters);
        services.AddSingleton(_plugins);
        services.AddSingleton(_agents);
        services.AddSingleton(new ClusterGatewayClient(new HttpClient(_gateway)));
        services.AddSingleton<IAuthorizationService>(_policies);
        services.AddQuasarCoreOperations();
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _servers.Dispose();
        _clusters.Dispose();
        _gateway.Dispose();
        _directory.Dispose();
    }

    [Theory]
    [InlineData("2026-12-30 10:00:00.123 - Thread:   1 ->  Loading world", null, "Thread:   1 ->  Loading world")]
    [InlineData("2026-12-30 10:00:00.1234 [WARN] (1) Slow start", "Warning", "(1) Slow start")]
    [InlineData("2026-12-30 10:00:00.123456 Error: [Probe] [thread 4] broke", "Error", "[Probe] [thread 4] broke")]
    [InlineData("2026-12-30T10:00:00.1230000Z [FATAL] stop", "Critical", "stop")]
    public void ParsesTheTimesAndLevelsTheLogsUse(string line, string? level, string text)
    {
        var header = LogFileReader.Parse(line);
        Assert.Equal((level, text), (header.Level, header.Text));
        var expected = line.Contains('Z') ? new DateTimeOffset(Start, TimeSpan.Zero) : new DateTimeOffset(Start);
        Assert.Equal(expected.ToUnixTimeSeconds(), header.Time!.Value.ToUnixTimeSeconds());
        Assert.Equal(123, header.Time.Value.Millisecond);
    }

    [Fact]
    public async Task ReadsALogBackInWindowsWithoutLosingOrRepeatingAnEntry()
    {
        var path = Path.Combine(Folder("reader"), "test.log");
        var expected = new List<string>();
        var text = new StringBuilder();
        for (var i = 0; i < 4000; i++)
        {
            // Accents make a window start inside a character, and the trace lines belong to the entry above them.
            var message = $"entry {i} " + new string('é', i % 70) + (i % 50 == 0 ? "\n  at One()\n  at Two()" : "");
            expected.Add("Thread:   1 ->  " + message);
            text.Append(Line(i, message)).Append('\n');
        }
        await File.WriteAllTextAsync(path, text.ToString());
        Assert.True(new FileInfo(path).Length > 4 * LogFileReader.WindowBytes);

        var budget = new LogBudget(long.MaxValue);
        await using var reader = await LogFileReader.OpenAsync(path, null, 0, null, default);
        var read = new List<LogRecord>();
        while (await reader.NextAsync(budget, default) is { } record) read.Add(record);
        read.Reverse();
        Assert.Equal(expected, read.Select(record => record.Text));
        Assert.Equal(read.OrderBy(record => record.Offset), read);

        // Any entry's offset is a place to go on from.
        await using var rest = await LogFileReader.OpenAsync(path, read[1234].Offset, 0, null, default);
        Assert.Equal(read[1233], await rest.NextAsync(budget, default));

        var end = await LogFileReader.FindEndAsync(path, read[1000].Time, default);
        Assert.InRange(end!.Value, read[1000].Offset + 1, read[1000].Offset + 6 * LogFileReader.WindowBytes);
    }

    [Fact]
    public async Task ReadsLogsWithoutDatesOrWithoutAnyTimes()
    {
        var folder = Folder("formats");
        var gateway = Path.Combine(folder, "gateway.log");
        await File.WriteAllTextAsync(gateway, "23:59:58 before\n23:59:59 Warning: late\n00:00:01 after\n");
        File.SetLastWriteTime(gateway, new DateTime(2026, 12, 31, 0, 0, 5));
        var records = await AllAsync(gateway);
        Assert.Equal([new DateTime(2026, 12, 30, 23, 59, 58), new(2026, 12, 30, 23, 59, 59), new(2026, 12, 31, 0, 0, 1)],
            records.Select(record => record.Time.LocalDateTime));
        Assert.Equal(["Info", "Warning", "Info"], records.Select(record => record.Level));

        var plain = Path.Combine(folder, "plain.log");
        await File.WriteAllTextAsync(plain, "one\ntwo failed\n");
        Assert.Equal([("one", "Info"), ("two failed", "Error")], (await AllAsync(plain)).Select(record => (record.Text, record.Level)));

        // One line far larger than a window is cut into pieces, in bounded memory.
        var endless = Path.Combine(folder, "endless.log");
        await File.WriteAllTextAsync(endless, new string('x', 3 * LogFileReader.WindowBytes + 5));
        Assert.Equal(3 * LogFileReader.WindowBytes + 5, (await AllAsync(endless)).Sum(record => record.Text.Length));
    }

    [Fact]
    public async Task CombinesServersInTimeOrderWithFiltersAndOlderPages()
    {
        var alpha = await ServerAsync("alpha");
        var beta = await ServerAsync("beta");
        await File.WriteAllLinesAsync(Path.Combine(alpha.Server, "SpaceEngineersDedicated_1.log"), Enumerable.Range(0, 400).Select(i => Line(i * 2, $"alpha old {i}")));
        await File.WriteAllLinesAsync(Path.Combine(alpha.Server, "SpaceEngineersDedicated_2.log"), Enumerable.Range(400, 400).Select(i => Line(i * 2, $"alpha new {i}")));
        File.SetLastWriteTimeUtc(Path.Combine(alpha.Server, "SpaceEngineersDedicated_1.log"), DateTime.UtcNow.AddHours(-1));
        await File.WriteAllLinesAsync(Path.Combine(beta.Server, "SpaceEngineersDedicated_1.log"), Enumerable.Range(0, 800).Select(i => Line(i * 2 + 1, $"beta {i}")));
        await File.WriteAllTextAsync(Path.Combine(beta.Magnetar, "info_1.log"), $"{Start.AddSeconds(5000):yyyy-MM-dd HH:mm:ss.ffff} [ERROR] (1) beta broke\n  at Beta()\n");

        var all = new List<LogEntry>();
        var page = await QueryAsync(new());
        Assert.Equal(CentralLogReader.PageEntries, page.Entries.Length);
        Assert.Equal(("Beta", "Error", "(1) beta broke\n  at Beta()"), (page.Entries[^1].Source, page.Entries[^1].Level, page.Entries[^1].Text));
        Assert.NotNull(page.Newer);
        for (; ; page = await QueryAsync(new(Before: page.Older)))
        {
            all.InsertRange(0, page.Entries);
            if (!page.More) break;
        }
        Assert.Equal(1601, all.Count);
        Assert.Equal(all.OrderBy(entry => entry.Time), all);
        Assert.Equal(1601, all.Distinct().Count());

        var owned = await QueryAsync(new(Owner: "server:alpha", File: "SpaceEngineersDedicated_1.log", Text: "OLD 39"));
        Assert.Equal(Enumerable.Range(0, 11).Select(i => $"Thread:   1 ->  alpha old {(i == 0 ? 39 : 389 + i)}"), owned.Entries.Select(entry => entry.Text));
        Assert.Single((await QueryAsync(new(Level: "Error"))).Entries);
        var until = await QueryAsync(new(Until: new DateTimeOffset(Start.AddSeconds(100))));
        Assert.Null(until.Newer);
        Assert.Equal(101, until.Entries.Length);
        Assert.Equal("Thread:   1 ->  alpha old 50", until.Entries[^1].Text);
    }

    [Fact]
    public async Task FollowsAppendedLinesNewFilesAndPluginEntries()
    {
        var alpha = await ServerAsync("alpha");
        var first = Path.Combine(alpha.Server, "SpaceEngineersDedicated_1.log");
        await File.WriteAllTextAsync(first, Line(0, "started") + "\n" + Line(1, "half a li"));
        Plugin("alpha", "first");
        var page = await QueryAsync(new());
        Assert.Equal(["Thread:   1 ->  started", "[Probe] first"], page.Entries.Select(entry => entry.Text));

        Assert.Empty((await QueryAsync(new(After: page.Newer))).Entries);
        await File.AppendAllTextAsync(first, "ne\n" + Line(2, "ready") + "\n");
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddSeconds(-5));
        await File.WriteAllTextAsync(Path.Combine(alpha.Server, "SpaceEngineersDedicated_2.log"), Line(3, "restarted") + "\n");
        Plugin("alpha", "second");
        page = await QueryAsync(new(After: page.Newer));
        Assert.False(page.Reset);
        Assert.Equal(["Thread:   1 ->  half a line", "Thread:   1 ->  ready", "Thread:   1 ->  restarted", "[Probe] second"], page.Entries.Select(entry => entry.Text));
        Assert.Empty((await QueryAsync(new(After: page.Newer))).Entries);

        // Magnetar's log has the plugin lines too, so it takes their place, and the viewer starts again.
        await File.WriteAllTextAsync(Path.Combine(alpha.Magnetar, "info_1.log"), $"{Start:yyyy-MM-dd HH:mm:ss.ffff} [INFO] (1) Magnetar\n");
        page = await QueryAsync(new(After: page.Newer));
        Assert.True(page.Reset);
        Assert.Equal(5, page.Entries.Length);
        Assert.DoesNotContain(page.Entries, entry => entry.Kind == LogKinds.Plugins);

        // Too much at once isn't sent line by line.
        await File.AppendAllLinesAsync(Path.Combine(alpha.Server, "SpaceEngineersDedicated_2.log"), Enumerable.Range(4, CentralLogReader.LiveEntries + 1).Select(i => Line(i, "flood")));
        page = await QueryAsync(new(After: page.Newer));
        Assert.True(page.Reset);
        Assert.Equal(CentralLogReader.PageEntries, page.Entries.Length);

        var stale = page.Older with { Epoch = "an earlier process" };
        Assert.Equal(409, (await Assert.ThrowsAsync<QuasarOperationException>(() => QueryAsync(new(Before: stale)))).StatusCode);
    }

    [Theory]
    [InlineData("../SpaceEngineersDedicated_1.log")]
    [InlineData("/etc/passwd")]
    [InlineData("SpaceEngineers-Dedicated.cfg")]
    [InlineData("SpaceEngineersDedicated_link.log")]
    public async Task RefusesFilesOutsideTheListedLogs(string name)
    {
        var alpha = await ServerAsync("alpha");
        await File.WriteAllTextAsync(Path.Combine(alpha.Server, "SpaceEngineersDedicated_1.log"), Line(0, "fine") + "\n");
        var secret = Path.Combine(alpha.Server, "SpaceEngineers-Dedicated.cfg");
        await File.WriteAllTextAsync(secret, "password");
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(alpha.Server, "SpaceEngineersDedicated_link.log"), secret);

        Assert.Equal(404, (await Assert.ThrowsAsync<QuasarOperationException>(() => QueryAsync(new(Owner: "server:alpha", File: name)))).StatusCode);
        Assert.Equal(404, (await Assert.ThrowsAsync<QuasarOperationException>(() => ExportAsync(new(Owner: "server:alpha", File: name)))).StatusCode);
        // A forged position can't name one either: it only ends that log.
        var page = await QueryAsync(new());
        var forged = page.Older with { Positions = [page.Older.Positions[0] with { File = name, Offset = 1000, Ended = false }] };
        Assert.Empty((await QueryAsync(new(Before: forged))).Entries);
    }

    [Fact]
    public async Task ExportsTheFilteredSelectionWithoutLaunchTokens()
    {
        var alpha = await ServerAsync("alpha");
        await File.WriteAllLinesAsync(Path.Combine(alpha.Server, "SpaceEngineersDedicated_1.log"),
            [Line(0, "Environment.CommandLine: ds -loginToken SECRET -github-token ALSO"), Line(1, "ordinary"), Line(2, new string('y', 10_000) + " CommandLine")]);

        var (name, text) = await ExportAsync(new(Owner: "server:alpha", Text: "commandline"));
        Assert.Matches("^quasar-logs-Alpha-[0-9]{8}-[0-9]{6}[.]txt$", name);
        Assert.Contains("# Alpha, containing \"commandline\"", text);
        Assert.Contains("# 2 entries\n", text);
        Assert.Contains($"{new DateTimeOffset(Start).UtcDateTime:yyyy-MM-dd HH:mm:ss.fff}Z Info     [Alpha] [Server log]", text);
        Assert.DoesNotContain("SECRET", text);
        Assert.DoesNotContain("ALSO", text);
        Assert.DoesNotContain("ordinary", text);
        // The page cuts a huge entry, the download has all of it.
        Assert.Contains(new string('y', 10_000), text);
        Assert.InRange((await QueryAsync(new(Text: "yyy"))).Entries[0].Text.Length, 1, 9000);
    }

    [Fact]
    public async Task ShowsClusterLogsOnlyToCallersOfThatCluster()
    {
        await _clusters.CreateAsync(new("test", "Cluster", "http://gateway.test", ""), default);
        _gateway.Events = [new(1, new DateTimeOffset(Start), "node-joined", null, null, "slot-a", null)];
        // What Quasar.Host keeps of the processes it ran on this machine.
        var run = Path.Combine(ClusterLocalHost.DefaultDirectory, "state", "conversions", "x", "runtime", "nodes", "1");
        var gateway = Path.Combine(ClusterLocalHost.DefaultDirectory, "state", "conversions", "x", "runtime", "gateway");
        foreach (var folder in new[] { Path.Combine(run, "data"), Path.Combine(run, "config"), gateway }) Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(run, "data", "SpaceEngineersDedicated_1.log"), Line(1, "node world") + "\n");
        await File.WriteAllTextAsync(Path.Combine(run, "config", "info_1.log"), $"{Start.AddSeconds(2):yyyy-MM-dd HH:mm:ss.ffff} [INFO] (1) node plugin\n");
        await File.WriteAllTextAsync(Path.Combine(gateway, "gateway.log"), "10:00:03 gateway up\n");
        File.SetLastWriteTime(Path.Combine(gateway, "gateway.log"), Start.AddSeconds(3));
        LaunchRecord("launch-records", new { clusterId = "test", slotKey = "slot-a", runDirectory = run });
        LaunchRecord("launch-records", new { clusterId = "other", slotKey = "slot-z", runDirectory = run });
        LaunchRecord("gateway-launch-records", new { clusterId = "test", runRoot = gateway });
        foreach (var slot in new[] { "slot-a", "slot-b" })
        {
            _agents.UpsertHello(new AgentHello
            {
                AgentId = slot, UniqueName = slot, HostId = "host", ClusterMode = true, ClusterId = "test",
                ClusterSlot = slot, ClusterNodeId = slot, ClusterEpoch = 2,
            }, slot, (_, _) => Task.CompletedTask);
            Plugin(_agents.GetAgents().Single(agent => agent.AgentId == slot).TelemetryKey, slot + " says");
        }

        var sources = await ReadAsync<LogSources>("logs.sources", new { });
        Assert.Equal(["Cluster / slot-b"], sources.RemoteNodes);
        Assert.DoesNotContain(sources.Sources, source => source.Node == "slot-z");
        var page = await QueryAsync(new());
        Assert.Equal(
            [("Cluster / Cluster Gateway", "node-joined · slot-a"), ("Cluster / slot-a", "Thread:   1 ->  node world"), ("Cluster / slot-a", "(1) node plugin"),
                ("Cluster / Cluster Gateway", "gateway up"), ("Cluster / slot-b", "[Probe] slot-b says")],
            page.Entries.Select(entry => (entry.Source, entry.Text)));
        Assert.Equal(["[Probe] slot-a says"], (await QueryAsync(new(Owner: "cluster:test", Node: "slot-a", Kind: LogKinds.Plugins))).Entries.Select(entry => entry.Text));

        _gateway.Events = [.. _gateway.Events, new(2, new DateTimeOffset(Start.AddSeconds(9)), "world-saved", null, null, null, null)];
        Assert.Equal(["world-saved"], (await QueryAsync(new(After: page.Newer))).Entries.Select(entry => entry.Text));

        // A Registry that numbers its events anew can't be followed.
        _gateway.Events = [new(1, new DateTimeOffset(Start.AddSeconds(10)), "cluster-recreated", null, null, null, null)];
        page = await QueryAsync(new(Owner: "cluster:test", Kind: LogKinds.Events));
        var ahead = page.Newer! with { Positions = [page.Newer.Positions[0] with { Offset = 40 }] };
        Assert.True((await QueryAsync(new(Owner: "cluster:test", Kind: LogKinds.Events, After: ahead))).Reset);

        // A service principal of another cluster, and a caller without the cluster policy, see none of it.
        var stranger = new ClaimsPrincipal(new ClaimsIdentity([new(QuasarClaimTypes.Provider, QuasarAuthSchemes.ServicePrincipal), new(QuasarClaimTypes.Cluster, "other")], "test"));
        Assert.Empty((await ReadAsync<LogSources>("logs.sources", new { }, stranger)).Sources);
        await Assert.ThrowsAsync<QuasarOperationException>(() => ReadAsync<LogPage>("logs.query", new LogQuery(Owner: "cluster:test"), stranger));
        _policies.Cluster = false;
        Assert.Empty((await QueryAsync(new())).Entries);
    }

    [Fact]
    public async Task KeepsShowingOtherLogsWhenTheRegistryIsDown()
    {
        await _clusters.CreateAsync(new("test", "Cluster", "http://127.0.0.1:1", ""), default);
        var alpha = await ServerAsync("alpha");
        await File.WriteAllTextAsync(Path.Combine(alpha.Server, "SpaceEngineersDedicated_1.log"), Line(0, "fine") + "\n");
        _gateway.Dispose();
        using var broken = new ServiceCollection().AddSingleton(_servers).AddSingleton(_clusters).AddSingleton(_plugins).AddSingleton(_agents)
            .AddSingleton(new ClusterGatewayClient(new HttpClient(new Offline()))).AddSingleton<IAuthorizationService>(_policies).BuildServiceProvider();
        var caller = new QuasarOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")), broken);
        var page = await new CentralLogReader(broken, await CentralLogSources.ListAsync(caller), new()).ReadPageAsync(default);
        Assert.Single(page.Entries);
        Assert.Contains("Cluster Registry is unavailable", Assert.Single(page.Notices));
    }

    private static string Line(int second, string message) => $"{Start.AddSeconds(second):yyyy-MM-dd HH:mm:ss.fff} - Thread:   1 ->  {message}";

    private static async Task<List<LogRecord>> AllAsync(string path)
    {
        await using var reader = await LogFileReader.OpenAsync(path, null, 0, null, default);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path));
        var records = new List<LogRecord>();
        var budget = new LogBudget(long.MaxValue);
        while (await reader.NextAsync(budget, default) is { } record) records.Insert(0, record);
        return records;
    }

    private static string Folder(string name) =>
        Directory.CreateDirectory(Path.Combine(MagnetarPaths.GetQuasarDirectory(), name)).FullName;

    private async Task<(string Server, string Magnetar)> ServerAsync(string name)
    {
        await _servers.UpsertAsync(new DedicatedServerDefinition { UniqueName = name, DisplayName = char.ToUpperInvariant(name[0]) + name[1..], WorldSaveName = "World" });
        var paths = DedicatedServerPathResolver.Resolve(_servers.GetServer(name)!);
        Directory.CreateDirectory(paths.DedicatedServerAppDataPath);
        Directory.CreateDirectory(paths.MagnetarAppDataPath);
        return (paths.DedicatedServerAppDataPath, paths.MagnetarAppDataPath);
    }

    private void Plugin(string key, string message) =>
        _plugins.Append(new PluginLogEntry { UniqueName = key, TimestampUtc = DateTimeOffset.UtcNow, Level = "Info", Plugin = "Probe", Message = message });

    private static void LaunchRecord(string folder, object record)
    {
        var directory = Directory.CreateDirectory(Path.Combine(ClusterLocalHost.DefaultDirectory, "state", folder)).FullName;
        File.WriteAllText(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"), JsonSerializer.Serialize(record));
    }

    private Task<LogPage> QueryAsync(LogQuery query) => ReadAsync<LogPage>("logs.query", query);

    private async Task<T> ReadAsync<T>(string operation, object request, ClaimsPrincipal? user = null)
    {
        await using var stream = await (await OpenAsync(operation, request, user)).OpenAsync(default);
        return (await JsonSerializer.DeserializeAsync<T>(stream, JsonSerializerOptions.Web))!;
    }

    private async Task<(string Name, string Text)> ExportAsync(LogQuery query)
    {
        var read = await OpenAsync("logs.export", query, null);
        using var reader = new StreamReader(await read.OpenAsync(default));
        return (read.FileName!, await reader.ReadToEndAsync());
    }

    private async Task<QuasarRead> OpenAsync(string operation, object request, ClaimsPrincipal? user)
    {
        var registered = _services.GetServices<QuasarOperation>().Single(candidate => candidate.OperationId == operation);
        Assert.Equal([QuasarPolicyNames.CanView], registered.DefaultPolicies);
        Assert.Equal(QuasarAgentAccess.Denied, registered.Metadata.AgentAccess);
        var caller = new QuasarOperationContext(user ?? new ClaimsPrincipal(new ClaimsIdentity("test")), _services);
        return (QuasarRead)(await registered.InvokeAsync(caller, JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web), default))!;
    }

    private sealed class Policies : IAuthorizationService
    {
        internal bool Cluster { get; set; } = true;
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            Task.FromResult(AuthorizationResult.Failed());
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
            Task.FromResult(policyName != QuasarPolicyNames.ClusterQuery || Cluster ? AuthorizationResult.Success() : AuthorizationResult.Failed());
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => throw new HttpRequestException("offline");
    }
}
