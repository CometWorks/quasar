namespace CometWorks.ClusterGateway.AdminContract.V1;

/// <summary>Expiring, installation-owned Discord decisions. An enabled whitelist requires a current grant for ordinary world access.</summary>
public sealed record PlayerAccessPolicy(
    int Version,
    string Target,
    long Revision,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    bool Enabled,
    bool Whitelist,
    PlayerAccessGrant[] Players,
    int KickDelaySeconds = PlayerAccessPolicy.DefaultKickDelaySeconds
)
{
    public const int DefaultKickDelaySeconds = 30;
    public const int MaxKickDelaySeconds = 300;
}

public sealed record PlayerAccessGrant(
    ulong SteamId,
    bool Allowed,
    bool Confirmed,
    bool Priority,
    int Promotion,
    DateTimeOffset ExpiresAt
);

public sealed record PlayerAccessStatus(
    bool Enabled,
    bool Whitelist,
    long Revision,
    DateTimeOffset ExpiresAt
);
