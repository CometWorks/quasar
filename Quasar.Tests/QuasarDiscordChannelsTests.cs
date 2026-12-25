using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Plugin.Abstractions.Discord;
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
    public async Task AnImplementationFromBeforeMessagesCouldBeChangedStillWorks()
    {
        IQuasarDiscordChannels channels = new OlderChannels();
        Assert.Null(await channels.PostMessageAsync("1", new MessageBuilder(), default));
        Assert.Equal(QuasarDiscordMessageResult.Unavailable, await channels.EditMessageAsync("1", "2", new MessageBuilder(), default));
        Assert.Equal(QuasarDiscordMessageResult.Unavailable, await channels.DeleteMessageAsync("1", "2", default));
    }

    private sealed class OlderChannels : IQuasarDiscordChannels
    {
        public Task<bool> PostAsync(string channelId, string text, CancellationToken token) => Task.FromResult(true);
    }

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

    private static readonly MessageBuilder Hello = new MessageBuilder().WithContent("hi");

    private static QuasarDiscordChannels Channels(FakeMessenger? discord, ulong guild = Guild) =>
        new QuasarDiscordChannels(() => discord, () => guild, NullLogger<QuasarDiscordChannels>.Instance);

    [Fact]
    public async Task APluginPostsEditsAndDeletesOnlyInTheConfiguredGuild()
    {
        var discord = new FakeMessenger(Channel(7, Guild, 0), Channel(8, 200, 0));
        var channels = Channels(discord);

        Assert.Equal("55", await channels.PostMessageAsync("7", Hello, default));
        Assert.Equal(QuasarDiscordMessageResult.Done, await channels.EditMessageAsync("7", "55", Hello, default));
        Assert.Equal(QuasarDiscordMessageResult.Done, await channels.DeleteMessageAsync("7", "55", default));
        string[] expected = ["post 7", "edit 7/55", "delete 7/55"];
        Assert.Equal(expected, discord.Calls, StringComparer.Ordinal);

        foreach (var (target, channel) in new[] { (channels, "8"), (channels, "404"), (channels, "0"), (channels, "x"),
                     (Channels(discord, 0), "7"), (Channels(null), "7") })
        {
            Assert.Null(await target.PostMessageAsync(channel, Hello, default));
            Assert.Equal(QuasarDiscordMessageResult.Unavailable, await target.EditMessageAsync(channel, "55", Hello, default));
            Assert.Equal(QuasarDiscordMessageResult.Unavailable, await target.DeleteMessageAsync(channel, "55", default));
        }
        foreach (var messageId in new[] { "0", "", "x" })
        {
            Assert.Equal(QuasarDiscordMessageResult.Unavailable, await channels.EditMessageAsync("7", messageId, Hello, default));
            Assert.Equal(QuasarDiscordMessageResult.Unavailable, await channels.DeleteMessageAsync("7", messageId, default));
        }
        Assert.Equal(expected, discord.Calls, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, QuasarDiscordMessageResult.Gone)]
    [InlineData(HttpStatusCode.Forbidden, QuasarDiscordMessageResult.Gone)]
    [InlineData(HttpStatusCode.BadRequest, QuasarDiscordMessageResult.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, QuasarDiscordMessageResult.Unavailable)]
    public async Task ARefusalSaysWhetherTheMessageIsGone(HttpStatusCode status, QuasarDiscordMessageResult expected)
    {
        var channels = Channels(new(Channel(7, Guild, 0)) { Failure = new HttpRequestException("refused", null, status) });
        Assert.Null(await channels.PostMessageAsync("7", Hello, default));
        Assert.Equal(expected, await channels.EditMessageAsync("7", "55", Hello, default));
        Assert.Equal(expected, await channels.DeleteMessageAsync("7", "55", default));
    }

    [Fact]
    public async Task ATimeoutOrAStoppedBotIsNotAMissingMessageButACancelledCallThrows()
    {
        foreach (Exception failure in new Exception[] { new TaskCanceledException(), new ObjectDisposedException("bot"),
                     new HttpRequestException("no connection"), new IOException("cut off"), new JsonException("not JSON") })
        {
            var channels = Channels(new(Channel(7, Guild, 0)) { Failure = failure });
            Assert.Null(await channels.PostMessageAsync("7", Hello, default));
            Assert.Equal(QuasarDiscordMessageResult.Unavailable, await channels.EditMessageAsync("7", "55", Hello, default));
            Assert.Equal(QuasarDiscordMessageResult.Unavailable, await channels.DeleteMessageAsync("7", "55", default));
        }
        foreach (Exception failure in new Exception[] { new TaskCanceledException(), new ObjectDisposedException("bot"),
                     new IOException("cut off"), new JsonException("not JSON") })
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Channels(new(Channel(7, Guild, 0)) { Failure = failure })
                .EditMessageAsync("7", "55", Hello, new CancellationToken(true)));
    }

    [Fact]
    public async Task AMistakeInThePluginsMessageReachesThePlugin()
    {
        var channels = Channels(new(Channel(7, Guild, 0)) { Failure = new InvalidOperationException("a layout with an embed") });
        await Assert.ThrowsAsync<InvalidOperationException>(() => channels.PostMessageAsync("7", Hello, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => channels.EditMessageAsync("7", "55", Hello, default));
        await Assert.ThrowsAsync<ArgumentNullException>(() => channels.PostMessageAsync("7", null!, default));
        await Assert.ThrowsAsync<ArgumentNullException>(() => channels.EditMessageAsync("7", "55", null!, default));
    }

    [Fact]
    public async Task PluginsResolveItBeforeTheBotRuns()
    {
        using var directory = new TempDirectory();
        using var options = new DiscordOptionsCatalog(NullLogger<DiscordOptionsCatalog>.Instance,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), Path.Combine(directory.Path, "discord.json"));
        await using var services = new ServiceCollection().AddLogging().AddSingleton(options)
            .AddSingleton<IQuasarDiscordChannels, QuasarDiscordChannels>().BuildServiceProvider();
        Assert.Null(await services.GetRequiredService<IQuasarDiscordChannels>().PostMessageAsync("7", Hello, default));
    }

    [Fact]
    public async Task PostEditAndDeleteReachDiscordWithoutMentions()
    {
        List<(string Call, string Body)> calls = [];
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        api.Map("/api/v10/channels/7/messages/{id?}", async (string? id, HttpRequest request) =>
        {
            using var reader = new StreamReader(request.Body);
            calls.Add(($"{request.Method} {id}", await reader.ReadToEndAsync(request.HttpContext.RequestAborted)));
            return request.Method == "DELETE" ? Results.NoContent()
                : Results.Json(new { id = "55", channel_id = "7", content = "", author = new { id = "5", username = "bot" } });
        });
        await api.StartAsync(CancellationToken.None);
        await using var bot = DiscordBotService.CreateBot(DiscordOptions.Normalize(new()
        {
            Mode = DiscordBotMode.Managed, ManagedUrl = api.Urls.First(), ManagedGuildId = Guild, ManagedCredential = "fixture", UseProxy = false,
        }));
        var discord = new DiscordMessenger(bot);
        static MessageBuilder Message() => new MessageBuilder().WithEmbed(new EmbedBuilder().WithTitle("Leaderboard")).WithEveryoneMention();

        Assert.Equal(55UL, await discord.CreateAsync(7, Message(), default));
        await discord.EditAsync(7, 55, Message(), default);
        // The documented way to drop the text, and what an edit does to the parts it leaves out.
        await discord.EditAsync(7, 55, new MessageBuilder().WithContent(""), default);
        await discord.DeleteAsync(7, 55, default);

        Assert.Equal(["POST ", "PATCH 55", "PATCH 55", "DELETE 55"], calls.Select(call => call.Call), StringComparer.Ordinal);
        Assert.All(calls.Take(2), call =>
        {
            var body = JsonNode.Parse(call.Body)!;
            Assert.Equal("Leaderboard", body["embeds"]![0]!["title"]!.GetValue<string>());
            Assert.Empty(body["allowed_mentions"]!["parse"]!.AsArray());
        });
        var textOnly = JsonNode.Parse(calls[2].Body)!.AsObject();
        Assert.Equal("", textOnly["content"]!.GetValue<string>());
        Assert.False(textOnly.ContainsKey("embeds"));
        Assert.False(textOnly.ContainsKey("components"));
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
        public void Dispose() => TestDirectory.Delete(Path);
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
        public List<string> Calls { get; } = [];
        public Exception? Failure { get; init; }

        internal override async Task<ulong> CreateAsync(ulong channelId, MessageBuilder message, CancellationToken token)
        {
            await RecordAsync($"post {channelId}");
            return 55;
        }

        internal override Task EditAsync(ulong channelId, ulong messageId, MessageBuilder message, CancellationToken token) =>
            RecordAsync($"edit {channelId}/{messageId}");

        internal override Task DeleteAsync(ulong channelId, ulong messageId, CancellationToken token) =>
            RecordAsync($"delete {channelId}/{messageId}");

        private Task RecordAsync(string call)
        {
            if (Failure is not null) return Task.FromException(Failure);
            Calls.Add(call);
            return Task.CompletedTask;
        }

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
