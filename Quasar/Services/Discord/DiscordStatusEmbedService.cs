using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Quasar.Services.ServerList;
using SimpleDiscordNet;

namespace Quasar.Services.Discord;

/// <summary>What a refresh did: showed the whole status, showed one with readings still missing, or sent nothing yet.</summary>
internal enum DiscordStatusRefresh { Complete, Incomplete, Held }

/// <summary>
/// Keeps one message per server or cluster with a status embed channel, and edits it on every refresh. A message that
/// was deleted in Discord is posted again; one whose channel setting was cleared or changed is deleted.
/// </summary>
public sealed class DiscordStatusEmbedService(
    DedicatedServerCatalog servers,
    DedicatedServerSupervisor supervisor,
    AgentRegistry registry,
    DiscordClusterBridge clusters,
    ServerListSettingsCatalog listings,
    DiscordStatusMessageStore messages,
    ILogger<DiscordStatusEmbedService> logger)
{
    // Lets the guild's channels, the agents and the clusters report in first, so a Quasar restart does not
    // overwrite every embed with unknown values.
    internal TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan ChannelRetry { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan IncompleteRetry { get; init; } = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RefusedRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan UnansweredRetry = TimeSpan.FromHours(1);
    private static readonly TimeSpan PostTimeout = TimeSpan.FromSeconds(15);
    private const int MissingChannelAttempts = 6;
    private const int FailuresBeforeProblem = 3;
    private const int AbsencesBeforeDelete = 3;
    private const int MaxReposts = 3;
    private const int MaxUnanswered = 3;
    private const int UnknownBeforeShown = 5;
    private const int MaxIncompleteRetries = 20;

    private readonly ConcurrentDictionary<string, (DiscordServerOptions Server, string Text)> _problems =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _absences = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _reposts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _unanswered = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _unknowns = new(StringComparer.OrdinalIgnoreCase);
    private Task _running = Task.CompletedTask;

    /// <summary>Embeds that can't be updated, and why. Those of clusters the reader may not see are left out.</summary>
    internal string[] Problems(Func<string, bool>? seesCluster) => _problems
        .Where(entry => !entry.Value.Server.IsCluster || seesCluster is null || seesCluster(entry.Value.Server.UniqueName))
        .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
        .Select(entry => entry.Value.Text).ToArray();

    /// <summary>Starts refreshing until <paramref name="token"/> is cancelled. Await <see cref="StopAsync"/> before
    /// starting again.</summary>
    public void Start(DiscordMessenger discord, DiscordOptions options, CancellationToken token)
    {
        _problems.Clear();
        _absences.Clear();
        _reposts.Clear();
        _unanswered.Clear();
        _unknowns.Clear();
        _running = Task.Run(() => RunAsync(discord, options, token), CancellationToken.None);
    }

    /// <summary>Waits for the refreshes to end once their token is cancelled, so a message being posted is recorded.</summary>
    public Task StopAsync() => _running.WaitAsync(CancellationToken.None);

    private async Task RunAsync(DiscordMessenger discord, DiscordOptions options, CancellationToken token)
    {
        try
        {
            var targets = options.Servers.Where(server => server.StatusEmbed.ChannelId.HasValue)
                .DistinctBy(server => server.TargetKey, StringComparer.OrdinalIgnoreCase).ToArray();
            await LoadMessagesAsync(targets, token);
            await Task.Delay(StartDelay, token);
            await Task.WhenAll(targets.Select(server => RunTargetAsync(discord, server, token))
                .Append(RunCleanupAsync(discord, options, token)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The bot stops, or starts again with new settings.
        }
        catch (Exception error)
        {
            logger.LogError(error, "Discord status embeds stopped.");
        }
    }

    // Without the saved IDs every embed would be posted a second time, and the next save would lose the old ones.
    private async Task LoadMessagesAsync(DiscordServerOptions[] targets, CancellationToken token)
    {
        string? lastError = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await messages.LoadAsync(token);
                _problems.Clear();
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                foreach (var server in targets)
                    _problems[server.TargetKey] = (server, $"The Discord status embed of {server.UniqueName} waits: Quasar can't read "
                        + "discord-status-messages.json, which says where the message is. Quasar keeps trying.");
                if (lastError != error.Message)
                    logger.LogWarning(error, "Could not read the saved Discord status embed messages. Quasar tries again.");
                lastError = error.Message;
            }
            await Task.Delay(IncompleteRetry, token);
        }
    }

    private async Task RunCleanupAsync(DiscordMessenger discord, DiscordOptions options, CancellationToken token)
    {
        while (!await RemoveObsoleteAsync(discord, options, token))
            await Task.Delay(RefusedRetry, token);
    }

    private async Task RunTargetAsync(DiscordMessenger discord, DiscordServerOptions server, CancellationToken token)
    {
        var progress = new Progress();
        while (!token.IsCancellationRequested)
            await Task.Delay(await RunPassAsync(discord, server, progress, token), token);
    }

    /// <summary>What the passes of one target have run into so far.</summary>
    internal sealed class Progress
    {
        internal int Missing { get; set; }
        internal int Failures { get; set; }
        internal int Incomplete { get; set; }
        internal string? LastError { get; set; }
    }

    /// <summary>Refreshes a target once, reports a problem that lasts, and returns how long to wait for the next pass.</summary>
    internal async Task<TimeSpan> RunPassAsync(DiscordMessenger discord, DiscordServerOptions server, Progress progress, CancellationToken token)
    {
        var channelId = server.StatusEmbed.ChannelId!.Value;
        var interval = TimeSpan.FromSeconds(server.StatusEmbed.RefreshSeconds);
        try
        {
            // Also the case while the bot is still connecting. A server that was deleted has no setting to correct, and its
            // message goes without the channel being known.
            var found = discord.Channel(channelId) is not null;
            if (!found && Read(server) is not null)
            {
                _absences.TryRemove(server.TargetKey, out _);
                if (++progress.Missing >= MissingChannelAttempts)
                    _problems[server.TargetKey] = (server, $"Discord channel {channelId} for the status embed of {server.UniqueName} was not found. "
                        + "Check the channel ID in the server settings and that the bot can view the channel."
                        + (messages.Get(server.TargetKey) is { } old && old.ChannelId != channelId
                            ? $" The message in the old channel {old.ChannelId} stays until then." : ""));
                return ChannelRetry;
            }
            if (found)
            {
                if (progress.Missing >= MissingChannelAttempts) _problems.TryRemove(server.TargetKey, out _);
                progress.Missing = 0;
            }

            var result = await RefreshAsync(discord, server, token, showUnknownAt: UnknownBeforeShown);
            // An agent may reconnect, or a cluster answer, well before a long interval ends.
            var soon = IncompleteRetry < interval ? IncompleteRetry : interval;
            // Holding back ends by itself after a few passes. Only an answer from Discord shows that an earlier problem is over.
            if (result == DiscordStatusRefresh.Held) return soon;
            progress.Missing = 0;
            progress.Failures = 0;
            progress.LastError = null;
            _problems.TryRemove(server.TargetKey, out _);
            progress.Incomplete = result == DiscordStatusRefresh.Complete ? 0 : progress.Incomplete + 1;
            return progress.Incomplete is > 0 and <= MaxIncompleteRetries ? soon : interval;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            // The same failure repeats on every refresh during an outage.
            if (progress.LastError != error.Message)
                logger.LogWarning(error, "Failed updating the Discord status embed of {Target}.", server.TargetKey);
            progress.LastError = error.Message;
            if (error is RepostLimitException limit)
            {
                _problems[server.TargetKey] = (server, limit.Message);
                return limit.Retry;
            }
            if (error is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound })
            {
                _problems[server.TargetKey] = (server, $"Discord refused the status embed of {server.UniqueName} in channel {channelId}. "
                    + "Give the bot View Channel, Send Messages and Embed Links there. Quasar retries every 5 minutes. "
                    + "Save the Discord settings to retry now.");
                return RefusedRetry;
            }
            var gone = _absences.GetValueOrDefault(server.TargetKey) >= AbsencesBeforeDelete;
            if (gone && progress.Missing > 0)
            {
                // The channel setting of a server that is gone no longer matters.
                _problems.TryRemove(server.TargetKey, out _);
                progress.Missing = 0;
            }
            if (++progress.Failures >= FailuresBeforeProblem)
            {
                // A message in another channel, or of a server that is gone, is saved only until it is deleted.
                var what = messages.Get(server.TargetKey) is { } old
                    && (old.ChannelId != channelId || gone)
                    ? $"The old Discord status embed of {server.UniqueName} in channel {old.ChannelId} could not be deleted"
                    : $"The Discord status embed of {server.UniqueName} in channel {channelId} could not be updated";
                var why = error switch
                {
                    HttpRequestException { StatusCode: { } status } => "Discord answered " + ((int)status).ToString(CultureInfo.InvariantCulture),
                    OperationCanceledException => "Discord did not answer in time",
                    _ => error.Message.TrimEnd('.'),
                };
                _problems[server.TargetKey] = (server, $"{what}: {why}. Quasar keeps trying.");
            }
            return interval;
        }
    }

    /// <summary>Edits the target's message, or posts it when there is none in this channel yet.</summary>
    /// <param name="showUnknownAt">How many unknown readings in a row it takes to show that on a message that is already there.</param>
    internal async Task<DiscordStatusRefresh> RefreshAsync(DiscordMessenger discord, DiscordServerOptions server, CancellationToken token,
        int showUnknownAt = 1)
    {
        var channelId = server.StatusEmbed.ChannelId!.Value;
        var saved = messages.Get(server.TargetKey);
        if (Read(server) is not { } reading)
        {
            // The server or cluster was deleted; its Discord settings stay. A definition file that can't be read for a
            // moment looks the same, so one miss is not enough.
            if (_absences.AddOrUpdate(server.TargetKey, 1, (_, count) => count + 1) < AbsencesBeforeDelete) return DiscordStatusRefresh.Held;
            if (saved is not null) await DeleteAsync(discord, saved, token);
            return DiscordStatusRefresh.Complete;
        }
        _absences.TryRemove(server.TargetKey, out _);
        var unknown = reading.State == DiscordStatusState.Unknown;
        if (!unknown) _unknowns.TryRemove(server.TargetKey, out _);
        else if (_unknowns.AddOrUpdate(server.TargetKey, 1, (_, count) => count + 1) < showUnknownAt && saved?.ChannelId == channelId)
            return DiscordStatusRefresh.Held;
        var result = unknown || reading.State.Online && reading.Players is null ? DiscordStatusRefresh.Incomplete : DiscordStatusRefresh.Complete;

        var refused = false;
        var message = new MessageBuilder().WithComponents(DiscordStatusEmbed.Build(server.StatusEmbed, reading, DateTimeOffset.UtcNow));
        if (saved?.ChannelId == channelId)
        {
            try
            {
                await discord.EditAsync(channelId, saved.MessageId, message, token);
                _reposts.TryRemove(server.TargetKey, out _);
                _unanswered.TryRemove(server.TargetKey, out _);
                return result;
            }
            // Not found: someone deleted it. Forbidden: another bot wrote it, before the bot was changed.
            // Posting fails the same way when the channel is the problem, and the saved message is then kept.
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                // When every new message is refused too, Quasar would fill the channel, so it stops posting.
                if (_reposts.GetValueOrDefault(server.TargetKey) >= MaxReposts)
                    throw new RepostLimitException($"The status embed of {server.UniqueName} in channel {channelId} was deleted or "
                        + $"could not be edited {MaxReposts + 1} times in a row, so Quasar stopped posting new ones. "
                        + "Save the Discord settings to post it again.", RefusedRetry, error);
                refused = error.StatusCode is HttpStatusCode.Forbidden;
            }
        }
        // Moved to another channel. The old message goes first: the store keeps one per target, so posting before a
        // failed deletion could be tried again would leave it behind for good.
        else if (saved is not null)
            await DeleteAsync(discord, saved, token);

        token.ThrowIfCancellationRequested();
        // A settings save stops the bot at any moment. Finish the post then, or its message is never recorded.
        using var timeout = new CancellationTokenSource(PostTimeout);
        ulong messageId;
        try
        {
            messageId = await discord.CreateAsync(channelId, message, timeout.Token);
        }
        catch (Exception error) when (MayHavePosted(error))
        {
            // Trying on at the normal pace could fill the channel with messages Quasar knows nothing about.
            var count = _unanswered.AddOrUpdate(server.TargetKey, 1, (_, count) => count + 1);
            if (count < MaxUnanswered) throw;
            throw new RepostLimitException($"Discord did not confirm the status embed of {server.UniqueName} in channel {channelId} "
                + $"{MaxUnanswered} times or more in a row. Each try can leave an extra message there, so Quasar now tries once an hour. "
                + "Save the Discord settings to try again now.", UnansweredRetry, error);
        }
        _unanswered.TryRemove(server.TargetKey, out _);
        await messages.SetAsync(new(server.TargetKey, channelId, messageId));
        if (saved?.ChannelId == channelId)
            _reposts.AddOrUpdate(server.TargetKey, 1, (_, count) => count + 1);
        // A refused message is still there, and the bot may be allowed to delete it. It goes last, so a card always stays.
        if (!refused) return result;
        try
        {
            if (await TryDeleteAsync(discord, saved!, timeout.Token)) return result;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or ObjectDisposedException
            or IOException or System.Text.Json.JsonException)
        {
            // The new message is up, so the old one is only reported.
        }
        LogLeftBehind(saved!);
        return result;
    }

    /// <summary>Deletes the messages of embeds that were turned off. False when one is left to try again.</summary>
    internal async Task<bool> RemoveObsoleteAsync(DiscordMessenger discord, DiscordOptions options, CancellationToken token)
    {
        var done = true;
        foreach (var saved in messages.GetAll())
        {
            if (options.Servers.Exists(server => server.StatusEmbed.ChannelId.HasValue
                && string.Equals(server.TargetKey, saved.Target, StringComparison.OrdinalIgnoreCase)))
                continue;
            try
            {
                await DeleteAsync(discord, saved, token);
            }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
            {
                done = false;
                logger.LogWarning(error, "Could not delete the old Discord status embed of {Target}. Quasar tries again.", saved.Target);
            }
        }
        return done;
    }

    private async Task DeleteAsync(DiscordMessenger discord, DiscordStatusMessageStore.Entry saved, CancellationToken token)
    {
        // Trying a refused deletion again would hold up the new message forever.
        if (!await TryDeleteAsync(discord, saved, token)) LogLeftBehind(saved);
        await messages.RemoveAsync(saved.Target);
    }

    private void LogLeftBehind(DiscordStatusMessageStore.Entry saved) =>
        logger.LogWarning("Quasar could not delete the old Discord status embed of {Target}, message {MessageId} in channel "
            + "{ChannelId}. Delete it by hand if it is still there.", saved.Target, saved.MessageId, saved.ChannelId);

    /// <summary>False when Discord refuses: another bot wrote it, or this one lost its access.</summary>
    private static async Task<bool> TryDeleteAsync(DiscordMessenger discord, DiscordStatusMessageStore.Entry saved, CancellationToken token)
    {
        try
        {
            await discord.DeleteAsync(saved.ChannelId, saved.MessageId, token);
            return true;
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound)
        {
            return true;
        }
        catch (HttpRequestException error) when (error.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
            and not (HttpStatusCode.Unauthorized or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests))
        {
            return false;
        }
    }

    /// <summary>Whether a post that failed can be in the channel all the same: Discord had an error of its own, or its
    /// answer was late, cut off or unreadable.</summary>
    private static bool MayHavePosted(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => status >= HttpStatusCode.InternalServerError,
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError } => false,
        _ => true,
    };

    /// <summary>Quasar holds back new messages, so they don't fill the channel.</summary>
    public sealed class RepostLimitException(string message, TimeSpan retry, Exception inner) : Exception(message, inner)
    {
        public TimeSpan Retry { get; } = retry;
    }

    /// <summary>The target's current state, or null when Quasar no longer has the server or cluster.</summary>
    internal DiscordStatusReading? Read(DiscordServerOptions target)
    {
        var agents = registry.GetAgents();
        var now = DateTimeOffset.UtcNow;
        var address = Address(target);
        if (target.IsCluster)
            return clusters.Observe(target.UniqueName) is { } observed
                ? ReadCluster(observed.Cluster, observed.Status, observed.Clients, observed.Transition, agents, now) with { Address = address }
                : null;

        if (servers.GetServer(target.UniqueName) is not { } server) return null;
        var runtime = supervisor.GetSnapshots().FirstOrDefault(item =>
            string.Equals(item.UniqueName, target.UniqueName, StringComparison.OrdinalIgnoreCase));
        return ReadServer(server, runtime, agents, now) with { Address = address };
    }

    internal static DiscordStatusReading ReadServer(Models.DedicatedServerDefinition server,
        Models.DedicatedServerRuntimeSnapshot? runtime, IReadOnlyList<AgentRuntimeState> agents, DateTimeOffset now)
    {
        var snapshot = FleetSummary.FreshSnapshot(agents.FirstOrDefault(agent => !agent.IsCluster && agent.IsConnected
            && string.Equals(agent.UniqueNameKey, server.UniqueName, StringComparison.OrdinalIgnoreCase)), now);
        var metrics = snapshot is { IsRunning: true } ? snapshot.Metrics : null;
        return new(new[] { server.InGameServerName, server.DisplayName, server.UniqueName }.First(name => !string.IsNullOrWhiteSpace(name)),
            DiscordStatusState.Of(runtime, now))
        {
            Players = metrics?.PlayersOnline,
            MaxPlayers = metrics?.MaxPlayers,
            PlayerNames = metrics is null ? [] : snapshot!.Players.Where(player => player.SteamId != 0)
                .Select(player => player.DisplayName).ToArray(),
            SimSpeed = metrics is null ? null : FleetSummary.SimSpeed(metrics),
            Health = runtime?.HealthState is { } health and not Models.DedicatedServerHealthState.Unknown ? health.ToString() : null,
            CpuPercent = Finite(metrics?.ServerCpuLoadPercent),
            MemoryMb = metrics?.MemoryWorkingSetMb,
            Uptime = runtime?.StartedAtUtc is { } started ? now - started : null,
            // The supervisor keeps the last stop until the next process runs. A server on its way up or down has not stopped yet.
            StoppedAt = runtime?.State is Models.DedicatedServerProcessState.Starting or Models.DedicatedServerProcessState.Stopping
                ? null : runtime?.StoppedAtUtc,
            UsedPcu = metrics?.UsedPcu,
            TotalPcu = metrics?.TotalPcu,
            Grids = metrics?.ActiveGridCount,
            Entities = metrics?.ActiveEntityCount,
        };
    }

    internal static DiscordStatusReading ReadCluster(Models.ClusterDefinition cluster,
        CometWorks.ClusterGateway.AdminContract.V1.ClusterStatus? status,
        IReadOnlyList<CometWorks.ClusterGateway.AdminContract.V1.ClientSummary> clients, DiscordClusterTransition transition,
        IReadOnlyList<AgentRuntimeState> agents, DateTimeOffset now)
    {
        // CPU and memory add up over the node processes. Grids, entities and PCU don't: nodes hold copies of each other's.
        var processes = status is null ? []
            : FleetSummary.ReportingClusterNodes(status, agents, now).Select(node => node.Snapshot.Metrics).ToArray();
        var loads = processes.Select(metrics => Finite(metrics.ServerCpuLoadPercent)).OfType<double>().ToArray();
        return new(DiscordClusterBridge.NameOf(cluster), DiscordStatusState.Of(cluster, status, transition))
        {
            IsCluster = true,
            Players = status?.Counts.ConnectedClients,
            MaxPlayers = status is null ? null : ServerListProtocol.MemberLimit(cluster, status),
            PlayerNames = clients.Where(client => client.AdmissionState.Equals("Admitted", StringComparison.OrdinalIgnoreCase)).Select(client => client.PlayerName ?? "").ToArray(),
            SimSpeed = status is null ? null : FleetSummary.ClusterSimSpeed(status, agents, now),
            Health = status?.Health.ToString(),
            CpuPercent = loads.Length == 0 ? null : loads.Sum(),
            MemoryMb = processes.Any(metrics => metrics.MemoryWorkingSetMb is >= 0)
                ? processes.Sum(metrics => Math.Max(0, metrics.MemoryWorkingSetMb ?? 0)) : null,
        };
    }

    /// <summary>The address typed on the Discord page, else the one the server's published listing already shows.</summary>
    private string? Address(DiscordServerOptions target)
    {
        if (target.StatusEmbed.Address.Length != 0) return target.StatusEmbed.Address;
        var options = listings.GetSnapshot().Options;
        return options.Enabled ? ListedAddress(options.Listings, target) : null;
    }

    internal static string? ListedAddress(IEnumerable<ServerListEntry> entries, DiscordServerOptions target)
    {
        var entry = entries.FirstOrDefault(item => item.Enabled && item.Kind == (target.IsCluster ? "cluster" : "server")
            && item.UniqueName.Equals(target.UniqueName, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.PublicHost.Length == 0) return null;
        // The listing may hold an IPv6 address with or without its brackets.
        var host = entry.PublicHost.Contains(':', StringComparison.Ordinal) ? $"[{entry.PublicHost.Trim('[', ']')}]" : entry.PublicHost;
        return string.Create(CultureInfo.InvariantCulture, $"{host}:{entry.PublicPort}");
    }

    private static double? Finite(float? value) => value is { } number && float.IsFinite(number) ? number : null;
}
