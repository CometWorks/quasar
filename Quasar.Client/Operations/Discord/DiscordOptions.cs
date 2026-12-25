using System.Text.Json.Serialization;

namespace Quasar.Services.Discord;

[JsonConverter(typeof(JsonStringEnumConverter<DiscordBotMode>))]
public enum DiscordBotMode
{
    /// <summary>The installation's own Discord application and bot token.</summary>
    OwnBot,
    /// <summary>The CometWorks bot through Nebula, with this installation's credential and its verified server.</summary>
    Managed,
}

public sealed class DiscordOptions
{
    public const string DefaultManagedUrl = "https://bot.se-servers.net";

    public const int MaxBioLength = 190;

    public DiscordBotMode Mode { get; set; }

    public string BotToken { get; set; } = string.Empty;

    /// <summary>Managed mode: this installation's Nebula credential, used as the bot token. Stored protected.</summary>
    public string ManagedCredential { get; set; } = string.Empty;

    /// <summary>Managed mode: Nebula's address, serving the bot's REST and gateway and server verification.</summary>
    public string ManagedUrl { get; set; } = DefaultManagedUrl;

    /// <summary>Managed mode: the server Nebula verified for this installation. In managed mode it is the guild ID.</summary>
    public ulong ManagedGuildId { get; set; }

    /// <summary>Managed mode: the verified server's name, for display.</summary>
    public string ManagedGuildName { get; set; } = string.Empty;

    /// <summary>Bio in the connected server. Null uses the generated status, empty explicitly clears it.</summary>
    public string? ManagedBio { get; set; }

    /// <summary>The token the bot logs in with in this mode.</summary>
    [JsonIgnore]
    public string ActiveToken => Mode == DiscordBotMode.Managed ? ManagedCredential : BotToken;

    public ulong GuildId { get; set; }

    public bool Enabled { get; set; }

    public bool UseProxy { get; set; } = true;
    public bool TrackMembers { get; set; }

    public DiscordPresenceOptions Presence { get; set; } = new();

    public List<DiscordServerOptions> Servers { get; set; } = [];

    public DiscordOptions Clone()
    {
        return new DiscordOptions
        {
            Mode = Mode,
            BotToken = BotToken,
            ManagedCredential = ManagedCredential,
            ManagedUrl = ManagedUrl,
            ManagedGuildId = ManagedGuildId,
            ManagedGuildName = ManagedGuildName,
            ManagedBio = ManagedBio,
            GuildId = GuildId,
            Enabled = Enabled,
            UseProxy = UseProxy,
            TrackMembers = TrackMembers,
            Presence = DiscordPresenceOptions.Normalize(Presence),
            Servers = Servers.Select(server => server.Clone()).ToList(),
        };
    }

    public static DiscordOptions Normalize(DiscordOptions? options)
    {
        options ??= new DiscordOptions();
        var mode = Enum.IsDefined(options.Mode) ? options.Mode : DiscordBotMode.OwnBot;

        return new DiscordOptions
        {
            Mode = mode,
            BotToken = options.BotToken?.Trim() ?? string.Empty,
            ManagedCredential = options.ManagedCredential?.Trim() ?? string.Empty,
            ManagedUrl = NormalizeManagedUrl(options.ManagedUrl),
            ManagedGuildId = options.ManagedGuildId,
            ManagedGuildName = options.ManagedGuildName?.Trim() ?? string.Empty,
            ManagedBio = NormalizeBio(options.ManagedBio),
            // The CometWorks bot serves only the server Nebula verified.
            GuildId = mode == DiscordBotMode.Managed ? options.ManagedGuildId : options.GuildId,
            Enabled = options.Enabled,
            UseProxy = options.UseProxy,
            TrackMembers = options.TrackMembers,
            Presence = DiscordPresenceOptions.Normalize(options.Presence),
            Servers = (options.Servers ?? [])
                .Select(DiscordServerOptions.Normalize)
                .OrderBy(server => server.UniqueName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(server => server.CommandPrefix, StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }

    private static string? NormalizeBio(string? value)
    {
        var bio = value?.Trim();
        if (bio is null || bio.Length <= MaxBioLength) return bio;
        var end = char.IsHighSurrogate(bio[MaxBioLength - 1]) ? MaxBioLength - 1 : MaxBioLength;
        return bio[..end];
    }

    /// <summary>An http(s) address without a path, or the CometWorks default.</summary>
    internal static string NormalizeManagedUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.GetLeftPart(UriPartial.Authority)
            : DefaultManagedUrl;
}

public sealed class DiscordServerOptions
{
    public bool IsCluster { get; set; }

    [JsonIgnore]
    public string TargetKey => IsCluster ? "cluster:" + UniqueName : UniqueName;

    public string UniqueName { get; set; } = string.Empty;

    public string CommandPrefix { get; set; } = string.Empty;

    public ulong? CommandChannelId { get; set; }

    public ulong? ChatRelayChannelId { get; set; }

    public ulong? StatusChannelId { get; set; }

    public bool EnablePlayerNotifications { get; set; } = true;

    public bool EnableServerNotifications { get; set; } = true;

    public ulong? AdminChannelId { get; set; }

    public List<DiscordFactionChannelOptions> FactionChannels { get; set; } = [];

    public ulong? LogChannelId { get; set; }

    public ulong? AnalyticsChannelId { get; set; }

    public ulong? DeathChannelId { get; set; }

    public ulong? SimSpeedAlertChannelId { get; set; }

    public int LogExportIntervalMinutes { get; set; } = 30;

    public int AnalyticsExportIntervalMinutes { get; set; } = 60;

    public bool EnableChatRelay { get; set; } = true;

    public bool EnableLogExport { get; set; } = true;

    public bool EnableAnalyticsExport { get; set; } = true;

    public bool EnableDeathMessages { get; set; }

    public bool EnableSimSpeedAlerts { get; set; } = true;

    public bool EnableSimSpeedSharpDropAlerts { get; set; } = true;

    public bool EnableSimSpeedSustainedAlerts { get; set; } = true;

    public float SimSpeedSharpDropPreviousMinimum { get; set; } = 0.98f;

    public float SimSpeedSharpDropThreshold { get; set; } = 0.80f;

    public float SimSpeedSharpDropDelta { get; set; } = 0.15f;

    public int SimSpeedSharpDropCooldownSeconds { get; set; } = 120;

    public float SimSpeedSustainedThreshold { get; set; } = 0.90f;

    public int SimSpeedSustainedSeconds { get; set; } = 60;

    public int SimSpeedSustainedCooldownSeconds { get; set; } = 300;

    public string DeathMessageEmotes { get; set; } = "💀,⚔️,🔥,💥,☠️";

    public bool RelayNonCommandMessages { get; set; }

    public DiscordStatusEmbedOptions StatusEmbed { get; set; } = new();

    [JsonIgnore]
    public bool HasCommandBinding => CommandChannelId.HasValue && !string.IsNullOrWhiteSpace(CommandPrefix);

    public DiscordServerOptions Clone()
    {
        return new DiscordServerOptions
        {
            UniqueName = UniqueName,
            IsCluster = IsCluster,
            CommandPrefix = CommandPrefix,
            CommandChannelId = CommandChannelId,
            ChatRelayChannelId = ChatRelayChannelId,
            StatusChannelId = StatusChannelId,
            EnablePlayerNotifications = EnablePlayerNotifications,
            EnableServerNotifications = EnableServerNotifications,
            AdminChannelId = AdminChannelId,
            FactionChannels = FactionChannels.Select(channel => channel.Clone()).ToList(),
            LogChannelId = LogChannelId,
            AnalyticsChannelId = AnalyticsChannelId,
            DeathChannelId = DeathChannelId,
            SimSpeedAlertChannelId = SimSpeedAlertChannelId,
            LogExportIntervalMinutes = LogExportIntervalMinutes,
            AnalyticsExportIntervalMinutes = AnalyticsExportIntervalMinutes,
            EnableChatRelay = EnableChatRelay,
            EnableLogExport = EnableLogExport,
            EnableAnalyticsExport = EnableAnalyticsExport,
            EnableDeathMessages = EnableDeathMessages,
            EnableSimSpeedAlerts = EnableSimSpeedAlerts,
            EnableSimSpeedSharpDropAlerts = EnableSimSpeedSharpDropAlerts,
            EnableSimSpeedSustainedAlerts = EnableSimSpeedSustainedAlerts,
            SimSpeedSharpDropPreviousMinimum = SimSpeedSharpDropPreviousMinimum,
            SimSpeedSharpDropThreshold = SimSpeedSharpDropThreshold,
            SimSpeedSharpDropDelta = SimSpeedSharpDropDelta,
            SimSpeedSharpDropCooldownSeconds = SimSpeedSharpDropCooldownSeconds,
            SimSpeedSustainedThreshold = SimSpeedSustainedThreshold,
            SimSpeedSustainedSeconds = SimSpeedSustainedSeconds,
            SimSpeedSustainedCooldownSeconds = SimSpeedSustainedCooldownSeconds,
            DeathMessageEmotes = DeathMessageEmotes,
            RelayNonCommandMessages = RelayNonCommandMessages,
            StatusEmbed = DiscordStatusEmbedOptions.Normalize(StatusEmbed),
        };
    }

    public static DiscordServerOptions Normalize(DiscordServerOptions? options)
    {
        options ??= new DiscordServerOptions();

        return new DiscordServerOptions
        {
            UniqueName = options.UniqueName?.Trim() ?? string.Empty,
            IsCluster = options.IsCluster,
            CommandPrefix = options.CommandPrefix?.Trim() ?? string.Empty,
            CommandChannelId = NormalizeChannelId(options.CommandChannelId),
            ChatRelayChannelId = NormalizeChannelId(options.ChatRelayChannelId),
            StatusChannelId = NormalizeChannelId(options.StatusChannelId),
            EnablePlayerNotifications = options.EnablePlayerNotifications,
            EnableServerNotifications = options.EnableServerNotifications,
            AdminChannelId = NormalizeChannelId(options.AdminChannelId),
            FactionChannels = (options.FactionChannels ?? [])
                .Select(DiscordFactionChannelOptions.Normalize)
                .Where(channel => !string.IsNullOrWhiteSpace(channel.FactionTag) && channel.ChannelId > 0)
                .GroupBy(channel => channel.FactionTag, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last())
                .OrderBy(channel => channel.FactionTag, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            LogChannelId = NormalizeChannelId(options.LogChannelId),
            AnalyticsChannelId = NormalizeChannelId(options.AnalyticsChannelId),
            DeathChannelId = NormalizeChannelId(options.DeathChannelId),
            SimSpeedAlertChannelId = NormalizeChannelId(options.SimSpeedAlertChannelId),
            LogExportIntervalMinutes = options.LogExportIntervalMinutes > 0 ? options.LogExportIntervalMinutes : 30,
            AnalyticsExportIntervalMinutes = options.AnalyticsExportIntervalMinutes > 0 ? options.AnalyticsExportIntervalMinutes : 60,
            EnableChatRelay = options.EnableChatRelay,
            EnableLogExport = options.EnableLogExport,
            EnableAnalyticsExport = options.EnableAnalyticsExport,
            EnableDeathMessages = options.EnableDeathMessages,
            EnableSimSpeedAlerts = options.EnableSimSpeedAlerts,
            EnableSimSpeedSharpDropAlerts = options.EnableSimSpeedSharpDropAlerts,
            EnableSimSpeedSustainedAlerts = options.EnableSimSpeedSustainedAlerts,
            SimSpeedSharpDropPreviousMinimum = NormalizeRatio(options.SimSpeedSharpDropPreviousMinimum, 0.98f),
            SimSpeedSharpDropThreshold = NormalizeRatio(options.SimSpeedSharpDropThreshold, 0.80f),
            SimSpeedSharpDropDelta = NormalizeRatio(options.SimSpeedSharpDropDelta, 0.15f),
            SimSpeedSharpDropCooldownSeconds = NormalizeSeconds(options.SimSpeedSharpDropCooldownSeconds, 120, 0, 86400),
            SimSpeedSustainedThreshold = NormalizeRatio(options.SimSpeedSustainedThreshold, 0.90f),
            SimSpeedSustainedSeconds = NormalizeSeconds(options.SimSpeedSustainedSeconds, 60, 5, 3600),
            SimSpeedSustainedCooldownSeconds = NormalizeSeconds(options.SimSpeedSustainedCooldownSeconds, 300, 0, 86400),
            DeathMessageEmotes = string.IsNullOrWhiteSpace(options.DeathMessageEmotes)
                ? "💀,⚔️,🔥,💥,☠️"
                : options.DeathMessageEmotes.Trim(),
            RelayNonCommandMessages = options.RelayNonCommandMessages,
            StatusEmbed = DiscordStatusEmbedOptions.Normalize(options.StatusEmbed),
        };
    }

    private static ulong? NormalizeChannelId(ulong? channelId)
    {
        return channelId is > 0 ? channelId : null;
    }

    private static float NormalizeRatio(float value, float fallback)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
            return fallback;

        return Math.Clamp(value, 0f, 2f);
    }

    private static int NormalizeSeconds(int value, int fallback, int minimum, int maximum)
    {
        if (value < minimum)
            value = fallback;

        return Math.Clamp(value, minimum, maximum);
    }
}

/// <summary>One message per server or cluster that Quasar keeps editing with its current status.</summary>
public sealed class DiscordStatusEmbedOptions
{
    public const int DefaultRefreshSeconds = 60;
    public const int MinRefreshSeconds = 15;
    public const int MaxRefreshSeconds = 3600;
    public const int MaxAddressLength = 200;

    /// <summary>Where the message is kept. Without a channel there is no embed.</summary>
    public ulong? ChannelId { get; set; }

    public int RefreshSeconds { get; set; } = DefaultRefreshSeconds;

    /// <summary>The address players connect to. Empty uses the server's published listing, if it has one.</summary>
    public string Address { get; set; } = string.Empty;

    public bool ShowPlayerCount { get; set; } = true;

    public bool ShowPlayerNames { get; set; }

    public bool ShowSimSpeed { get; set; } = true;

    public bool ShowUptime { get; set; } = true;

    public bool ShowHealth { get; set; } = true;

    public bool ShowCpu { get; set; }

    public bool ShowMemory { get; set; }

    public bool ShowPcu { get; set; }

    public bool ShowGrids { get; set; }

    public bool ShowEntities { get; set; }

    public static DiscordStatusEmbedOptions Normalize(DiscordStatusEmbedOptions? value)
    {
        value ??= new();
        // The embed shows the address as code, which backticks could end.
        var address = new string((value.Address ?? string.Empty).Where(c => !char.IsControl(c) && c != '`').ToArray()).Trim();
        if (address.Length > MaxAddressLength)
            address = address[..(char.IsHighSurrogate(address[MaxAddressLength - 1]) ? MaxAddressLength - 1 : MaxAddressLength)];
        return new()
        {
            ChannelId = value.ChannelId is > 0 ? value.ChannelId : null,
            RefreshSeconds = value.RefreshSeconds <= 0 ? DefaultRefreshSeconds
                : Math.Clamp(value.RefreshSeconds, MinRefreshSeconds, MaxRefreshSeconds),
            Address = address,
            ShowPlayerCount = value.ShowPlayerCount, ShowPlayerNames = value.ShowPlayerNames, ShowSimSpeed = value.ShowSimSpeed,
            ShowUptime = value.ShowUptime, ShowHealth = value.ShowHealth, ShowCpu = value.ShowCpu, ShowMemory = value.ShowMemory,
            ShowPcu = value.ShowPcu, ShowGrids = value.ShowGrids, ShowEntities = value.ShowEntities,
        };
    }
}

public sealed class DiscordFactionChannelOptions
{
    public string FactionTag { get; set; } = string.Empty;

    public ulong ChannelId { get; set; }

    public DiscordFactionChannelOptions Clone() => new()
    {
        FactionTag = FactionTag,
        ChannelId = ChannelId,
    };

    public static DiscordFactionChannelOptions Normalize(DiscordFactionChannelOptions? options)
    {
        options ??= new DiscordFactionChannelOptions();
        return new DiscordFactionChannelOptions
        {
            FactionTag = options.FactionTag?.Trim().ToUpperInvariant() ?? string.Empty,
            ChannelId = options.ChannelId,
        };
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<DiscordPresenceStatus>))]
public enum DiscordPresenceStatus { Automatic, Online, Idle, DoNotDisturb, Invisible }
[JsonConverter(typeof(JsonStringEnumConverter<DiscordPresenceActivity>))]
public enum DiscordPresenceActivity { Watching, Playing, Listening, Competing }

public sealed class DiscordPresenceOptions
{
    public bool AllServers { get; set; } = true;
    public List<string> SelectedTargets { get; set; } = [];
    public DiscordPresenceStatus Status { get; set; }
    public DiscordPresenceActivity ActivityType { get; set; }
    public bool ShowActivity { get; set; } = true;
    public bool ShowServerCount { get; set; } = true;
    public bool ShowPlayerCount { get; set; } = true;
    public bool ShowHealth { get; set; } = true;
    public bool ShowServerNames { get; set; }
    public bool ShowServerStates { get; set; }
    /// <summary>Adds sim speed: live for a standalone server, averaged over the serving nodes of a cluster.</summary>
    public bool ShowSimSpeed { get; set; }

    public bool Includes(string key) => AllServers || SelectedTargets.Contains(key, StringComparer.OrdinalIgnoreCase);

    public static DiscordPresenceOptions Normalize(DiscordPresenceOptions? value)
    {
        value ??= new();
        return new()
        {
            AllServers = value.AllServers,
            SelectedTargets = (value.SelectedTargets ?? []).Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Status = Enum.IsDefined(value.Status) ? value.Status : DiscordPresenceStatus.Automatic,
            ActivityType = Enum.IsDefined(value.ActivityType) ? value.ActivityType : DiscordPresenceActivity.Watching,
            ShowActivity = value.ShowActivity, ShowServerCount = value.ShowServerCount, ShowPlayerCount = value.ShowPlayerCount,
            ShowHealth = value.ShowHealth, ShowServerNames = value.ShowServerNames, ShowServerStates = value.ShowServerStates,
            ShowSimSpeed = value.ShowSimSpeed,
        };
    }
}
