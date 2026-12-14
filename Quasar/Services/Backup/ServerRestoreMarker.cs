using Magnetar.Protocol.Runtime;

namespace Quasar.Services.Backup;

/// <summary>
/// A file in the server's Quasar folder that exists while a restore overwrites the server's files.
/// The restore slot lives in memory only, so a Quasar stop or crash in the middle of a restore
/// would otherwise leave a half restored server that nothing stops from starting (SE-2358).
/// </summary>
public static class ServerRestoreMarker
{
    public static string GetPath(string uniqueName) =>
        Path.Combine(MagnetarPaths.GetQuasarServerDirectory(uniqueName), "restore-in-progress");

    public static void Write(string uniqueName, string backupKindLabel)
    {
        var path = GetPath(uniqueName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"{backupKindLabel} backup restore started {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
    }

    public static void Clear(string uniqueName) => File.Delete(GetPath(uniqueName));

    /// <summary>Why the server must not start, or null when no restore was interrupted.</summary>
    public static string? GetInterruptedRestoreMessage(string uniqueName)
    {
        var path = GetPath(uniqueName);
        if (!File.Exists(path))
            return null;

        string what;
        try
        {
            what = File.ReadAllText(path).Trim();
        }
        catch (IOException)
        {
            what = "A restore";
        }

        return $"Restore was interrupted ({what}), so the server's files may be half restored. " +
            $"Restore the backup again, or delete {path} to start on the files as they are.";
    }
}
