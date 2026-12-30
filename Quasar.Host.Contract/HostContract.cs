using System.Text.Json.Serialization;

namespace Quasar.Host.Contract.V1;

public sealed record HostManagedCredentials(string ClusterId, string AdminToken, string JoinToken,
    Dictionary<string, string> ExecutorTokens, string? Generation = null);

/// <summary>A cluster Gateway's Steam game server login token (GSLT). A secret: never logged or echoed.</summary>
public sealed record HostSteamLoginToken(string Token);

public static class ManagedCredentialReference
{
    public static string Cluster(string cluster, string purpose) => "QSR_MANAGED_" + Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("cluster:" + cluster + ":" + purpose)));
}

/// <summary>
/// The credential a Quasar.Agent presents on Quasar's /ws/agent socket. Quasar derives one per standalone
/// server from its own key. A Host derives one from its enrollment credential for the cluster nodes it
/// starts, so the nodes never see that credential.
/// </summary>
public static class AgentSocketToken
{
    public const string HeaderName = "X-Quasar-Agent-Token";
    public const string EnvironmentVariable = "QUASAR_AGENT_TOKEN";

    public static string Derive(string secret, string scope) => Convert.ToHexString(
        System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret),
            System.Text.Encoding.UTF8.GetBytes("quasar-agent:" + scope))).ToLowerInvariant();

    public static string ForHost(string hostCredential) => Derive(hostCredential, "host");

    public static string ForNode(string hostAgentKey, string cluster, string slot, string node, string role, string attempt) =>
        Derive(hostAgentKey, System.Text.Json.JsonSerializer.Serialize(new[] { cluster, slot, node, role, attempt }));
}

public static class HostProtocol
{
    public const int Version = 1;
    public const string HeaderName = "X-Quasar-Host-Protocol";
    public const string RoutePrefix = "/host/v1";
    public const string StatusRoute = RoutePrefix + "/status";
    public const string SteamClientLibraryRoute = RoutePrefix + "/steam-client-library";

    public static string AttachmentRoute(string clusterId) =>
        $"{RoutePrefix}/attachments/{Uri.EscapeDataString(clusterId)}";

    public static string GatewayRoute(string clusterId) =>
        $"{RoutePrefix}/gateways/{Uri.EscapeDataString(clusterId)}";

    /// <summary>SE-2198: PUT a <see cref="GatewaySpec"/> for the cluster's region relay on this Host. It takes the
    /// same goal, fence and start generation rules as the Gateway, without player access intent.</summary>
    public static string RelayRoute(string clusterId) =>
        $"{RoutePrefix}/relays/{Uri.EscapeDataString(clusterId)}";

    /// <summary>PUT a <see cref="HostSteamLoginToken"/> to set a cluster's Steam game server login token, DELETE to clear
    /// it. The Host passes it to the cluster's Gateway only, when it next starts the Gateway process.</summary>
    public static string SteamLoginTokenRoute(string clusterId) =>
        $"{RoutePrefix}/steam-login-tokens/{Uri.EscapeDataString(clusterId)}";

    /// <summary>DELETE detaches a deleted cluster from the Host; <c>?sha256=</c> fences it to the active bundle.</summary>
    public static string ClusterRoute(string clusterId) =>
        $"{RoutePrefix}/clusters/{Uri.EscapeDataString(clusterId)}";
}

public sealed record HostEnvelope<T>(int ProtocolVersion, DateTimeOffset CapturedAt, T Data);

public sealed record HostErrorEnvelope(int ProtocolVersion, DateTimeOffset CapturedAt, HostError Error);

public sealed record HostError(string Code, string Message);

// Preparation only: never a spawn specification or permission to activate a cluster.
public sealed record ClusterDeploymentInputs(string ClusterId, long PackageSelectionRevision,
    string PackageVersion, string PackageSha256, string PackageCommit, string DependencyManifestSha256,
    string PackageDirectory, string DependencyDirectory, Dictionary<string, DeploymentFile> Files);

public sealed record DeploymentFile(string Sha256, long Bytes, bool Executable);
public sealed record PreparedClusterDeployment(string Directory, string InputsSha256, string EnvironmentFile);

public sealed record HostStatus(
    string ExecutorId,
    string HostId,
    HostAttachmentStatus[] Attachments,
    GatewayStatus[]? Gateways = null,
    bool GatewayStopFencing = false,
    bool SteamClientLibrary = false,
    DateTimeOffset? StartedAt = null,
    string[]? Warnings = null,
    bool ClusterDetach = false,
    HostNodeFailure[]? NodeFailures = null,
    bool PlayerAccessFencing = false,
    // SE-2198: the region relays (gateway-rs) of clusters whose bundle on this Host has one. Null from a Host
    // that cannot run them; such a Host cannot serve as a region host.
    GatewayStatus[]? Relays = null,
    // SE-2296: the shared storage services (cluster-storage) of clusters whose bundle on this Host has one: the
    // Gateway host of a deployment with several Hosts. The Host runs one while the Gateway's goal is On. Null from
    // a Host that cannot run them; such a Host cannot be the Gateway host of a deployment with several Hosts.
    GatewayStatus[]? Storages = null,
    // SE-2651: this Host can send a snapshot without the files the backup store already has
    // (GET snapshots/…?index=true, POST snapshots/…?sparse=true).
    bool SparseSnapshots = false,
    // SE-4087: this Host keeps a cluster's Steam game server login token (PUT/DELETE steam-login-tokens/…) and gives
    // it to that cluster's Gateway only, as CLUSTER_STEAM_LOGIN_TOKEN.
    bool SteamLoginToken = false,
    // SE-2873: this Host can plan a stopped snapshot instead of writing it (HostSnapshotRequest.Incremental) and
    // stream it from the runtime as sparse frames, reading only the files the backup store lacks.
    bool IncrementalSnapshots = false,
    // This Host converts a partition world into world units when a units-only cluster release is activated
    // (POST unit-conversions/{clusterId} before the activation).
    bool UnitConversion = false);

/// <summary>Why a node slot's last launch on this Host failed. <c>Cause</c> is the exception the node reported, when it
/// reported one; <c>LogPath</c> is the node's own log on this Host. Null when there is none.</summary>
public sealed record HostNodeFailure(string ClusterId, string SlotKey, string Failure, string? Cause, string? LogPath);

/// <summary>What the Host stopped supervising: the state files it moved (attachment, gateway,
/// deployment) and where they went. Runtime data, launch records and snapshots stay in place.</summary>
public sealed record HostClusterDetach(string ClusterId, string[] Detached, string? ArchiveDirectory);

/// <summary>Result of staging Valve's steamclient.so for the Gateway's Steam frontend on this Host.</summary>
public sealed record HostSteamClientLibrary(string Path, string Sha256, bool Installed);

public sealed record HostAttachmentStatus(
    string ClusterId,
    string GatewayUrl,
    bool ActualizationConfigured,
    string? BundleManifestSha256,
    string? RunRoot,
    string? CandidateBundleManifestSha256 = null
);

public sealed record HostAttachmentSpec(
    string ClusterId,
    string GatewayUrl,
    string TokenEnvironmentVariable,
    string? BundleManifestPath = null,
    string? BundleManifestSha256 = null,
    string? RunRoot = null,
    // SE-2095: a roll's candidate bundle, staged next to the active one. A slot spawns from it when the Gateway's
    // plan names its revision; the Gateway keeps running from the active bundle.
    string? CandidateBundleManifestPath = null,
    string? CandidateBundleManifestSha256 = null);

/// <summary>SE-2095: stages (PUT) or previews (POST) a roll candidate next to the active bundle, or clears it
/// (candidate fields null). <paramref name="ExpectedBundleManifestSha256"/> fences the active bundle.</summary>
public sealed record HostRollCandidate(string ClusterId, string ExpectedBundleManifestSha256,
    string? CandidateBundleManifestPath, string? CandidateBundleManifestSha256);

/// <summary>SE-2097: makes the staged roll candidate the active bundle once the Gateway confirmed it. Nodes keep
/// running; the Gateway keeps running from the bundle it was started from, which a roll never replaces.
/// <paramref name="ExpectedBundleManifestSha256"/> fences the bundle that was active. Answers the new active
/// deployment, also when it is replayed after the promotion.</summary>
public sealed record HostRollPromotion(string ClusterId, string ExpectedBundleManifestSha256,
    string CandidateBundleManifestSha256);

/// <summary>What differs between the active bundle and the candidate on this Host. <paramref name="Components"/> names
/// each changed component (<c>cluster</c>, <c>plugin:ID</c>, <c>gateway</c>); <paramref name="Refusals"/> lists what a
/// roll cannot carry. A roll needs no refusal and one component over all Hosts. <paramref name="CandidateCompatibility"/>
/// is the candidate cluster build's compatibility contract, which a Gateway swap checks first (SE-2104).</summary>
public sealed record HostRollCandidateStatus(string ClusterId, string HostId, string Revision,
    string? CandidateRevision, string? CandidateBundleManifestSha256, string[] Components, string[] Refusals,
    string? CandidateCompatibility = null);

[JsonConverter(typeof(JsonStringEnumConverter<GatewayGoal>))]
public enum GatewayGoal { Off, On }

[JsonConverter(typeof(JsonStringEnumConverter<GatewayObservedState>))]
public enum GatewayObservedState { Missing, Running, Failed, UnmanagedConflict }

public sealed record GatewaySpec(
    string ClusterId,
    GatewayGoal Goal,
    string BundleManifestPath,
    string BundleManifestSha256,
    string ConfigRevision,
    int[] Ports,
    string RunRoot,
    GatewayStopFence? StopFence = null, Guid? StartGeneration = null, bool Recover = false,
    // With Recover: the recovery start may also take a new revision and slot inventory (an update despite a dirty shutdown).
    bool RecoveryUpdate = false, GatewayPlayerAccessIntent? PlayerAccess = null);

// Durable launch intent, independent of the short-lived player decisions supplied to the Gateway.
public sealed record GatewayPlayerAccessIntent(long Revision, bool Enabled, bool Whitelist);

public sealed record GatewayStopFence(int ProcessId, DateTimeOffset LaunchedAt);

public sealed record GatewayStatus(
    string ClusterId,
    GatewayGoal Goal,
    GatewayObservedState Observed,
    string BundleManifestSha256,
    string ConfigRevision,
    int[] Ports,
    string RunRoot,
    int? ProcessId,
    DateTimeOffset? LaunchedAt,
    string? Failure,
    GatewayStopFence? CompletedStopFence = null, Guid? StartGeneration = null,
    // The last lines the failed Gateway wrote to stdout or stderr, oldest first. Null when the Host did not capture them.
    string[]? Output = null, GatewayProcessMetrics? Metrics = null,
    // Failed under goal On: launches in a row that did not stay up. A Host that reports this also refuses
    // to persist an Off goal over a live process that the goal's fence does not name. Null otherwise.
    int? LaunchAttempts = null);

/// <summary>Process totals; CPU 100% equals one logical CPU. Null CPU until two samples exist.</summary>
public sealed record GatewayProcessMetrics(DateTimeOffset CapturedAt, double? CpuPercent, long MemoryWorkingSetBytes);

public sealed record HostDeploymentActivation(string ClusterId, string? ExpectedBundleManifestSha256,
    string BundleManifestPath, string BundleManifestSha256, string GatewayUrl, string ExecutorTokenEnvironmentVariable);
public sealed record HostActiveDeployment(string ClusterId, string Revision, string BundleManifestSha256,
    HostAttachmentSpec Attachment, GatewaySpec? Gateway, string[]? RequiredHosts = null,
    // SE-2198: the region relay this Host runs for the deployment (goal Off at activation), when the bundle has one.
    GatewaySpec? Relay = null,
    // SE-2296: the shared storage service this Host runs for the deployment, when the bundle has one.
    GatewaySpec? Storage = null,
    // Preview only: activating this bundle converts the world into world units first.
    bool UnitConversion = false);

/// <summary>The answer of POST unit-conversions/{clusterId}. <paramref name="Required"/>: the world still holds
/// partitions and the conversion is prepared; the activation of the same request applies it.</summary>
public sealed record HostUnitConversion(string ClusterId, bool Required, string? Summary);

public sealed record HostDeploymentPreparation(string ClusterId, string InstallationDirectory,
    string InputsSha256, string SpecificationJson, string SpecificationSha256, string WorldDirectory,
    string ConfigurationDirectory, string? ModDirectory = null);
public sealed record HostPreparedConfiguration(string HostId, string Revision, string Manifest, string Sha256);

// Online: copy a running cluster without stopping it, at most BytesPerSecond. On the Gateway Host, the Gateway's
// registry copy (RegistryArtifactId, with its RegistrySha256) stands in for the live registry database.
// Incremental (SE-2873, stopped captures only): the Host lists the runtime without writing an archive. The answer has no
// archive hash or length; the snapshot exists only as the sparse stream the caller then takes (?index, ?sparse).
public sealed record HostSnapshotRequest(string ClusterId, Guid SnapshotId, string ExpectedBundleManifestSha256, string CaptureFence,
    bool Online = false, string? RegistryArtifactId = null, string? RegistrySha256 = null, long BytesPerSecond = 0,
    bool Incremental = false);
public sealed record HostSnapshot(string ClusterId, string HostId, Guid SnapshotId, string Revision,
    string BundleManifestSha256, string ArchiveSha256, long ArchiveBytes);
public sealed record HostSnapshotRestore(string ClusterId, Guid RestoreId, Guid SnapshotId, string ArchiveSha256,
    string CandidateManifestPath, string CandidateManifestSha256, string CandidateExecutorTokenEnvironmentVariable);

public sealed record HostRecoveryReadiness(string HostId, string BundleManifestSha256);

public sealed record HostConversionPaths(string HostId, string Directory, string ConfigurationDirectory, string RuntimeDirectory);
