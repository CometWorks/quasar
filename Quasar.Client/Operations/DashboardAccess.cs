namespace Quasar.Services.Players;

public sealed class PlayerAccessSettings
{
    public long Revision { get; set; }
    public List<PlayerAccessPolicy> Policies { get; set; } = [];
}

public sealed class PlayerAccessPolicy
{
    public string Target { get; set; } = "";
    public ulong GuildId { get; set; }
    public bool Enabled { get; set; }
    public int KickDelaySeconds { get; set; } = CometWorks.ClusterGateway.AdminContract.V1.PlayerAccessPolicy.DefaultKickDelaySeconds;
    public string Instructions { get; set; } = "";
    public List<ulong> RequiredRoles { get; set; } = [];
    public List<ulong> PriorityRoles { get; set; } = [];
    public List<PlayerPromotionMapping> Promotions { get; set; } = [];
    public List<string> AllowedSteamIds { get; set; } = [];
}

public sealed record PlayerPromotionMapping(ulong RoleId, int Level);
public sealed record AccessTarget(string Key, string Name, string Enforcement);
public sealed record AccessRole(string Id, string Name);
public sealed record AccessDashboard(string Settings, string GuildId, bool Configured, bool GuildConnected, string GuildName, AccessRole[] Roles,
    AccessTarget[] Targets, string[]? BotProblems = null, bool MemberTracking = true);
public sealed record AccessRow(string Steam, string Discord, string Reason, int Promotion, bool Priority, DateTimeOffset ExpiresAt);
public sealed record LinkedPlayer(string SteamId, string DiscordUserId, bool Authenticated, DateTimeOffset LinkedAtUtc, string Name);
