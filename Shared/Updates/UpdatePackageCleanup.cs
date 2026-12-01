using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Logging;

namespace Quasar.Updates;

// DIS-0121, #3249: an update leaves <data>\Updates\Staged\Package-<id> (written by the main service),
// <install>\Updates\Package\<id> (the updater's private copy, formerly <install>\.update-cache\<id>)
// and the files LauncherReplacement retired to Updates\LauncherTransaction\<guid>.retired.
// Recovery, `Quasar rollback` and `Quasar.Updater recover` restore only from
// LauncherTransaction\previous, never from a package or a retired file, so once an update is
// Healthy, Failed or Abandoned none of them is needed. Kept: the package of a Ready operation
// (the updater copies and applies it on activation), the Settings folder that holds the resolution
// a retry reuses, and anything a release pointer or a legacy WebRelease points into.
// Each process removes only what it writes: the privileged updater never deletes the
// application-writable Staged tree. Callers hold the maintenance lease, so staging and replacement
// cannot run concurrently.
internal static class UpdatePackageCleanup
{
    internal const string StagedPrefix = "Package-";
    internal const string SettingsDirectoryName = "Settings";
    internal const string LegacyCacheDirectoryName = ".update-cache";
    internal const string RetiredExtension = ".retired";

    // The updater's private package copies. Protected by the installer like Updater\.
    internal static string CacheDirectory(string installDirectory) => Path.Combine(installDirectory, "Updates", "Package");
    internal static string LegacyCacheDirectory(string installDirectory) => Path.Combine(installDirectory, LegacyCacheDirectoryName);

    internal static bool PruneStaged(string installDirectory, ILogger logger, Action<string>? delete = null)
    {
        var staged = MagnetarPaths.GetQuasarStagingDirectory();
        return Run([staged], installDirectory, logger, references => Prune(staged, StagedPrefix, references, logger, delete));
    }

    internal static bool PruneCache(string installDirectory, ILogger logger, Action<string>? delete = null)
    {
        var (cache, legacy) = (CacheDirectory(installDirectory), LegacyCacheDirectory(installDirectory));
        return Run([cache, legacy], installDirectory, logger, references =>
        {
            Prune(cache, "", references, logger, delete);
            RemoveLegacyCache(legacy, references, logger, delete);
        });
    }

    // Only a committed or rolled-back transaction: until then Restore() may still retire files.
    internal static bool PruneLauncherTransaction(string installDirectory, ILogger logger, Action<string>? delete = null)
    {
        var transaction = LauncherReplacement.TransactionDirectory(installDirectory);
        return Run([transaction], installDirectory, logger, references: false, _ =>
        {
            if (new DirectoryInfo(transaction).LinkTarget is not null) return;
            var phase = LauncherReplacement.Phase(installDirectory);
            if (phase is not ("committed" or "rolled-back"))
            {
                logger.LogDebug("Retired application files in {Path} are kept for now: the launcher transaction is {Phase}.", transaction, phase.Length == 0 ? "not recorded" : phase);
                return;
            }
            var (removed, kept) = (0, new List<string>());
            foreach (var file in Directory.EnumerateFiles(transaction, "*" + RetiredExtension))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out Guid _)) continue;
                try { (delete ?? File.Delete)(file); removed++; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    kept.Add(file);
                    logger.LogDebug(exception, "Could not remove retired application file {Path}.", file);
                }
            }
            if (removed > 0) logger.LogInformation("Removed {Count} retired application file(s) from {Path}.", removed, transaction);
            if (kept.Count > 0)
                logger.LogWarning("Could not remove {Count} retired application file(s) from {Path}, for example {File}. A running process may still use them. They are retried after the next update or restart; they are safe to delete by hand.",
                    kept.Count, transaction, Path.GetFileName(kept[0]));
        });
    }

    // False when nothing was checked because an update is in progress or recovery state is unreadable.
    // Never throws: a package that cannot be removed is logged and retried on the next pass.
    private static bool Run(string[] directories, string installDirectory, ILogger logger, Action<References> clean) =>
        Run(directories, installDirectory, logger, references: true, clean);

    private static bool Run(string[] directories, string installDirectory, ILogger logger, bool references, Action<References> clean)
    {
        try
        {
            if (!directories.Any(Directory.Exists)) return true;
            var operation = QuasarUpdateJournal.Read();
            if (BusyReason(operation, installDirectory) is { } reason)
            {
                logger.LogDebug("Update files in {Path} are kept for now: {Reason}", directories[0], reason);
                return false;
            }
            clean(references ? ReadReferences(operation, installDirectory) : new References(null, [], []));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            logger.LogWarning(exception, "Could not check {Path} for unused Quasar update files; nothing was removed.", directories[0]);
            return false;
        }
    }

    private static void Prune(string directory, string prefix, References references, ILogger logger, Action<string>? delete)
    {
        if (!Directory.Exists(directory)) return;
        var removed = 0;
        foreach (var candidate in Directory.GetDirectories(directory))
        {
            var name = Path.GetFileName(candidate);
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out var id) ||
                new DirectoryInfo(candidate).LinkTarget is not null || references.KeepsWhole(id, candidate))
                continue;
            if (references.KeepsSettings(candidate))
            {
                // A failed update keeps only the administrator's settings resolution for its retry.
                foreach (var entry in Directory.EnumerateFileSystemEntries(candidate))
                    if (!string.Equals(Path.GetFileName(entry), SettingsDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                        !File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint) && Delete(entry, delete, logger))
                        logger.LogInformation("Removed {Path}; only the settings of this update are kept for a retry.", entry);
                continue;
            }
            if (!Delete(candidate, delete, logger)) continue;
            removed++;
            logger.LogInformation("Removed unused Quasar update package {Path}.", candidate);
        }
        if (removed > 0) logger.LogInformation("Removed {Count} unused Quasar update package(s) from {Path}.", removed, directory);
    }

    // Updaters before #3249 kept their private copies here. Nothing writes it any more.
    private static void RemoveLegacyCache(string directory, References references, ILogger logger, Action<string>? delete)
    {
        if (!Directory.Exists(directory) || new DirectoryInfo(directory).LinkTarget is not null) return;
        if (references.Paths.Any(path => IsWithin(path, directory)))
        {
            logger.LogDebug("The legacy update cache {Path} is kept: a release pointer still refers to it.", directory);
            return;
        }
        if (Delete(directory, delete, logger)) logger.LogInformation("Removed the legacy update cache {Path}.", directory);
    }

    private static bool Delete(string path, Action<string>? delete, ILogger logger)
    {
        try
        {
            if (delete is not null) delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove unused Quasar update files {Path}. They are retried after the next update or restart; they are safe to delete by hand.", path);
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

    private sealed record References(Guid? Ready, List<string> Paths, List<string> Settings)
    {
        internal bool KeepsWhole(Guid id, string candidate) => id == Ready || Paths.Any(path => IsWithin(path, candidate));
        internal bool KeepsSettings(string candidate) => Settings.Any(path => IsWithin(path, candidate));
    }

    // Whole package: a Ready operation, and any folder a legacy WebRelease or an active-release.json,
    // .previous or .rollback pointer points into. Settings only: the folders holding the journal's
    // ResolvedSettings (reused by `update --retry`) and WebStageDirectory (where Updates resolves a conflict).
    private static References ReadReferences(QuasarUpdateOperation? operation, string installDirectory)
    {
        var paths = new List<string>();
        var settings = new List<string>();
        if (operation is not null)
        {
            paths.AddRange([operation.WebRelease?.WorkingDirectory ?? "", operation.WebRelease?.FileName ?? ""]);
            if (operation.Stage is UpdateStage.Failed or UpdateStage.Ready) settings.AddRange([operation.ResolvedSettings, operation.WebStageDirectory]);
        }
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
        settings.RemoveAll(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path));
        return new References(operation?.Stage == UpdateStage.Ready ? operation.Id : null, paths, settings);
    }

    private static bool IsWithin(string path, string directory)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var parent = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(full, parent, comparison) || full.StartsWith(parent + Path.DirectorySeparatorChar, comparison);
    }
}
