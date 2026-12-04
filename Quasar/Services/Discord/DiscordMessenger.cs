using Quasar.Services.Players;
using SimpleDiscordNet;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Entities;

namespace Quasar.Services.Discord;

/// <summary>Posts through the running bot. Every message is paced per channel and never pings anyone.</summary>
public class DiscordMessenger(DiscordBot? bot, DiscordRateLimiter limiter)
{
    public DiscordBot Bot => bot ?? throw new InvalidOperationException("The Discord bot is not running.");

    /// <summary>A cached guild text channel, thread or announcement channel the bot can post in.</summary>
    public virtual DiscordChannel? Channel(ulong channelId) =>
        DiscordContext.GetChannel(channelId) is { Guild_Id: not null } channel && IsMessageChannel(channel) ? channel : null;

    internal static bool IsMessageChannel(DiscordChannel channel) =>
        channel.ChannelType is ChannelType.GuildText or ChannelType.GuildAnnouncement or ChannelType.GuildVoice
            or ChannelType.PublicThread or ChannelType.PrivateThread or ChannelType.AnnouncementThread;

    /// <summary>Sends one message. False when the channel isn't a cached message channel.</summary>
    public Task<bool> SendAsync(ulong channelId, string text, CancellationToken token) =>
        SendAsync(channelId, Text(text), token);

    public Task<bool> SendAsync(ulong channelId, EmbedBuilder embed, CancellationToken token) =>
        SendAsync(channelId, new MessageBuilder().WithEmbed(embed).WithNoMentions(), token);

    public async Task<bool> SendAsync(ulong channelId, MessageBuilder message, CancellationToken token)
    {
        if (Channel(channelId) is null) return false;
        await limiter.RunAsync(channelId, () => PostAsync(channelId, message, token), token);
        return true;
    }

    /// <summary>Splits <paramref name="text"/> at Discord's message limits and sends each part. False when the channel
    /// isn't a cached message channel or the text is empty.</summary>
    public async Task<bool> SendSplitAsync(ulong channelId, string text, CancellationToken token)
    {
        var parts = QuasarTextSplitter.Split(text, QuasarTextSplitter.DiscordLength, QuasarTextSplitter.MaxDiscordMessages);
        if (parts.Count == 0 || Channel(channelId) is null) return false;
        foreach (var part in parts)
            await limiter.RunAsync(channelId, () => PostAsync(channelId, Text(part), token), token);
        return true;
    }

    protected virtual Task PostAsync(ulong channelId, MessageBuilder message, CancellationToken token) =>
        Bot.SendMessageAsync(channelId, message, token);

    /// <summary>A plain message that resolves no mentions.</summary>
    public static MessageBuilder Text(string text) => new MessageBuilder().WithContent(text).WithNoMentions();

    private static readonly System.Buffers.SearchValues<char> Markdown = System.Buffers.SearchValues.Create("\\*_~`.:/>|#-[]()");

    /// <summary>Escapes markdown and link syntax so game text shows literally.</summary>
    public static string Escape(string text)
    {
        if (text.AsSpan().IndexOfAny(Markdown) < 0) return text;
        var escaped = new System.Text.StringBuilder(text.Length + 8);
        foreach (var character in text)
        {
            if (Markdown.Contains(character)) escaped.Append('\\');
            escaped.Append(character);
        }
        return escaped.ToString();
    }
}
