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
    public void RelayLinesQueueOnlyForMessageChannels()
    {
        var discord = new FakeMessenger(Channel(7, Guild, 0), Channel(9, null, 1));

        Assert.True(discord.Queue(7, "**Player**: hi"));
        Assert.False(discord.Queue(9, "hi"));
        Assert.False(discord.Queue(404, "hi"));
        Assert.False(discord.Queue(7, " "));
        Assert.Equal([(7UL, "**Player**: hi")], discord.Queued);
    }

    [Fact]
    public async Task ShortLogsAreCodeBlocksAndLongLogsOneFile()
    {
        var discord = new FakeMessenger(Channel(7, Guild, 0));

        Assert.True(await discord.SendLogAsync(7, "boot ``` done", "server-log.txt", default));
        Assert.True(await discord.SendLogAsync(7, new string('x', 3000), "server-log.txt", default));
        Assert.False(await discord.SendLogAsync(7, "", "server-log.txt", default));

        Assert.Equal("```\nboot ``\u200B` done\n```", discord.Sent[0].Content);
        Assert.Null(discord.Sent[1].Content);
        var file = Assert.Single(FakeMessenger.Files(discord.Sent[1]));
        Assert.Equal(("server-log.txt", 3000), (file.Name, file.Length));
        Assert.All(discord.Sent, s => Assert.Empty(FakeMessenger.AllowedMentions(s)));
    }

    [Fact]
    public async Task ALogNamesTheServerItCameFrom()
    {
        var discord = new FakeMessenger(Channel(7, Guild, 0));

        Assert.True(await discord.SendLogAsync(7, "boot", "rec-log.txt", default, source: "cjs-recording-server"));
        Assert.True(await discord.SendLogAsync(7, new string('x', 3000), "rec-log.txt", default, source: "cjs-recording-server"));

        Assert.Equal("Log from **cjs\\-recording\\-server**\n```\nboot\n```", discord.Sent[0].Content);
        Assert.Equal("Log from **cjs\\-recording\\-server**", discord.Sent[1].Content);
        Assert.Equal(("rec-log.txt", 3000), Assert.Single(FakeMessenger.Files(discord.Sent[1])));
    }

    [Fact]
    public async Task LogExportSendsOnlyLinesWrittenSinceQuasarStarted()
    {
        using var directory = new TempDirectory();
        var old = Path.Combine(directory.Path, "SpaceEngineersDedicated_1.log");
        await File.WriteAllTextAsync(old, "a whole session from a server stopped days ago\n");
        var relay = new DiscordLogRelayService(null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<DiscordLogRelayService>.Instance);

        // After a Quasar start the existing log is history: nothing is reposted, later lines are sent.
        Assert.Equal("", await relay.ReadDeltaAsync("rec", old, default));
        await File.AppendAllTextAsync(old, "stopping\n");
        Assert.Equal("stopping\n", await relay.ReadDeltaAsync("rec", old, default));
        Assert.Equal("", await relay.ReadDeltaAsync("rec", old, default));

        // The server started again with a new log: that one is sent from its first line.
        var next = Path.Combine(directory.Path, "SpaceEngineersDedicated_2.log");
        await File.WriteAllTextAsync(next, "new session\n");
        Assert.Equal("new session\n", await relay.ReadDeltaAsync("rec", next, default));
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("quasar-log-relay-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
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
    internal sealed class FakeMessenger(params DiscordChannel[] channels) : DiscordMessenger(null)
    {
        public List<MessageBuilder> Sent { get; } = [];
        public List<(ulong ChannelId, string Text)> Queued { get; } = [];

        public override bool Queue(ulong channelId, string text)
        {
            if (string.IsNullOrWhiteSpace(text) || Channel(channelId) is null) return false;
            Queued.Add((channelId, text));
            return true;
        }

        public override DiscordChannel? Channel(ulong channelId) =>
            channels.FirstOrDefault(c => c.Id == channelId) is { Guild_Id: not null } channel && IsMessageChannel(channel) ? channel : null;

        protected override Task PostAsync(ulong channelId, MessageBuilder message, CancellationToken token)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public static (string Name, int Length)[] Files(MessageBuilder message) =>
            ((List<(string fileName, ReadOnlyMemory<byte> data)>?)typeof(MessageBuilder)
                .GetMethod("GetFiles", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(message, null) ?? [])
            .Select(file => (file.fileName, file.data.Length)).ToArray();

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
