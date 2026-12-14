using Magnetar.Protocol.Model;

namespace Quasar.Services.Discord;

public sealed class DiscordDeathRelayService
{
    private readonly object _sync = new();
    private readonly AgentRegistry _registry;
    private readonly DiscordClusterBridge? _clusters;
    private readonly DeathMessagesCatalog _deathMessagesCatalog;
    private readonly ILogger<DiscordDeathRelayService> _logger;
    private readonly Dictionary<string, DedupState> _dedup = new(StringComparer.OrdinalIgnoreCase);

    public DiscordDeathRelayService(
        AgentRegistry registry,
        DeathMessagesCatalog deathMessagesCatalog,
        ILogger<DiscordDeathRelayService> logger, DiscordClusterBridge? clusters = null)
    {
        _registry = registry;
        _clusters = clusters;
        _deathMessagesCatalog = deathMessagesCatalog;
        _logger = logger;
    }

    public async Task HandleChangedAsync(DiscordMessenger discord, DiscordOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(discord);
        ArgumentNullException.ThrowIfNull(options);

        var config = _deathMessagesCatalog.GetConfig();
        var agents = _registry.GetAgents();

        foreach (var serverOptions in options.Servers.Where(server =>
                     server.EnableDeathMessages &&
                     server.DeathChannelId.HasValue))
        {
            var deathChannelId = serverOptions.DeathChannelId;
            if (!deathChannelId.HasValue)
                continue;

            if (serverOptions.IsCluster && _clusters == null) continue;
            var targets = _clusters?.GetAgents(serverOptions) ?? agents.Where(a => !a.IsCluster && a.IsConnected
                && a.Snapshot != null && a.UniqueNameKey.Equals(serverOptions.UniqueName, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var agent in targets)
            {
                var deaths = CollectFreshDeaths(serverOptions.IsCluster ? agent.TelemetryKey : serverOptions.UniqueName, agent.Snapshot!.RecentDeaths);
                if (deaths.Count == 0)
                    continue;

                foreach (var death in deaths)
                    if (!discord.Queue(deathChannelId.Value, BuildMessage(config, serverOptions, death)))
                        break;
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _dedup.Clear();
        }
    }

    private IReadOnlyList<DeathEventSnapshot> CollectFreshDeaths(string uniqueName, IReadOnlyList<DeathEventSnapshot> recentDeaths)
    {
        if (recentDeaths.Count == 0)
            return [];

        lock (_sync)
        {
            if (!_dedup.TryGetValue(uniqueName, out var dedupState))
            {
                dedupState = new DedupState();
                _dedup[uniqueName] = dedupState;
            }

            var fresh = new List<DeathEventSnapshot>();
            foreach (var death in recentDeaths.OrderBy(item => item.TimestampTicksUtc))
            {
                if (!dedupState.Seen.Add(death.TimestampTicksUtc))
                    continue;

                dedupState.Order.Enqueue(death.TimestampTicksUtc);
                while (dedupState.Order.Count > 500)
                {
                    var expired = dedupState.Order.Dequeue();
                    dedupState.Seen.Remove(expired);
                }

                fresh.Add(death);
            }

            return fresh;
        }
    }

    private string BuildMessage(DeathMessagesConfig config, DiscordServerOptions serverOptions, DeathEventSnapshot death)
    {
        var template = config.GetRandomMessage(death.DeathType);
        var killer = DeathName(death.KillerName);
        var weapon = DeathName(death.WeaponName);
        var victim = DeathName(death.VictimName);

        var emotes = ParseEmotes(serverOptions.DeathMessageEmotes);
        var emote = emotes.Count == 0 ? "💀" : emotes[Random.Shared.Next(emotes.Count)];

        var message = template
            .Replace("{victim}", victim, StringComparison.Ordinal)
            .Replace("{killer}", killer, StringComparison.Ordinal)
            .Replace("{weapon}", weapon, StringComparison.Ordinal);

        return $"{emote} {message}";
    }

    /// <summary>A game name as Discord shows it: without SE's platform icons and control characters, escaped.</summary>
    internal static string DeathName(string? value)
    {
        var clean = TextSanitizer.CleanGameText(value);
        return string.IsNullOrWhiteSpace(clean) ? "Unknown" : DiscordMessenger.Escape(clean);
    }

    private static List<string> ParseEmotes(string? value)
    {
        return (value ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToList();
    }

    private sealed class DedupState
    {
        public HashSet<long> Seen { get; } = [];

        public Queue<long> Order { get; } = new();
    }
}
