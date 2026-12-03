using Discord;
using Discord.Net.Rest;
using Discord.Net.WebSockets;
using Discord.WebSocket;
using Quasar.Models;

namespace Quasar.Services.Discord;

public sealed class DiscordBotService : IHostedService, IDisposable
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _restartGate = new(1, 1);
    private readonly SemaphoreSlim _presenceGate = new(1, 1);
    private readonly DiscordOptionsCatalog _optionsCatalog;
    private readonly DiscordClusterBridge _clusters;
    private Task _clusterPolling = Task.CompletedTask;
    private readonly AgentRegistry _registry;
    private readonly DedicatedServerSupervisor _supervisor;
    private readonly DiscordCommandRouter _commandRouter;
    private readonly DiscordChatRelayService _chatRelayService;
    private readonly DiscordDeathRelayService _deathRelayService;
    private readonly DiscordStatusRelayService _statusRelayService;
    private readonly DiscordSimSpeedAlertService _simSpeedAlertService;
    private readonly DiscordLogRelayService _logRelayService;
    private readonly DiscordAnalyticsExportService _analyticsExportService;
    private readonly ILogger<DiscordBotService> _logger;
    private readonly CancellationTokenSource _shutdown = new();

    private DiscordSocketClient? _client;
    private CancellationTokenSource? _botLifetime;
    private int _disposed;
    private string _stateText = "Stopped";
    private string _lastError = string.Empty;
    private DiscordPresenceSnapshot? _lastPresence;
    private DateTimeOffset _nextPresenceUpdateUtc;
    private bool _statusReady;
    private string _gatewayProblem = string.Empty;
    private DateTimeOffset? _disconnectedSinceUtc;
    private long _generation;

    internal const string TokenRejectedMessage =
        "Discord rejected the bot token. In the Discord Developer Portal, open the bot's application, choose Bot → Reset Token, and save the new token here.";
    private static readonly TimeSpan MissingIntentsRetry = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RefusedIntentsRetry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DisconnectedGrace = TimeSpan.FromMinutes(1);

    public DiscordBotService(
        DiscordOptionsCatalog optionsCatalog,
        AgentRegistry registry,
        DedicatedServerSupervisor supervisor,
        DiscordCommandRouter commandRouter,
        DiscordChatRelayService chatRelayService,
        DiscordDeathRelayService deathRelayService,
        DiscordStatusRelayService statusRelayService,
        DiscordSimSpeedAlertService simSpeedAlertService,
        DiscordLogRelayService logRelayService,
        DiscordAnalyticsExportService analyticsExportService,
        ILogger<DiscordBotService> logger, DiscordClusterBridge clusters)
    {
        _optionsCatalog = optionsCatalog;
        _clusters = clusters;
        _registry = registry;
        _supervisor = supervisor;
        _commandRouter = commandRouter;
        _chatRelayService = chatRelayService;
        _deathRelayService = deathRelayService;
        _statusRelayService = statusRelayService;
        _simSpeedAlertService = simSpeedAlertService;
        _logRelayService = logRelayService;
        _analyticsExportService = analyticsExportService;
        _logger = logger;
    }

    public event Action? Changed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _optionsCatalog.Changed += HandleOptionsChanged;
        _registry.Changed += HandleRegistryChanged;
        _supervisor.Changed += HandleSupervisorChanged;
        return TryRestartBotAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _optionsCatalog.Changed -= HandleOptionsChanged;
        _registry.Changed -= HandleRegistryChanged;
        _supervisor.Changed -= HandleSupervisorChanged;
        _shutdown.Cancel();
        await StopBotCoreAsync(cancellationToken);
        SetState("Stopped", string.Empty);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _shutdown.Dispose();
        _restartGate.Dispose();
        _presenceGate.Dispose();
        _botLifetime?.Dispose();
    }

    public DiscordBotStatusSnapshot GetStatus()
    {
        var options = _optionsCatalog.GetOptions();
        DiscordSocketClient? client;
        string stateText;
        string lastError;
        string gatewayProblem;
        DateTimeOffset? disconnectedSince;
        bool ready;

        lock (_sync)
        {
            client = _client;
            stateText = _stateText;
            lastError = _lastError;
            gatewayProblem = _gatewayProblem;
            disconnectedSince = _disconnectedSinceUtc;
            ready = _statusReady;
        }

        bool connected = client?.ConnectionState == ConnectionState.Connected;
        return new DiscordBotStatusSnapshot
        {
            Enabled = options.Enabled,
            TokenConfigured = !string.IsNullOrWhiteSpace(options.BotToken),
            GuildConfigured = options.GuildId != 0,
            StateText = client is null ? stateText : client.ConnectionState.ToString(),
            LastError = lastError,
            IsRunning = client is not null,
            Connected = connected,
            Problems = options.Enabled
                ? CollectProblems(lastError, gatewayProblem, client is not null, connected,
                    connected && ready && options.GuildId != 0 && client!.GetGuild(options.GuildId) is null ? options.GuildId : null,
                    disconnectedSince, DateTimeOffset.UtcNow)
                : [],
        };
    }

    internal static string[] CollectProblems(string lastError, string gatewayProblem, bool running, bool connected, ulong? missingGuild,
        DateTimeOffset? disconnectedSince, DateTimeOffset now)
    {
        var problems = new List<string>();
        if (lastError.Length != 0) problems.Add(lastError);
        if (gatewayProblem.Length != 0 && gatewayProblem != lastError) problems.Add(gatewayProblem);
        if (missingGuild is { } guild)
            problems.Add($"The bot is not a member of the Discord server {guild}. Invite it with the bot and applications.commands scopes, or check the Discord server ID.");
        if (problems.Count == 0 && running && !connected && disconnectedSince is { } since && now - since >= DisconnectedGrace)
            problems.Add($"The bot has not been connected to Discord since {since.UtcDateTime:yyyy-MM-dd HH:mm} UTC. It keeps retrying. Console logs show why.");
        return problems.ToArray();
    }

    /// <summary>The privileged intents the bot asks Discord for with these settings.</summary>
    internal static string[] RequestedPrivilegedIntents(DiscordOptions options) =>
        options.TrackMembers ? ["Message Content Intent", "Server Members Intent"] : ["Message Content Intent"];

    /// <summary>The requested privileged intents the application's flags do not enable.</summary>
    internal static string[] MissingIntents(ApplicationFlags flags, DiscordOptions options)
    {
        var missing = new List<string>();
        if ((flags & (ApplicationFlags.GatewayMessageContent | ApplicationFlags.GatewayMessageContentLimited)) == 0)
            missing.Add("Message Content Intent");
        if (options.TrackMembers && (flags & (ApplicationFlags.GatewayGuildMembers | ApplicationFlags.GatewayGuildMembersLimited)) == 0)
            missing.Add("Server Members Intent");
        return missing.ToArray();
    }

    internal static string MissingIntentsMessage(IReadOnlyList<string> intents) =>
        $"Discord has not enabled {Join(intents)} for this bot. In the Discord Developer Portal, open the bot's application, go to Bot → Privileged Gateway Intents, "
        + $"turn {(intents.Count == 1 ? "it" : "them")} on and save. Quasar checks again every minute and connects once {(intents.Count == 1 ? "it is" : "they are")} on.";

    internal static string RefusedIntentsMessage(DiscordOptions options) =>
        $"Discord refused the bot's privileged intents ({Join(RequestedPrivilegedIntents(options))}). Turn them on under Bot → Privileged Gateway Intents in the Discord Developer Portal; "
        + "a bot in 100 or more servers also needs Discord's approval. Quasar retries every 10 minutes. Save the Discord settings to retry now.";

    private static string Join(IReadOnlyList<string> items) =>
        items.Count <= 1 ? string.Concat(items) : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    /// <summary>The Discord gateway close code in an exception chain, such as 4014 for disallowed intents.</summary>
    internal static int? CloseCode(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
            if (current is global::Discord.Net.WebSocketClosedException closed)
                return closed.CloseCode;
        return null;
    }

    private void HandleOptionsChanged()
    {
        _ = Task.Run(() => TryRestartBotAsync(CancellationToken.None), CancellationToken.None);
    }

    private void HandleRegistryChanged()
    {
        HandleStatusChanged();
        _ = Task.Run(async () =>
        {
            try
            {
                var client = GetClient();
                var botLifetimeToken = GetBotLifetimeToken();
                if (client is null || botLifetimeToken is null)
                    return;

                var options = _optionsCatalog.GetOptions();
                await _chatRelayService.HandleChangedAsync(client, options, botLifetimeToken.Value);
                await _deathRelayService.HandleChangedAsync(client, options, botLifetimeToken.Value);
                await _simSpeedAlertService.HandleChangedAsync(client, options, botLifetimeToken.Value);
                await UpdatePresenceAsync(client, botLifetimeToken.Value);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Discord registry-driven dispatch failed.");
            }
        }, CancellationToken.None);
    }

    private void HandleSupervisorChanged()
    {
        HandleStatusChanged();
        _ = Task.Run(async () =>
        {
            try
            {
                var client = GetClient();
                var botLifetimeToken = GetBotLifetimeToken();
                if (client is null || botLifetimeToken is null)
                    return;

                await UpdatePresenceAsync(client, botLifetimeToken.Value);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "Discord presence update failed after supervisor change.");
            }
        }, CancellationToken.None);
    }

    private void HandleStatusChanged()
    {
        try
        {
            lock (_sync)
            {
                if (!_statusReady || _client is null || _botLifetime is null)
                    return;

                _ = _statusRelayService.HandleChangedAsync(_client, _optionsCatalog.GetOptions(), _botLifetime.Token);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Discord status observation failed.");
        }
    }

    private async Task TryRestartBotAsync(CancellationToken cancellationToken, long? expectedGeneration = null)
    {
        await _restartGate.WaitAsync(cancellationToken);

        try
        {
            if (_shutdown.IsCancellationRequested || expectedGeneration is { } expected && expected != _generation)
                return;
            // A newer start makes every retry scheduled before it obsolete.
            long generation = ++_generation;
            await StopBotCoreAsync(cancellationToken);

            var options = _optionsCatalog.GetOptions();
            if (!options.Enabled)
            {
                SetState("Disabled", string.Empty);
                return;
            }

            if (string.IsNullOrWhiteSpace(options.BotToken) || options.GuildId == 0)
            {
                SetState("NotConfigured", "Bot token and guild ID required.");
                return;
            }

            var client = new DiscordSocketClient(CreateSocketConfig(options));

            var botLifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            client.Log += HandleClientLogAsync;
            client.MessageReceived += _commandRouter.HandleAsync;
            client.InteractionCreated += _commandRouter.HandleInteractionAsync;
            client.Ready += HandleClientReadyAsync;
            client.Connected += () => HandleClientConnectedAsync(client);
            client.Disconnected += error => HandleClientDisconnectedAsync(client, options, generation, error);

            try
            {
                // Keep the last problem visible while a retry starts, so a status poll never sees a healthy gap.
                lock (_sync) _stateText = "Starting";
                Changed?.Invoke();

                lock (_sync)
                {
                    _client = client;
                    _botLifetime = botLifetime;
                    _disconnectedSinceUtc = DateTimeOffset.UtcNow;
                }

                await client.LoginAsync(TokenType.Bot, options.BotToken);
                // Discord closes the gateway with 4014 when a requested privileged intent is off, and Discord.Net
                // then stops reconnecting. The application flags name the missing intents before that happens.
                if (await MissingIntentsAsync(client, options, botLifetime.Token) is { Length: > 0 } missing)
                    throw new DiscordSetupException(MissingIntentsMessage(missing), "Missing intents", MissingIntentsRetry);
                await client.StartAsync();

                _chatRelayService.Reset();
                _deathRelayService.Reset();
                _simSpeedAlertService.Reset();
                _logRelayService.Reset();
                _analyticsExportService.Reset();

                await _logRelayService.StartAsync(client, options, botLifetime.Token);
                await _analyticsExportService.StartAsync(client, options, botLifetime.Token);
                await _chatRelayService.HandleChangedAsync(client, options, botLifetime.Token);
                await _simSpeedAlertService.HandleChangedAsync(client, options, botLifetime.Token);
                await UpdatePresenceAsync(client, botLifetime.Token);

                _clusters.Reset();
                _clusterPolling = PollClustersAsync(client, botLifetime.Token);
                SetState("Running", string.Empty);
            }
            catch (Exception exception)
            {
                botLifetime.Cancel();
                client.MessageReceived -= _commandRouter.HandleAsync;
                client.InteractionCreated -= _commandRouter.HandleInteractionAsync;
                client.Ready -= HandleClientReadyAsync;
                client.Log -= HandleClientLogAsync;

                lock (_sync)
                {
                    if (ReferenceEquals(_client, client))
                    {
                        _client = null;
                        _botLifetime = null;
                    }
                }

                try
                {
                    await client.StopAsync();
                    await client.LogoutAsync();
                }
                catch
                {
                }

                client.Dispose();
                botLifetime.Dispose();

                if (exception is DiscordSetupException setup)
                {
                    _logger.LogWarning("Discord bot not started: {Problem}", setup.Message);
                    SetState(setup.State, setup.Message);
                    ScheduleRetry(setup.RetryAfter, generation);
                }
                else if (exception is global::Discord.Net.HttpException { HttpCode: System.Net.HttpStatusCode.Unauthorized })
                {
                    _logger.LogWarning("Discord bot not started: Discord rejected the bot token.");
                    SetState("Faulted", TokenRejectedMessage);
                }
                else
                {
                    _logger.LogError(exception, "Failed starting Discord bot.");
                    SetState("Faulted", exception.Message);
                }
            }
        }
        finally
        {
            _restartGate.Release();
        }
    }

    private sealed class DiscordSetupException(string message, string state, TimeSpan retryAfter) : Exception(message)
    {
        public string State { get; } = state;
        public TimeSpan RetryAfter { get; } = retryAfter;
    }

    /// <summary>The requested privileged intents the bot's application does not enable, or none when the check fails
    /// (the gateway then reports a refusal itself).</summary>
    private async Task<string[]> MissingIntentsAsync(DiscordSocketClient client, DiscordOptions options, CancellationToken token)
    {
        try
        {
            var application = await client.GetApplicationInfoAsync(new RequestOptions { CancelToken = token, Timeout = 10000, RetryMode = RetryMode.AlwaysFail });
            return MissingIntents(application.Flags, options);
        }
        catch (Exception error) when (error is global::Discord.Net.HttpException or global::Discord.Net.RateLimitedException or HttpRequestException or TimeoutException
            || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            _logger.LogDebug(error, "Could not read the Discord application's intent settings.");
            return [];
        }
    }

    /// <summary>Starts the bot again after <paramref name="delay"/> unless another start or a stop came first.</summary>
    private void ScheduleRetry(TimeSpan delay, long generation) => _ = Task.Run(async () =>
    {
        try { await Task.Delay(delay, _shutdown.Token); }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }
        if (!_shutdown.IsCancellationRequested)
            await TryRestartBotAsync(CancellationToken.None, generation);
    });

    private Task HandleClientConnectedAsync(DiscordSocketClient client)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_client, client)) return Task.CompletedTask;
            _disconnectedSinceUtc = null;
            _gatewayProblem = string.Empty;
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    private Task HandleClientDisconnectedAsync(DiscordSocketClient client, DiscordOptions options, long generation, Exception? error)
    {
        int? code = CloseCode(error);
        lock (_sync)
        {
            if (!ReferenceEquals(_client, client)) return Task.CompletedTask;
            _disconnectedSinceUtc ??= DateTimeOffset.UtcNow;
            if (code == 4014) _gatewayProblem = RefusedIntentsMessage(options);
            else if (code == 4004) _gatewayProblem = TokenRejectedMessage;
        }
        if (code == 4014)
        {
            // Discord.Net gives up after 4014; the intents may be switched on later.
            _logger.LogWarning("Discord refused the bot's privileged intents (close 4014). Retrying in {Minutes} minutes.", RefusedIntentsRetry.TotalMinutes);
            ScheduleRetry(RefusedIntentsRetry, generation);
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    internal static DiscordSocketConfig CreateSocketConfig(DiscordOptions options) => new()
    {
        GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMessages | GatewayIntents.MessageContent
            | (options.TrackMembers ? GatewayIntents.GuildMembers : GatewayIntents.None),
        RestClientProvider = DefaultRestClientProvider.Create(useProxy: options.UseProxy),
        WebSocketProvider = DefaultWebSocketProvider.Create(options.UseProxy ? HttpClient.DefaultProxy : null),
    };

    private async Task StopBotCoreAsync(CancellationToken cancellationToken)
    {
        DiscordSocketClient? client;
        CancellationTokenSource? botLifetime;

        lock (_sync)
        {
            client = _client;
            botLifetime = _botLifetime;
            _client = null;
            _botLifetime = null;
            _lastPresence = null;
            _nextPresenceUpdateUtc = DateTimeOffset.MinValue;
            _statusReady = false;
            _gatewayProblem = string.Empty;
            _disconnectedSinceUtc = null;
            _statusRelayService.Reset();
        }

        botLifetime?.Cancel();
        await _clusterPolling;
        _clusters.Reset();
        _chatRelayService.Reset();
        _deathRelayService.Reset();
        _simSpeedAlertService.Reset();
        _logRelayService.Reset();
        _analyticsExportService.Reset();

        if (client is null)
        {
            botLifetime?.Dispose();
            return;
        }

        client.MessageReceived -= _commandRouter.HandleAsync;
        client.InteractionCreated -= _commandRouter.HandleInteractionAsync;
        client.Ready -= HandleClientReadyAsync;
        client.Log -= HandleClientLogAsync;

        try
        {
            await client.StopAsync();
            await client.LogoutAsync();
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Discord bot stop encountered an error.");
        }
        finally
        {
            client.Dispose();
            botLifetime?.Dispose();
        }
    }

    private async Task PollClustersAsync(DiscordSocketClient client, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(token))
            {
                await _clusters.PollAsync(client, _optionsCatalog.GetOptions(), token);
                await UpdatePresenceAsync(client, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _logger.LogError(error, "Discord cluster polling stopped."); }
    }

    /// <summary>The connected client, or null while the bot is off.</summary>
    internal DiscordSocketClient? CurrentClient => GetClient();

    internal async Task<string?> GetUsernameAsync(ulong userId, CancellationToken token)
    {
        if (CurrentClient is not { ConnectionState: ConnectionState.Connected } client) return null;
        try
        {
            var user = await client.Rest.GetUserAsync(userId, new RequestOptions { CancelToken = token, Timeout = 5000, RetryMode = RetryMode.AlwaysFail });
            return user?.Username;
        }
        catch (Exception ex) when (ex is global::Discord.Net.HttpException or global::Discord.Net.RateLimitedException or HttpRequestException or TimeoutException or InvalidOperationException
            || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not retrieve a linked Discord username.");
            return null;
        }
    }

    private DiscordSocketClient? GetClient()
    {
        lock (_sync)
        {
            return _client;
        }
    }

    private CancellationToken? GetBotLifetimeToken()
    {
        lock (_sync)
        {
            return _botLifetime?.Token;
        }
    }

    private Task HandleClientLogAsync(LogMessage message)
    {
        var level = message.Severity switch
        {
            LogSeverity.Critical => LogLevel.Critical,
            LogSeverity.Error => LogLevel.Error,
            LogSeverity.Warning => LogLevel.Warning,
            LogSeverity.Info => LogLevel.Information,
            LogSeverity.Verbose => LogLevel.Debug,
            LogSeverity.Debug => LogLevel.Debug,
            _ => LogLevel.Information,
        };

        _logger.Log(level, message.Exception, "Discord.Net {Source}: {Message}", message.Source, message.Message);
        return Task.CompletedTask;
    }

    private async Task HandleClientReadyAsync()
    {
        lock (_sync)
        {
            _statusRelayService.Reset();
            _statusReady = true;
            HandleStatusChanged();
        }

        var client = GetClient();
        if (client is null)
            return;

        try
        {
            await _commandRouter.RegisterApplicationCommandsAsync(client);
            _logger.LogInformation("Registered Discord application commands.");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed registering Discord application commands.");
        }
    }

    private async Task UpdatePresenceAsync(DiscordSocketClient client, CancellationToken cancellationToken)
    {
        await _presenceGate.WaitAsync(cancellationToken);
        try
        {
            if (DateTimeOffset.UtcNow < _nextPresenceUpdateUtc) return;
            var presence = BuildPresenceSnapshot();
            lock (_sync)
            {
                if (_lastPresence == presence)
                    return;
            }

            await client.SetStatusAsync(presence.Status);
            await client.SetGameAsync(presence.Activity, type: presence.ActivityType);
            _nextPresenceUpdateUtc = DateTimeOffset.UtcNow.AddSeconds(5);

            lock (_sync)
            {
                _lastPresence = presence;
            }
        }
        finally
        {
            _presenceGate.Release();
        }
    }

    private DiscordPresenceSnapshot BuildPresenceSnapshot() => PreviewPresence(_optionsCatalog.GetOptions().Presence);

    internal DiscordPresenceSnapshot PreviewPresence(DiscordPresenceOptions options) => DiscordPresence.Build(options,
        DiscordPresence.Standalone(_supervisor.GetSnapshots(), _registry.GetAgents()).Concat(_clusters.PresenceServers()));

    private void SetState(string stateText, string lastError)
    {
        lock (_sync)
        {
            _stateText = stateText;
            _lastError = lastError;
        }
        Changed?.Invoke();
    }

}
