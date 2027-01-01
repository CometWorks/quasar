using System.Collections.Generic;
using Magnetar.Protocol.Model;

namespace Magnetar.Protocol.Transport;

public class AgentWireMessage
{
    public string Kind { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    public AgentHello? Hello { get; set; }

    public AgentSnapshot? Snapshot { get; set; }

    /// <summary>With the first snapshot of a connection: the chart metrics the agent recorded before it, oldest
    /// first, so Quasar can fill in what it missed while the agent had no connection.</summary>
    public List<MetricsBacklogEntry>? MetricsBacklog { get; set; }

    public ServerCommandEnvelope? Command { get; set; }

    public ServerCommandResult? CommandResult { get; set; }

    public PluginConfigSnapshot? PluginConfigSnapshot { get; set; }

    public PluginConfigUpdateRequest? PluginConfigUpdateRequest { get; set; }

    public PluginConfigUpdateResult? PluginConfigUpdateResult { get; set; }

    public PluginLogBatch? PluginLogs { get; set; }

    public PlayerRequest? PlayerRequest { get; set; }

    public List<ChatCommandInfo>? ChatCommands { get; set; }
}
