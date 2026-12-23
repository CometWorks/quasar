namespace Quasar.Services.Updates;

/// <summary>Account-wide choices shared by the notification panel, bell and browser push.</summary>
public sealed record NotificationPreferences
{
    public bool Updates { get; set; } = true;
    public bool UiPluginUpdates { get; set; }
    public bool Crashes { get; set; }
    public bool HealthRestarts { get; set; }
    // On by default: Quasar has stopped acting on its own and only an admin can resolve it.
    public bool NeedsAttention { get; set; } = true;
    public bool LowSimSpeed { get; set; }
    public float SimSpeedThreshold { get; set; } = 0.8f;
    public bool HighCpu { get; set; }
    public float CpuThreshold { get; set; } = 200;
    public bool HighMemory { get; set; }
    public long MemoryThresholdMb { get; set; } = 8192;
    public bool UnsavedWorld { get; set; }
    public int UnsavedThresholdMinutes { get; set; } = 15;
    public int SustainedSeconds { get; set; } = 30;
    public int CooldownSeconds { get; set; } = 300;
    public bool Recoveries { get; set; }
    public WorkshopDependencyPreference[]? WorkshopDependencies { get; set; }

    public void Validate()
    {
        if (!float.IsFinite(SimSpeedThreshold) || SimSpeedThreshold is <= 0 or > 1
            || !float.IsFinite(CpuThreshold) || CpuThreshold is <= 0 or > 100000
            || MemoryThresholdMb is < 1 or > 1048576
            || UnsavedThresholdMinutes is < 1 or > 10080
            || SustainedSeconds is < 5 or > 3600 || CooldownSeconds is < 30 or > 86400)
            throw new InvalidDataException("Check notification thresholds: sim speed 0–1 (exclusive of 0), CPU 0–100,000% (exclusive of 0), memory 1–1,048,576 MB, unsaved time 1–10,080 minutes, duration 5–3,600 seconds, cooldown 30–86,400 seconds.");

        var servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var watch in WorkshopDependencies ?? [])
        {
            if (watch is null || string.IsNullOrWhiteSpace(watch.ServerId) || !servers.Add(watch.ServerId)
                || watch.IntervalSeconds is < WorkshopDependencyPreference.MinIntervalSeconds or > WorkshopDependencyPreference.MaxIntervalSeconds)
                throw new InvalidDataException("Select each server once and set a Workshop check interval between 15 and 86,400 seconds.");
        }
    }
}

public sealed record WorkshopDependencyPreference(string ServerId, bool Enabled, int IntervalSeconds)
{
    public const int DefaultIntervalSeconds = 15;
    public const int MinIntervalSeconds = 15;
    public const int MaxIntervalSeconds = 86400;
}

internal sealed record WorkshopDependencyServer(string UniqueName, string DisplayName, string Kind);
