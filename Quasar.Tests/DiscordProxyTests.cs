using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Quasar.Services.Discord;
using Xunit;

namespace Quasar.Tests;

// HttpClient.DefaultProxy is process-wide; do not overlap these tests with other collections.
[CollectionDefinition("Discord proxy", DisableParallelization = true)]
public sealed class DiscordProxyCollection;

[Collection("Discord proxy")]
public sealed class DiscordProxyTests
{
    [Fact]
    public void ExistingSettingsEnableProxyAndExplicitOptOutSurvivesRoundTripAndClone()
    {
        Assert.True(DiscordOptions.Normalize(JsonSerializer.Deserialize<DiscordOptions>("{}")).UseProxy);
        Assert.True(DiscordOptions.Normalize(null).UseProxy);
        var options = new DiscordOptions { UseProxy = false };
        var restored = DiscordOptions.Normalize(JsonSerializer.Deserialize<DiscordOptions>(JsonSerializer.Serialize(options)));
        Assert.False(restored.UseProxy);
        Assert.False(restored.Clone().UseProxy);
    }

    [Fact]
    public async Task BotRestTrafficUsesTheSystemProxyWhenTurnedOn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var previousProxy = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}");

        try
        {
            // SimpleDiscordNet's own tests cover the opt-out on both transports; this checks Quasar passes the setting on.
            var bot = DiscordBotService.CreateBot(new DiscordOptions { BotToken = "token", UseProxy = true });
            var request = RespondAsync(proxy, "403 Forbidden", timeout.Token);
            await Assert.ThrowsAnyAsync<Exception>(() => bot.GetApplicationInfoAsync(timeout.Token));
            Assert.Equal("CONNECT discord.com:443 HTTP/1.1", await request);
        }
        finally
        {
            HttpClient.DefaultProxy = previousProxy;
        }
    }

    private static async Task<string> RespondAsync(TcpListener listener, string status, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var requestLine = await reader.ReadLineAsync(token);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
        return requestLine!;
    }
}
