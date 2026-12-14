using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Services;
using Quasar.Services.Discord;
using SimpleDiscordNet;
using Xunit;

namespace Quasar.Tests;

public sealed class DiscordRelayFailureTests
{
    private static DiscordCommandDispatcher Dispatcher()
    {
        var registry = new AgentRegistry(null!, null!, null!, null!);
        return new DiscordCommandDispatcher(registry, null!, null!,
            new DiscordChatRelayService(registry, NullLogger<DiscordChatRelayService>.Instance),
            NullLogger<DiscordCommandDispatcher>.Instance);
    }

    private static (DiscordCommandMessage Message, List<string> Replies, List<(ulong, string)> Posts) Message()
    {
        var replies = new List<string>();
        var posts = new List<(ulong, string)>();
        var message = new DiscordCommandMessage(1, 2, 3, "player",
            reply => { replies.Add(reply.Content!); return Task.CompletedTask; },
            (channel, post) => { posts.Add((channel, post.Content!)); return Task.CompletedTask; });
        return (message, replies, posts);
    }

    [Fact]
    public async Task AnUndeliveredChatLineIsReportedInTheLogChannelOnceInsteadOfTheChat()
    {
        var dispatcher = Dispatcher();
        var server = new DiscordServerOptions { UniqueName = "offline", ChatRelayChannelId = 2, LogChannelId = 9 };
        var (message, replies, posts) = Message();
        await dispatcher.RelayChatAsync(server, "hello", message);
        await dispatcher.RelayChatAsync(server, "again", message);
        Assert.Empty(replies);
        var post = Assert.Single(posts);
        Assert.Equal(9ul, post.Item1);
        Assert.StartsWith("Discord chat relay failed for offline: ", post.Item2);
    }

    [Fact]
    public async Task WithoutALogChannelTheErrorIsStillAnsweredInTheChat()
    {
        var (message, replies, posts) = Message();
        await Dispatcher().RelayChatAsync(new DiscordServerOptions { UniqueName = "offline", ChatRelayChannelId = 2 }, "hello", message);
        Assert.Empty(posts);
        Assert.StartsWith("Error: ", Assert.Single(replies));
    }

    [Fact]
    public void DeathNamesLoseTheirPlatformIcons()
    {
        Assert.Equal("Player", DiscordDeathRelayService.DeathName("Player"));
        Assert.Equal("Unknown", DiscordDeathRelayService.DeathName(""));
    }
}
