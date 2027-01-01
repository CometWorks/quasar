namespace Quasar.Client.Fleet;

public sealed record AgentPlugin(string Id, string Name);
public sealed record ConfigAgent(string Id, string ConnectionId, string Name, string HostName, AgentPlugin[] Plugins, string UniqueName = "");
public sealed record ClusterPlugin(string PluginId, string ConfigType, string Name);
/// <summary>A deployed cluster, listed once for all its nodes. Its plugin configuration is staged and applied from Maintenance.</summary>
public sealed record ConfigCluster(string UniqueName, string Name, int ConnectedNodes, bool CanEdit, string? Revision, ClusterPlugin[] Plugins);
public sealed record LivePlugins(ConfigAgent[] Agents, ConfigCluster[] Clusters, bool CanEdit, long ConfigRevision, long LogRevision);
public sealed record PluginSelection(string AgentId, string ConnectionId, string PluginId);
/// <summary>One search on a <c>[Lookup]</c> config field of a live plugin, answered by the running server.</summary>
public sealed record PluginLookupRequest(string AgentId, string ConnectionId, string PluginId, string Source, string Query, int Limit);
public sealed record PluginLookupItem(string Value, string? Caption, string? Detail);
public sealed record PluginLookupResult(PluginLookupItem[] Items);
public sealed record PluginLogRequest(string Server, string Plugin, string Level, string Text, string Range, int Limit,
    int Page, int PageSize, string? Sort, bool Descending);
public sealed record PluginLogLine(DateTimeOffset TimestampUtc, string Server, string Level, string Plugin, string Message, string? Exception);
public sealed record PluginLogResult(PluginLogLine[] Lines, int Total, ConversionDestination[] Servers, string[] Plugins);
