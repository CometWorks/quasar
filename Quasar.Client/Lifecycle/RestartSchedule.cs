using System.Text.Json.Serialization;

namespace Quasar.Models;

/// <summary>What a restart schedule restarts. Only clusters have one: the API refuses a standalone server.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RestartTargetKind>))]
public enum RestartTargetKind
{
    Server,
    Cluster,
}

/// <summary>
/// A daily restart of one cluster: reminders in game chat, a clean stop, and a start that waits
/// for an earliest time of day and for the network. Stored in <c>restart-schedules.json</c>.
/// </summary>
public sealed class RestartSchedule
{
    public const string DefaultReminderTemplate =
        "Daily server restart in {in}. Back at about {back}, in ~{backIn}.";
    public const string DefaultShutdownTemplate =
        "Daily server restart now. Your progress is saved. Back at about {back}, in ~{backIn}.";
    public const int DefaultExpectedStartupSeconds = 300;
    public const int MaxReminders = 12;
    public const int MaxTemplateLength = 400;
    public const int MaxNetworkTargets = 8;

    public bool Enabled { get; set; }

    /// <summary>Check the cluster release, mods and plugins during the scheduled stop.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Move this cluster's automatic backups into the clean stop.</summary>
    public bool BackupBeforeStart { get; set; }

    public const int DefaultBackupTimeoutMinutes = 60;

    /// <summary>A restart backup still running after this long is cancelled and counts as failed, so the cluster starts.</summary>
    public int BackupTimeoutMinutes { get; set; } = DefaultBackupTimeoutMinutes;

    /// <summary>When the stop starts, in <see cref="TimeZone"/>. Seconds are honored, which tests use.</summary>
    public TimeOnly TimeOfDay { get; set; } = new(3, 55);

    /// <summary>IANA time zone, such as Europe/Stockholm. Empty is the time zone of the Quasar machine.</summary>
    public string TimeZone { get; set; } = string.Empty;

    /// <summary>Minutes before the stop at which the players are reminded. Fractions are allowed (0.5 is 30 s).</summary>
    public double[] ReminderMinutes { get; set; } = [10, 5, 2, 1];

    /// <summary>The reminder text. Placeholders: {in} time left until the stop, {back} expected time back,
    /// {backIn} time until then.</summary>
    public string ReminderTemplate { get; set; } = DefaultReminderTemplate;

    /// <summary>The text sent when the stop starts. Same placeholders as <see cref="ReminderTemplate"/>.</summary>
    public string ShutdownTemplate { get; set; } = DefaultShutdownTemplate;

    /// <summary>The first time of day after the stop at which the cluster may start. Null removes the time restriction.</summary>
    public TimeOnly? EarliestStart { get; set; }

    /// <summary>
    /// The start waits until each of these answers: <c>gateway</c> for the default gateway, a host name or address
    /// for a ping, <c>host:port</c> for a TCP connect. Empty skips the check.
    /// </summary>
    public string[] NetworkCheck { get; set; } = [];

    /// <summary>How long the network check must keep passing before the start.</summary>
    public int NetworkStableSeconds { get; set; } = 30;

    /// <summary>The startup time the reminders promise until Quasar has measured a start.</summary>
    public int ExpectedStartupSeconds { get; set; } = DefaultExpectedStartupSeconds;

    /// <summary>
    /// How long a whole scheduled restart takes, from the scheduled stop until it serves again, backup and updates
    /// included. The messages promise it until Quasar has measured a restart. Null leaves the promise to the stop
    /// and start times.
    /// </summary>
    public int? ExpectedRestartSeconds { get; set; }

    public RestartSchedule Clone() =>
        new()
        {
            Enabled = Enabled,
            AutoUpdate = AutoUpdate,
            BackupBeforeStart = BackupBeforeStart,
            BackupTimeoutMinutes = BackupTimeoutMinutes,
            TimeOfDay = TimeOfDay,
            TimeZone = TimeZone,
            ReminderMinutes = [.. ReminderMinutes],
            ReminderTemplate = ReminderTemplate,
            ShutdownTemplate = ShutdownTemplate,
            EarliestStart = EarliestStart,
            NetworkCheck = [.. NetworkCheck],
            NetworkStableSeconds = NetworkStableSeconds,
            ExpectedStartupSeconds = ExpectedStartupSeconds,
            ExpectedRestartSeconds = ExpectedRestartSeconds,
        };

    /// <summary>The first problem with these settings, or null when they are valid.</summary>
    public string? Validate()
    {
        if (ResolveTimeZone(TimeZone) is null)
            return $"Unknown time zone '{TimeZone}'. Use an IANA name such as Europe/Stockholm.";
        if (ReminderMinutes is null || ReminderMinutes.Length > MaxReminders)
            return $"At most {MaxReminders} reminders.";
        if (
            ReminderMinutes.Any(minutes =>
                !double.IsFinite(minutes) || minutes <= 0 || minutes > 24 * 60
            )
        )
            return "Reminder minutes must be above 0 and at most a day.";
        if (
            string.IsNullOrWhiteSpace(ShutdownTemplate)
            || ReminderMinutes.Length > 0 && string.IsNullOrWhiteSpace(ReminderTemplate)
        )
            return "The messages must not be empty.";
        if (
            ReminderTemplate?.Length > MaxTemplateLength
            || ShutdownTemplate.Length > MaxTemplateLength
        )
            return $"Messages are limited to {MaxTemplateLength} characters.";
        if (NetworkCheck is null || NetworkCheck.Length > MaxNetworkTargets)
            return $"At most {MaxNetworkTargets} network check targets.";
        if (NetworkStableSeconds is < 0 or > 3600)
            return "The network must be stable for 0 to 3600 seconds.";
        if (BackupTimeoutMinutes is < 1 or > 24 * 60)
            return "The restart backup timeout must be 1 to 1440 minutes.";
        if (ExpectedStartupSeconds is < 0 or > 24 * 3600)
            return "The expected startup time must be 0 to 86400 seconds.";
        if (ExpectedRestartSeconds is < 0 or > 24 * 3600)
            return "The expected restart time must be 0 to 86400 seconds.";
        return null;
    }

    /// <summary>A copy with trimmed text and reminders sorted earliest first, without duplicates.</summary>
    public RestartSchedule Normalize()
    {
        var copy = Clone();
        copy.TimeZone = (TimeZone ?? string.Empty).Trim();
        copy.ReminderMinutes =
        [
            .. (ReminderMinutes ?? []).Distinct().OrderByDescending(minutes => minutes),
        ];
        copy.ReminderTemplate = (ReminderTemplate ?? string.Empty).Trim();
        copy.ShutdownTemplate = (ShutdownTemplate ?? string.Empty).Trim();
        copy.NetworkCheck =
        [
            .. (NetworkCheck ?? [])
                .Select(target => target?.Trim() ?? string.Empty)
                .Where(target => target.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        return copy;
    }

    /// <summary>The time zone of an IANA (or Windows) id; empty is the local zone. Null when unknown.</summary>
    public static TimeZoneInfo? ResolveTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return TimeZoneInfo.Local;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
        }
        catch (Exception error)
            when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }
}

/// <summary>Where a restart run is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RestartRunPhase>))]
public enum RestartRunPhase
{
    /// <summary>Reminding the players until the stop is due.</summary>
    Countdown,

    /// <summary>The stop was requested; waiting for the clean stop.</summary>
    Stopping,

    /// <summary>Stopped cleanly; waiting for the earliest start time and the network.</summary>
    Waiting,

    /// <summary>The start was requested; waiting until it serves again.</summary>
    Starting,
}

/// <summary>The restart in progress, persisted so a Quasar restart resumes it.</summary>
public sealed class RestartRun
{
    /// <summary>The scheduled stop.</summary>
    public DateTimeOffset StopAtUtc { get; set; }

    public RestartRunPhase Phase { get; set; }

    /// <summary>The reminders already sent, in minutes before the stop.</summary>
    public List<double> Reminded { get; set; } = [];

    /// <summary>The start happens at this time at the earliest.</summary>
    public DateTimeOffset? EarliestStartUtc { get; set; }

    /// <summary>What the messages promised.</summary>
    public DateTimeOffset BackAtUtc { get; set; }

    /// <summary>When the stop first waited for a backup; such a stop may go up to the hold limit late.</summary>
    public DateTimeOffset? HeldUtc { get; set; }

    public DateTimeOffset? StopRequestedUtc { get; set; }

    public DateTimeOffset? StoppedUtc { get; set; }

    public DateTimeOffset? StartRequestedUtc { get; set; }

    /// <summary>Saved before submitting maintenance. The job and durable update share this id.</summary>
    public Guid? BackupId { get; set; }

    public DateTimeOffset? BackupStartedUtc { get; set; }

    public bool? BackupSucceeded { get; set; }

    public Guid? UpdateId { get; set; }

    public string? UpdateMessage { get; set; }

    /// <summary>Since when the network check has passed without a break.</summary>
    public DateTimeOffset? NetworkUpSinceUtc { get; set; }

    public string Message { get; set; } = string.Empty;
}

/// <summary>A finished or skipped restart run.</summary>
public sealed record RestartRunResult(
    DateTimeOffset StopAtUtc,
    DateTimeOffset FinishedUtc,
    bool Success,
    string Message,
    DateTimeOffset? StoppedUtc = null,
    DateTimeOffset? StartRequestedUtc = null,
    DateTimeOffset? BackAtUtc = null
);

/// <summary>One cluster's schedule and what Quasar keeps for it.</summary>
public sealed class RestartScheduleEntry
{
    public RestartTargetKind Kind { get; set; }

    public string UniqueName { get; set; } = string.Empty;

    public RestartSchedule Schedule { get; set; } = new();

    /// <summary>The restart in progress, if any.</summary>
    public RestartRun? Run { get; set; }

    /// <summary>The stop of the latest run that began or was skipped, so each one runs once.</summary>
    public DateTimeOffset? LastStopAtUtc { get; set; }

    public DateTimeOffset? BackupFailedAtUtc { get; set; }

    public RestartRunResult? LastResult { get; set; }

    /// <summary>Measured starts in seconds, newest last: from the start request until it serves.</summary>
    public List<double> StartSeconds { get; set; } = [];

    /// <summary>Measured stops in seconds, newest last: from the stop request until it is cleanly down.</summary>
    public List<double> StopSeconds { get; set; } = [];

    /// <summary>Measured scheduled restarts in seconds, newest last: from the scheduled stop until it serves again,
    /// backup and updates included.</summary>
    public List<double> RestartSeconds { get; set; } = [];
}

/// <summary>A target's schedule as the UI and the API see it.</summary>
public sealed record RestartScheduleView(
    RestartTargetKind Kind,
    string UniqueName,
    RestartSchedule Schedule,
    DateTimeOffset? NextStopUtc,
    DateTimeOffset? NextBackUtc,
    int ExpectedStartupSeconds,
    int ExpectedStopSeconds,
    int MeasuredStarts,
    RestartRun? Run,
    RestartRunResult? LastResult,
    string TimeZoneId,
    int? ExpectedRestartSeconds = null,
    int MeasuredRestarts = 0
);
