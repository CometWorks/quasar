namespace Quasar.Client.Fleet;

/// <summary>Selects the standalone server or cluster whose Steam game server login token (GSLT) is read.</summary>
public sealed record SteamLoginTokenRequest(string UniqueName);

/// <summary>Sets, replaces or clears (<paramref name="Token"/> empty) the GSLT of a standalone server or cluster.
/// The audit log redacts the value: its property name contains "token".</summary>
public sealed record SteamLoginTokenChange(string UniqueName, string? Token);

/// <summary>What Quasar tells about a stored GSLT: never the token itself, only whether one is set and its last
/// four characters, so an operator can tell tokens apart. <paramref name="Notice"/> explains when a change takes
/// effect, or why it could not be passed on yet. <paramref name="LoginResult"/> is what the server or Gateway last reported
/// about its Steam login with the token ("Logged in with token", "Token rejected: …"), null while nothing reports it.</summary>
public sealed record SteamLoginTokenStatus(bool IsSet, string? LastFour, DateTimeOffset? UpdatedAtUtc, string? Notice = null,
    string? LoginResult = null);

public static class SteamLoginTokenInfo
{
    /// <summary>Steam app ID of the Space Engineers Dedicated Server, which a GSLT is created for.</summary>
    public const int DedicatedServerAppId = 244850;

    public const string ManageUrl = "https://steamcommunity.com/dev/managegameservers";
}
