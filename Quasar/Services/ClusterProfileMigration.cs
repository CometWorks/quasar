using Magnetar.Protocol.Runtime;

namespace Quasar.Services;

/// <summary>
/// One-time startup migration for the cluster profile mark. Profiles that a deployed cluster uses, as its current
/// profile or one staged for its next update, become cluster profiles; every other profile stays unmarked, for
/// standalone Magnetar servers. A marker file records the run, so later starts skip it. New clusters get a marked
/// copy of their profile from setup or conversion.
/// </summary>
internal sealed class ClusterProfileMigration(ClusterCatalog clusters, QuasarConfigProfileCatalog profiles,
    ILogger<ClusterProfileMigration> logger) : IHostedService
{
    internal static string MarkerPath => Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ConfigProfiles", ".cluster-profiles-marked");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(MarkerPath)) return;
        try
        {
            await RunAsync(cancellationToken);
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            await File.WriteAllTextAsync(MarkerPath, DateTimeOffset.UtcNow.ToString("O") + Environment.NewLine, cancellationToken);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Not recorded, so the next start tries again; nothing depends on it before then.
            logger.LogWarning(error, "Could not mark the configuration profiles of deployed clusters. Quasar tries again at its next start.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        var used = clusters.GetClusters().Where(cluster => cluster.ActiveDeployment is not null)
            .SelectMany(cluster => new[] { cluster.ConfigProfileId, cluster.PreparedProfile?.ProfileId })
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var id in used)
            if (await profiles.MarkClusterProfileAsync(id!, cancellationToken))
                logger.LogInformation("Marked configuration profile {Profile} as a cluster profile because a deployed cluster uses it.",
                    profiles.GetProfile(id!)?.Name ?? id);
    }
}
