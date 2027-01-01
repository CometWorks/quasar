using Quasar.Models;

namespace Quasar.Services;

/// <summary>
/// What a profile marked <see cref="QuasarConfigProfile.ClusterProfile"/> may hold. A cluster ships its own
/// infrastructure plugins and writes its own Dedicated Server configuration, so those profile parts either
/// collide with the cluster or never reach it.
/// </summary>
public static class QuasarClusterProfileRules
{
    public const long MagnetarModId = 3750200326;

    public const string RequiredModReason = "MagnetarMod is required for cluster lobby access and player teleporter permissions.";

    public static bool IsRequiredMod(QuasarConfigProfile? profile, long workshopId) =>
        profile?.ClusterProfile == true && workshopId == MagnetarModId;

    public static bool EnsureRequiredMod(QuasarConfigProfile profile)
    {
        if (!profile.ClusterProfile) return false;
        profile.Mods ??= [];
        if (profile.Mods.Any(mod => mod.WorkshopId == MagnetarModId)) return false;
        profile.Mods.Add(new() { WorkshopId = MagnetarModId, DisplayName = "MagnetarMod" });
        return true;
    }

    /// <summary>Plugins the cluster release package supplies itself. Selecting them in the profile makes
    /// cluster preparation fail ("extra plugins cannot replace required infrastructure").</summary>
    public static readonly IReadOnlyDictionary<string, string> ProvidedPlugins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["direct-transport"] = "Direct Transport",
        ["C88741F0-0AA5-4263-BD78-5D21467A84D3"] = "Concealment",
        ["cluster-node"] = "Cluster Node",
        ["cluster-wa"] = "World Authority",
    };

    /// <summary>Dedicated Server settings a cluster still takes from the profile, or must see to refuse
    /// (the password). The cluster writes every other one itself on each node.</summary>
    private static readonly HashSet<string> RootSettingsUsed = new(StringComparer.Ordinal)
    {
        nameof(QuasarWorldRootSettings.MessageOfTheDay),
        nameof(QuasarWorldRootSettings.MessageOfTheDayUrl),
        nameof(QuasarWorldRootSettings.ServerPassword),
    };

    public static bool IsProvidedPlugin(string? pluginId) =>
        !string.IsNullOrWhiteSpace(pluginId) && ProvidedPlugins.ContainsKey(pluginId.Trim());

    /// <summary>True for a setting a cluster does not use: auto-restart, watchdog, auto-update, chat and network
    /// settings of the Dedicated Server config, and world backups (a node keeps none).</summary>
    public static bool IsIgnored(QuasarConfigOptionDefinition option) => option.Scope == QuasarConfigOptionScope.Root
        ? !RootSettingsUsed.Contains(option.PropertyName)
        : option.PropertyName == nameof(QuasarSessionSettings.MaxBackupSaves);

    /// <summary>Names of the selected plugins the cluster supplies itself.</summary>
    public static string[] ProvidedPluginsIn(QuasarConfigProfile profile) => profile.Plugins
        .Where(plugin => IsProvidedPlugin(plugin.PluginId))
        .Select(plugin => ProvidedPlugins[plugin.PluginId.Trim()])
        .ToArray();

    public static string ProvidedPluginMessage(IReadOnlyCollection<string> names) =>
        $"The cluster supplies its own {string.Join(", ", names)}. Remove {(names.Count == 1 ? "it" : "them")} from this cluster profile's plugins.";

    /// <summary>Turns a profile read from a world into one a cluster can run: afterwards <see cref="Problems"/> is empty.</summary>
    public static void MakeRunnable(QuasarConfigProfile profile)
    {
        profile.ClusterProfile = true;
        EnsureRequiredMod(profile);
        profile.Plugins.RemoveAll(plugin => IsProvidedPlugin(plugin.PluginId));
        profile.RootSettings.ServerPassword = string.Empty;
        profile.RootSettings.GroupId = 0;
        profile.RootSettings.Reserved.Clear();
        profile.RootSettings.Banned.Clear();
        profile.SessionSettings.OnlineMode = 1;
        profile.SessionSettings.MaxPlayers = Math.Max(2, profile.SessionSettings.MaxPlayers);
    }

    /// <summary>What keeps this profile from running as a cluster; empty when nothing does.</summary>
    public static List<string> Problems(QuasarConfigProfile profile)
    {
        var problems = new List<string>();
        if (ProvidedPluginsIn(profile) is { Length: > 0 } provided)
            problems.Add(ProvidedPluginMessage(provided));
        if (!string.IsNullOrEmpty(profile.RootSettings.ServerPassword))
            problems.Add("A cluster cannot use a server password. Clear Server Password.");
        if (profile.RootSettings.GroupId != 0 || profile.RootSettings.Reserved.Count != 0 || profile.RootSettings.Banned.Count != 0)
            problems.Add("A cluster does not use the group whitelist, reserved slots or bans. Clear them in Access.");
        if (profile.SessionSettings.OnlineMode != 1)
            problems.Add("A cluster needs Online Mode set to Public.");
        if (profile.SessionSettings.MaxPlayers < 2)
            problems.Add("A cluster needs Max Players of at least 2.");
        return problems;
    }
}
