namespace Quasar.Services.Discord;

public sealed record DiscordTarget(string UniqueName, string Name, string DisplayName, bool IsCluster);
public sealed record DiscordDashboardState(bool CanManage, DiscordTarget[] Targets, string Settings, string? TemplatePath, DeathMessagesConfig? Templates, DiscordBotStatusSnapshot BotStatus, bool CanLinkDiscord = false, string? LinkSteamId = null);
public sealed record DiscordSettingsSave(string Settings, string? BotToken, bool ClearToken);
public sealed record DiscordPresencePreview(string Status, string? Activity, string ActivityType);
public sealed record DiscordLogExcerpt(string Path, bool Missing, bool Truncated, string Text);
public sealed record DiscordManagedConnect(string PanelName);
/// <summary>A server verification in progress for the CometWorks bot: the link to open, or why the last one ended.</summary>
public sealed record DiscordManagedState(string? VerifyUrl, DateTimeOffset? ExpiresAt, string? Problem);

public sealed class DiscordBotStatusSnapshot
{
    public bool Enabled { get; init; }

    public bool TokenConfigured { get; init; }

    public bool GuildConfigured { get; init; }

    public bool IsRunning { get; init; }

    public string StateText { get; init; } = string.Empty;

    public string LastError { get; init; } = string.Empty;

    /// <summary>The bot holds a live gateway connection to Discord.</summary>
    public bool Connected { get; init; }

    /// <summary>Setup or connection problems an admin has to fix, most important first. Empty when healthy or disabled.</summary>
    public string[] Problems { get; init; } = [];
}
