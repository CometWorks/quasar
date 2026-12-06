namespace Magnetar.Protocol.Model;

/// <summary>
/// Payload of a <see cref="CompanionPluginRequest"/> whose operation is
/// <see cref="Operation"/>: one search on a <c>[Lookup]</c> source of a plugin's
/// PluginSdk config. The agent answers it itself from the SDK's
/// <c>ConfigLookups</c> registry, so the plugin needs no companion handler.
/// The response payload is <c>{"items":[{"value","caption","detail"}]}</c>.
/// </summary>
public class ConfigLookupRequest
{
    /// <summary>Companion operation name the agent reserves for config lookups.</summary>
    public const string Operation = "quasar.config.lookup";

    /// <summary>Full name of the config type; empty selects the plugin's main config.</summary>
    public string ConfigType { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string Query { get; set; } = string.Empty;

    public int Limit { get; set; } = 50;
}
