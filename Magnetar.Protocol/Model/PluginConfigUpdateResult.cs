namespace Magnetar.Protocol.Model;

/// <summary>The agent's answer to a <see cref="PluginConfigUpdateRequest"/>. Never contains configuration values.</summary>
public class PluginConfigUpdateResult
{
    public string RequestId { get; set; } = string.Empty;

    public string PluginId { get; set; } = string.Empty;

    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;
}
