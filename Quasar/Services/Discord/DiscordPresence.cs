using System.Globalization;
using SimpleDiscordNet.Gateway;
using Quasar.Models;

namespace Quasar.Services.Discord;

internal sealed record DiscordPresenceServer(string Key, string Name, bool Online, int? Players,
    string State, bool Issue = false, bool Warning = false, double? SimSpeed = null);
internal readonly record struct DiscordPresenceSnapshot(PresenceStatus Status, string? Activity, ActivityType ActivityType);

internal static class DiscordPresence
{
    internal static DiscordPresenceSnapshot Build(DiscordPresenceOptions options, IEnumerable<DiscordPresenceServer> servers)
    {
        var selected = servers.Where(s => options.Includes(s.Key)).DistinctBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        var issues = selected.Count(s => s.Issue);
        var warnings = selected.Count(s => s.Warning);
        var online = selected.Count(s => s.Online);
        var status = options.Status switch
        {
            DiscordPresenceStatus.Online => PresenceStatus.Online,
            DiscordPresenceStatus.Idle => PresenceStatus.Idle,
            DiscordPresenceStatus.DoNotDisturb => PresenceStatus.DoNotDisturb,
            DiscordPresenceStatus.Invisible => PresenceStatus.Invisible,
            _ => issues > 0 ? PresenceStatus.DoNotDisturb : online > 0 ? PresenceStatus.Online : PresenceStatus.Idle,
        };
        var parts = new List<string>();
        if (options.ShowActivity && selected.Length > 0)
        {
            if (options.ShowServerCount) parts.Add($"{online}/{selected.Length} servers online");
            if (options.ShowPlayerCount)
                parts.Add(selected.All(s => s.Players == null) ? "player count unavailable"
                    : $"{selected.Sum(s => s.Players ?? 0)} players" + (selected.Any(s => s.Players == null) ? " (partial)" : ""));
            if (options.ShowHealth)
            {
                if (issues > 0) parts.Add($"{issues} issues");
                if (warnings > 0) parts.Add($"{warnings} warnings");
            }
            foreach (var server in selected)
            {
                var speed = options.ShowSimSpeed && server.SimSpeed is { } value
                    ? "SS " + value.ToString("0.00", CultureInfo.InvariantCulture) : null;
                var label = options.ShowServerStates ? $"{server.Name}: {server.State}"
                    : options.ShowServerNames || speed != null && selected.Length > 1 ? server.Name : null;
                if (label != null && speed != null) parts.Add($"{label} {speed}");
                else if ((label ?? speed) is { } part) parts.Add(part);
            }
        }
        var activity = string.Join(", ", parts);
        // Discord's activity limit is 128 UTF-16 code units; don't split a surrogate pair.
        if (activity.Length > 128)
            activity = activity[..(char.IsHighSurrogate(activity[126]) ? 126 : 127)] + "…";
        var type = options.ActivityType switch
        {
            DiscordPresenceActivity.Playing => ActivityType.Game,
            DiscordPresenceActivity.Listening => ActivityType.Listening,
            DiscordPresenceActivity.Competing => ActivityType.Competing,
            _ => ActivityType.Watching,
        };
        return new(status, activity.Length == 0 ? null : activity, type);
    }

    /// <summary>Discord's limit for a member bio in one server.</summary>
    internal const int MaxBioLength = 190;

    /// <summary>
    /// The presence as the CometWorks bot's bio in one server. The shared bot has one presence for every server, so a
    /// managed panel shows its own there: a status mark and the activity text. Null when there is no activity to show.
    /// </summary>
    internal static string? Bio(DiscordPresenceSnapshot presence)
    {
        if (presence.Activity is not { Length: > 0 } activity) return null;
        var mark = presence.Status switch
        {
            PresenceStatus.Online => "🟢 ",
            PresenceStatus.Idle => "🟡 ",
            PresenceStatus.DoNotDisturb => "🔴 ",
            _ => "",
        };
        var bio = mark + activity;
        return bio.Length <= MaxBioLength ? bio : bio[..(char.IsHighSurrogate(bio[MaxBioLength - 2]) ? MaxBioLength - 2 : MaxBioLength - 1)] + "…";
    }

    internal static IEnumerable<DiscordPresenceServer> Standalone(
        IEnumerable<DedicatedServerRuntimeSnapshot> servers, IReadOnlyList<AgentRuntimeState> agents)
    {
        foreach (var server in servers)
        {
            var matches = agents.Where(a => !a.IsCluster && a.IsConnected && a.Snapshot != null
                && a.UniqueNameKey.Equals(server.UniqueName, StringComparison.OrdinalIgnoreCase)
                && DateTimeOffset.UtcNow - a.LastSnapshotReceivedUtc <= TimeSpan.FromSeconds(15)).ToArray();
            var online = server.State == DedicatedServerProcessState.Running;
            var snapshot = matches.Length == 1 ? matches[0].Snapshot : null;
            int? players = snapshot?.Metrics.PlayersOnline
                ?? (server.State == DedicatedServerProcessState.Stopped ? 0 : null);
            double? simSpeed = online && snapshot is { IsRunning: true } ? FleetSummary.SimSpeed(snapshot.Metrics) : null;
            yield return new(server.UniqueName, server.UniqueName, online, players, server.State.ToString(),
                server.State is DedicatedServerProcessState.Crashed or DedicatedServerProcessState.Faulted
                    || server.HealthState == DedicatedServerHealthState.Unhealthy,
                server.HealthState == DedicatedServerHealthState.Warning, simSpeed);
        }
    }
}
