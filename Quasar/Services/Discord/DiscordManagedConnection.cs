using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Quasar.Services.Discord;

/// <summary>
/// Connects this installation to a Discord server through the CometWorks bot. Nebula hands out a verification link,
/// where an administrator signs in with Discord and picks a server the bot then checks they own or manage. This
/// service polls until that is done and saves the installation's credential and server. Nebula never takes a server
/// ID from Quasar.
/// </summary>
public sealed class DiscordManagedConnection(DiscordOptionsCatalog catalog, ILogger<DiscordManagedConnection> logger) : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private readonly Lock _sync = new();
    private CancellationTokenSource? _polling;
    private DiscordManagedState _state = new(null, null, null);

    public event Action? Changed;

    public DiscordManagedState State { get { lock (_sync) return _state; } }

    /// <summary>Starts a verification and returns the link to open. A pending one is replaced.</summary>
    public async Task<string> StartAsync(string panelName, CancellationToken token)
    {
        var options = catalog.GetOptions();
        using var client = Client(options);
        var reply = await PostStartAsync(client, options, panelName, options.ManagedCredential, token);
        if (reply.StatusCode == HttpStatusCode.Unauthorized && options.ManagedCredential.Length != 0)
        {
            // Nebula revoked this installation: start over as a new one. Its credential is replaced on completion.
            reply.Dispose();
            reply = await PostStartAsync(client, options, panelName, null, token);
        }
        using (reply)
        {
            var body = await reply.Content.ReadFromJsonAsync<JsonObject>(token);
            if (!reply.IsSuccessStatusCode || body is null)
                throw new InvalidOperationException(body?["error"]?.GetValue<string>() ?? $"The CometWorks bot service answered {(int)reply.StatusCode}.");
            var id = body["id"]!.GetValue<string>();
            var url = body["url"]!.GetValue<string>();
            var poll = body["pollSecret"]!.GetValue<string>();
            var expires = body["expiresAt"]!.GetValue<DateTimeOffset>();
            var polling = new CancellationTokenSource();
            lock (_sync)
            {
                _polling?.Cancel();
                _polling = polling;
                _state = new(url, expires, null);
            }
            _ = PollAsync(options.ManagedUrl, options.UseProxy, id, poll, expires, polling.Token);
            Changed?.Invoke();
            return url;
        }
    }

    /// <summary>Releases the server at Nebula and forgets it here. The credential stays for the next connection.</summary>
    public async Task DisconnectAsync(CancellationToken token)
    {
        var options = catalog.GetOptions();
        if (options.ManagedCredential.Length != 0)
        {
            using var client = Client(options);
            using var request = new HttpRequestMessage(HttpMethod.Delete, options.ManagedUrl + "/quasar/v1/installation/guild");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ManagedCredential);
            using var reply = await client.SendAsync(request, token);
            // 404: no server; 401: already revoked. Either way nothing is connected any more.
            if (!reply.IsSuccessStatusCode && reply.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Unauthorized))
                throw new InvalidOperationException($"The CometWorks bot service answered {(int)reply.StatusCode}.");
        }
        options = catalog.GetOptions();
        options.ManagedGuildId = 0;
        options.ManagedGuildName = string.Empty;
        await catalog.SaveAsync(options, token);
    }

    private async Task PollAsync(string baseUrl, bool useProxy, string id, string secret, DateTimeOffset expires, CancellationToken token)
    {
        using var client = Client(useProxy);
        try
        {
            while (DateTimeOffset.UtcNow < expires)
            {
                await Task.Delay(PollInterval, token);
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/quasar/v1/verifications/{Uri.EscapeDataString(id)}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                JsonObject? body;
                try
                {
                    using var reply = await client.SendAsync(request, token);
                    if (reply.StatusCode == HttpStatusCode.NotFound) break;
                    if (!reply.IsSuccessStatusCode) continue;
                    body = await reply.Content.ReadFromJsonAsync<JsonObject>(token);
                }
                catch (HttpRequestException error)
                {
                    logger.LogDebug(error, "Polling the Discord server verification failed; retrying.");
                    continue;
                }
                if (body?["status"]?.GetValue<string>() != "complete") continue;

                var options = catalog.GetOptions();
                options.Mode = DiscordBotMode.Managed;
                options.Enabled = true;
                if (body["credential"]?.GetValue<string>() is { Length: > 0 } credential)
                    options.ManagedCredential = credential;
                options.ManagedGuildId = ulong.Parse(body["guild"]!["id"]!.GetValue<string>());
                options.ManagedGuildName = body["guild"]!["name"]?.GetValue<string>() ?? string.Empty;
                await catalog.SaveAsync(options, CancellationToken.None);
                logger.LogInformation("Connected Discord server {Guild} through the CometWorks bot.", options.ManagedGuildId);
                Finish(token, null);
                return;
            }
            Finish(token, "The verification link expired. Connect a server again.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            logger.LogWarning(error, "Discord server verification failed.");
            Finish(token, "Connecting the server failed. Console logs show why.");
        }
    }

    private void Finish(CancellationToken token, string? problem)
    {
        lock (_sync)
        {
            if (token.IsCancellationRequested) return;
            _state = new(null, null, problem);
        }
        Changed?.Invoke();
    }

    private static Task<HttpResponseMessage> PostStartAsync(HttpClient client, DiscordOptions options, string panelName, string? credential, CancellationToken token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, options.ManagedUrl + "/quasar/v1/verifications")
        { Content = JsonContent.Create(new { name = panelName }) };
        if (!string.IsNullOrEmpty(credential)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return client.SendAsync(request, token);
    }

    private static HttpClient Client(DiscordOptions options) => Client(options.UseProxy);

    private static HttpClient Client(bool useProxy) =>
        new(new SocketsHttpHandler { UseProxy = useProxy, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    public void Dispose()
    {
        lock (_sync) _polling?.Cancel();
    }
}
