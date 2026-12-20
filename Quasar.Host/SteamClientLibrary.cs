using System.Diagnostics;
using System.Security.Cryptography;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

// The Gateway's Steam frontend needs Valve's steamclient.so. The cluster release cannot ship that file and a
// cluster machine usually has neither Steam nor SteamCMD, so Quasar sends the copy from its managed SteamCMD and
// the Host keeps it in its own state folder. libsteam_api tries dlopen("steamclient.so") first, which searches
// LD_LIBRARY_PATH, and only then ~/.steam/sdk64. So the Host puts this folder on the Gateway's LD_LIBRARY_PATH
// and leaves ~/.steam/sdk64 to the account's Steam client, whose games load whatever is there (SE-2926).
internal static class SteamClientLibrary
{
    private const long MaxBytes = 256L * 1024 * 1024;

    internal static string TargetPath(string stateDirectory) =>
        Path.Combine(stateDirectory, "steamclient", "steamclient.so");

    /// <summary>Puts the Host's copy first on the child's library path, if the Host has one.</summary>
    internal static void AddToLibraryPath(ProcessStartInfo start, string stateDirectory)
    {
        string library = TargetPath(stateDirectory);
        if (OperatingSystem.IsWindows() || !File.Exists(library))
            return;
        string directory = Path.GetDirectoryName(library)!;
        start.Environment.TryGetValue("LD_LIBRARY_PATH", out string? current);
        start.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(current)
            ? directory
            : directory + ":" + current;
    }

    internal static async Task<HostContract.HostSteamClientLibrary> InstallAsync(
        string stateDirectory,
        string sha256,
        Stream source,
        CancellationToken token
    )
    {
        if (string.IsNullOrWhiteSpace(stateDirectory) || !Path.IsPathFullyQualified(stateDirectory))
            throw new InvalidOperationException(
                "The Host has no state directory for steamclient.so."
            );
        if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("steamclient.so SHA-256 is required.");
        string target = TargetPath(stateDirectory);
        if (File.Exists(target) && Hash(target).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            return new(target, sha256.ToLowerInvariant(), Installed: false);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // Stage and rename, never write over the target: a running Gateway or server has the file
        // mapped, and truncating that inode kills the process with SIGBUS.
        string staging = target + "." + Environment.ProcessId + ".tmp";
        try
        {
            long total = 0;
            await using (
                var output = new FileStream(
                    staging,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                byte[] buffer = new byte[1024 * 1024];
                int count;
                while ((count = await source.ReadAsync(buffer, token)) != 0)
                {
                    if ((total += count) > MaxBytes)
                        throw new InvalidDataException("steamclient.so exceeds the size limit.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
                output.Flush(true);
            }
            if (total == 0 || !Hash(staging).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("steamclient.so upload checksum mismatch.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    staging,
                    UnixFileMode.UserRead
                        | UnixFileMode.UserWrite
                        | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead
                        | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead
                        | UnixFileMode.OtherExecute
                );
            File.Move(staging, target, overwrite: true);
            return new(target, sha256.ToLowerInvariant(), Installed: true);
        }
        finally
        {
            if (File.Exists(staging))
                File.Delete(staging);
        }
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
}
