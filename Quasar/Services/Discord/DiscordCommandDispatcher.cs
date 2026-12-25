using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Quasar.Models;
using Quasar.Services.Analytics;
using SimpleDiscordNet;

namespace Quasar.Services.Discord;

/// <summary>
/// A guild text message Quasar acts on, with a way to answer in its channel without pinging anyone, and, when
/// <paramref name="SendToAsync"/> is set, to post in another channel of the guild.
/// </summary>
public sealed record DiscordCommandMessage(ulong Id, ulong ChannelId, ulong AuthorId, string AuthorName,
    Func<MessageBuilder, Task> ReplyAsync, Func<ulong, MessageBuilder, Task>? SendToAsync = null);

public sealed class DiscordCommandDispatcher
{
    private readonly AgentRegistry _registry;
    private readonly DiscordClusterBridge? _clusters;
    private readonly DedicatedServerSupervisor _supervisor;
    private readonly DedicatedServerCatalog _serverCatalog;
    private readonly DiscordChatRelayService _chatRelayService;
    private readonly ILogger<DiscordCommandDispatcher> _logger;

    public DiscordCommandDispatcher(
        AgentRegistry registry,
        DedicatedServerSupervisor supervisor,
        DedicatedServerCatalog serverCatalog,
        DiscordChatRelayService chatRelayService,
        ILogger<DiscordCommandDispatcher> logger,
        DiscordClusterBridge? clusters = null)
    {
        _registry = registry;
        _clusters = clusters;
        _supervisor = supervisor;
        _serverCatalog = serverCatalog;
        _chatRelayService = chatRelayService;
        _logger = logger;
    }

    public async Task DispatchAsync(
        DiscordServerOptions serverOptions,
        string verb,
        string args,
        DiscordCommandMessage message,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (serverOptions.IsCluster && verb is "start" or "stop" or "restart" or "save" or "kick" or "ban" or "unban")
            {
                var reply = await RequireClusters().ExecuteAsync(serverOptions, verb, args,
                    $"discord:{message.Id}", $"discord:{message.AuthorId}", cancellationToken);
                await ReplyAsync(message, reply);
                return;
            }
            switch (verb)
            {
                case "chat":
                    if (string.IsNullOrWhiteSpace(args))
                    {
                        await ReplyAsync(message, "Usage: `chat <text>`");
                        return;
                    }

                    var commandChatText = FormatDiscordGameMessage(message, args);
                    _chatRelayService.TrackDiscordToGameMessage(serverOptions.TargetKey, commandChatText);
                    await SendTargetCommandAsync(serverOptions, ServerCommandType.SendChat, text: commandChatText, cancellationToken: cancellationToken);
                    await ReplyAsync(message, "Chat sent.");
                    return;

                case "save":
                    await SendTargetCommandAsync(serverOptions, ServerCommandType.SaveWorld, cancellationToken: cancellationToken);
                    await ReplyAsync(message, "Save requested.");
                    return;

                case "stop":
                    await _supervisor.SetGoalStateAsync(serverOptions.UniqueName, DedicatedServerGoalState.Off, cancellationToken);
                    await ReplyAsync(message, "Stop requested.");
                    return;

                case "start":
                    await _supervisor.SetGoalStateAsync(serverOptions.UniqueName, DedicatedServerGoalState.On, reconcile: false, cancellationToken);
                    await _supervisor.StartServerAsync(serverOptions.UniqueName, cancellationToken);
                    await ReplyAsync(message, "Start requested.");
                    return;

                case "restart":
                    await _supervisor.RestartServerAsync(serverOptions.UniqueName, cancellationToken);
                    await ReplyAsync(message, "Restart requested.");
                    return;

                case "kick":
                    await DispatchSteamIdCommandAsync(message, serverOptions, args, ServerCommandType.KickPlayer, "Kick requested.", cancellationToken);
                    return;

                case "ban":
                    await DispatchSteamIdCommandAsync(message, serverOptions, args, ServerCommandType.BanPlayer, "Ban requested.", cancellationToken);
                    return;

                case "unban":
                    await DispatchSteamIdCommandAsync(message, serverOptions, args, ServerCommandType.UnbanPlayer, "Unban requested.", cancellationToken);
                    return;

                case "promote":
                    await DispatchSteamIdCommandAsync(message, serverOptions, args, ServerCommandType.PromotePlayer, "Promote requested.", cancellationToken);
                    return;

                case "demote":
                    await DispatchSteamIdCommandAsync(message, serverOptions, args, ServerCommandType.DemotePlayer, "Demote requested.", cancellationToken);
                    return;

                case "status":
                    await ReplyAsync(message, serverOptions.IsCluster
                        ? await RequireClusters().BuildStatusAsync(serverOptions, cancellationToken)
                        : BuildStatusEmbed(serverOptions.UniqueName));
                    return;

                case "help":
                    await ReplyAsync(message, BuildHelpEmbed(serverOptions));
                    return;

                default:
                    await ReplyAsync(message, $"Unknown command `{verb}`.");
                    await ReplyAsync(message, BuildHelpEmbed(serverOptions));
                    return;
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Discord command {Verb} failed for server {UniqueName}", verb, serverOptions.UniqueName);
            await ReplyAsync(message, $"Error: {exception.Message}");
        }
    }

    public async Task RelayChatAsync(
        DiscordServerOptions serverOptions,
        string text,
        DiscordCommandMessage message,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            var gameText = FormatDiscordGameMessage(message, text);
            if (string.IsNullOrWhiteSpace(gameText))
                return;

            _chatRelayService.TrackDiscordToGameMessage(serverOptions.TargetKey, gameText);
            await SendTargetCommandAsync(serverOptions, ServerCommandType.SendChat, text: gameText, cancellationToken: cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Discord chat relay failed for server {UniqueName}", serverOptions.UniqueName);
            await ReportRelayFailureAsync(serverOptions, message, exception.Message);
        }
    }

    public async Task SendWhisperAsync(
        DiscordServerOptions serverOptions,
        string recipient,
        string text,
        string discordAuthor,
        CancellationToken cancellationToken = default)
    {
        var steamId = serverOptions.IsCluster
            ? await RequireClusters().ResolvePlayerAsync(serverOptions, recipient, cancellationToken)
            : ResolveOnlinePlayer(serverOptions.UniqueName, recipient).SteamId;
        var gameText = FormatDiscordGameMessage(discordAuthor, text);
        if (string.IsNullOrWhiteSpace(gameText))
            throw new InvalidOperationException("Whisper message is empty.");

        _chatRelayService.TrackDiscordToGameMessage(serverOptions.TargetKey, gameText);
        await SendTargetCommandAsync(
            serverOptions,
            ServerCommandType.SendWhisper,
            text: gameText,
            steamId: steamId,
            cancellationToken: cancellationToken);
    }

    public async Task RelayFactionChatAsync(
        DiscordServerOptions serverOptions,
        string factionTag,
        string text,
        DiscordCommandMessage message,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var gameText = FormatDiscordGameMessage(message, text);
            if (string.IsNullOrWhiteSpace(gameText))
                return;

            await SendTargetCommandAsync(
                serverOptions,
                ServerCommandType.SendFactionChat,
                text: gameText,
                payload: factionTag,
                cancellationToken: cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Discord faction chat relay failed for server {UniqueName}, faction {FactionTag}",
                serverOptions.UniqueName,
                factionTag);
            await ReportRelayFailureAsync(serverOptions, message, exception.Message);
        }
    }

    private async Task DispatchSteamIdCommandAsync(
        DiscordCommandMessage message,
        DiscordServerOptions serverOptions,
        string args,
        ServerCommandType commandType,
        string successReply,
        CancellationToken cancellationToken)
    {
        if (!long.TryParse(args?.Trim(), out var steamId))
        {
            await ReplyAsync(message, $"Usage: `{ResolveCommandName(commandType)} <steamId>`");
            return;
        }

        await SendTargetCommandAsync(serverOptions, commandType, steamId: steamId, cancellationToken: cancellationToken);
        await ReplyAsync(message, successReply);
    }

    private DiscordClusterBridge RequireClusters() => _clusters
        ?? throw new InvalidOperationException("Cluster Discord services are unavailable.");

    private Task SendTargetCommandAsync(DiscordServerOptions target, ServerCommandType type, string text = "",
        long? steamId = null, string payload = "", CancellationToken cancellationToken = default) => target.IsCluster
        ? RequireClusters().SendCommandAsync(target, type, text, steamId, payload, cancellationToken)
        : SendAgentCommandAsync(target.UniqueName, type, text, steamId, payload, cancellationToken);

    private async Task SendAgentCommandAsync(
        string uniqueName,
        ServerCommandType commandType,
        string text = "",
        long? steamId = null,
        string payload = "",
        CancellationToken cancellationToken = default)
    {
        var agent = ResolveConnectedAgent(uniqueName);
        if (agent is null)
            throw new InvalidOperationException("Server not connected.");

        await _registry.SendCommandAsync(new ServerCommandEnvelope
        {
            UniqueName = uniqueName,
            AgentId = agent.AgentId,
            ServerId = agent.ServerKey,
            CommandType = commandType,
            Text = text,
            SteamId = steamId,
            Payload = payload,
            IssuedAtUtc = DateTimeOffset.UtcNow,
        }, cancellationToken);
    }

    private PlayerSnapshot ResolveOnlinePlayer(string uniqueName, string recipient)
    {
        var agent = ResolveConnectedAgent(uniqueName)
            ?? throw new InvalidOperationException("Server not connected.");
        var query = (recipient ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(query))
            throw new InvalidOperationException("Whisper recipient is missing.");

        var matches = (agent.Snapshot?.Players ?? [])
            .Where(player => player.SteamId > 0 &&
                (string.Equals(player.SteamId.ToString(), query, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(player.DisplayName, query, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(player.PlatformDisplayName, query, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(player => player.SteamId)
            .Select(group => group.First())
            .ToList();

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException($"Online player '{query}' was not found."),
            _ => throw new InvalidOperationException($"Player name '{query}' is ambiguous; use the Steam ID."),
        };
    }

    private AgentRuntimeState? ResolveConnectedAgent(string uniqueName)
    {
        return _registry.GetAgents().FirstOrDefault(agent =>
            !agent.IsCluster && agent.IsConnected &&
            string.Equals(agent.UniqueNameKey, uniqueName, StringComparison.OrdinalIgnoreCase));
    }

    private EmbedBuilder BuildStatusEmbed(string uniqueName)
    {
        var definition = _serverCatalog.GetServer(uniqueName);
        var runtime = _supervisor.GetSnapshots()
            .FirstOrDefault(snapshot => string.Equals(snapshot.UniqueName, uniqueName, StringComparison.OrdinalIgnoreCase));
        var agent = _registry.GetAgents().FirstOrDefault(item =>
            !item.IsCluster && string.Equals(item.UniqueNameKey, uniqueName, StringComparison.OrdinalIgnoreCase));
        var metrics = agent?.Snapshot?.Metrics;

        var title = definition?.UniqueName ?? runtime?.UniqueName ?? uniqueName;

        var builder = new EmbedBuilder()
            .WithTitle($"{title} status")
            .WithColor(agent?.IsConnected == true ? DiscordColor.Green : DiscordColor.Orange)
            .WithTimestamp(DateTimeOffset.UtcNow)
            .AddField("Server", $"`{uniqueName}`", inline: false)
            .AddField("Goal", runtime?.GoalState.ToString() ?? definition?.GoalState.ToString() ?? "Unknown", inline: true)
            .AddField("State", runtime?.State.ToString() ?? "Unknown", inline: true)
            .AddField("Agent", agent?.IsConnected == true ? "Connected" : "Disconnected", inline: true)
            .AddField("Health", string.IsNullOrWhiteSpace(runtime?.HealthSummary)
                ? runtime?.HealthState.ToString() ?? "Unknown"
                : $"{runtime.HealthState}: {runtime.HealthSummary}", inline: false);

        if (runtime?.ProcessId is not null)
            builder.AddField("Process", runtime.ProcessId.Value.ToString(), inline: true);

        if (!string.IsNullOrWhiteSpace(agent?.WorldDisplayName))
            builder.AddField("World", agent.WorldDisplayName, inline: true);

        builder.AddField("Uptime", FormatUptime(runtime, metrics), inline: true);

        if (metrics is not null)
        {
            builder
                .AddField("Players", $"{metrics.PlayersOnline}/{metrics.MaxPlayers}", inline: true)
                .AddField("SimSpeed", metrics.SimSpeed.ToString("0.000"), inline: true)
                .AddField("Process CPU (100% = 1 logical CPU)", $"{metrics.ServerCpuLoadPercent:0.0}%", inline: true)
                .AddField("Memory", metrics.MemoryWorkingSetMb is > 0 ? $"{metrics.MemoryWorkingSetMb.Value} MB" : "n/a", inline: true)
                .AddField("PCU", $"{metrics.UsedPcu}/{metrics.TotalPcu}", inline: true)
                .AddField("Grids", metrics.ActiveGridCount?.ToString() ?? "n/a", inline: true)
                .AddField("Entities", metrics.ActiveEntityCount?.ToString() ?? "n/a", inline: true);
        }

        if (!string.IsNullOrWhiteSpace(runtime?.LastMessage))
            builder.AddField("Last Message", runtime.LastMessage, inline: false);

        return builder;
    }

    private static string FormatUptime(DedicatedServerRuntimeSnapshot? runtime, ServerMetrics? metrics)
    {
        if (runtime?.StartedAtUtc is not null)
            return FormatDuration(DateTimeOffset.UtcNow - runtime.StartedAtUtc.Value);

        if (metrics?.UptimeSeconds is > 0)
            return FormatDuration(TimeSpan.FromSeconds(metrics.UptimeSeconds));

        return "n/a";
    }

    private EmbedBuilder BuildHelpEmbed(DiscordServerOptions serverOptions)
    {
        var prefix = string.IsNullOrWhiteSpace(serverOptions.CommandPrefix) ? "!" : serverOptions.CommandPrefix;

        return new EmbedBuilder()
            .WithTitle("Quasar Discord Commands")
            .WithColor(DiscordColor.Blue)
            .WithDescription(string.Join('\n', new[]
            {
                $"`{prefix} help`",
                $"`{prefix} status`",
                $"`{prefix} chat <text>`",
                $"`{prefix} save`",
                $"`{prefix} start`",
                $"`{prefix} stop`",
                $"`{prefix} restart`",
                $"`{prefix} kick <steamId>`",
                $"`{prefix} ban <steamId>`",
                $"`{prefix} unban <steamId>`",
                $"`{prefix} promote <steamId>`",
                $"`{prefix} demote <steamId>`",
            }));
    }

    private static string ResolveCommandName(ServerCommandType commandType)
    {
        return commandType switch
        {
            ServerCommandType.KickPlayer => "kick",
            ServerCommandType.BanPlayer => "ban",
            ServerCommandType.UnbanPlayer => "unban",
            ServerCommandType.PromotePlayer => "promote",
            ServerCommandType.DemotePlayer => "demote",
            _ => commandType.ToString(),
        };
    }

    private static string FormatDiscordGameMessage(DiscordCommandMessage message, string text)
    {
        return FormatDiscordGameMessage(ResolveDiscordAuthorName(message), text);
    }

    private static string FormatDiscordGameMessage(string author, string text)
    {
        var content = NormalizeDiscordContent(text);
        if (string.IsNullOrWhiteSpace(content))
            return string.Empty;

        var normalizedAuthor = NormalizeDiscordContent(author);
        return $"[Discord] {(string.IsNullOrWhiteSpace(normalizedAuthor) ? "Discord user" : normalizedAuthor)}: {content}";
    }

    private static string ResolveDiscordAuthorName(DiscordCommandMessage message)
    {
        var author = message.AuthorName?.Trim();
        return string.IsNullOrWhiteSpace(author) ? "Discord user" : author;
    }

    private static string NormalizeDiscordContent(string text) =>
        string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static string FormatDuration(TimeSpan duration)
    {
        duration = duration < TimeSpan.Zero ? TimeSpan.Zero : duration;

        if (duration.TotalDays >= 1)
            return $"{(int)duration.TotalDays}d {duration.Hours}h {duration.Minutes}m";

        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";

        if (duration.TotalMinutes >= 1)
            return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";

        return $"{Math.Max(0, duration.Seconds)}s";
    }

    /// <summary>When a relayed line was not delivered, the last time each error was posted to a log channel.</summary>
    private readonly Dictionary<(ulong Channel, string Error), DateTimeOffset> _relayFailures = new();

    /// <summary>How often the same relay error is posted to a log channel.</summary>
    internal static readonly TimeSpan RelayFailureRepeat = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A chat line that did not reach the game. With a log channel, the error goes there (the same error at most once
    /// per <see cref="RelayFailureRepeat"/>), so an outage does not fill the chat channel. Without one, it is answered
    /// in the chat channel as before.
    /// </summary>
    private async Task ReportRelayFailureAsync(DiscordServerOptions serverOptions, DiscordCommandMessage message, string error)
    {
        if (serverOptions.LogChannelId is not { } log || message.SendToAsync is null || log == message.ChannelId)
        {
            await ReplyAsync(message, $"Error: {error}");
            return;
        }
        var now = DateTimeOffset.UtcNow;
        lock (_relayFailures)
        {
            if (_relayFailures.TryGetValue((log, error), out var last) && now - last < RelayFailureRepeat)
                return;
            _relayFailures[(log, error)] = now;
        }
        await message.SendToAsync(log, DiscordMessenger.Text(
            $"Discord chat relay failed for {DiscordMessenger.Escape(TargetName(serverOptions))}: {error}"));
    }

    private string TargetName(DiscordServerOptions target) =>
        target.IsCluster && _clusters != null ? _clusters.NameOf(target) : target.UniqueName;

    private static Task ReplyAsync(DiscordCommandMessage message, string text) =>
        message.ReplyAsync(DiscordMessenger.Text(text));

    private static Task ReplyAsync(DiscordCommandMessage message, EmbedBuilder embed) =>
        message.ReplyAsync(new MessageBuilder().WithEmbed(embed).WithNoMentions());
}
