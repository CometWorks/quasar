namespace Quasar.Services;

/// <summary>The author of a cluster's own chat messages. It is no player, so no player list can name it.</summary>
internal static class ClusterServerSender
{
    /// <summary>The Direct Transport server id every node has.</summary>
    public const ulong Id = 0xFF00000000000001;

    /// <summary>The name a standalone server's own messages have too.</summary>
    public const string Name = "Server";
}
