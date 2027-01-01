using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.Authorization;
using Quasar.Client.Fleet;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;
using Quasar.Services.PluginSdk;

namespace Quasar.Services.CentralLogs;

/// <summary>A source the caller may read. Requests name sources and files of this list, never paths.</summary>
internal sealed record CentralLogSource(LogSource Info, string Label, FileInfo[] Files, string? TelemetryKey = null, ClusterDefinition? Cluster = null)
{
    public string Id => Info.Id;
    public string Kind => Info.Kind;
    public bool HasFiles => TelemetryKey is null && Kind != LogKinds.Events;
}

/// <summary>
/// Lists the logs a caller may see: every standalone server's log files and plugin log entries, and for
/// each cluster in the caller's scope the Registry events, the nodes' plugin log entries and, for nodes
/// and Gateways that the local Host runs on this machine, their log files.
/// </summary>
internal static class CentralLogSources
{
    internal const string GatewayNode = "Cluster Gateway";
    private const int FilesPerSource = 100;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<CentralLogSource[]> ListAsync(QuasarOperationContext caller)
    {
        var logs = caller.Services.GetRequiredService<PluginLogStream>();
        var sources = new List<CentralLogSource>();
        foreach (var server in caller.Services.GetRequiredService<DedicatedServerCatalog>().GetServers())
        {
            var paths = DedicatedServerPathResolver.Resolve(server);
            var name = string.IsNullOrWhiteSpace(server.DisplayName) ? server.UniqueName : server.DisplayName;
            void Add(string kind, FileInfo[] files, string? telemetryKey = null)
            {
                if (files.Length == 0 && telemetryKey is null) return;
                var owner = "server:" + server.UniqueName;
                sources.Add(new(new($"{owner}|{kind}", owner, name, false, null, kind, Options(files)), name, files, telemetryKey));
            }
            Add(LogKinds.Server, Files(paths.DedicatedServerAppDataPath, "SpaceEngineersDedicated*.log"));
            Add(LogKinds.Magnetar, Files(paths.MagnetarAppDataPath, "info*.log"));
            if (logs.GetNumberedEntries(server.UniqueName).Last > 0) Add(LogKinds.Plugins, [], server.UniqueName);
        }

        if (caller.Services.GetService<ClusterCatalog>() is not { } catalog
            || !(await caller.Services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(caller.User, null, QuasarPolicyNames.ClusterQuery)).Succeeded)
            return [.. sources];
        var clusters = catalog.GetClusters().Where(cluster => caller.User.CanQueryCluster(cluster.UniqueName)).ToArray();
        if (clusters.Length == 0) return [.. sources];
        var nodes = LaunchRecords("launch-records");
        var gateways = LaunchRecords("gateway-launch-records");
        var relays = LaunchRecords("relay-launch-records");
        var agents = caller.Services.GetRequiredService<AgentRegistry>().GetAgents().Where(agent => agent.IsCluster && agent.ClusterSlot.Length > 0).ToArray();
        foreach (var cluster in clusters)
        {
            var name = string.IsNullOrWhiteSpace(cluster.DisplayName) ? cluster.UniqueName : cluster.DisplayName;
            var owner = "cluster:" + cluster.UniqueName;
            bool Mine(string clusterId) => clusterId.Equals(cluster.UniqueName, StringComparison.OrdinalIgnoreCase);
            void Add(string node, string kind, FileInfo[] files, string? telemetryKey = null)
            {
                if (files.Length == 0 && telemetryKey is null && kind != LogKinds.Events) return;
                sources.Add(new(new($"{owner}|{telemetryKey ?? node}|{kind}", owner, name, true, node, kind, Options(files)),
                    $"{name} / {node}", files, telemetryKey, cluster));
            }
            if (!string.IsNullOrWhiteSpace(cluster.GatewayUrl)) Add(GatewayNode, LogKinds.Events, []);
            foreach (var (records, kind) in new[] { (gateways, LogKinds.Gateway), (relays, LogKinds.Relay) })
                if (records.FirstOrDefault(record => Mine(record.ClusterId)) is { RunRoot: { } root })
                    Add(GatewayNode, kind, Files(root, kind + ".log*"));
            foreach (var node in nodes.Where(record => Mine(record.ClusterId) && record is { SlotKey: not null, RunDirectory: not null })
                .OrderBy(record => record.SlotKey, StringComparer.OrdinalIgnoreCase))
            {
                // The release starts each node with -path <run>/data and -config <run>/config.
                Add(node.SlotKey!, LogKinds.Server, Files(Path.Combine(node.RunDirectory!, "data"), "SpaceEngineersDedicated*.log"));
                Add(node.SlotKey!, LogKinds.Magnetar, Files(Path.Combine(node.RunDirectory!, "config"), "info*.log"));
            }
            // A replaced node keeps the log of its own process, listed under the same slot.
            foreach (var agent in agents.Where(agent => Mine(agent.ClusterId)).DistinctBy(agent => agent.TelemetryKey)
                .OrderBy(agent => agent.ClusterSlot, StringComparer.OrdinalIgnoreCase).ThenBy(agent => agent.ClusterEpoch))
                if (logs.GetNumberedEntries(agent.TelemetryKey).Last > 0)
                    Add(agent.ClusterSlot, LogKinds.Plugins, [], agent.TelemetryKey);
        }
        return [.. sources];
    }

    /// <summary>The cluster nodes that have no log files here: another machine runs them.</summary>
    internal static string[] RemoteNodes(IReadOnlyCollection<CentralLogSource> sources) =>
        [.. sources.Where(source => source.Kind == LogKinds.Plugins && source.Info.Cluster && !HasNodeFiles(sources, source))
            .Select(source => source.Label).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The sources of a query. Without a kind, a server's plugin lines come from Magnetar's log, which has them too.</summary>
    internal static CentralLogSource[] Select(IReadOnlyCollection<CentralLogSource> sources, LogQuery query)
    {
        static bool Matches(string? wanted, string? value) => string.IsNullOrEmpty(wanted) || string.Equals(wanted, value, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(query.Owner) && !sources.Any(source => Matches(query.Owner, source.Info.Owner)))
            throw new QuasarOperationException(404, "This server or cluster has no logs, or no longer exists.");
        var selected = sources.Where(source => Matches(query.Owner, source.Info.Owner) && Matches(query.Node, source.Info.Node)
            && Matches(query.Kind, source.Kind)
            && (!string.IsNullOrEmpty(query.Kind) || source.Kind != LogKinds.Plugins || !HasNodeFiles(sources, source)));
        if (string.IsNullOrEmpty(query.File)) return [.. selected];
        // Compared with the names of the listed files, so a path can't reach anything else.
        var chosen = selected.Select(source => source with { Files = [.. source.Files.Where(file => file.Name.Equals(query.File, StringComparison.Ordinal))] })
            .Where(source => source.Files.Length > 0).ToArray();
        return chosen.Length > 0 ? chosen : throw new QuasarOperationException(404, "The selected log file no longer exists.");
    }

    private static bool HasNodeFiles(IEnumerable<CentralLogSource> sources, CentralLogSource source) => sources.Any(other =>
        other.Kind == LogKinds.Magnetar && other.Info.Owner == source.Info.Owner
        && string.Equals(other.Info.Node, source.Info.Node, StringComparison.OrdinalIgnoreCase));

    private static LogFileOption[] Options(FileInfo[] files) =>
        [.. files.Select(file => new LogFileOption(file.Name, file.Length, new(file.LastWriteTimeUtc, TimeSpan.Zero)))];

    /// <summary>A folder's log files, newest first. Links are left out, as in the server console.</summary>
    private static FileInfo[] Files(string directory, string pattern)
    {
        try
        {
            return !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory) ? []
                : [.. new DirectoryInfo(directory).EnumerateFiles(pattern).Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    .OrderByDescending(file => file.LastWriteTimeUtc).ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(FilesPerSource)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    // Quasar.Host's own records (LaunchRecord, GatewayLaunchRecord) of the processes it ran on this machine.
    private sealed record LaunchRecord(string ClusterId, string? SlotKey, string? RunDirectory, string? RunRoot);

    private static LaunchRecord[] LaunchRecords(string folder)
    {
        var records = new List<LaunchRecord>();
        try
        {
            var directory = Path.Combine(ClusterLocalHost.DefaultDirectory, "state", folder);
            if (!Directory.Exists(directory)) return [];
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
                try
                {
                    if (JsonSerializer.Deserialize<LaunchRecord>(File.ReadAllBytes(path), Json) is { ClusterId: not null } record) records.Add(record);
                }
                catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return [.. records];
    }
}
