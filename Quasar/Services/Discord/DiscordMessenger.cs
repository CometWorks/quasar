using System.Text;
using Quasar.Services.Players;
using SimpleDiscordNet;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Messaging;

namespace Quasar.Services.Discord;

/// <summary>Posts through the running bot. Nothing it sends pings anyone. Relay lines go through SimpleDiscordNet's
/// per-channel message queues, which join lines that arrive close together into one message, so a busy server costs
/// a few calls instead of one per line.</summary>
public class DiscordMessenger(DiscordBot? bot)
{
    /// <summary>How long a relay line may wait for others to share its message, and how many lines may wait in a
    /// channel before the oldest are dropped.</summary>
    internal static readonly MessageQueueSettings RelayQueue = new()
    {
        FlushAfter = TimeSpan.FromSeconds(2),
        MaxLines = 20,
        MaxWaitingLines = 500,
        WhenFull = QueueFullAction.DropOldest,
    };

    /// <summary>Text longer than this goes out as a file instead of several messages.</summary>
    internal const int FileThreshold = QuasarTextSplitter.DiscordLength;

    public DiscordBot Bot => bot ?? throw new InvalidOperationException("The Discord bot is not running.");

    /// <summary>A cached guild text channel, thread or announcement channel the bot can post in.</summary>
    public virtual DiscordChannel? Channel(ulong channelId) =>
        DiscordContext.GetChannel(channelId) is { Guild_Id: not null } channel && IsMessageChannel(channel) ? channel : null;

    internal static bool IsMessageChannel(DiscordChannel channel) =>
        channel.ChannelType is ChannelType.GuildText or ChannelType.GuildAnnouncement or ChannelType.GuildVoice
            or ChannelType.PublicThread or ChannelType.PrivateThread or ChannelType.AnnouncementThread;

    /// <summary>Queues one relay line for the channel. It is sent within a couple of seconds, together with the lines
    /// queued around it. False when the channel isn't a cached message channel or the text is empty.</summary>
    public virtual bool Queue(ulong channelId, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Channel(channelId) is not { } channel)
            return false;
        return Bot.EnqueueMessage(channelId, text, channel.Guild_Id);
    }

    /// <summary>Sends one message now. False when the channel isn't a cached message channel.</summary>
    public Task<bool> SendAsync(ulong channelId, string text, CancellationToken token) =>
        SendAsync(channelId, Text(text), token);

    public Task<bool> SendAsync(ulong channelId, EmbedBuilder embed, CancellationToken token) =>
        SendAsync(channelId, new MessageBuilder().WithEmbed(embed).WithNoMentions(), token);

    public async Task<bool> SendAsync(ulong channelId, MessageBuilder message, CancellationToken token)
    {
        if (Channel(channelId) is null) return false;
        await PostAsync(channelId, message, token);
        return true;
    }

    /// <summary>Splits <paramref name="text"/> at Discord's message limits and sends each part. False when the channel
    /// isn't a cached message channel or the text is empty.</summary>
    public async Task<bool> SendSplitAsync(ulong channelId, string text, CancellationToken token)
    {
        var parts = QuasarTextSplitter.Split(text, QuasarTextSplitter.DiscordLength, QuasarTextSplitter.MaxDiscordMessages);
        if (parts.Count == 0 || Channel(channelId) is null) return false;
        foreach (var part in parts)
            await PostAsync(channelId, Text(part), token);
        return true;
    }

    /// <summary>Sends <paramref name="text"/> in a code block, or as a text file when it doesn't fit in one message,
    /// so a long log costs one call. <paramref name="source"/> names the server or cluster node the lines come from,
    /// so a channel shared by several targets shows whose log it is. False when the channel isn't a cached message
    /// channel or the text is empty.</summary>
    public Task<bool> SendLogAsync(ulong channelId, string text, string fileName, CancellationToken token, string? source = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return Task.FromResult(false);
        var title = string.IsNullOrWhiteSpace(source) ? "" : $"Log from **{Escape(source)}**";
        var block = (title.Length == 0 ? "" : title + "\n") + $"```\n{EscapeCodeBlock(text)}\n```";
        if (block.Length <= FileThreshold) return SendAsync(channelId, Text(block), token);
        var file = new MessageBuilder().AddFile(fileName, Encoding.UTF8.GetBytes(text)).WithNoMentions();
        return SendAsync(channelId, title.Length == 0 ? file : file.WithContent(title), token);
    }

    protected virtual Task PostAsync(ulong channelId, MessageBuilder message, CancellationToken token) =>
        Bot.SendMessageAsync(channelId, message, token);

    /// <summary>Posts a message Quasar edits later, and returns its ID.</summary>
    internal virtual async Task<ulong> CreateAsync(ulong channelId, MessageBuilder message, CancellationToken token) =>
        (await Bot.SendMessageAsync(channelId, message.WithNoMentions(), token))?.Id
            ?? throw new HttpRequestException("Discord returned no message for the post.");

    internal virtual Task EditAsync(ulong channelId, ulong messageId, MessageBuilder message, CancellationToken token) =>
        Bot.EditMessageAsync(channelId, messageId, message.WithNoMentions(), token);

    internal virtual Task DeleteAsync(ulong channelId, ulong messageId, CancellationToken token) =>
        Bot.DeleteMessageAsync(channelId, messageId, token);

    /// <summary>A plain message that resolves no mentions.</summary>
    public static MessageBuilder Text(string text) => new MessageBuilder().WithContent(text).WithNoMentions();

    /// <summary>Keeps text from closing a code block early.</summary>
    internal static string EscapeCodeBlock(string text) => text.Replace("```", "``\u200B`", StringComparison.Ordinal);

    private static readonly System.Buffers.SearchValues<char> Markdown = System.Buffers.SearchValues.Create("\\*_~`.:/>|#-[]()");

    /// <summary>Escapes markdown and link syntax so game text shows literally.</summary>
    public static string Escape(string text)
    {
        if (text.AsSpan().IndexOfAny(Markdown) < 0) return text;
        var escaped = new StringBuilder(text.Length + 8);
        foreach (var character in text)
        {
            if (Markdown.Contains(character)) escaped.Append('\\');
            escaped.Append(character);
        }
        return escaped.ToString();
    }
}
