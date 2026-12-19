namespace Quasar.Services;

// Magnetar logs the Dedicated Server's Steam game server in with the token in MAGNETAR_STEAM_LOGIN_TOKEN instead of
// anonymously (CometWorks/magnetar#144). It never logs the value. The variable is set for every build: older ones
// ignore it, so it is harmless and starts working once Magnetar is updated.
internal static class MagnetarSteamLoginToken
{
    internal const string EnvironmentVariable = "MAGNETAR_STEAM_LOGIN_TOKEN";

    // The first Magnetar release that reads MAGNETAR_STEAM_LOGIN_TOKEN (CometWorks/magnetar#144).
    internal static readonly Version FirstSupportedVersion = new(2, 4, 3, 17);

    internal const string LaunchArgumentRefusal =
        "Remove -loginToken from the launch arguments: every local user can read a process's arguments, and Quasar logs them. Set the token in the server's Steam game server login token (GSLT) setting instead.";

    internal static bool HasLaunchArgument(string? launchArguments) =>
        !string.IsNullOrEmpty(launchArguments) && DedicatedServerRuntimePreparer.SteamLoginTokenOptionPattern.IsMatch(launchArguments);

    internal static bool IsSupported(Version? magnetarVersion) =>
        magnetarVersion is not null && magnetarVersion >= FirstSupportedVersion;
}
