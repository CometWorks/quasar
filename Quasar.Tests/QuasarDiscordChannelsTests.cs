using System.Reflection;
using System.Text.Json;
using Quasar.Services.Discord;
using Quasar.Services.Players;
using SimpleDiscordNet;
using SimpleDiscordNet.Entities;
using Xunit;

namespace Quasar.Tests;

public sealed class QuasarDiscordChannelsTests
{
    private const ulong Guild = 100;

    [Fact]
    public async Task PostsOnlyToTheConfiguredGuildWithoutMentionsAndSplitsLongText()
    {
        var discord = new FakeMessenger(Channel(7, Guild, 0), Channel(8, 200, 0), Channel(9, null, 1));

        Assert.True(await QuasarDiscordChannels.PostAsync(discord, Guild, 7, "@everyone approve this", default));
        var post = Assert.Single(discord.Sent);
        Assert.Equal("@everyone approve this", post.Content);
        Assert.Empty(FakeMessenger.AllowedMentions(post));

        discord.Sent.Clear();
        var paragraph = new string('a', 1500);
        Assert.True(await QuasarDiscordChannels.PostAsync(discord, Guild, 7, paragraph + "\n\n" + paragraph, default));
        Assert.Equal(new[] { paragraph, paragraph }, discord.Sent.Select(s => s.Content));
        Assert.All(discord.Sent, s => Assert.Empty(FakeMessenger.AllowedMentions(s)));

        discord.Sent.Clear();
        Assert.False(await QuasarDiscordChannels.PostAsync(discord, Guild, 8, "hi", default));
        Assert.False(await QuasarDiscordChannels.PostAsync(discord, 0, 7, "hi", default));
        Assert.False(await QuasarDiscordChannels.PostAsync(discord, Guild, 404, "hi", default));
        Assert.False(await QuasarDiscordChannels.PostAsync(discord, Guild, 9, "hi", default));
        Assert.False(await QuasarDiscordChannels.PostAsync(discord, Guild, 7, "  ", default));
        Assert.Empty(discord.Sent);
        Assert.Equal(2000, QuasarTextSplitter.DiscordLength);
    }

    [Fact]
    public void EscapeShowsGameTextLiterally()
    {
        Assert.Equal("plain text", DiscordMessenger.Escape("plain text"));
        Assert.Equal(@"\*\*bold\*\* \_x\_ \`c\` \~\~s\~\~ \|\|p\|\| \> q", DiscordMessenger.Escape("**bold** _x_ `c` ~~s~~ ||p|| > q"));
        Assert.Equal(@"https\:\/\/evil\.example \[a\]\(b\) \# h \- l \\", DiscordMessenger.Escape(@"https://evil.example [a](b) # h - l \"));
    }

    internal static DiscordChannel Channel(ulong id, ulong? guild, int type) =>
        JsonSerializer.Deserialize<DiscordChannel>(JsonSerializer.Serialize(new { id, guild_id = guild, type }),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    /// <summary>Messenger over a fixed channel list that records what it would send.</summary>
    internal sealed class FakeMessenger(params DiscordChannel[] channels) : DiscordMessenger(null, new DiscordRateLimiter())
    {
        public List<MessageBuilder> Sent { get; } = [];

        public override DiscordChannel? Channel(ulong channelId) =>
            channels.FirstOrDefault(c => c.Id == channelId) is { Guild_Id: not null } channel && IsMessageChannel(channel) ? channel : null;

        protected override Task PostAsync(ulong channelId, MessageBuilder message, CancellationToken token)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }

        /// <summary>The mention types Discord may resolve for the message.</summary>
        public static string[] AllowedMentions(MessageBuilder message)
        {
            var payload = typeof(MessageBuilder).GetMethod("Build", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(message, null)!;
            var mentions = payload.GetType().GetProperty("allowed_mentions")!.GetValue(payload)
                ?? throw new InvalidOperationException("The message lets Discord resolve every mention.");
            return (string[])mentions.GetType().GetProperty("parse")!.GetValue(mentions)!;
        }
    }
}
