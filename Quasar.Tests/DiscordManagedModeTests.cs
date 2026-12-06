using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Services.Discord;
using Xunit;

namespace Quasar.Tests;

public sealed class DiscordManagedModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "discord-managed-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public DiscordManagedModeTests()
    {
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "discord.json");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ManagedModeUsesTheVerifiedServerAndCredential()
    {
        var options = DiscordOptions.Normalize(new DiscordOptions
        {
            Mode = DiscordBotMode.Managed, BotToken = "own-token", ManagedCredential = "nmb_credential", GuildId = 1, ManagedGuildId = 2,
            ManagedUrl = "https://bot.example.com/some/path?x=1",
        });
        Assert.Equal((ulong)2, options.GuildId);
        Assert.Equal("nmb_credential", options.ActiveToken);
        Assert.Equal("https://bot.example.com", options.ManagedUrl);
        Assert.Equal("wss://bot.example.com/gateway", DiscordBotService.ManagedGatewayUrl(options.ManagedUrl));
        Assert.Equal("ws://localhost:5000/gateway", DiscordBotService.ManagedGatewayUrl("http://localhost:5000"));

        var own = DiscordOptions.Normalize(new DiscordOptions { BotToken = "own-token", GuildId = 1, ManagedGuildId = 2, ManagedUrl = "ftp://x" });
        Assert.Equal((ulong)1, own.GuildId);
        Assert.Equal("own-token", own.ActiveToken);
        Assert.Equal(DiscordOptions.DefaultManagedUrl, own.ManagedUrl);
    }

    [Fact]
    public async Task TheManagedCredentialIsStoredProtected()
    {
        var protection = new EphemeralDataProtectionProvider();
        using (var catalog = Catalog(protection))
            await catalog.SaveAsync(new DiscordOptions { Mode = DiscordBotMode.Managed, ManagedCredential = "nmb_secret-credential", ManagedGuildId = 5 });

        var persisted = await File.ReadAllTextAsync(_path);
        Assert.DoesNotContain("nmb_secret-credential", persisted, StringComparison.Ordinal);
        Assert.Contains("protectedManagedCredential", persisted, StringComparison.Ordinal);
        using var reloaded = Catalog(protection);
        Assert.Equal("nmb_secret-credential", reloaded.GetOptions().ManagedCredential);
        Assert.Equal((ulong)5, reloaded.GetOptions().GuildId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("First line\nSecond line")]
    public async Task ServerBioSurvivesSavingAndReloading(string? bio)
    {
        var protection = new EphemeralDataProtectionProvider();
        using (var catalog = Catalog(protection))
            await catalog.SaveAsync(new DiscordOptions { Mode = DiscordBotMode.Managed, ManagedBio = bio });
        using var reloaded = Catalog(protection);
        Assert.Equal(bio, reloaded.GetOptions().ManagedBio);
    }

    [Theory]
    [InlineData("Join us on Saturday!")]
    [InlineData("")]
    public async Task WritesOnlyTheCustomBioToTheVerifiedServer(string text)
    {
        await using var nebula = await FakeNebula.StartAsync();
        var options = DiscordOptions.Normalize(new()
        {
            Mode = DiscordBotMode.Managed, ManagedUrl = nebula.Url, ManagedGuildId = 777,
            ManagedCredential = "fixture", ManagedBio = text, UseProxy = false,
        });
        await using var bot = DiscordBotService.CreateBot(options);
        using var service = new DiscordBotService(null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, NullLogger<DiscordBotService>.Instance, null!);
        await service.UpdateServerBioAsync(bot, options, CancellationToken.None);
        var body = Assert.IsType<JsonObject>(nebula.ServerProfile);
        var field = Assert.Single(body);
        Assert.Equal("bio", field.Key);
        Assert.Equal(text.Length == 0 ? null : text, field.Value?.GetValue<string>());
    }

    [Fact]
    public void BioLengthLimitPreservesWholeUnicodeCharacters()
    {
        var prefix = new string('a', DiscordOptions.MaxBioLength - 1);
        Assert.Equal(prefix, DiscordOptions.Normalize(new() { ManagedBio = prefix + "🚀" }).ManagedBio);
    }

    [Fact]
    public void ManagedProblemsPointAtReconnecting()
    {
        var problems = DiscordBotService.CollectProblems("", "", running: true, connected: true, missingGuild: 9,
            disconnectedSince: null, now: DateTimeOffset.UtcNow, mode: DiscordBotMode.Managed);
        Assert.Contains(problems, problem => problem.Contains("Connect a server again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VerificationSavesTheCredentialAndServerAndDisconnectReleasesIt()
    {
        await using var nebula = await FakeNebula.StartAsync();
        var protection = new EphemeralDataProtectionProvider();
        using var catalog = Catalog(protection);
        await catalog.SaveAsync(new DiscordOptions { Mode = DiscordBotMode.Managed, ManagedUrl = nebula.Url });
        using var connection = new DiscordManagedConnection(catalog, NullLogger<DiscordManagedConnection>.Instance);

        var url = await connection.StartAsync("My panel", CancellationToken.None);
        Assert.Equal(nebula.Url + "/quasar/verify/v1", url);
        Assert.Equal(url, connection.State.VerifyUrl);
        Assert.Equal("My panel", nebula.Name);
        Assert.Null(nebula.StartCredential);

        nebula.Complete = true;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (catalog.GetOptions().ManagedGuildId == 0 && DateTime.UtcNow < deadline) await Task.Delay(100);
        var options = catalog.GetOptions();
        Assert.Equal((ulong)777, options.GuildId);
        Assert.Equal("Fixture Server", options.ManagedGuildName);
        Assert.Equal("nmb_delivered", options.ManagedCredential);
        Assert.True(options.Enabled);
        Assert.Null(connection.State.VerifyUrl);

        // A second connection sends the credential, so Nebula keeps the same installation.
        nebula.Complete = false;
        await connection.StartAsync("My panel", CancellationToken.None);
        Assert.Equal("nmb_delivered", nebula.StartCredential);

        await connection.DisconnectAsync(CancellationToken.None);
        Assert.Equal("nmb_delivered", nebula.DisconnectCredential);
        Assert.Equal((ulong)0, catalog.GetOptions().GuildId);
        Assert.Equal("nmb_delivered", catalog.GetOptions().ManagedCredential);
    }

    private DiscordOptionsCatalog Catalog(IDataProtectionProvider protection) =>
        new(NullLogger<DiscordOptionsCatalog>.Instance, protection, _path);

    private sealed class FakeNebula : IAsyncDisposable
    {
        private WebApplication _app = null!;
        public string Url { get; private set; } = "";
        public string? Name { get; private set; }
        public string? StartCredential { get; private set; }
        public string? DisconnectCredential { get; private set; }
        public volatile bool Complete;
        public JsonObject? ServerProfile;

        public static async Task<FakeNebula> StartAsync()
        {
            var fake = new FakeNebula();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            fake._app = builder.Build();
            fake._app.MapPatch("/api/v10/guilds/777/members/@me", async (HttpContext context) =>
            {
                fake.ServerProfile = await context.Request.ReadFromJsonAsync<JsonObject>();
                return Results.NoContent();
            });
            fake._app.MapPost("/quasar/v1/verifications", async (HttpContext context) =>
            {
                var body = await context.Request.ReadFromJsonAsync<JsonObject>();
                fake.Name = body!["name"]!.GetValue<string>();
                fake.StartCredential = Bearer(context);
                return Results.Ok(new { id = "v1", url = fake.Url + "/quasar/verify/v1", pollSecret = "poll", expiresAt = DateTimeOffset.UtcNow.AddMinutes(30) });
            });
            fake._app.MapGet("/quasar/v1/verifications/v1", (HttpContext context) =>
                Bearer(context) != "poll" ? Results.NotFound()
                : !fake.Complete ? Results.Ok(new { status = "pending" })
                : Results.Ok(new { status = "complete", credential = "nmb_delivered", guild = new { id = "777", name = "Fixture Server" } }));
            fake._app.MapDelete("/quasar/v1/installation/guild", (HttpContext context) =>
            {
                fake.DisconnectCredential = Bearer(context);
                return Results.StatusCode((int)HttpStatusCode.NoContent);
            });
            await fake._app.StartAsync();
            fake.Url = fake._app.Urls.First();
            return fake;
        }

        private static string? Bearer(HttpContext context) =>
            context.Request.Headers.Authorization.ToString() is { Length: > 7 } header ? header[7..] : null;

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}
