extern alias Updater;

using System.Reflection;
using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Updates;
using Xunit;

namespace Quasar.Tests;

// DIS-0121, #3249: once an update settles, Updates\Staged\Package-<id>, <install>\Updates\Package\<id>,
// the legacy <install>\.update-cache and LauncherTransaction\*.retired keep only what recovery or a retry needs.
[Collection("Exact server creation")]
public sealed class UpdatePackageCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quasar-package-cleanup-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly object? _previous;
    private readonly string _install;

    public UpdatePackageCleanupTests()
    {
        _previous = _cache.GetValue(null); _cache.SetValue(null, _root);
        _install = Path.Combine(_root, "application");
        Directory.CreateDirectory(_install);
    }

    [Fact]
    public void AHealthyUpdateLeavesNoPackageAndUnrelatedEntriesStay()
    {
        var (stale, current) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { stale, current }) { Staged(id); Cached(id); }
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = UpdateStage.Healthy,
            PackageDirectory = Path.Combine(Staged(current), "extracted", "Quasar"), WebStageDirectory = Path.Combine(Staged(current), "Settings"),
            ResolvedSettings = Path.Combine(Staged(current), "Settings", "appsettings.json") });
        var legacy = Directory.CreateDirectory(Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), "1.4.0")).FullName;
        var bootstrap = Directory.CreateDirectory(Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), "Bootstrap-1.4.0")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(CacheRoot, "not-an-operation")).FullName;
        File.WriteAllText(Path.Combine(CacheRoot, "acl-probe.txt"), "probe");

        Assert.True(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.True(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));

        Assert.Empty(Remaining());
        Assert.Empty(RemainingCache());
        Assert.True(Directory.Exists(legacy) && Directory.Exists(bootstrap) && Directory.Exists(unrelated));
        Assert.True(File.Exists(Path.Combine(CacheRoot, "acl-probe.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReadyPackageIsKeptForActivation(bool activate)
    {
        var (stale, ready) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { stale, ready }) { Staged(id); Cached(id); }
        Journal(new QuasarUpdateOperation { Id = ready, Version = "1.5.0", Stage = UpdateStage.Ready, ActivateWhenReady = activate,
            WebStageDirectory = Path.Combine(Staged(ready), "Settings"), ResolvedSettings = Path.Combine(Staged(ready), "Settings", "appsettings.json") });

        Assert.True(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.True(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));

        Assert.Equal([ready], Remaining());
        Assert.Equal([ready], RemainingCache());
        Assert.True(File.Exists(Path.Combine(StagedPath(ready), "quasar-win-x64.zip")));
    }

    [Fact]
    public void AFailedUpdateKeepsOnlyTheSettingsItsRetryReuses()
    {
        var (failed, earlier, stale) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { failed, earlier, stale }) { Staged(id); Cached(id); }
        // The failed retry still reads the administrator's resolved settings from the earlier package.
        Journal(new QuasarUpdateOperation { Id = failed, Version = "1.5.0", Stage = UpdateStage.Failed,
            WebStageDirectory = Path.Combine(Staged(failed), "Settings"), ResolvedSettings = Path.Combine(Staged(earlier), "Settings", "appsettings.json") });

        Assert.True(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.True(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));

        Assert.Equal(new[] { failed, earlier }.Order(), Remaining().Order());
        foreach (var id in new[] { failed, earlier })
            Assert.Equal([UpdatePackageCleanup.SettingsDirectoryName], Directory.GetFileSystemEntries(StagedPath(id)).Select(Path.GetFileName));
        Assert.True(File.Exists(Path.Combine(StagedPath(earlier), "Settings", "appsettings.json")));
        Assert.Empty(RemainingCache());
    }

    [Fact]
    public void PackagesReferencedByReleasePointersAreKeptButNotTheLauncherTransactionOperation()
    {
        var (transaction, previousPointer, rollbackPointer, stale, current) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { transaction, previousPointer, rollbackPointer, stale, current }) { Staged(id); Cached(id); }
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = UpdateStage.Healthy });
        QuasarUpdateJournal.WriteText(Path.Combine(LauncherReplacement.TransactionDirectory(_install), "operation-id"), transaction.ToString());
        LauncherReplacement.SetPhase(_install, "committed");
        Pointer(MagnetarPaths.GetQuasarActiveReleasePath() + ".previous", Path.Combine(Staged(previousPointer), "extracted"));
        Pointer(Path.Combine(_install, "Updates", "active-release.json.rollback"), Cached(rollbackPointer));

        Assert.True(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.True(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));

        Assert.Equal([previousPointer], Remaining());
        Assert.Equal([rollbackPointer], RemainingCache());
    }

    [Fact]
    public void TheLegacyCacheIsRemovedUnlessAPointerStillRefersToIt()
    {
        var current = Guid.NewGuid();
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = UpdateStage.Healthy });
        var legacy = LegacyCached(current);
        Pointer(MagnetarPaths.GetQuasarActiveReleasePath() + ".rollback", legacy);

        Assert.True(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));
        Assert.True(Directory.Exists(legacy));

        File.Delete(MagnetarPaths.GetQuasarActiveReleasePath() + ".rollback");
        File.WriteAllText(Path.Combine(_install, UpdatePackageCleanup.LegacyCacheDirectoryName, "acl-probe.txt"), "probe");
        Assert.True(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));
        Assert.False(Directory.Exists(Path.Combine(_install, UpdatePackageCleanup.LegacyCacheDirectoryName)));
    }

    public static TheoryData<string> InProgress => ["Queued", "Downloading", "Verified", "Restarting", "maintenance", "attempted", "installing", "ready", "bootstrap-request"];

    [Theory]
    [MemberData(nameof(InProgress))]
    public void NothingIsRemovedWhileAnUpdateIsInProgress(string state)
    {
        var (stale, current) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { stale, current }) { Staged(id); Cached(id); }
        var legacy = LegacyCached(stale);
        var stage = Enum.TryParse<UpdateStage>(state, out var parsed) ? parsed : UpdateStage.Healthy;
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = stage });
        var retired = Transaction(state is "attempted" or "installing" or "ready" ? state : "committed");
        if (state == "maintenance") QuasarUpdateJournal.WriteText(Path.Combine(MagnetarPaths.GetQuasarUpdatesDirectory(), "application-maintenance"), current.ToString());
        if (state == "bootstrap-request") QuasarUpdateJournal.WriteText(MagnetarPaths.GetQuasarBootstrapUpdateRequestPath(), "{}");

        Assert.False(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.False(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));
        Assert.False(UpdatePackageCleanup.PruneLauncherTransaction(_install, NullLogger.Instance));

        Assert.Equal(2, Remaining().Length);
        Assert.Equal(2, RemainingCache().Length);
        Assert.True(Directory.Exists(legacy));
        Assert.All(retired, file => Assert.True(File.Exists(file)));
    }

    [Theory]
    [InlineData("committed")]
    [InlineData("rolled-back")]
    public void RetiredFilesGoOnceTheTransactionIsSettledAndThePreviousApplicationStays(string phase)
    {
        Journal(new QuasarUpdateOperation { Version = "1.5.0", Stage = phase == "committed" ? UpdateStage.Healthy : UpdateStage.Failed });
        var retired = Transaction(phase);
        var transaction = LauncherReplacement.TransactionDirectory(_install);
        var unrelated = Path.Combine(transaction, "notes.retired");
        File.WriteAllText(unrelated, "not written by LauncherReplacement");

        Assert.True(UpdatePackageCleanup.PruneLauncherTransaction(_install, NullLogger.Instance));

        Assert.All(retired, file => Assert.False(File.Exists(file)));
        Assert.True(File.Exists(unrelated));
        // `Quasar rollback` and `Quasar.Updater recover` restore from these after the commit.
        foreach (var kept in new[] { "phase", "files", "previous-version", Path.Combine("previous", "Quasar.exe") })
            Assert.True(File.Exists(Path.Combine(transaction, kept)), kept);
        Assert.Equal(phase, LauncherReplacement.Phase(_install));
    }

    [Fact]
    public void RetiredFilesStayWithoutARecordedPhase()
    {
        Journal(new QuasarUpdateOperation { Version = "1.5.0", Stage = UpdateStage.Healthy });
        var retired = Transaction("committed");
        File.Delete(Path.Combine(LauncherReplacement.TransactionDirectory(_install), "phase"));

        Assert.True(UpdatePackageCleanup.PruneLauncherTransaction(_install, NullLogger.Instance));
        Assert.All(retired, file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public void LockedRetiredFilesAreKeptWithOneWarningAndTheRestRemoved()
    {
        Journal(new QuasarUpdateOperation { Version = "1.5.0", Stage = UpdateStage.Healthy });
        var retired = Transaction("committed");
        var locked = retired.Take(2).ToHashSet();
        var logger = new RecordingLogger();

        Assert.True(UpdatePackageCleanup.PruneLauncherTransaction(_install, logger, path =>
        {
            if (locked.Contains(path)) throw new UnauthorizedAccessException("Access to the path is denied.");
            File.Delete(path);
        }));

        Assert.All(retired, file => Assert.Equal(locked.Contains(file), File.Exists(file)));
        Assert.Contains("2 retired", Assert.Single(logger.Warnings));

        Assert.True(UpdatePackageCleanup.PruneLauncherTransaction(_install, logger));
        Assert.All(retired, file => Assert.False(File.Exists(file)));
    }

    [Fact]
    public void LockedPackageIsLoggedAndTheRestAreStillRemoved()
    {
        var (locked, stale, current) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { locked, stale, current }) Cached(id);
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = UpdateStage.Healthy });
        var lockedPath = Path.Combine(CacheRoot, locked.ToString("N"));
        var logger = new RecordingLogger();

        Assert.True(UpdatePackageCleanup.PruneCache(_install, logger, path =>
        {
            if (path == lockedPath) throw new IOException("The process cannot access the file because it is being used by another process.");
            Directory.Delete(path, recursive: true);
        }));

        Assert.Equal([locked], RemainingCache());
        Assert.Contains(logger.Warnings, warning => warning.Contains(lockedPath));
    }

    [Fact]
    public void PackageTheProcessMayNotDeleteIsLoggedWithoutFailing()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return; // Windows ACLs: checked by hand on a real install.
        var (denied, current) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { denied, current }) Cached(id);
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = UpdateStage.Healthy });
        var extracted = Path.Combine(CacheRoot, denied.ToString("N"), "extracted");
        File.SetUnixFileMode(extracted, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var logger = new RecordingLogger();
        try
        {
            Assert.True(UpdatePackageCleanup.PruneCache(_install, logger));
            Assert.Equal([denied], RemainingCache());
            Assert.Single(logger.Warnings);
        }
        finally { File.SetUnixFileMode(extracted, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void UnreadableRecoveryPointerKeepsEveryPackage()
    {
        var (stale, current) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { stale, current }) Staged(id);
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = UpdateStage.Healthy });
        QuasarUpdateJournal.WriteText(MagnetarPaths.GetQuasarActiveReleasePath() + ".previous", "{ not json");

        Assert.False(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.Equal(2, Remaining().Length);
    }

    [Fact]
    public async Task UpdaterCleansUpAtStartAndAgainOnlyAfterTheJournalChanges()
    {
        var (stale, first, second) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { stale, first }) Cached(id);
        LegacyCached(stale);
        var retired = Transaction("committed");
        Journal(new QuasarUpdateOperation { Id = first, Version = "1.5.0", Stage = UpdateStage.Healthy });
        var installation = new Updater::Quasar.Updates.QuasarServiceInstallation { InstallDirectory = _install, DataDirectory = _root };
        var updater = new Updater::QuasarUpdater(installation, NullLogger<Updater::QuasarUpdater>.Instance);

        await updater.CleanUpAfterUpdatesAsync(CancellationToken.None);
        Assert.Empty(RemainingCache());
        Assert.False(Directory.Exists(Path.Combine(_install, UpdatePackageCleanup.LegacyCacheDirectoryName)));
        Assert.All(retired, file => Assert.False(File.Exists(file)));

        Cached(second);
        await updater.CleanUpAfterUpdatesAsync(CancellationToken.None);
        Assert.Equal([second], RemainingCache());

        Journal(new QuasarUpdateOperation { Id = second, Version = "1.5.1", Stage = UpdateStage.Healthy });
        await updater.CleanUpAfterUpdatesAsync(CancellationToken.None);
        Assert.Empty(RemainingCache());
    }

    public void Dispose()
    {
        _cache.SetValue(null, _previous);
        Directory.Delete(_root, true);
    }

    private string CacheRoot => UpdatePackageCleanup.CacheDirectory(_install);

    // Layout written by QuasarUpdateService: archive, extracted payload and the Settings resolution.
    private static string StagedPath(Guid id) => Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), UpdatePackageCleanup.StagedPrefix + id.ToString("N"));

    private static string Staged(Guid id)
    {
        var path = StagedPath(id);
        Directory.CreateDirectory(Path.Combine(path, "extracted", "Quasar"));
        Directory.CreateDirectory(Path.Combine(path, UpdatePackageCleanup.SettingsDirectoryName));
        File.WriteAllText(Path.Combine(path, "extracted", "Quasar", "payload.bin"), id.ToString());
        File.WriteAllText(Path.Combine(path, "quasar-win-x64.zip"), id.ToString());
        File.WriteAllText(Path.Combine(path, UpdatePackageCleanup.SettingsDirectoryName, "appsettings.json"), "{}");
        return path;
    }

    private string Cached(Guid id) => Payload(Path.Combine(CacheRoot, id.ToString("N")), id);
    private string LegacyCached(Guid id) => Payload(Path.Combine(_install, UpdatePackageCleanup.LegacyCacheDirectoryName, id.ToString("N")), id);

    private static string Payload(string path, Guid id)
    {
        Directory.CreateDirectory(Path.Combine(path, "extracted"));
        File.WriteAllText(Path.Combine(path, "extracted", "payload.bin"), id.ToString());
        return path;
    }

    // A transaction as LauncherReplacement.Apply leaves it, with three retired files.
    private string[] Transaction(string phase)
    {
        var transaction = LauncherReplacement.TransactionDirectory(_install);
        Directory.CreateDirectory(Path.Combine(transaction, "previous"));
        File.WriteAllText(Path.Combine(transaction, "previous", "Quasar.exe"), "previous application");
        File.WriteAllText(Path.Combine(transaction, "files"), "+Quasar.exe\n");
        File.WriteAllText(Path.Combine(transaction, "previous-version"), "1.4.0");
        LauncherReplacement.SetPhase(_install, phase);
        var retired = Enumerable.Range(0, 3).Select(_ => Path.Combine(transaction, Guid.NewGuid().ToString("N") + UpdatePackageCleanup.RetiredExtension)).ToArray();
        foreach (var file in retired) File.WriteAllText(file, "replaced application file");
        return retired;
    }

    private static void Journal(QuasarUpdateOperation operation) => QuasarUpdateJournal.Write(operation);

    private static void Pointer(string path, string workingDirectory) =>
        QuasarUpdateJournal.WriteText(path, JsonSerializer.Serialize(new QuasarActiveReleasePointer
            { Version = "1.4.0", FileName = Path.Combine(workingDirectory, "Quasar"), WorkingDirectory = workingDirectory }, QuasarUpdateJournal.JsonOptions));

    private static Guid[] Remaining() => Ids(MagnetarPaths.GetQuasarStagingDirectory(), UpdatePackageCleanup.StagedPrefix);
    private Guid[] RemainingCache() => Ids(CacheRoot, "");

    private static Guid[] Ids(string directory, string prefix) => Directory.GetDirectories(directory)
        .Select(Path.GetFileName).Where(name => name!.StartsWith(prefix, StringComparison.Ordinal))
        .Select(name => Guid.TryParseExact(name![prefix.Length..], "N", out var id) ? id : Guid.Empty)
        .Where(id => id != Guid.Empty).ToArray();

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
