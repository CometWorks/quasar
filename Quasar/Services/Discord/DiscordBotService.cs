using System.Net;
using System.Net.WebSockets;
using Quasar.Models;
using SimpleDiscordNet;
using SimpleDiscordNet.Context;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Models;
using SdnLogLevel = SimpleDiscordNet.Logging.LogLevel;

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
    private readonly DiscordStatusEmbedService? _statusEmbeds;
    private readonly ILogger<DiscordBotService> _logger;
    private readonly CancellationTokenSource _shutdown = new();

    private DiscordBot? _bot;
    private DiscordOptions? _botOptions;
    private DiscordMessenger? _messenger;
    private IReadOnlyList<ApplicationCommandDefinition> _commands = [];
    // Relay channels whose message queue Discord stopped, with Discord's status code. Cleared when the bot restarts.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, int> _refusedChannels = new();
    private CancellationTokenSource? _botLifetime;
    private int _disposed;
    private string _stateText = "Stopped";
    private string _lastError = string.Empty;
    private DiscordPresenceSnapshot? _lastPresence;
    private DateTimeOffset _nextPresenceUpdateUtc;
    // Discord keeps a server bio across reconnects. Keep its last successful write and rate limit here.
    private (ulong Guild, string? Bio)? _lastBio;
    private DateTimeOffset _nextBioUpdateUtc;
    private static readonly TimeSpan BioInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BioRefusedBackoff = TimeSpan.FromMinutes(30);
    private bool _connected;
    private DateTimeOffset? _connectedSinceUtc;
    private string _gatewayProblem = string.Empty;
    private DateTimeOffset? _disconnectedSinceUtc;
    private long _generation;

    internal const string TokenRejectedMessage =
        "Discord rejected the bot token. In the Discord Developer Portal, open the bot's application, choose Bot → Reset Token, and save the new token here.";
    internal const string CredentialRejectedMessage =
        "The CometWorks bot no longer accepts this panel's credential: its server was disconnected, moved to another panel, or its access was revoked. Connect a server again.";
    private static readonly TimeSpan MissingIntentsRetry = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RefusedIntentsRetry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DisconnectedGrace = TimeSpan.FromMinutes(1);
    // Guilds arrive after READY. Report a missing guild only once they have had time to.
    private static readonly TimeSpan GuildArrivalGrace = TimeSpan.FromSeconds(15);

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
        ILogger<DiscordBotService> logger, DiscordClusterBridge clusters,
        DiscordStatusEmbedService? statusEmbeds = null)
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
        _statusEmbeds = statusEmbeds;
        _logger = logger;
    }

    public event Action? Changed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _optionsCatalog.Changed += HandleOptionsChanged;
        _registry.Changed += HandleRegistryChanged;
        _supervisor.Changed += HandleSupervisorChanged;
        // SimpleDiscordNet raises events statically; each handler ignores events from bots other than the current one.
        DiscordEvents.Connected += HandleConnected;
        // A resumed session raises SessionResumed, not Connected. Without it the bot stays "disconnected" after a resume
        // and player access stops confirming Discord membership.
        DiscordEvents.SessionResumed += HandleConnected;
        DiscordEvents.Disconnected += HandleDisconnected;
        DiscordEvents.MessageCreated += HandleMessageCreated;
        return TryRestartBotAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _optionsCatalog.Changed -= HandleOptionsChanged;
        _registry.Changed -= HandleRegistryChanged;
        _supervisor.Changed -= HandleSupervisorChanged;
        DiscordEvents.Connected -= HandleConnected;
        DiscordEvents.SessionResumed -= HandleConnected;
        DiscordEvents.Disconnected -= HandleDisconnected;
        DiscordEvents.MessageCreated -= HandleMessageCreated;
        _shutdown.Cancel();
        await StopBotCoreAsync();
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

    /// <param name="seesCluster">Leaves out the problems of clusters the reader may not see. Null for all of them.</param>
    public DiscordBotStatusSnapshot GetStatus(Func<string, bool>? seesCluster = null)
    {
        var options = _optionsCatalog.GetOptions();
        bool running;
        bool connected;
        string stateText;
        string lastError;
        string gatewayProblem;
        DateTimeOffset? disconnectedSince;
        DateTimeOffset? connectedSince;

        lock (_sync)
        {
            running = _bot is not null;
            connected = _connected;
            stateText = _stateText;
            lastError = _lastError;
            gatewayProblem = _gatewayProblem;
            disconnectedSince = _disconnectedSinceUtc;
            connectedSince = _connectedSinceUtc;
        }

        var now = DateTimeOffset.UtcNow;
        return new DiscordBotStatusSnapshot
        {
            Enabled = options.Enabled,
            TokenConfigured = !string.IsNullOrWhiteSpace(options.ActiveToken),
            GuildConfigured = options.GuildId != 0,
            StateText = !running ? stateText : connected ? "Connected" : disconnectedSince is null ? "Connecting" : "Disconnected",
            LastError = lastError,
            IsRunning = running,
            Connected = connected,
            Problems = options.Enabled
                ? [.. CollectProblems(lastError, gatewayProblem, running, connected,
                    connected && options.GuildId != 0 && now - connectedSince >= GuildArrivalGrace && DiscordContext.GetGuild(options.GuildId) is null
                        ? options.GuildId : null,
                    disconnectedSince, now, _refusedChannels, options.Mode), .. connected ? _statusEmbeds?.Problems(seesCluster) ?? [] : []]
                : [],
        };
    }

    internal static string[] CollectProblems(string lastError, string gatewayProblem, bool running, bool connected, ulong? missingGuild,
        DateTimeOffset? disconnectedSince, DateTimeOffset now, IReadOnlyDictionary<ulong, int>? refusedChannels = null,
        DiscordBotMode mode = DiscordBotMode.OwnBot)
    {
        var problems = new List<string>();
        if (lastError.Length != 0) problems.Add(lastError);
        if (gatewayProblem.Length != 0 && gatewayProblem != lastError) problems.Add(gatewayProblem);
        if (missingGuild is { } guild)
            problems.Add(mode == DiscordBotMode.Managed
                ? $"The CometWorks bot is not in the Discord server {guild}, or the server was moved to another panel. Connect a server again."
                : $"The bot is not a member of the Discord server {guild}. Invite it with the bot and applications.commands scopes, or check the Discord server ID.");
        if (problems.Count == 0 && running && !connected && disconnectedSince is { } since && now - since >= DisconnectedGrace)
            problems.Add($"The bot has not been connected to Discord since {since.UtcDateTime:yyyy-MM-dd HH:mm} UTC. It keeps retrying. Console logs show why.");
        foreach (var (channel, status) in (refusedChannels ?? new Dictionary<ulong, int>()).OrderBy(entry => entry.Key))
            problems.Add(RefusedChannelMessage(channel, status));
        return problems.ToArray();
    }

    internal static string RefusedChannelMessage(ulong channel, int status) => status switch
    {
        403 => $"Discord refused Quasar's messages in channel {channel}: the bot is missing View Channel, Send Messages or Attach Files there. Relayed lines for it are dropped. Fix the channel's permissions, then save the Discord settings to retry.",
        404 => $"Discord channel {channel} no longer exists. Relayed lines for it are dropped. Change the channel ID in the server settings.",
        _ => $"Relaying to Discord channel {channel} stopped after an error. Console logs show why. Save the Discord settings to retry.",
    };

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
            if (current is WebSocketException { NativeErrorCode: >= 4000 and < 5000 } closed)
                return closed.NativeErrorCode;
        return null;
    }

    internal static DiscordIntents Intents(DiscordOptions options) =>
        DiscordIntents.Guilds | DiscordIntents.GuildMessages | DiscordIntents.MessageContent
        | (options.TrackMembers ? DiscordIntents.GuildMembers : 0);

    /// <summary>The bot Quasar runs for these settings, the same in both modes: managed mode only logs in to Nebula's
    /// host with the installation's credential instead of to Discord with a bot token. Guild data comes from the
    /// gateway; nothing is preloaded.</summary>
    internal static DiscordBot CreateBot(DiscordOptions options, Action<SimpleDiscordNet.Logging.LogMessage>? log = null) =>
        DiscordBot.FromOptions(new DiscordBotOptions
        {
            Token = options.ActiveToken,
            Server = options.GuildId != 0 ? options.GuildId : null,
            ApiBaseUrl = options.Mode == DiscordBotMode.Managed ? options.ManagedUrl + "/api/v10" : null,
            GatewayUrl = options.Mode == DiscordBotMode.Managed ? ManagedGatewayUrl(options.ManagedUrl) : null,
            Intents = Intents(options),
            PreloadGuilds = false,
            PreloadChannels = false,
            PreloadMembers = false,
            AutoLoadFullGuildData = false,
            UseProxy = options.UseProxy,
            MessageQueue = DiscordMessenger.RelayQueue,
            LogSink = log,
            MinimumLogLevel = SdnLogLevel.Debug,
        });

    internal static string ManagedGatewayUrl(string managedUrl) =>
        (managedUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "ws://" + managedUrl[7..] : "wss://" + managedUrl[8..]) + "/gateway";

    // Discord refused a relay channel's messages (403: no permission, 404: channel gone); its waiting lines are dropped.
    private void HandleMessageQueueStopped(object? sender, SimpleDiscordNet.Messaging.MessageQueueStoppedEvent e)
    {
        lock (_sync)
            if (!ReferenceEquals(sender, _bot)) return;
        _logger.LogWarning("Discord stopped relaying to channel {ChannelId}: {Message}", e.ChannelId, e.Message);
        _refusedChannels[e.ChannelId] = e.StatusCode;
        Changed?.Invoke();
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
                if (GetConnected() is not { } current)
                    return;

                var options = _optionsCatalog.GetOptions();
                await _chatRelayService.HandleChangedAsync(current.Messenger, options, current.Token);
                await _deathRelayService.HandleChangedAsync(current.Messenger, options, current.Token);
                await _simSpeedAlertService.HandleChangedAsync(current.Messenger, options, current.Token);
                await UpdatePresenceAsync(current.Messenger.Bot, current.Token);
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
                if (GetConnected() is { } current)
                    await UpdatePresenceAsync(current.Messenger.Bot, current.Token);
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
                if (!_connected || _messenger is null || _botLifetime is null)
                    return;

                _ = _statusRelayService.HandleChangedAsync(_messenger, _optionsCatalog.GetOptions(), _botLifetime.Token);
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
            await StopBotCoreAsync();

            var options = _optionsCatalog.GetOptions();
            if (!options.Enabled)
            {
                SetState("Disabled", string.Empty);
                return;
            }

            if (string.IsNullOrWhiteSpace(options.ActiveToken) || options.GuildId == 0)
            {
                SetState("NotConfigured", options.Mode == DiscordBotMode.Managed
                    ? "Connect a Discord server to use the CometWorks bot."
                    : "Bot token and guild ID required.");
                return;
            }

            var bot = CreateBot(options, HandleLog);
            var messenger = new DiscordMessenger(bot);
            bot.MessageQueueStopped += HandleMessageQueueStopped;
            _refusedChannels.Clear();
            var botLifetime = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);

            try
            {
                // Keep the last problem visible while a retry starts, so a status poll never sees a healthy gap.
                lock (_sync) _stateText = "Starting";
                Changed?.Invoke();

                lock (_sync)
                {
                    _bot = bot;
                    _botOptions = options;
                    _messenger = messenger;
                    _botLifetime = botLifetime;
                    _connected = false;
                    _disconnectedSinceUtc = null;
                }

                // Discord closes the gateway with 4014 when a requested privileged intent is off, and the gateway
                // then stops reconnecting. The application flags name the missing intents before that happens.
                // The CometWorks bot's intents are Nebula's to manage.
                if (options.Mode == DiscordBotMode.OwnBot
                    && await MissingIntentsAsync(bot, options, botLifetime.Token) is { Length: > 0 } missing)
                    throw new DiscordSetupException(MissingIntentsMessage(missing), "Missing intents", MissingIntentsRetry);

                var commands = _commandRouter.CreateCommands(messenger);
                commands.MapTo(bot, options.GuildId);
                lock (_sync) _commands = commands.Definitions;
                await bot.StartAsync(botLifetime.Token);

                _chatRelayService.Reset();
                _deathRelayService.Reset();
                _simSpeedAlertService.Reset();
                _logRelayService.Reset();
                _analyticsExportService.Reset();

                await _logRelayService.StartAsync(messenger, options, botLifetime.Token);
                await _analyticsExportService.StartAsync(messenger, options, botLifetime.Token);

                _clusters.Reset();
                _clusterPolling = PollClustersAsync(messenger, botLifetime.Token);
                _statusEmbeds?.Start(messenger, options, botLifetime.Token);
                SetState("Running", string.Empty);
            }
            catch (Exception exception)
            {
                botLifetime.Cancel();
                lock (_sync)
                {
                    if (ReferenceEquals(_bot, bot))
                    {
                        _botOptions = null;
                        _bot = null;
                        _messenger = null;
                        _botLifetime = null;
                        _connected = false;
                    }
                }

                await DisposeBotAsync(bot);
                botLifetime.Dispose();

                if (exception is DiscordSetupException setup)
                {
                    _logger.LogWarning("Discord bot not started: {Problem}", setup.Message);
                    SetState(setup.State, setup.Message);
                    ScheduleRetry(setup.RetryAfter, generation);
                }
                else if (exception is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
                {
                    _logger.LogWarning("Discord bot not started: {Who} rejected the token.", options.Mode == DiscordBotMode.Managed ? "Nebula" : "Discord");
                    SetState("Faulted", options.Mode == DiscordBotMode.Managed ? CredentialRejectedMessage : TokenRejectedMessage);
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

    /// <summary>Whether member tracking can be turned on without the gateway refusing it: always for the CometWorks bot,
    /// and for an own bot once its application enables Server Members Intent.</summary>
    internal async Task<bool> CanTrackMembersAsync(DiscordOptions options, CancellationToken token)
    {
        if (options.Mode == DiscordBotMode.Managed) return true;
        if (ConnectedMessenger?.Bot is not { } bot) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var application = await bot.GetApplicationInfoAsync(timeout.Token);
            return application is not null
                && (application.Flags & (ApplicationFlags.GatewayGuildMembers | ApplicationFlags.GatewayGuildMembersLimited)) != 0;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !token.IsCancellationRequested)
        {
            _logger.LogDebug(error, "Could not read the Discord application's intent settings.");
            return false;
        }
    }

    /// <summary>The requested privileged intents the bot's application does not enable, or none when the check fails
    /// (the gateway then reports a refusal itself). A rejected token is thrown.</summary>
    private async Task<string[]> MissingIntentsAsync(DiscordBot bot, DiscordOptions options, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var application = await bot.GetApplicationInfoAsync(timeout.Token);
            return application is null ? [] : MissingIntents(application.Flags, options);
        }
        catch (HttpRequestException error) when (error.StatusCode != HttpStatusCode.Unauthorized)
        {
            _logger.LogDebug(error, "Could not read the Discord application's intent settings.");
            return [];
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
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

    private void HandleConnected(object? sender, EventArgs e)
    {
        DiscordMessenger? messenger;
        IReadOnlyList<ApplicationCommandDefinition> commands;
        CancellationToken token;
        lock (_sync)
        {
            if (sender is null || !ReferenceEquals(_bot, sender) || _messenger is null || _botLifetime is null) return;
            messenger = _messenger;
            commands = _commands;
            token = _botLifetime.Token;
            _connected = true;
            _connectedSinceUtc = DateTimeOffset.UtcNow;
            _disconnectedSinceUtc = null;
            _gatewayProblem = string.Empty;
            _lastPresence = null;
            _statusRelayService.Reset();
        }
        HandleStatusChanged();
        Changed?.Invoke();

        _ = Task.Run(async () =>
        {
            try
            {
                var options = _optionsCatalog.GetOptions();
                await _chatRelayService.HandleChangedAsync(messenger, options, token);
                await _simSpeedAlertService.HandleChangedAsync(messenger, options, token);
                await UpdatePresenceAsync(messenger.Bot, token);
                await messenger.Bot.SetGuildCommandsAsync(options.GuildId, commands, ct: token);
                _logger.LogInformation("Registered Discord application commands.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed registering Discord application commands.");
            }
        }, CancellationToken.None);
    }

    private void HandleDisconnected(object? sender, Exception? error)
    {
        int? code = CloseCode(error);
        long generation;
        DiscordOptions options = _optionsCatalog.GetOptions();
        lock (_sync)
        {
            if (sender is null || !ReferenceEquals(_bot, sender)) return;
            generation = _generation;
            _connected = false;
            _disconnectedSinceUtc ??= DateTimeOffset.UtcNow;
            if (code == 4014) _gatewayProblem = RefusedIntentsMessage(options);
            else if (code == 4004) _gatewayProblem = options.Mode == DiscordBotMode.Managed ? CredentialRejectedMessage : TokenRejectedMessage;
        }
        if (code == 4014)
        {
            // The gateway gives up after 4014; the intents may be switched on later.
            _logger.LogWarning("Discord refused the bot's privileged intents (close 4014). Retrying in {Minutes} minutes.", RefusedIntentsRetry.TotalMinutes);
            ScheduleRetry(RefusedIntentsRetry, generation);
        }
        Changed?.Invoke();
    }

    private void HandleMessageCreated(object? sender, MessageCreateEvent message)
    {
        DiscordMessenger? messenger;
        lock (_sync)
        {
            if (sender is null || !ReferenceEquals(_bot, sender)) return;
            messenger = _messenger;
        }
        if (messenger is not null)
            _commandRouter.Handle(messenger, message);
    }

    private async Task StopBotCoreAsync()
    {
        DiscordBot? bot;
        CancellationTokenSource? botLifetime;

        lock (_sync)
        {
            bot = _bot;
            _botOptions = null;
            botLifetime = _botLifetime;
            _bot = null;
            _messenger = null;
            _botLifetime = null;
            _lastPresence = null;
            _nextPresenceUpdateUtc = DateTimeOffset.MinValue;
            _connected = false;
            _connectedSinceUtc = null;
            _gatewayProblem = string.Empty;
            _disconnectedSinceUtc = null;
            _statusRelayService.Reset();
        }

        botLifetime?.Cancel();
        await _clusterPolling;
        // Before the bot is disposed: a status embed being posted still has to be recorded.
        if (_statusEmbeds is not null)
            await _statusEmbeds.StopAsync();
        _clusters.Reset();
        _chatRelayService.Reset();
        _deathRelayService.Reset();
        _simSpeedAlertService.Reset();
        _logRelayService.Reset();
        _analyticsExportService.Reset();

        if (bot is not null)
            await DisposeBotAsync(bot);
        botLifetime?.Dispose();
    }

    private async Task DisposeBotAsync(DiscordBot bot)
    {
        try
        {
            await bot.DisposeAsync();
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Discord bot stop encountered an error.");
        }
    }

    private async Task PollClustersAsync(DiscordMessenger messenger, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(token))
            {
                await _clusters.PollAsync(messenger, _optionsCatalog.GetOptions(), token);
                if (GetConnected() is not null)
                    await UpdatePresenceAsync(messenger.Bot, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _logger.LogError(error, "Discord cluster polling stopped."); }
    }

    /// <summary>The messenger of the bot while it is connected to Discord, or null.</summary>
    internal DiscordMessenger? ConnectedMessenger => GetConnected()?.Messenger;

    internal async Task<string?> GetUsernameAsync(ulong userId, CancellationToken token)
    {
        if (ConnectedMessenger is not { } messenger) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var user = await messenger.Bot.GetUserAsync(userId, timeout.Token);
            return user?.Username;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or ObjectDisposedException
            || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not retrieve a linked Discord username.");
            return null;
        }
    }

    private (DiscordMessenger Messenger, CancellationToken Token)? GetConnected()
    {
        lock (_sync)
        {
            return _connected && _messenger is not null && _botLifetime is not null ? (_messenger, _botLifetime.Token) : null;
        }
    }

    private void HandleLog(SimpleDiscordNet.Logging.LogMessage message)
    {
        // Quasar asks for guild events only; the library's note about direct messages is expected.
        if (message.Message.StartsWith("DirectMessages intent is not enabled", StringComparison.Ordinal))
            return;

        var level = message.Level switch
        {
            SdnLogLevel.Critical => LogLevel.Critical,
            SdnLogLevel.Error => LogLevel.Error,
            SdnLogLevel.Warning => LogLevel.Warning,
            SdnLogLevel.Information => LogLevel.Information,
            _ => LogLevel.Debug,
        };

        _logger.Log(level, message.Exception, "SimpleDiscordNet: {Message}", message.Message);
    }

    private async Task UpdatePresenceAsync(DiscordBot bot, CancellationToken cancellationToken)
    {
        await _presenceGate.WaitAsync(cancellationToken);
        try
        {
            // A settings save may already be starting a different bot. Use the settings this connection signed in with.
            DiscordOptions options;
            lock (_sync)
            {
                if (!ReferenceEquals(bot, _bot) || _botOptions is null) return;
                options = _botOptions;
            }
            if (options.Mode == DiscordBotMode.Managed)
            {
                await UpdateServerBioAsync(bot, options, cancellationToken);
                return;
            }
            if (DateTimeOffset.UtcNow < _nextPresenceUpdateUtc) return;
            var presence = PreviewPresence(options.Presence);
            lock (_sync)
            {
                if (_lastPresence == presence)
                    return;
            }

            await bot.SetPresenceAsync(presence.Status,
                presence.Activity is null ? null : [new BotActivity(presence.Activity, presence.ActivityType)]);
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

    internal async Task UpdateServerBioAsync(DiscordBot bot, DiscordOptions options, CancellationToken cancellationToken)
    {
        var guild = options.ManagedGuildId;
        if (guild == 0 || DateTimeOffset.UtcNow < _nextBioUpdateUtc) return;
        var bio = options.ManagedBio switch
        {
            null => DiscordPresence.Bio(PreviewPresence(options.Presence)),
            "" => null,
            var custom => custom,
        };
        // An automatic summary never clears an unknown bio. An explicitly empty custom bio can.
        var unchanged = _lastBio is { } known && known.Guild == guild ? known.Bio == bio : bio is null && options.ManagedBio is null;
        if (unchanged) return;
        try
        {
            await bot.SetServerProfileAsync(guild, new ServerProfileUpdate().WithBio(bio), "Quasar server bio", cancellationToken);
            _lastBio = (guild, bio);
            _nextBioUpdateUtc = DateTimeOffset.UtcNow + BioInterval;
        }
        catch (HttpRequestException error)
        {
            _nextBioUpdateUtc = DateTimeOffset.UtcNow + BioRefusedBackoff;
            _logger.LogWarning("Discord refused the CometWorks bot's bio in server {Guild} ({Problem}); retrying in {Minutes} minutes.",
                guild, error.Message, BioRefusedBackoff.TotalMinutes);
        }
    }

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
