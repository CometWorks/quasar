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
    /// <summary>The first Magnetar release that logs the Dedicated Server in with MAGNETAR_STEAM_LOGIN_TOKEN
    /// (CometWorks/magnetar#144). Older builds ignore the variable and log in anonymously.</summary>
    // TODO: confirm once CometWorks/magnetar#144 ships in a release; 2.4.3.17 is the next version after 2.4.3.16.
    public const string FirstMagnetarVersion = "2.4.3.17";

    /// <summary>Steam app ID of the Space Engineers Dedicated Server, which a GSLT is created for.</summary>
    public const int DedicatedServerAppId = 244850;

    public const string ManageUrl = "https://steamcommunity.com/dev/managegameservers";
}
