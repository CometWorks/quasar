using Quasar.Services;

namespace Quasar.Client.Fleet;

public sealed record SetupMachine(HostRegistration Host, bool Connected);
public sealed record SetupProfile(string Id, string Name, string[] PendingDefaults);
public sealed record SetupLookup(string? Id = null, Guid? Attempt = null);
public sealed record SetupSubmission(ClusterSetupRequest Request, Guid Attempt);
public sealed record SetupRegistration(string Id, string Name, string Url, string CredentialReference);
public sealed record SetupSnapshot(SetupMachine[] Machines, ConversionDestination[] Worlds, SetupProfile[] Profiles,
    string? HostError, bool Enroll, ClusterSetupStatus? Status, ClusterSetupRequest? ActiveRequest,
    bool Registered, string? ProgressMessage, int? Percent, string? AttemptError, SetupAttempt[]? Unfinished = null,
    SetupDraft? Draft = null);
/// <summary>A cluster setup that has not reached "Ready to start": still running, interrupted or failed.</summary>
public sealed record SetupAttempt(string Id, string Name, string Phase, string? Error, string? FailedPhase,
    DateTimeOffset UpdatedAt, bool Running, string? Progress);
/// <summary>The settings of the cluster setup being prepared, shared by every admin until it is deployed or discarded.</summary>
public sealed record SetupDraft(string Id, string Name, string World, string Profile, string Gateway, int Port, int Spares,
    bool DefaultPlugins, SetupDraftMachine[] Machines, int Revision = 0, string? UpdatedBy = null, DateTimeOffset? UpdatedAt = null,
    ClusterRegionPlan? Regions = null);
public sealed record SetupDraftMachine(string HostId, bool Selected, int Nodes);
/// <summary>Saves a draft made from <paramref name="BaseRevision"/>; a stale base is not applied.</summary>
public sealed record SetupDraftSave(SetupDraft Draft, int BaseRevision);
/// <summary>The stored draft after a save. <paramref name="Saved"/> is false when another admin changed it first.</summary>
public sealed record SetupDraftResult(SetupDraft? Draft, bool Saved);
