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

    /// <summary>lobbyUnit=v1: the unit that holds the station, which runs in lobby mode; 0 for a station in a
    /// partition (<see cref="Partition"/>), which a Gateway before lobbyUnit=v1 placed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long Unit { get; init; }
}

/// <param name="Spawn">Capability <c>lobbySpawn=v1</c>: where waiting guests land, as the node that owns the lobby
/// partition last reported it. Null when the lobby is unconfigured, has no serving owner, or that node predates
/// <c>lobbySpawn=v1</c>.</param>
public sealed record LobbyStatus(
    long Revision,
    LobbyAnchor? Anchor,
    string? Owner,
    string State,
    string? PendingOperation = null,
    LobbySpawn? Spawn = null
);

/// <summary>A respawn block (medical room, cryo chamber, survival kit or any block with a respawn component) on the
/// lobby station. <see cref="Fault"/> is null for a working block, otherwise <c>damaged</c>, <c>off</c> or
/// <c>unpowered</c>.</summary>
public sealed record LobbySpawnBlock(
    [property: JsonRequired] long EntityId,
    string Name,
    string BlockType,
    bool Working,
    bool Marked,
    string? Fault = null
);

/// <summary>
/// Capability <c>lobbySpawn=v1</c>: the respawn block guests waiting for whitelist approval spawn at. The landing is
/// always a working respawn block on the lobby station; without one the lobby has no landing and guests wait.
/// </summary>
/// <param name="Selection"><see cref="ByMarker"/>, <see cref="OnlyBlock"/>, <see cref="ByDefault"/> or
/// <see cref="NoBlock"/>.</param>
/// <param name="Block">The chosen block, null for <see cref="NoBlock"/>.</param>
/// <param name="Candidates">Working respawn blocks on the station.</param>
/// <param name="Marked">Working respawn blocks whose Custom Data carries <see cref="Marker"/>.</param>
/// <param name="Warning">What the administrator should fix, or null.</param>
/// <param name="Blocks">Every respawn block on the station, working or not, by entity ID (at most
/// <see cref="MaxBlocks"/>).</param>
public sealed record LobbySpawn(
    [property: JsonRequired] string Selection,
    LobbySpawnBlock? Block,
    int Candidates,
    int Marked,
    string? Warning,
    LobbySpawnBlock[]? Blocks = null
)
{
    /// <summary>A line of the block's Custom Data equal to this, ignoring case and surrounding whitespace, marks the
    /// primary spawn point.</summary>
    public const string Marker = "[lobby-spawn]";

    /// <summary>Several working blocks; exactly one carries the marker.</summary>
    public const string ByMarker = "marker";

    /// <summary>The only working respawn block; no marker needed.</summary>
    public const string OnlyBlock = "only";

    /// <summary>Several working blocks and none or several marked: the lowest entity ID (among the marked ones, if
    /// any) is used, with a warning.</summary>
    public const string ByDefault = "default";

    /// <summary>No working respawn block: the lobby has no landing and guests wait.</summary>
    public const string NoBlock = "none";

    public const int MaxBlocks = 64;

    /// <summary>The keys a <c>PUT /lobby</c> operation's <c>result</c> carries when the node reported the spawn.</summary>
    public static class ResultKeys
    {
        public const string Selection = "spawnSelection";
        public const string BlockId = "spawnBlockId";
        public const string BlockName = "spawnBlockName";
        public const string BlockType = "spawnBlockType";
        public const string Candidates = "spawnCandidates";
        public const string Marked = "spawnMarked";
        public const string Warning = "spawnWarning";
    }

    /// <summary>The flat operation-result form (<see cref="ResultKeys"/>). <see cref="Blocks"/> is not carried.</summary>
    public void WriteTo(IDictionary<string, string> result)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        result[ResultKeys.Selection] = Selection;
        result[ResultKeys.Candidates] = Candidates.ToString(invariant);
        result[ResultKeys.Marked] = Marked.ToString(invariant);
        if (Block != null)
        {
            result[ResultKeys.BlockId] = Block.EntityId.ToString(invariant);
            result[ResultKeys.BlockName] = Block.Name;
            result[ResultKeys.BlockType] = Block.BlockType;
        }
        if (Warning != null)
            result[ResultKeys.Warning] = Warning;
    }

    /// <summary>Reads <see cref="WriteTo"/>'s form back, or null when the result has no spawn (an older node or
    /// Gateway). The chosen block reads as working and <see cref="Blocks"/> as null.</summary>
    public static LobbySpawn? FromOperationResult(IReadOnlyDictionary<string, string>? result)
    {
        if (result == null || !result.TryGetValue(ResultKeys.Selection, out var selection))
            return null;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        int Count(string key) =>
            result.TryGetValue(key, out var text) && int.TryParse(text, System.Globalization.NumberStyles.Integer, invariant, out int n) ? n : 0;
        LobbySpawnBlock? block =
            result.TryGetValue(ResultKeys.BlockId, out var id)
            && long.TryParse(id, System.Globalization.NumberStyles.Integer, invariant, out long entity)
                ? new(
                    entity,
                    result.GetValueOrDefault(ResultKeys.BlockName) ?? "",
                    result.GetValueOrDefault(ResultKeys.BlockType) ?? "",
                    true,
                    selection == ByMarker || (selection == ByDefault && Count(ResultKeys.Marked) > 1)
                )
                : null;
        return new(
            selection,
            block,
            Count(ResultKeys.Candidates),
            Count(ResultKeys.Marked),
            result.GetValueOrDefault(ResultKeys.Warning)
        );
    }
}

/// <summary><c>GET /lobby/site</c>: the site an automatically placed lobby would take now, or null with the reason.
/// A preview only; the write runs the same deterministic selection again when it dispatches.</summary>
public sealed record LobbySite(LobbyPosition? Position, string? Reason = null);
