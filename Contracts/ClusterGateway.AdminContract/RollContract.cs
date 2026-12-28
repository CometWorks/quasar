namespace CometWorks.ClusterGateway.AdminContract.V1;

/// <summary>SE-2095: starts one roll round onto <paramref name="Candidate"/>, a deployment revision prepared and staged
/// on every Host next to the current one. Starting the same candidate again resumes an aborted round.</summary>
public sealed record RollRequest(string Candidate);

/// <summary>Stops the round where it is. A recycle already draining finishes; no new step starts. SE-2097: the same
/// body says why for <c>POST /admin/v1/roll/rollback</c>.</summary>
public sealed record RollAbortRequest(string Reason);

/// <summary>SE-2097 adds <see cref="RolledBack"/> (every regular node back on the deployment's revision, the candidate
/// no longer admitted) and <see cref="Confirmed"/> (the candidate became the deployment's revision).</summary>
public enum RollState
{
    Rolling,
    Rolled,
    Aborted,
    RolledBack,
    Confirmed,
}

/// <summary>One step of a round: <c>spare</c> restarts a hot spare on the candidate, <c>recycle</c> drains a serving
/// node into the candidate spare and restarts its slot on the candidate as the next spare.</summary>
public sealed record RollStep(
    string Kind,
    string Node,
    long Epoch,
    string? Spare,
    DateTimeOffset StartedAt
);

/// <summary>A health gate checked after a step settled, before the next one starts.</summary>
public sealed record RollGate(string Name, bool Passed, string Detail);

/// <summary><paramref name="Assigned"/> is the revision the slot spawns from; <paramref name="Running"/> the one its
/// live, proven incarnation runs (null while none has proven its configuration).</summary>
public sealed record RollSlot(
    string SlotKey,
    string Node,
    NodeRole Role,
    bool Spare,
    string Assigned,
    string? Running
);

/// <summary><paramref name="Back"/>: the round rolls (or rolled) back onto <paramref name="Current"/> (SE-2097).
/// <paramref name="From"/>: once Confirmed, the revision the deployment had before.</summary>
public sealed record RollStatus(
    string Current,
    string? Candidate,
    RollState? State,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    int StepsDone,
    RollStep? Step,
    string? AbortReason,
    RollGate[] LastGates,
    RollSlot[] Slots,
    bool Back = false,
    string? From = null
)
{
    /// <summary>Revision in a fresh poll from the parked WA. Null while missing, promoting or unknown.</summary>
    public string? StandbyRevision { get; init; }
}
