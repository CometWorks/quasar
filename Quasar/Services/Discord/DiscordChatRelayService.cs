using SimpleDiscordNet.Context;
using SimpleDiscordNet;
using Magnetar.Protocol.Model;
using Quasar.Services;

namespace Quasar.Services.Discord;

public sealed class DiscordChatRelayService
{
    private static readonly TimeSpan DiscordEchoSuppressionWindow = TimeSpan.FromMinutes(2);
    private readonly object _sync = new();
    private readonly AgentRegistry _registry;
    private readonly ILogger<DiscordChatRelayService> _logger;
    private readonly Dictionary<string, DedupState> _dedup = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<SuppressedMessage>> _suppressedDiscordEchoes = new(StringComparer.OrdinalIgnoreCase);
    private long _relayStartedTicksUtc = DateTimeOffset.UtcNow.UtcTicks;

    public DiscordChatRelayService(
        AgentRegistry registry,
        ILogger<DiscordChatRelayService> logger)
    {
        _registry = registry;
        _logger = logger;
    }

    public Task HandleChangedAsync(DiscordMessenger discord, DiscordOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(discord);
        ArgumentNullException.ThrowIfNull(options);

        var agents = _registry.GetAgents();

        foreach (var serverOptions in options.Servers.Where(server => !server.IsCluster && server.EnableChatRelay))
        {
            var agent = agents.FirstOrDefault(item =>
                !item.IsCluster && item.IsConnected &&
                item.Snapshot is not null &&
                string.Equals(item.UniqueNameKey, serverOptions.UniqueName, StringComparison.OrdinalIgnoreCase));

            if (agent?.Snapshot is null)
                continue;

            var freshMessages = CollectFreshMessages(serverOptions, agent.Snapshot.RecentChat);
            foreach (var freshMessage in freshMessages)
            {
                if (freshMessage.RequiresAdminOnlyChannel && !IsAdminOnlyChannel(discord, freshMessage.ChannelId))
                {
                    _logger.LogWarning(
                        "Refused to relay private {ChatChannel} chat to Discord channel {ChannelId}; channel is not admin-only.",
                        freshMessage.ChatChannel,
                        freshMessage.ChannelId);
                    continue;
                }

                Enqueue(discord, freshMessage.ChannelId, freshMessage.Content, freshMessage.RequiresAdminOnlyChannel);
            }
        }

        return Task.CompletedTask;
    }

    internal void EnqueueClusterGlobal(DiscordMessenger discord, DiscordServerOptions settings,
        string author, string content, CancellationToken token)
    {
        if (settings.ChatRelayChannelId is { } channel)
            Enqueue(discord, channel, $"**{DiscordMessenger.Escape(TextSanitizer.CleanGameText(author))}**: {DiscordMessenger.Escape(TextSanitizer.CleanGameText(content))}");
    }

    internal void RelayPrivateClusterChat(DiscordMessenger discord, DiscordServerOptions settings,
        IReadOnlyList<ChatMessageSnapshot> messages, long epoch, CancellationToken token)
    {
        foreach (var message in CollectFreshMessages(settings, messages.Where(m => RequiresAdminOnlyChannel(m.Channel)).ToArray(), settings.TargetKey + ":wa:" + epoch))
            if (IsAdminOnlyChannel(discord, message.ChannelId))
                Enqueue(discord, message.ChannelId, message.Content, adminOnly: true);
    }

    public void Reset()
    {
        lock (_sync)
        {
            _dedup.Clear();
            _suppressedDiscordEchoes.Clear();
            _relayStartedTicksUtc = DateTimeOffset.UtcNow.UtcTicks;
        }
    }

    public void TrackDiscordToGameMessage(string uniqueName, string content)
    {
        if (string.IsNullOrWhiteSpace(uniqueName) || string.IsNullOrWhiteSpace(content))
            return;

        var normalizedContent = NormalizeContent(content);
        if (string.IsNullOrWhiteSpace(normalizedContent))
            return;

        lock (_sync)
        {
            if (!_suppressedDiscordEchoes.TryGetValue(uniqueName, out var messages))
            {
                messages = [];
                _suppressedDiscordEchoes[uniqueName] = messages;
            }

            PruneSuppressedMessages(messages);
            messages.Add(new SuppressedMessage(normalizedContent, DateTimeOffset.UtcNow + DiscordEchoSuppressionWindow));

            if (messages.Count > 100)
                messages.RemoveRange(0, messages.Count - 100);
        }
    }

    internal IReadOnlyList<RelayMessage> CollectFreshMessages(
        DiscordServerOptions serverOptions,
        IReadOnlyList<ChatMessageSnapshot> recentChat, string? sourceKey = null)
    {
        var uniqueName = sourceKey ?? serverOptions.TargetKey;
        lock (_sync)
        {
            if (!_dedup.TryGetValue(uniqueName, out var dedupState))
            {
                dedupState = new DedupState();
                _dedup[uniqueName] = dedupState;
            }

            if (recentChat.Count == 0)
            {
                dedupState.HasObservedSnapshot = true;
                return [];
            }

            if (!dedupState.HasObservedSnapshot && sourceKey == null)
            {
                foreach (var message in recentChat)
                    AddSeen(dedupState, message.TimestampTicksUtc);

                dedupState.HasObservedSnapshot = true;
                return [];
            }

            var fresh = new List<RelayMessage>();
            foreach (var message in recentChat.OrderBy(item => item.TimestampTicksUtc))
            {
                if (!AddSeen(dedupState, message.TimestampTicksUtc))
                    continue;

                if (message.TimestampTicksUtc <= _relayStartedTicksUtc)
                    continue;

                var isQuasarBroadcast = message.IsQuasarBroadcast && message.IsServerMessage &&
                    message.Channel == ChatMessageChannel.Global;
                if (IsServerAuthoredMessage(message) && !isQuasarBroadcast)
                    continue;

                if (IsSuppressedDiscordEcho(uniqueName, message.Content))
                    continue;

                var channelId = ResolveRelayChannelId(serverOptions, message);
                if (!channelId.HasValue)
                    continue;

                var author = TextSanitizer.CleanGameText(message.AuthorName);
                if (string.IsNullOrWhiteSpace(author))
                    author = "Unknown";

                var content = TextSanitizer.CleanGameText(message.Content);
                fresh.Add(new RelayMessage(
                    channelId.Value,
                    FormatRelayMessage(message, author, content),
                    message.Channel,
                    RequiresAdminOnlyChannel(message.Channel)));
            }

            return fresh;
        }
    }

    internal static ulong? ResolveRelayChannelId(DiscordServerOptions serverOptions, ChatMessageSnapshot message)
    {
        return message.Channel switch
        {
            ChatMessageChannel.Global => serverOptions.ChatRelayChannelId,
            ChatMessageChannel.Whisper => serverOptions.AdminChannelId,
            ChatMessageChannel.Faction => serverOptions.FactionChannels
                .FirstOrDefault(channel => string.Equals(
                    channel.FactionTag,
                    message.FactionTag,
                    StringComparison.OrdinalIgnoreCase))
                ?.ChannelId,
            _ => null,
        };
    }

    internal static bool RequiresAdminOnlyChannel(ChatMessageChannel channel) =>
        channel is ChatMessageChannel.Faction or ChatMessageChannel.Whisper;

    private static string FormatRelayMessage(ChatMessageSnapshot message, string author, string content)
    {
        if (message.Channel == ChatMessageChannel.Whisper)
        {
            var target = TextSanitizer.CleanGameText(message.TargetName);
            if (string.IsNullOrWhiteSpace(target))
                target = message.TargetId > 0 ? message.TargetId.ToString() : "Unknown";

            return $"🔒 **{author}** → **{target}**: {content}";
        }

        if (message.Channel == ChatMessageChannel.Faction)
        {
            var factionTag = TextSanitizer.CleanGameText(message.FactionTag);
            return $"[{factionTag}] **{author}**: {content}";
        }

        return $"**{author}**: {content}";
    }

    /// <summary>Only Discord administrators and the bot can see the channel: @everyone is denied View Channel and
    /// every overwrite that allows it targets the bot or an administrator role.</summary>
    internal static bool IsAdminOnlyChannel(DiscordMessenger discord, ulong channelId)
    {
        if (discord.Channel(channelId) is not { Guild_Id: { } guildId } channel || DiscordContext.GetGuild(guildId) is not { } guild)
            return false;

        var overwrites = channel.Permission_Overwrites ?? [];
        if (!overwrites.Any(overwrite => overwrite.IsRole && overwrite.Id == guildId && overwrite.HasDeny(PermissionFlags.ViewChannel)))
            return false;

        return overwrites.All(overwrite =>
        {
            if (!overwrite.HasAllow(PermissionFlags.ViewChannel))
                return true;
            if (overwrite.IsMember)
                return overwrite.Id == DiscordContext.BotUser?.Id;

            return guild.Roles?.FirstOrDefault(role => role.Id == overwrite.Id)?.IsAdministrator == true;
        });
    }

    private static bool AddSeen(DedupState dedupState, long timestampTicksUtc)
    {
        if (!dedupState.Seen.Add(timestampTicksUtc))
            return false;

        dedupState.Order.Enqueue(timestampTicksUtc);
        while (dedupState.Order.Count > 1000)
        {
            var expired = dedupState.Order.Dequeue();
            dedupState.Seen.Remove(expired);
        }

        return true;
    }

    private static bool IsServerAuthoredMessage(ChatMessageSnapshot message)
    {
        return message.IsServerMessage ||
               message.SteamId <= 0 ||
               IsServerAuthorName(message.AuthorName);
    }

    private static bool IsServerAuthorName(string authorName)
    {
        var normalized = TextSanitizer.CleanGameText(authorName);
        return string.Equals(normalized, "Good.bot", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "Server", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsSuppressedDiscordEcho(string uniqueName, string content)
    {
        if (!_suppressedDiscordEchoes.TryGetValue(uniqueName, out var messages))
            return false;

        PruneSuppressedMessages(messages);
        if (messages.Count == 0)
            return false;

        var normalizedContent = NormalizeContent(content);
        // Multiple game callbacks can capture the same send with different timestamps.
        // Keep the match until expiry so every echo is suppressed.
        return messages.Any(message =>
            string.Equals(message.Content, normalizedContent, StringComparison.Ordinal));
    }

    private static void PruneSuppressedMessages(List<SuppressedMessage> messages)
    {
        var now = DateTimeOffset.UtcNow;
        messages.RemoveAll(message => message.ExpiresAtUtc <= now);
    }

    private static string NormalizeContent(string content)
    {
        return (content ?? string.Empty).Trim();
    }

    private void Enqueue(DiscordMessenger discord, ulong channelId, string message, bool adminOnly = false)
    {
        // Faction and private chat only goes to a channel that only admins can read.
        if (adminOnly && !IsAdminOnlyChannel(discord, channelId))
            return;
        if (!discord.Queue(channelId, message))
            _logger.LogDebug("Discord chat relay line for channel {ChannelId} was not queued.", channelId);
    }

    private sealed class DedupState
    {
        public HashSet<long> Seen { get; } = [];

        public Queue<long> Order { get; } = new();

        public bool HasObservedSnapshot { get; set; }
    }

    private sealed record SuppressedMessage(string Content, DateTimeOffset ExpiresAtUtc);

    internal sealed record RelayMessage(
        ulong ChannelId,
        string Content,
        ChatMessageChannel ChatChannel,
        bool RequiresAdminOnlyChannel);
}
