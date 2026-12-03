using System.Text.Json.Serialization;

namespace CometWorks.ClusterGateway.AdminContract.V1;

public sealed record LobbyPosition(
    [property: JsonRequired] double X,
    [property: JsonRequired] double Y,
    [property: JsonRequired] double Z
);

/// <summary>
/// Three mutually exclusive forms. GridId (optional with a single station) and Partition adopt a station where it
/// stands. GridId, Partition and Position move that station to a remote site and adopt it. BlueprintXml and
/// Position create a new station.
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

    /// <summary>Moves an existing station to <see cref="Position"/> before adopting it.</summary>
    [JsonIgnore]
    public bool Moves => BlueprintXml is null && Position is not null;

    public string? ValidationError()
    {
        if (ExpectedRevision < 0)
            return "A nonnegative revision is required.";
        if (BlueprintXml is null)
        {
            if (Partition is null or 0)
                return "Choose the station's online partition.";
            if (GridId is <= 0 || (Moves && GridId is null))
                return "Specify a positive station grid ID.";
        }
        else
        {
            if (GridId.HasValue || Partition.HasValue || string.IsNullOrWhiteSpace(BlueprintXml) || Position is null)
                return "A blueprint needs a position and cannot select an existing station.";
            if (System.Text.Encoding.UTF8.GetByteCount(BlueprintXml) > MaxBlueprintBytes)
                return "Blueprint exceeds 1 MiB.";
        }
        if (Position is { } site && (!double.IsFinite(site.X) || !double.IsFinite(site.Y) || !double.IsFinite(site.Z)))
            return "World coordinates must be finite metres.";
        return null;
    }

    public const int MaxBlueprintBytes = 1024 * 1024;
}

public sealed record LobbyAnchor(long GridId, ulong Partition, string Name, LobbyPosition Position)
{
    // Zero for a station bound before relocation was supported. The World Authority uses this
    // stamp to apply each relocation once, including moves completed while it was offline.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long MoveRevision { get; init; }
}

public sealed record LobbyStatus(
    long Revision,
    LobbyAnchor? Anchor,
    string? Owner,
    string State,
    string? PendingOperation = null
);
