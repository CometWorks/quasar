extern alias Updater;

using System.Reflection;
using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Updates;
using Xunit;

namespace Quasar.Tests;

// DIS-0121: Updates\Staged\Package-<id> and <install>\.update-cache\<id> settle at the packages recovery needs.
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
    public void StalePackagesAreRemovedWhileTheJournalOperationAndUnrelatedEntriesStay()
    {
        var (stale, older, current) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { stale, older, current }) { Staged(id); Cached(id); }
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = UpdateStage.Healthy });
        var legacy = Directory.CreateDirectory(Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), "1.4.0")).FullName;
        var bootstrap = Directory.CreateDirectory(Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), "Bootstrap-1.4.0")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(CacheRoot, "not-an-operation")).FullName;
        File.WriteAllText(Path.Combine(CacheRoot, "acl-probe.txt"), "probe");

        Assert.True(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.True(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));

        Assert.Equal([current], Remaining());
        Assert.Equal([current], RemainingCache());
        Assert.True(Directory.Exists(legacy) && Directory.Exists(bootstrap) && Directory.Exists(unrelated));
        Assert.True(File.Exists(Path.Combine(CacheRoot, "acl-probe.txt")));
    }

    [Fact]
    public void PackagesReferencedByRecoveryStateAreKept()
    {
        var (transaction, previousPointer, rollbackPointer, retrySettings, failed, stale) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { transaction, previousPointer, rollbackPointer, retrySettings, failed, stale }) { Staged(id); Cached(id); }
        // A failed retry still reads the administrator's resolved settings from the earlier package.
        Journal(new QuasarUpdateOperation { Id = failed, Version = "1.5.0", Stage = UpdateStage.Failed,
            ResolvedSettings = Path.Combine(Staged(retrySettings), "Settings", "appsettings.json") });
        QuasarUpdateJournal.WriteText(Path.Combine(LauncherReplacement.TransactionDirectory(_install), "operation-id"), transaction.ToString());
        LauncherReplacement.SetPhase(_install, "committed");
        Pointer(MagnetarPaths.GetQuasarActiveReleasePath() + ".previous", Path.Combine(Staged(previousPointer), "extracted"));
        Pointer(Path.Combine(_install, "Updates", "active-release.json.rollback"), Cached(rollbackPointer));

        Assert.True(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.True(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));

        Guid[] kept = [transaction, previousPointer, retrySettings, failed];
        Assert.Equal(kept.Order(), Remaining().Order());
        Assert.Equal(new[] { transaction, rollbackPointer, failed }.Order(), RemainingCache().Order());
    }

    public static TheoryData<string> InProgress => ["Queued", "Downloading", "Verified", "Restarting", "maintenance", "attempted", "bootstrap-request"];

    [Theory]
    [MemberData(nameof(InProgress))]
    public void NothingIsRemovedWhileAnUpdateIsInProgress(string state)
    {
        var (stale, current) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { stale, current }) { Staged(id); Cached(id); }
        var stage = Enum.TryParse<UpdateStage>(state, out var parsed) ? parsed : UpdateStage.Ready;
        Journal(new QuasarUpdateOperation { Id = current, Version = "1.5.0", Stage = stage });
        if (state == "maintenance") QuasarUpdateJournal.WriteText(Path.Combine(MagnetarPaths.GetQuasarUpdatesDirectory(), "application-maintenance"), current.ToString());
        if (state == "attempted") LauncherReplacement.SetPhase(_install, "attempted");
        if (state == "bootstrap-request") QuasarUpdateJournal.WriteText(MagnetarPaths.GetQuasarBootstrapUpdateRequestPath(), "{}");

        Assert.False(UpdatePackageCleanup.PruneStaged(_install, NullLogger.Instance));
        Assert.False(UpdatePackageCleanup.PruneCache(_install, NullLogger.Instance));

        Assert.Equal(2, Remaining().Length);
        Assert.Equal(2, RemainingCache().Length);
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

        Assert.Equal(new[] { locked, current }.Order(), RemainingCache().Order());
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
            Assert.Contains(denied, RemainingCache());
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
    public async Task UpdaterPrunesItsCacheAtStartAndAgainOnlyAfterTheJournalChanges()
    {
        var (stale, first, second) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { stale, first }) Cached(id);
        Journal(new QuasarUpdateOperation { Id = first, Version = "1.5.0", Stage = UpdateStage.Healthy });
        var installation = new Updater::Quasar.Updates.QuasarServiceInstallation { InstallDirectory = _install, DataDirectory = _root };
        var updater = new Updater::QuasarUpdater(installation, NullLogger<Updater::QuasarUpdater>.Instance);

        await updater.PruneUpdateCacheAsync(CancellationToken.None);
        Assert.Equal([first], RemainingCache());

        Cached(second);
        await updater.PruneUpdateCacheAsync(CancellationToken.None);
        Assert.Equal(new[] { first, second }.Order(), RemainingCache().Order());

        Journal(new QuasarUpdateOperation { Id = second, Version = "1.5.1", Stage = UpdateStage.Healthy });
        await updater.PruneUpdateCacheAsync(CancellationToken.None);
        Assert.Equal([second], RemainingCache());
    }

    public void Dispose()
    {
        _cache.SetValue(null, _previous);
        Directory.Delete(_root, true);
    }

    private string CacheRoot => Path.Combine(_install, UpdatePackageCleanup.CacheDirectoryName);

    private static string Staged(Guid id)
    {
        var path = Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), UpdatePackageCleanup.StagedPrefix + id.ToString("N"));
        Directory.CreateDirectory(Path.Combine(path, "extracted", "Quasar"));
        File.WriteAllText(Path.Combine(path, "extracted", "Quasar", "payload.bin"), id.ToString());
        return path;
    }

    private string Cached(Guid id)
    {
        var path = Path.Combine(CacheRoot, id.ToString("N"));
        Directory.CreateDirectory(Path.Combine(path, "extracted"));
        File.WriteAllText(Path.Combine(path, "extracted", "payload.bin"), id.ToString());
        return path;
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
