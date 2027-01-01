namespace Quasar.Client.Fleet;

public sealed record AgentPlugin(string Id, string Name);
public sealed record ConfigAgent(string Id, string ConnectionId, string Name, string HostName, AgentPlugin[] Plugins, string UniqueName);
/// <summary>A standalone server whose agent is not connected, with the plugins whose configuration its last run reported.</summary>
public sealed record StoppedConfigServer(string UniqueName, string Name, bool Active, DateTimeOffset? CapturedAtUtc, AgentPlugin[] Plugins);
/// <summary>Settings saved for a stopped server: pending until the next start applied them, then the result.
/// Option names and values are only filled in for users who may edit configuration.</summary>
public sealed record PluginConfigEditStatus(string Server, string PluginId, string Name, bool Pending, string[] Options, string? Error,
    PluginConfigReplacedValue[] Replaced, string[] Kept, string[] Skipped);
public sealed record PluginConfigReplacedValue(string Option, string ValueJson);
public sealed record StoppedPluginSelection(string UniqueName, string PluginId);
public sealed record StoppedPluginSave(string UniqueName, string PluginId, string Revision);
public sealed record StoppedPluginConfig(string Revision, System.Text.Json.JsonElement Config);
public sealed record ClusterPlugin(string PluginId, string ConfigType, string Name);
/// <summary>A deployed cluster, listed once for all its nodes. Its plugin configuration is staged and applied from Maintenance.</summary>
public sealed record ConfigCluster(string UniqueName, string Name, int ConnectedNodes, bool CanEdit, string? Revision, ClusterPlugin[] Plugins);
public sealed record LivePlugins(ConfigAgent[] Agents, ConfigCluster[] Clusters, bool CanEdit, long ConfigRevision, long LogRevision,
    StoppedConfigServer[] Stopped, PluginConfigEditStatus[] Edits);
public sealed record PluginSelection(string AgentId, string ConnectionId, string PluginId);
/// <summary>One search on a <c>[Lookup]</c> config field of a live plugin, answered by the running server.</summary>
public sealed record PluginLookupRequest(string AgentId, string ConnectionId, string PluginId, string Source, string Query, int Limit);
public sealed record PluginLookupItem(string Value, string? Caption, string? Detail);
public sealed record PluginLookupResult(PluginLookupItem[] Items);
public sealed record PluginLogRequest(string Server, string Plugin, string Level, string Text, string Range, int Limit,
    int Page, int PageSize, string? Sort, bool Descending);
public sealed record PluginLogLine(DateTimeOffset TimestampUtc, string Server, string Level, string Plugin, string Message, string? Exception);
public sealed record PluginLogResult(PluginLogLine[] Lines, int Total, ConversionDestination[] Servers, string[] Plugins);
