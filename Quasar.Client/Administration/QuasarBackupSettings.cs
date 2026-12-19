namespace Quasar.Models;

/// <summary>How often automatic backups are taken.</summary>
public enum BackupFrequency
{
    Hourly,
    Daily,
    Weekly,
}

/// <summary>
/// One automatic-backup rule for a single backup scope.
/// </summary>
public sealed class QuasarBackupRuleSettings
{
    public const int MinRetentionCount = 1;
    public const int MaxRetentionCount = 1000;
    public const int DefaultRetentionCount = 10;

    /// <summary>Whether this rule writes automatic backups.</summary>
    public bool Enabled { get; set; }

    public BackupFrequency Frequency { get; set; } = BackupFrequency.Daily;

    /// <summary>Time-of-day (local) for Daily/Weekly backups. Ignored for Hourly.</summary>
    public TimeOnly TimeOfDay { get; set; } = new(3, 0);

    /// <summary>Day-of-week for Weekly backups. Ignored for Hourly/Daily.</summary>
    public DayOfWeek DayOfWeek { get; set; } = DayOfWeek.Sunday;

    /// <summary>How many of the most-recent automatic backups to retain.</summary>
    public int RetentionCount { get; set; } = DefaultRetentionCount;

    /// <summary>Timestamp of the last automatic backup, used to compute the next due time.</summary>
    public DateTimeOffset? LastBackupUtc { get; set; }

    public QuasarBackupRuleSettings Clone()
    {
        return new QuasarBackupRuleSettings
        {
            Enabled = Enabled,
            Frequency = Frequency,
            TimeOfDay = TimeOfDay,
            DayOfWeek = DayOfWeek,
            RetentionCount = RetentionCount,
            LastBackupUtc = LastBackupUtc,
        };
    }

    /// <summary>Returns a copy with values clamped to their valid ranges.</summary>
    public static QuasarBackupRuleSettings Normalize(QuasarBackupRuleSettings? settings)
    {
        settings ??= new QuasarBackupRuleSettings();

        var retention = settings.RetentionCount;
        if (retention < MinRetentionCount)
            retention = MinRetentionCount;
        else if (retention > MaxRetentionCount)
            retention = MaxRetentionCount;

        return new QuasarBackupRuleSettings
        {
            Enabled = settings.Enabled,
            Frequency = settings.Frequency,
            TimeOfDay = settings.TimeOfDay,
            DayOfWeek = settings.DayOfWeek,
            RetentionCount = retention,
            LastBackupUtc = settings.LastBackupUtc,
        };
    }
}

public sealed class ServerBackupRules
{
    public QuasarBackupRuleSettings Server { get; set; } = new();
    public QuasarBackupRuleSettings World { get; set; } = new();
}

/// <summary>
/// Persistent configuration for the automatic backup scheduler, serialized to
/// <c>backup-settings.json</c> in the Quasar install directory. Each backup scope
/// has its own rule.
/// </summary>
public sealed class QuasarBackupSettings
{
    public const int MinRetentionCount = QuasarBackupRuleSettings.MinRetentionCount;
    public const int MaxRetentionCount = QuasarBackupRuleSettings.MaxRetentionCount;
    public const int DefaultRetentionCount = QuasarBackupRuleSettings.DefaultRetentionCount;
    public const int MinOnlineClusterMiBPerSecond = 1;
    public const int MaxOnlineClusterMiBPerSecond = 4096;
    public const int DefaultOnlineClusterMiBPerSecond = 32;
    public const int MinDeletedClusterRetentionDays = 0;
    public const int MaxDeletedClusterRetentionDays = 3650;
    public const int DefaultDeletedClusterRetentionDays = 7;

    public QuasarBackupRuleSettings Configuration { get; set; } = new();

    public QuasarBackupRuleSettings Server { get; set; } = new();

    public QuasarBackupRuleSettings World { get; set; } = new();

    // Existing installations keep their global rules until a server opts out of the defaults.
    public Dictionary<string, ServerBackupRules> ServerOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How fast a scheduled backup of a running cluster copies its runtime, in MiB/s. The copy competes
    /// with the cluster's own saves for disk bandwidth.
    /// </summary>
    public int OnlineClusterMiBPerSecond { get; set; } = DefaultOnlineClusterMiBPerSecond;

    /// <summary>
    /// Whether a cluster whose daily restart takes its backup also gets the Server rule's scheduled backup while it
    /// runs. Off: the restart backup is the only one, and a failed one is not caught up online.
    /// </summary>
    public bool OnlineClusterBackupsWithRestartBackups { get; set; }

    /// <summary>
    /// How long a deleted cluster's backups, world and Host data stay before Quasar removes them. 0 keeps them forever.
    /// </summary>
    public int DeletedClusterRetentionDays { get; set; } = DefaultDeletedClusterRetentionDays;

    public QuasarBackupSettings Clone() => Normalize(this);

    /// <summary>Returns a copy with values clamped to their valid ranges.</summary>
    public static QuasarBackupSettings Normalize(QuasarBackupSettings? settings)
    {
        settings ??= new QuasarBackupSettings();

        return new QuasarBackupSettings
        {
            Configuration = QuasarBackupRuleSettings.Normalize(settings.Configuration),
            Server = QuasarBackupRuleSettings.Normalize(settings.Server),
            World = QuasarBackupRuleSettings.Normalize(settings.World),
            ServerOverrides = (settings.ServerOverrides ?? [])
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => new ServerBackupRules
                {
                    Server = QuasarBackupRuleSettings.Normalize(pair.Value.Server),
                    World = QuasarBackupRuleSettings.Normalize(pair.Value.World),
                }, StringComparer.OrdinalIgnoreCase),
            OnlineClusterMiBPerSecond = Math.Clamp(
                settings.OnlineClusterMiBPerSecond,
                MinOnlineClusterMiBPerSecond,
                MaxOnlineClusterMiBPerSecond
            ),
            OnlineClusterBackupsWithRestartBackups = settings.OnlineClusterBackupsWithRestartBackups,
            DeletedClusterRetentionDays = Math.Clamp(
                settings.DeletedClusterRetentionDays,
                MinDeletedClusterRetentionDays,
                MaxDeletedClusterRetentionDays
            ),
        };
    }

    public QuasarBackupRuleSettings GetRule(QuasarBackupKind kind, string? server = null)
    {
        var rules = server is null ? null : ServerOverrides.GetValueOrDefault(server);
        return kind switch
        {
            QuasarBackupKind.Server => rules?.Server ?? Server,
            QuasarBackupKind.World => rules?.World ?? World,
            _ => Configuration,
        };
    }
}
