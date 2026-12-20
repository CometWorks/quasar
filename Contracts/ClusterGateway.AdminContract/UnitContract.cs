namespace CometWorks.ClusterGateway.AdminContract.V1;

/// <summary>units=v1: where a unit stands with its owner row.</summary>
public enum UnitState
{
    /// <summary>A node simulates it.</summary>
    Online,

    /// <summary>Its owner is handing it to another node (a grant is pending).</summary>
    Flipping,

    /// <summary>Its owner was asked to park it.</summary>
    Unloading,

    /// <summary>Parked: no node simulates it; its last save is its state.</summary>
    Offline,
}

/// <summary>units=v1: a unit's bounding sphere in world metres.</summary>
public sealed record UnitPlaceView(double X, double Y, double Z, double Radius);

/// <summary>units=v1: the unit's newest auto-save in the Registry. <c>Entities</c> counts every saved entity (its grids
/// and the loose entities riding with it). <c>Parked</c>: the save of a parked unit's final state.</summary>
public sealed record UnitSaveStamp(
    long Stamp,
    DateTimeOffset? WrittenAt,
    string Node,
    long Epoch,
    int Entities,
    bool Parked
);

/// <summary>
/// units=v1, a row of <c>GET /admin/v1/units</c>. <c>Owner</c> is the node simulating it (null while offline) at unit
/// epoch <c>Epoch</c>; <c>GrantTarget</c>/<c>GrantEpoch</c> name a pending flip. <c>Place</c> is where its owner last
/// measured it (online, within 10 s) or its parked sphere (offline). <c>LoadUs</c>: its owner's measured simulation
/// cost, microseconds per second. <c>Aboard</c>: a player sits in it. <c>Players</c>: the Steam ids of players whose
/// character rides it, when the Gateway knows character units. <c>Pin</c>: the node it is pinned or summoned to.
/// <c>Lobby</c>: it holds the dedicated lobby station (lobby mode).
/// </summary>
public sealed record UnitSummary(
    long Unit,
    UnitState State,
    string? Owner,
    long Epoch,
    string? GrantTarget,
    long? GrantEpoch,
    UnitPlaceView? Place,
    double? LoadUs,
    double? Speed,
    bool Fast,
    bool Aboard,
    ulong[] Players,
    UnitSaveStamp? Save,
    string? Pin,
    bool Lobby
);

/// <summary>units=v1, <c>GET /admin/v1/units/{unit}</c>: the summary plus the owner row's protocol state.</summary>
public sealed record UnitDetails(
    UnitSummary Summary,
    string? Previous,
    long NextEpoch,
    bool Probing,
    int PendingDecisions,
    long Unload,
    int RespawnPoints,
    double? PlaceAgeSeconds,
    string? SaveSha256,
    long? SaveBytes,
    bool OfflineProfiles
);

/// <summary>
/// units=v1, <c>GET /admin/v1/units/at?x=&amp;y=&amp;z=</c>: the unit whose sphere holds a world position
/// (<c>Covered</c>), else the nearest one. <c>Distance</c> is metres from the position to the sphere's surface, negative
/// inside. Null fields: no unit has a known place.
/// </summary>
public sealed record UnitAtPosition(
    bool Covered,
    long? Unit,
    UnitState? State,
    string? Node,
    double? Distance,
    double? Radius
);

/// <summary>units=v1: unit counts, in <see cref="ClusterCounts.Units"/> and the <c>/diag</c> registry section.</summary>
public sealed record UnitCounts(
    int Total,
    int Online,
    int Flipping,
    int Unloading,
    int Offline,
    int Pinned
);
