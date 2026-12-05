using System.Text.Json.Serialization;

namespace CometWorks.ClusterGateway.AdminContract.V1;

public sealed record LobbyPosition(
    [property: JsonRequired] double X,
    [property: JsonRequired] double Y,
    [property: JsonRequired] double Z
);

/// <summary>
/// Two forms, both ending with the station alone in a dedicated lobby partition (capability <c>lobbyPartition=v1</c>).
/// <see cref="GridId"/> selects an existing grid, ship or station, which the cluster converts to a station if needed and
/// moves. <see cref="BlueprintXml"/> creates a new station. <see cref="Position"/> is optional for both: without it the
/// cluster picks a clear site. <see cref="Partition"/> is accepted only in the older <c>lobbyMove=v1</c> form (with a
/// grid and a position) and is ignored; adopting a station in place is no longer supported.
/// </summary>
public sealed record LobbyUpdate(
    [property: JsonRequired] long ExpectedRevision,
    long? GridId = null,
    ulong? Partition = null,
    string? BlueprintXml = null,
    LobbyPosition? Position = null
)
{
    /// <summary>Builds a new station from <see cref="BlueprintXml"/>.</summary>
    [JsonIgnore]
    public bool Creates => BlueprintXml is not null;

    /// <summary>Moves an existing grid to its lobby site.</summary>
    [JsonIgnore]
    public bool Moves => BlueprintXml is null;

    /// <summary>The cluster chooses the site.</summary>
    [JsonIgnore]
    public bool AutoSite => Position is null;

    public string? ValidationError()
    {
        if (ExpectedRevision < 0)
            return "A nonnegative revision is required.";
        if (BlueprintXml is null)
        {
            if (Partition.HasValue && Position is null)
                return InPlaceUnsupported;
            if (GridId is not > 0)
                return "Select the grid by its positive entity ID.";
        }
        else
        {
            if (GridId.HasValue || Partition.HasValue)
                return "A blueprint cannot select an existing grid.";
            if (string.IsNullOrWhiteSpace(BlueprintXml))
                return "Supply the blueprint XML.";
            if (System.Text.Encoding.UTF8.GetByteCount(BlueprintXml) > MaxBlueprintBytes)
                return "Blueprint exceeds 1 MiB.";
        }
        if (Position is { } site && (!double.IsFinite(site.X) || !double.IsFinite(site.Y) || !double.IsFinite(site.Z)))
            return "World coordinates must be finite metres.";
        return null;
    }

    public const string InPlaceUnsupported =
        "Adopting a station in place is no longer supported. Send gridId only; the cluster moves the grid to a dedicated lobby partition.";

    public const int MaxBlueprintBytes = 1024 * 1024;
}

public sealed record LobbyAnchor(long GridId, ulong Partition, string Name, LobbyPosition Position)
{
    // Zero for a station bound before relocation was supported. The World Authority uses this
    // stamp to apply each relocation once, including moves completed while it was offline.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long MoveRevision { get; init; }

    /// <summary>The station was placed alone in its own partition, which runs in lobby mode. False for a station
    /// adopted in place before <c>lobbyPartition=v1</c>, until the lobby is set again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Dedicated { get; init; }
}

public sealed record LobbyStatus(
    long Revision,
    LobbyAnchor? Anchor,
    string? Owner,
    string State,
    string? PendingOperation = null
);

/// <summary><c>GET /lobby/site</c>: the site an automatically placed lobby would take now, or null with the reason.
/// A preview only; the write runs the same deterministic selection again when it dispatches.</summary>
public sealed record LobbySite(LobbyPosition? Position, string? Reason = null);
