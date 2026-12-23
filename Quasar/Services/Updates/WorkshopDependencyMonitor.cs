using Quasar.Models;
using Account = Quasar.Services.Updates.PushNotificationService.AccountPreferences;

namespace Quasar.Services.Updates;

/// <summary>Schedules live metadata checks for dependencies in standalone servers' assigned profiles.</summary>
public sealed class WorkshopDependencyMonitor
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NoticeLifetime = TimeSpan.FromHours(24);
    private readonly Func<string, DedicatedServerDefinition?> _getServer;
    private readonly Func<string, QuasarConfigProfile?> _getProfile;
    private readonly Func<IEnumerable<long>, CancellationToken, Task<IReadOnlyDictionary<long, WorkshopUpdateObservation>>> _checkUpdates;
    // Each enabled watch has its own lifetime. Turning it off and back on starts a fresh
    // check even when both saves happen between timer ticks.
    private readonly Dictionary<WorkshopDependencyPreference, DateTimeOffset> _nextCheck = new(ReferenceEqualityComparer.Instance);

    public WorkshopDependencyMonitor(DedicatedServerCatalog servers, QuasarConfigProfileCatalog profiles,
        QuasarWorkshopModResolver workshop) : this(servers.GetServer, profiles.GetProfile, workshop.CheckUpdatesAsync) { }

    internal WorkshopDependencyMonitor(Func<string, DedicatedServerDefinition?> getServer,
        Func<string, QuasarConfigProfile?> getProfile,
        Func<IEnumerable<long>, CancellationToken, Task<IReadOnlyDictionary<long, WorkshopUpdateObservation>>> checkUpdates)
    {
        _getServer = getServer;
        _getProfile = getProfile;
        _checkUpdates = checkUpdates;
    }

    // Called by the single polling loop. Each due server contributes its dependencies to one
    // batch shared by all accounts, even when servers use different profiles or intervals.
    internal async Task<Poll[]> PollAsync(IEnumerable<Account> accounts, DateTimeOffset now, CancellationToken token)
    {
        var activeWatches = new HashSet<WorkshopDependencyPreference>(ReferenceEqualityComparer.Instance);
        var polls = new List<Poll>();
        var targets = new Dictionary<string, Target?>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts)
        {
            var dueServers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var watch in account.Options.WorkshopDependencies ?? [])
            {
                if (!watch.Enabled) continue;
                activeWatches.Add(watch);
                // Keep the configured cadence across timer rounding. After a longer
                // interruption start from now so we never replay missed checks.
                if (!_nextCheck.TryGetValue(watch, out var deadline) || now - deadline > PollInterval)
                    deadline = now;
                if (deadline > now) continue;
                _nextCheck[watch] = deadline.AddSeconds(watch.IntervalSeconds);
                dueServers.Add(watch.ServerId);
            }
            if (dueServers.Count == 0) continue;

            var active = EnabledTargets(account.Options, targets).ToArray();
            polls.Add(new(account, active.SelectMany(server => server.Dependencies).ToHashSet(),
                active.Where(server => dueServers.Contains(server.Id)).SelectMany(server => server.Dependencies).ToHashSet()));
        }

        foreach (var stale in _nextCheck.Keys.Where(watch => !activeWatches.Contains(watch)).ToArray())
            _nextCheck.Remove(stale);

        var ids = polls.SelectMany(poll => poll.Due).Distinct().ToArray();
        if (ids.Length == 0) return polls.ToArray();
        var observed = await _checkUpdates(ids, token);
        return polls.Select(poll => poll with
        {
            Observed = poll.Due.Where(observed.ContainsKey).Select(id => observed[id]).ToArray(),
        }).ToArray();
    }

    internal static Dictionary<long, Version>? Apply(Dictionary<long, Version>? previous, Poll poll, DateTimeOffset now)
    {
        var next = Prune(previous, poll.Active);
        foreach (var observation in poll.Observed)
        {
            if (observation.UpdatedTimestamp is not { } timestamp) continue;
            var version = next?.GetValueOrDefault(observation.WorkshopId);
            if (version is not null && timestamp <= version.Timestamp) continue;

            if (ReferenceEquals(next, previous))
                next = previous is null ? [] : new(previous);
            next![observation.WorkshopId] = version is null ? new(timestamp) : new(timestamp, now, Limit(observation.Name, 120));
        }
        return next;
    }

    internal Dictionary<long, Version>? Prune(Dictionary<long, Version>? previous, NotificationPreferences options) =>
        previous is null ? null : Prune(previous, EnabledTargets(options, new(StringComparer.OrdinalIgnoreCase))
            .SelectMany(server => server.Dependencies).ToHashSet());

    private static Dictionary<long, Version>? Prune(Dictionary<long, Version>? previous, HashSet<long> active)
    {
        if (previous is null || previous.Keys.All(active.Contains)) return previous;
        return previous.Where(entry => active.Contains(entry.Key)).ToDictionary();
    }

    internal UpdateNotice[] GetNotices(Account? account, DateTimeOffset now)
    {
        if (account?.WorkshopVersions is not { } versions) return [];
        var recent = versions.Where(entry => entry.Value.ChangedAt is { } changed && now - changed < NoticeLifetime)
            .OrderByDescending(entry => entry.Value.ChangedAt).ThenBy(entry => entry.Key).ToArray();
        if (recent.Length == 0) return [];
        var servers = EnabledTargets(account.Options, new(StringComparer.OrdinalIgnoreCase)).ToArray();
        var notices = new List<UpdateNotice>();
        foreach (var (id, version) in recent)
        {
            var affected = servers.Where(server => server.Dependencies.Contains(id)).ToArray();
            if (affected.Length == 0) continue;
            var names = string.Join(", ", affected.Take(3).Select(server => Limit(server.Name, 64)));
            if (affected.Length > 3) names += $" and {affected.Length - 3} more";
            notices.Add(new(NoticeKey(id, version.Timestamp),
                "Workshop dependency updated", $"{version.Name} (Workshop {id}) was updated. Used by {names}.",
                "/configs", version.ChangedAt));
            if (notices.Count == 100) break;
        }
        return notices.ToArray();
    }

    // Keep receipts for recent versions even when a notice falls outside the visible list.
    internal static IEnumerable<string> RecentNoticeKeys(Account? account, DateTimeOffset now) =>
        (account?.WorkshopVersions ?? []).Where(entry => entry.Value.ChangedAt is { } changed && now - changed < NoticeLifetime)
            .Select(entry => NoticeKey(entry.Key, entry.Value.Timestamp));

    private static string NoticeKey(long id, long timestamp) => FormattableString.Invariant($"workshop-dependency:{id}:{timestamp}");

    private IEnumerable<Target> EnabledTargets(NotificationPreferences options,
        Dictionary<string, Target?> targets)
    {
        foreach (var watch in options.WorkshopDependencies ?? [])
        {
            if (!watch.Enabled) continue;
            if (!targets.TryGetValue(watch.ServerId, out var target))
                targets[watch.ServerId] = target = ReadTarget(watch.ServerId);
            if (target is not null) yield return target;
        }
    }

    private Target? ReadTarget(string serverId)
    {
        if (_getServer(serverId) is not { } server) return null;
        var profile = _getProfile(server.ConfigProfileId);
        var excluded = QuasarModDependencyExclusions.Ids(profile);
        var dependencies = (profile?.Mods ?? [])
            .Where(mod => mod.IsDependency && mod.WorkshopId > 0 && !excluded.Contains(mod.WorkshopId))
            .Select(mod => mod.WorkshopId).ToHashSet();
        return new(server.UniqueName, server.DisplayName, dependencies);
    }

    private static string Limit(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)] + "…";

    private sealed record Target(string Id, string Name, HashSet<long> Dependencies);
    internal sealed record Version(long Timestamp, DateTimeOffset? ChangedAt = null, string? Name = null);
    internal sealed record Poll(Account Account, HashSet<long> Active, HashSet<long> Due)
    {
        internal WorkshopUpdateObservation[] Observed { get; init; } = [];
    }
}
