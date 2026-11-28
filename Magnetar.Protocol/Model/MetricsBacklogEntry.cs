using System;

namespace Magnetar.Protocol.Model;

/// <summary>The chart metrics of one moment the agent recorded and Quasar may have missed.</summary>
public class MetricsBacklogEntry
{
    public DateTimeOffset CapturedAtUtc { get; set; }

    public ServerMetrics Metrics { get; set; } = new();
}
