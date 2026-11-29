using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Quasar.Models;
using Quasar.Services.Plugins;
using Quasar.Services.Auth;

namespace Quasar.Services.Updates;

internal static class UpdateNotices
{
    internal const string CompanionRestartKeyPrefix = "ui-plugin-companion:";

    internal static UpdateNotice? CompanionRestart(QuasarUiPluginHubEntry entry, QuasarUiPluginInstallState installed) =>
        installed.Installed && installed.CompanionUpdatedAtUtc is { } updatedAt
            ? new(CompanionRestartKeyPrefix + entry.CatalogId + ":" + installed.InstalledCommit.ToLowerInvariant(),
                "UI plugin updated: restart game servers",
                $"{entry.FriendlyName} was updated and has a Magnetar companion. After loading the update in Quasar, restart game servers using that companion for functional changes and fixes to take effect.",
                "/settings/ui-plugins", updatedAt, "warning")
            : null;

    internal static IEnumerable<UpdateNotice> UiPlugins(IEnumerable<QuasarUiPluginHubEntry> entries,
        Func<QuasarUiPluginHubEntry, QuasarUiPluginInstallState> state, ClaimsPrincipal user,
        Func<QuasarUiPluginInstallState, UpdateNotice, bool> showCompanionRestart)
    {
        if (!user.IsInRole(QuasarRoles.Admin)) yield break;
        foreach (var entry in entries.OrderBy(e => e.CatalogId, StringComparer.Ordinal))
        {
            var installed = state(entry);
            if (CompanionRestart(entry, installed) is { } reminder && showCompanionRestart(installed, reminder))
                yield return reminder;
            if (!QuasarUiPluginHubCatalogService.HasUpdate(entry, installed)) continue;
            yield return new("ui-plugin:" + entry.CatalogId + ":" + entry.Commit,
                "Quasar UI plugin update available", $"{entry.FriendlyName} has a new catalog revision. Open UI Plugins to review it.",
                "/settings/ui-plugins");
        }
    }

    internal static bool HasPendingCompanionRestart(QuasarUiPluginInstallState installed,
        IReadOnlyList<DedicatedServerRuntimeSnapshot> runtimes, IReadOnlyList<AgentRuntimeState> agents)
    {
        return agents.Any(agent =>
        {
            if (agent.Snapshot is not { } snapshot || !snapshot.Plugins.Any(plugin => plugin.IsLoaded
                && installed.CompanionRuntimeIds.Contains(plugin.PluginId, StringComparer.OrdinalIgnoreCase)))
                return false;

            var runtime = agent.IsCluster ? null : runtimes.FirstOrDefault(server =>
                server.UniqueName.Equals(agent.UniqueNameKey, StringComparison.OrdinalIgnoreCase));
            if (runtime is null) return agent.IsConnected && snapshot.IsRunning;

            // A supervisor can still see the process when its Agent has lost its connection.
            return runtime.ProcessId is not null
                && runtime.State is DedicatedServerProcessState.Starting or DedicatedServerProcessState.Running
                    or DedicatedServerProcessState.Restarting or DedicatedServerProcessState.Stopping
                && runtime.StartedAtUtc is { } started
                && started <= agent.LastSnapshotReceivedUtc && started < installed.CompanionUpdatedAtUtc;
        });
    }

    internal static UpdateNotice? Current(QuasarUpdateSnapshot updates, ClusterReleaseSnapshot releases,
        IEnumerable<ClusterDefinition> clusters, ClaimsPrincipal user) =>
        All(updates, releases, clusters, user).FirstOrDefault();

    internal static IEnumerable<UpdateNotice> All(QuasarUpdateSnapshot updates, ClusterReleaseSnapshot releases,
        IEnumerable<ClusterDefinition> clusters, ClaimsPrincipal user,
        Func<ClusterDefinition, ClusterContentSnapshot>? content = null)
    {
        if (!string.IsNullOrWhiteSpace(updates.GitHubTokenWarning))
            yield return new("token:" + updates.GitHubTokenWarning, "Quasar update credentials",
                updates.GitHubTokenWarning, "/settings/updates");

        var web = updates.WebReleases.FirstOrDefault(candidate => candidate.IsNewer && candidate.IsStaged)
            ?? updates.WebReleases.FirstOrDefault(candidate => candidate.IsNewer);
        if (web is not null)
            yield return new("web:" + web.Version + ":" + web.IsStaged, "Quasar update available",
                web.IsStaged ? $"Quasar UI {web.Version} is staged. Open Updates to activate."
                    : $"Quasar UI {web.Version} is ready to download.", "/settings/updates");

        if (updates.Bootstrap is { } bootstrap)
            yield return new("launcher:" + bootstrap.Version, "Quasar launcher update available",
                $"Quasar launcher {bootstrap.Version} update available.", "/settings/updates");

        foreach (var cluster in clusters.Where(candidate => user.CanQueryCluster(candidate.UniqueName))
                     .OrderBy(candidate => candidate.UniqueName, StringComparer.Ordinal))
        {
            if (releases.Release is { } release && ClusterReleaseMonitor.IsUpdateAvailable(cluster, release))
                yield return new("cluster:" + cluster.UniqueName + ":" + release.Version,
                    "Cluster update available", $"Cluster package {release.Version} available for {cluster.DisplayName}.",
                    "/clusters/" + Uri.EscapeDataString(cluster.UniqueName));
            var snapshot = content?.Invoke(cluster);
            if (cluster.ActiveDeployment is null || snapshot?.DeploymentRevision != cluster.ActiveDeployment.Revision) continue;
            var changed = snapshot.Items.Where(item => item.HasUpdate).OrderBy(item => item.Kind, StringComparer.Ordinal)
                .ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
            if (changed.Length == 0) continue;
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                System.Text.Json.JsonSerializer.Serialize(changed.Select(item => new
                    { item.Kind, item.Id, item.PinnedVersion, item.BaselineVersion, item.LatestVersion }))))).ToLowerInvariant();
            yield return new("content:" + cluster.UniqueName + ":" + key, "Cluster content changes available",
                $"{cluster.DisplayName}: {changed.Count(i => i.Kind == "mod")} mod change(s), {changed.Count(i => i.Kind == "plugin")} plugin update(s). Review before updating.",
                "/clusters/" + Uri.EscapeDataString(cluster.UniqueName) + "#cluster-configuration");
        }
    }
}
