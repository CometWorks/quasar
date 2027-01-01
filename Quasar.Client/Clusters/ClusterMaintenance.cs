namespace Quasar.Client.Clusters;

public sealed record MaintenanceBackup(Guid SnapshotId, DateTimeOffset CreatedAt, string Consistency, bool Online);
public sealed record MaintenanceContent(string Name, string Kind, string TargetVersion);
public sealed record MaintenanceUpdate(Guid Id, string Phase, bool HasBackup, string? LastError,
    int Stage = 0, int StageCount = 0, string? Activity = null);
public sealed record MaintenanceJob(Guid Id, string Action, string Message, bool Complete, bool Failed, string? Document = null,
    int Stage = 0, int StageCount = 0)
{
    internal bool StartsUpdate => Action is "apply" or "apply-dirty" or "rollback" or "update-json";
}
public sealed record ClusterMaintenance(string? ActiveRevision, bool Latest, string? LatestVersion, bool HasPreparation,
    bool HasSelection, bool HasFrozenDependencies, string? ConfigProfile, string? PreparedActivation, bool Prepared,
    bool Stopped, bool HasGateway, bool CleanStop, bool PendingActivation, bool RollbackAvailable,
    bool MayEditConfigs, MaintenanceContent[]? Queued, MaintenanceUpdate? Update, MaintenanceBackup[] Backups, MaintenanceJob? Job,
    bool LatestSelected = false, bool? ProfileChanged = null, bool ProfileStaged = false,
    ClusterProfileChoice[]? Profiles = null, string? PendingProfile = null,
    string? StagedRelease = null, string? StagedProfile = null, bool StagedProfileStale = false,
    bool? RestartUpdateQueued = null)
{
    /// <summary>Revision of the prepared deployment, which apply and queue requests must name.</summary>
    internal string? PreparedRevision()
    {
        if (PreparedActivation is null) return null;
        using var parsed = System.Text.Json.JsonDocument.Parse(PreparedActivation);
        return parsed.RootElement.GetProperty("revision").GetString();
    }
}
