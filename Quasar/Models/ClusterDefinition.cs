using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Models;

public sealed class ClusterDefinition
{
    public string UniqueName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string GatewayUrl { get; set; } = string.Empty;
    public string GatewayAdminTokenEnvironmentVariable { get; set; } = string.Empty;
    public string HostCommandUrl { get; set; } = string.Empty;
    public string HostCommandTokenEnvironmentVariable { get; set; } = string.Empty;
    public string ConfigProfileId { get; set; } = string.Empty;
    public string WorldTemplateId { get; set; } = string.Empty;
    [JsonConverter(typeof(JsonStringEnumConverter<DedicatedServerGoalState>))]
    public DedicatedServerGoalState GoalState { get; set; } = DedicatedServerGoalState.Off;
    public HostContract.GatewaySpec? Gateway { get; set; }
    // Candidate for future provisioning, never an instruction to activate a running cluster.
    public ClusterPackageSelection? PackageSelection { get; set; }
    public string? DependencyManifestSha256 { get; set; }
    public int ShutdownGracePeriodSeconds { get; set; } = 60;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public ClusterShutdownProof? ShutdownProof { get; set; }
    public ClusterActivationProof? ActivationProof { get; set; }
    // SE-2368: the evidence a goal change dropped, with the spec it was for. Not part of the lifecycle identity.
    public ClusterKeptStop? KeptStop { get; set; }
    public ClusterActiveRevision? ActiveDeployment { get; set; }
    public string? PendingDeploymentHash { get; set; }
    public string? PendingRestoreHash { get; set; }
    public string? LastRestoreHash { get; set; }
    public ClusterActiveRevision? PreviousDeployment { get; set; }
    public ClusterUpdate? Update { get; set; }
    internal ClusterUpdate? ActiveUpdate => Update is { Phase: not ClusterUpdatePhase.Complete } active ? active : null;
    // SE-2095: the online roll onto a candidate staged next to the active deployment, while the cluster runs.
    public ClusterRoll? Roll { get; set; }
    public Quasar.Services.ClusterPreparationRequest? Preparation { get; set; }
    public Quasar.Services.ClusterDeploymentRequest? PreparedDeployment { get; set; }
    public bool PreparedForSelectedRelease { get; set; }
    public ClusterPreparedProfile? PreparedProfile { get; set; }
    public ClusterStagedNames? StagedNames { get; set; }
    // The saved preparation's revision while it is Quasar's own staging. Unlike PreparedDeployment it outlives a
    // dependency or package selection, so the next staging still builds on it.
    public string? StagedRevision { get; set; }
    public ClusterContentUpdateQueue? QueuedContentUpdates { get; set; }
    public ClusterRestartUpdate? RestartUpdate { get; set; }

    // A replacement preparation must never inherit an operator's queue or cancellation.
    internal bool? RestartUpdateQueued => HasPreparedUpdate && RestartUpdate?.Revision == PreparedDeployment!.Revision
        ? RestartUpdate?.Queued : null;

    [JsonIgnore]
    public bool HasPreparedUpdate => ActiveDeployment is { } active && PreparedDeployment is { } prepared
        && prepared.ExpectedRevision == active.Revision && prepared.Revision != active.Revision;

    internal string GetLifecycleId() => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            UniqueName, GoalState, UpdatedAtUtc, GatewayUrl, HostCommandUrl, Gateway,
            ConfigProfileId, WorldTemplateId, ShutdownGracePeriodSeconds,
        }))).ToLowerInvariant();

    internal bool HasCleanShutdownProof() => ShutdownProof?.LifecycleId == GetLifecycleId();

    internal bool HasActivationProof() => ActivationProof?.LifecycleId == GetLifecycleId();

    /// <summary>Why lifecycle changes are refused while an operation runs: the update and what it waits for, and the way out of it.</summary>
    internal string BusyMessage(string action)
    {
        string message = $"Finish the current setup, update or activation before {action}.";
        if (Update is not { Phase: not ClusterUpdatePhase.Complete } update) return message;
        message += $" Update {update.Id} is in {update.Phase}" + (update.LastError is null ? "." : ": " + update.LastError);
        return PendingDeploymentHash is null && PendingRestoreHash is null
            ? message + " To stop waiting, use cluster update-abandon or Abandon update in Maintenance."
            : message;
    }

    // Nothing of this lifecycle runs: it shut down cleanly, or was activated and has not started since.
    // requireRun also refuses a first deployment that never ran, so there is no saved cluster state yet.
    internal bool IsProvenStopped(bool requireRun = false) => HasCleanShutdownProof()
        || HasActivationProof() && (!requireRun || ActivationProof!.CleanShutdownAt is not null);

    public ClusterDefinition Clone() => new()
    {
        UniqueName = UniqueName,
        DisplayName = DisplayName,
        GatewayUrl = GatewayUrl,
        GatewayAdminTokenEnvironmentVariable = GatewayAdminTokenEnvironmentVariable,
        HostCommandUrl = HostCommandUrl,
        HostCommandTokenEnvironmentVariable = HostCommandTokenEnvironmentVariable,
        ConfigProfileId = ConfigProfileId,
        WorldTemplateId = WorldTemplateId,
        GoalState = GoalState,
        Gateway = Gateway is null ? null : Gateway with { Ports = [.. Gateway.Ports] },
        PackageSelection = PackageSelection,
        DependencyManifestSha256 = DependencyManifestSha256,
        ShutdownGracePeriodSeconds = ShutdownGracePeriodSeconds,
        UpdatedAtUtc = UpdatedAtUtc,
        ShutdownProof = ShutdownProof,
        ActivationProof = ActivationProof,
        KeptStop = KeptStop,
        ActiveDeployment = ActiveDeployment,
        PendingDeploymentHash = PendingDeploymentHash,
        PendingRestoreHash = PendingRestoreHash,
        LastRestoreHash = LastRestoreHash,
        PreviousDeployment = PreviousDeployment,
        Update = Update,
        Roll = Roll,
        Preparation = Preparation,
        PreparedDeployment = PreparedDeployment,
        PreparedForSelectedRelease = PreparedForSelectedRelease,
        PreparedProfile = PreparedProfile,
        StagedNames = StagedNames,
        StagedRevision = StagedRevision,
        RestartUpdate = RestartUpdate,
        QueuedContentUpdates = QueuedContentUpdates is { } queued ? queued with { Items = [.. queued.Items] } : null,
    };
}

public sealed record ClusterRestartUpdate(string Revision, bool Queued);

// Requested observations only; these are not downloaded or prepared content pins.
public sealed record ClusterContentUpdateQueue(string DeploymentRevision, DateTimeOffset QueuedAt,
    ClusterContentUpdateTarget[] Items);
public sealed record ClusterContentUpdateTarget(string Kind, string Id, string Name, string TargetVersion,
    DateTimeOffset ObservedAt);

public sealed record ClusterPackageSelection(long Revision, string Version, string Sha256,
    string Commit, string IdempotencyKey);
public sealed record ClusterPreparedProfile(string ProfileId, string DeploymentRevision, string? ProfileSha256 = null);
/// <summary>In-game names waiting for the next activation. Every staging builds on them, whichever preparation it starts from.</summary>
public sealed record ClusterStagedNames(string? ServerName, string? WorldName);

// Recorded before Gateway teardown, so a lost Host response does not erase the
// authoritative clean-Down observation. Valid only for the exact lifecycle identity.
public sealed record ClusterShutdownProof(string LifecycleId, DateTimeOffset CleanShutdownAt,
    HostContract.GatewayStopFence StopFence);

// Written with the activation that follows a clean Down, or with the first deployment. Every way of
// running the Gateway changes the lifecycle identity first, so while it matches, the activated Gateway
// has not run. CleanShutdownAt is the clean Down it replaced, null for a first deployment.
public sealed record ClusterActivationProof(string LifecycleId, DateTimeOffset? CleanShutdownAt);

// SE-2368: the last proven stop, kept when a goal change or a recovery dropped its evidence. A Start followed by a
// Stop before the Host got the new spec leaves the Host exactly as the evidence found it; under goal Off the reconciler
// then binds the evidence again. StopFence is null for an activation that never ran.
public sealed record ClusterKeptStop(HostContract.GatewaySpec Gateway, ClusterRoll? Roll, DateTimeOffset? CleanShutdownAt,
    HostContract.GatewayStopFence? StopFence);

public sealed record ClusterActiveRevision(string Revision, ClusterHostRevision[] Hosts, DateTimeOffset ActivatedAt,
    string? PackageVersion = null)
{
    public ClusterDeploymentProvenance? Provenance { get; init; }
    /// <summary>Hash of the configuration profile this deployment was staged from; null when unknown (a deployment
    /// from before it was recorded, or from guided setup).</summary>
    public string? ProfileSha256 { get; init; }
}
public sealed record ClusterDeploymentProvenance(ClusterPackageSelection PackageSelection,
    string DependencyManifestSha256, Quasar.Services.ClusterPreparationRequest Preparation);
public sealed record ClusterHostRevision(string HostId, string CommandUrl, string TokenEnvironmentVariable,
    HostContract.HostActiveDeployment Deployment);

public enum ClusterUpdatePhase { Stopping, Activating, Starting, Complete, Reverting }

/// <summary>SE-2095: a roll Quasar staged and started. <paramref name="Candidate"/> is the prepared deployment each Host
/// keeps next to the active one; <paramref name="Components"/> what differs (one component).</summary>
public sealed record ClusterRoll(Guid Id, string Revision, Quasar.Services.ClusterDeploymentRequest Candidate,
    string[] Components, DateTimeOffset StartedAt, string Actor);
public sealed record ClusterUpdate(Guid Id, Quasar.Services.ClusterDeploymentRequest Deployment,
    ClusterActiveRevision Previous, bool Rollback, ClusterUpdatePhase Phase, DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt, string? LastError = null, bool BackupRequired = false, DateTimeOffset? PhaseStartedAt = null,
    DedicatedServerGoalState? GoalBefore = null, Guid? Backup = null, string? Failure = null, Guid? RevertRestoreId = null,
    Quasar.Services.ClusterRestoreRequest? Revert = null,
    // An update despite a recorded dirty shutdown: the Dirty list the operator accepted, and whether
    // its fenced stop of the Gateway has happened.
    string[]? DirtyShutdown = null, bool FencedStop = false, bool SkipBackup = false,
    // The world's one-time conversion to units: what the update is doing about it, or what it did.
    string? WorldConversion = null);
