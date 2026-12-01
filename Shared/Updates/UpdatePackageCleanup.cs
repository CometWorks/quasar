using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Logging;

namespace Quasar.Updates;

// DIS-0121: every update leaves <data>\Updates\Staged\Package-<id> (written by the main service) and
// <install>\.update-cache\<id> (the updater's private copy). Recovery restores from
// Updates\LauncherTransaction, never from a package, so only the packages the journal, the
// launcher transaction or a release pointer still reference are kept. Each process prunes only
// what it writes: the privileged updater never deletes the application-writable Staged tree.
// Callers hold the maintenance lease, so staging and replacement cannot run concurrently.
internal static class UpdatePackageCleanup
{
    internal const string StagedPrefix = "Package-";
    internal const string CacheDirectoryName = ".update-cache";

    internal static bool PruneStaged(string installDirectory, ILogger logger, Action<string>? deleteDirectory = null) =>
        Prune(MagnetarPaths.GetQuasarStagingDirectory(), StagedPrefix, installDirectory, logger, deleteDirectory);

    internal static bool PruneCache(string installDirectory, ILogger logger, Action<string>? deleteDirectory = null) =>
        Prune(Path.Combine(installDirectory, CacheDirectoryName), "", installDirectory, logger, deleteDirectory);

    // False when nothing was checked because an update is in progress or recovery state is unreadable.
    // Never throws: a package that cannot be removed is logged and retried on the next pass.
    private static bool Prune(string directory, string prefix, string installDirectory, ILogger logger, Action<string>? deleteDirectory)
    {
        try
        {
            if (!Directory.Exists(directory)) return true;
            var operation = QuasarUpdateJournal.Read();
            if (BusyReason(operation, installDirectory) is { } reason)
            {
                logger.LogDebug("Unused update packages in {Path} are kept for now: {Reason}", directory, reason);
                return false;
            }
            var (ids, paths) = References(operation, installDirectory);
            var removed = 0;
            foreach (var candidate in Directory.GetDirectories(directory))
            {
                var name = Path.GetFileName(candidate);
                if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out var id) ||
                    ids.Contains(id) || paths.Any(path => IsWithin(path, candidate)) || new DirectoryInfo(candidate).LinkTarget is not null)
                    continue;
                try
                {
                    (deleteDirectory ?? (path => Directory.Delete(path, recursive: true)))(candidate);
                    removed++;
                    logger.LogInformation("Removed unused Quasar update package {Path}.", candidate);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "Could not remove unused Quasar update package {Path}. It is retried after the next update or restart; it is safe to delete by hand.", candidate);
                }
            }
            if (removed > 0) logger.LogInformation("Removed {Count} unused Quasar update package(s) from {Path}.", removed, directory);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            logger.LogWarning(exception, "Could not check {Path} for unused Quasar update packages; nothing was removed.", directory);
            return false;
        }
    }

    private static string? BusyReason(QuasarUpdateOperation? operation, string installDirectory)
    {
        var updates = MagnetarPaths.GetQuasarUpdatesDirectory();
        if (operation?.Stage is UpdateStage.Queued or UpdateStage.Downloading or UpdateStage.Verified or UpdateStage.Restarting)
            return $"update {operation.Id:N} is {operation.Stage}";
        if (File.Exists(Path.Combine(updates, "application-maintenance"))) return "the updater is replacing or recovering Quasar";
        if (File.Exists(MagnetarPaths.GetQuasarBootstrapUpdateRequestPath())) return "a Bootstrap update request is pending";
        if (LauncherReplacement.Phase(installDirectory) is "installing" or "ready" or "attempted") return "an application replacement awaits recovery";
        return null;
    }

    // Kept: the journal operation (active, pending, failed-for-retry or just applied), the operation of
    // the launcher transaction, and any folder a journal path or a .previous/.rollback pointer points into.
    private static (HashSet<Guid> Ids, List<string> Paths) References(QuasarUpdateOperation? operation, string installDirectory)
    {
        var ids = new HashSet<Guid>();
        var paths = new List<string>();
        if (operation is not null)
        {
            ids.Add(operation.Id);
            paths.AddRange([operation.PackageDirectory, operation.WebStageDirectory, operation.ResolvedSettings,
                operation.WebRelease?.WorkingDirectory ?? "", operation.WebRelease?.FileName ?? ""]);
        }
        var transactionOperation = Path.Combine(LauncherReplacement.TransactionDirectory(installDirectory), "operation-id");
        if (File.Exists(transactionOperation) && Guid.TryParse(QuasarUpdateJournal.ReadText(transactionOperation).Trim(), out var transactionId))
            ids.Add(transactionId);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var active in new[] { MagnetarPaths.GetQuasarActiveReleasePath(), Path.Combine(installDirectory, "Updates", "active-release.json") }.Distinct())
            foreach (var pointerPath in new[] { active, active + ".previous", active + ".rollback" })
            {
                if (!File.Exists(pointerPath)) continue;
                var pointer = JsonSerializer.Deserialize<QuasarActiveReleasePointer>(QuasarUpdateJournal.ReadText(pointerPath), options)
                    ?? throw new InvalidDataException($"Invalid release pointer: {pointerPath}");
                paths.AddRange([pointer.WorkingDirectory, pointer.FileName]);
            }
        paths.RemoveAll(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path));
        return (ids, paths);
    }

    private static bool IsWithin(string path, string directory)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var parent = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(full, parent, comparison) || full.StartsWith(parent + Path.DirectorySeparatorChar, comparison);
    }
}
