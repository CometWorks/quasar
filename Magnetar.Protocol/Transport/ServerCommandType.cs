namespace Magnetar.Protocol.Transport;

public enum ServerCommandType
{
    Unknown = 0,
    Refresh = 1,
    SendChat = 2,
    SaveWorld = 3,
    StopServer = 4,
    KickPlayer = 5,
    BanPlayer = 6,
    UnbanPlayer = 7,
    PromotePlayer = 8,
    DemotePlayer = 9,
    ListEntities = 10,
    DeleteEntity = 11,
    SetPlayerPromoteLevel = 12,
    ClearKickCooldown = 13,
    SetProfilerMode = 14,
    PluginRequest = 15,
    SendWhisper = 16,
    SendFactionChat = 17,

    /// <summary>
    /// Runs Text, a chat command with its "!", through the server's registered
    /// commands as the console. Replies come back as Console chat lines.
    /// </summary>
    RunChatCommand = 18,

    /// <summary>
    /// Asks a cluster node for its nearest owned grid or character to a position
    /// (<see cref="Model.PositionOwnerRequest"/> in Payload, <see cref="Model.PositionOwnerResult"/> back).
    /// </summary>
    ResolvePositionOwner = 19,
    UpdatePlayerAccess = 20,
    // 21 was the retired panel-hosted player authentication command.

    /// <summary>
    /// Runs an Entity List row action other than delete on one entity
    /// (<see cref="Model.EntityActionRequest"/> in Payload).
    /// </summary>
    EntityAction = 22,

    /// <summary>
    /// Opens Text, a steamcommunity.com URL, in the Steam overlay of the online player SteamId.
    /// The game client opens only its whitelisted hosts, so other sites go through Steam's link filter.
    /// </summary>
    OpenPlayerUrl = 23,
}
