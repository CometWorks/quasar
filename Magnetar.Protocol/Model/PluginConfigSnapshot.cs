using System.Collections.Generic;

namespace Magnetar.Protocol.Model;

/// <summary>
/// The set of configurable plugins reported by a single agent. Keyed by
/// <see cref="AgentId"/> on the Quasar side so editors can be matched to the
/// server they came from.
/// </summary>
public class PluginConfigSnapshot
{
    public string AgentId { get; set; } = string.Empty;

    /// <summary>Identifies this run of the server process. Empty from an agent that sends no
    /// <see cref="PluginConfigUpdateResult"/>.</summary>
    public string RunId { get; set; } = string.Empty;

    /// <summary>False while plugins may still be initializing, so a missing plugin means nothing yet.
    /// Older agents omit it.</summary>
    public bool? Complete { get; set; }

    public List<PluginConfigData> Plugins { get; set; } = new();
}
