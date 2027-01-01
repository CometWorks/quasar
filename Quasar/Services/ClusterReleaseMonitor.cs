using Quasar.Models;
using Quasar.Services.Updates;

namespace Quasar.Services;

/// <summary>Observes published cluster packages; never stages or activates them.</summary>
public sealed class ClusterReleaseMonitor(ClusterCatalog catalog, ClusterPackageService packages,
    QuasarUpdateOptions options,
    ILogger<ClusterReleaseMonitor> logger) : BackgroundService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ClusterReleaseSnapshot _snapshot = new(null, null, null);

    public event Action? Changed;

    public ClusterReleaseSnapshot GetSnapshot() => Volatile.Read(ref _snapshot);

    private int _refreshing;

    /// <summary>Starts a background release check when the last one is older than <paramref name="maxAge"/>, so a
    /// page visit sees a newly published release without waiting for the periodic check. Never blocks the caller.</summary>
    public void RefreshIfStale(TimeSpan maxAge)
    {
        if (GetSnapshot().LastCheckedUtc is { } checkedAt && DateTimeOffset.UtcNow - checkedAt < maxAge) return;
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try { await CheckNowAsync(); }
            catch (Exception error) { logger.LogWarning(error, "On-demand cluster release check failed."); }
            finally { Volatile.Write(ref _refreshing, 0); }
        });
    }

    public static bool IsUpdateAvailable(ClusterDefinition cluster, ClusterPackageRelease? release) =>
        cluster.PackageSelection is { } selection && release is not null
        && (selection.Version != release.Version || !selection.Sha256.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase));

    public static bool IsOnLatestRelease(ClusterDefinition cluster, ClusterPackageRelease? release)
    {
        if (release is null || cluster.ActiveDeployment is null)
            return false;

        var activeSelection = GetActiveSelection(cluster);
        return activeSelection is not null && activeSelection.Version == release.Version
            && activeSelection.Sha256.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    public static string? GetDeployedVersion(ClusterDefinition cluster) =>
        cluster.ActiveDeployment?.PackageVersion ?? GetActiveSelection(cluster)?.Version;

    private static ClusterPackageSelection? GetActiveSelection(ClusterDefinition cluster) =>
        cluster.ActiveDeployment is null ? null : cluster.ActiveDeployment.Provenance?.PackageSelection
            // Existing first deployments predate the recorded active package version.
            ?? (cluster.ActiveDeployment.PackageVersion is null
                && cluster.PackageSelection is { Revision: 1 } selection
                && cluster.PreviousDeployment is null && cluster.PreparedDeployment is null
                && cluster.Update is null ? selection : null);

    public async Task CheckNowAsync(CancellationToken token = default)
    {
        if (!options.Enabled || !OperatingSystem.IsLinux()
            || !catalog.GetClusters().Any(cluster => cluster.PackageSelection is not null)) return;

        await _gate.WaitAsync(token);
        try
        {
            try
            {
                var release = await packages.GetReleaseAsync(null, token);
                SetSnapshot(new(release, DateTimeOffset.UtcNow, null, packages.UsesArchiveOverride));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Cluster release check failed.");
                SetSnapshot(new(null, DateTimeOffset.UtcNow, error.Message, packages.UsesArchiveOverride));
            }
        }
        finally { _gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled || !OperatingSystem.IsLinux()) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await CheckNowAsync(stoppingToken);
                await Task.Delay(options.CheckInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void SetSnapshot(ClusterReleaseSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        Changed?.Invoke();
    }
}

/// <param name="FromArchive">The release is the package QUASAR_CLUSTER_ARCHIVE_URL names, not the latest published one.</param>
public sealed record ClusterReleaseSnapshot(ClusterPackageRelease? Release,
    DateTimeOffset? LastCheckedUtc, string? Error, bool FromArchive = false);
