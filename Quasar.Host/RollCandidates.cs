using System.Text.Json.Nodes;
using System.Xml.Linq;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

/// <summary>
/// SE-2095: what differs between the active bundle and a roll candidate on this Host. A roll restarts the regular nodes
/// one at a time on the candidate while the Gateway and the World Authority keep running, so it can carry only what
/// nodes on both bundles can run side by side with: plugin code and plugin configuration. Each changed plugin is a
/// component; the cluster's own plugins (ClusterNode, WorldAuthority) and the rest of its package are one component,
/// <c>cluster</c>. A rebuild of the same plugin code is no change (SE-3346, <see cref="PluginRebuild"/>). SE-2154: a new build of one world mod is a component too (<c>mod:ID</c>) when the world keeps its mod
/// list and the build changes only scripts and assets; a respawning slot takes its revision's mods
/// (<see cref="ProfileContentMigration.RefreshNodeMods"/>). Everything else is refused here and needs the full-stop
/// update: the Dedicated Server, Magnetar, Direct Transport, the slot inventory and launch settings, the world seed and
/// settings, a changed mod list and a mod build that changes definitions, models or world data (nodes on both revisions
/// would disagree on them). A change of the cluster package without its node plugins is the <c>gateway</c> component: no
/// node restarts for it, the Gateway is swapped onto the candidate instead (SE-2104).
/// </summary>
internal static class RollCandidates
{
    /// <summary>Package folders of the cluster's own plugins; their plugin IDs form the <c>cluster</c> component.</summary>
    private static readonly string[] ClusterFolders = ["ClusterNode", "WorldAuthority"];

    /// <summary>Node environment that names the bundle itself, so it differs for every revision.</summary>
    private static readonly string[] RevisionBound =
    [
        "CLUSTER_CONFIG_HASH",
        "CLUSTER_PLUGIN_CONFIGURATION",
        "CLUSTER_PLUGIN_CONFIGURATION_SHA256",
    ];

    internal static HostContract.HostRollCandidateStatus Classify(string hostId, string clusterId,
        BundleManifest active, string activeManifestPath, BundleManifest candidate, string candidateManifestPath,
        string candidateSha256)
    {
        var refusals = new SortedSet<string>(StringComparer.Ordinal);
        var components = new SortedSet<string>(StringComparer.Ordinal);
        string activeRoot = Path.GetDirectoryName(Path.GetFullPath(activeManifestPath))!;
        string candidateRoot = Path.GetDirectoryName(Path.GetFullPath(candidateManifestPath))!;

        if (candidate.ClusterId != active.ClusterId || candidate.HostId != active.HostId)
            refusals.Add("the candidate belongs to another cluster or Host");
        if (
            !(active.RequiredHosts ?? [])
                .Order(StringComparer.Ordinal)
                .SequenceEqual((candidate.RequiredHosts ?? []).Order(StringComparer.Ordinal))
        )
            refusals.Add("the required Host inventory differs");
        if (!SameService(active.Relay, candidate.Relay))
            refusals.Add("the relay launch settings differ");
        if (!SameService(active.Storage, candidate.Storage))
            refusals.Add("the storage service launch settings differ");
        if (UnitConversion.UnitsBundle(active) != UnitConversion.UnitsBundle(candidate))
            refusals.Add("only one of the two cluster releases runs world units only: the world is converted by the full-stop update");
        if (candidate.RuntimeRoot != active.RuntimeRoot)
            refusals.Add("the runtime root differs");
        try
        {
            ExecutionBundle.RequireCompatibleStorage(candidate.StorageFormats, active.StorageFormats);
        }
        catch (InvalidDataException error)
        {
            refusals.Add(error.Message);
        }
        string[] activeMods = active.ProfileContent?.ModIds ?? [], candidateMods = candidate.ProfileContent?.ModIds ?? [];
        if (!activeMods.SequenceEqual(candidateMods))
            refusals.Add(ModListDifference(activeMods, candidateMods));

        // The slot inventory and how each node is launched.
        var activeNodes = active.Nodes.ToDictionary(node => node.SlotKey, StringComparer.Ordinal);
        if (candidate.Nodes.Length != active.Nodes.Length
            || candidate.Nodes.Any(node => !activeNodes.ContainsKey(node.SlotKey)))
            refusals.Add("the slot inventory differs");
        else
            foreach (NodeSpawnSpec node in candidate.Nodes)
                if (LaunchDifference(activeNodes[node.SlotKey], active.ArtifactRoot, node, candidate.ArtifactRoot) is
                    { } difference)
                    refusals.Add($"slot {node.SlotKey}: {difference} differs");

        // The installation: package, Dedicated Server, Magnetar, transport, common plugins.
        bool package = false;
        foreach (string path in Differing(active.Files, candidate.Files))
        {
            // SE-2428: the dependency manifest names the package and every installed file's hash, so it changes with
            // every package; each file it lists is compared here on its own.
            if (path is "inputs.json" or "Dependencies/manifest.json"
                || path.StartsWith("Package/plugins/", StringComparison.Ordinal)
                || path.StartsWith("Dependencies/payload/CommonPlugins/", StringComparison.Ordinal))
                continue; // The plugins are compared as each node's Local copy below.
            if (path.StartsWith("Package/", StringComparison.Ordinal))
                package = true;
            else if (path.StartsWith("Dependencies/payload/DedicatedServer/", StringComparison.Ordinal))
                refusals.Add("the Dedicated Server differs");
            else if (path.StartsWith("Dependencies/payload/Magnetar/", StringComparison.Ordinal))
                refusals.Add("Magnetar differs");
            else if (path.StartsWith("Dependencies/payload/DirectTransport/", StringComparison.Ordinal))
                refusals.Add("Direct Transport differs");
            else
                refusals.Add("installation file " + path + " differs");
        }

        // The generated configuration: per-node plugin copies and canonical configuration, seeds, Gateway files.
        var folderIds = new Dictionary<string, string>(StringComparer.Ordinal);
        string Component(string pluginId) =>
            ClusterFolders.Any(folder => folderIds.TryGetValue(folder, out string? id) && id == pluginId)
                ? "cluster" : "plugin:" + pluginId;
        string? FolderId(string seed, string folder)
        {
            if (folderIds.TryGetValue(folder, out string? known)) return known;
            string xml = Path.Combine(candidateRoot, seed, "Local", folder, folder + ".xml");
            if (!File.Exists(xml)) return null;
            string? id = XDocument.Load(xml).Root?.Element("Id")?.Value;
            if (id is not null) folderIds[folder] = id;
            return id;
        }
        string[] seeds = [.. candidate.Nodes.Select(node => node.ConfigurationSeed ?? "config/" + node.SlotKey).Distinct()];
        foreach (string seed in seeds)
            foreach (string folder in ClusterFolders)
                FolderId(seed, folder);
        var activeConfig = (active.ConfigFiles ?? []).ToDictionary(file => file.Path, file => file.Sha256, StringComparer.Ordinal);
        var candidateConfig = (candidate.ConfigFiles ?? []).ToDictionary(file => file.Path, file => file.Sha256, StringComparer.Ordinal);
        var changedFolders = new SortedSet<string>(StringComparer.Ordinal);
        // SE-3346: the plugins, per node, whose assembly is a rebuild of the same code.
        var rebuilt = new HashSet<(string Seed, string Id)>();
        foreach (string path in Differing(active.ConfigFiles ?? [], candidate.ConfigFiles ?? []))
        {
            string[] parts = path.Split('/');
            if (path is "bundle.json" or "managed.json")
                continue; // Both name the revision.
            string? seed = seeds.FirstOrDefault(seed => path.StartsWith(seed + "/", StringComparison.Ordinal));
            if (seed is not null)
            {
                string rest = path[(seed.Length + 1)..];
                string[] local = rest.Split('/');
                if (rest == "canonical.json")
                    continue; // Compared by content below.
                if (local is ["Local", var folder, ..])
                {
                    if (!activeConfig.Keys.Any(key => key.StartsWith(seed + "/Local/" + folder + "/", StringComparison.Ordinal))
                        || !candidateConfig.Keys.Any(key => key.StartsWith(seed + "/Local/" + folder + "/", StringComparison.Ordinal)))
                        refusals.Add($"the plugin set differs ({folder})");
                    else if (local is [_, _, var manifest] && manifest == folder + ".xml")
                        continue; // Its manifest names absolute bundle paths, so it always differs.
                    else if (!PluginRebuild.Same(Path.Combine(activeRoot, path), Path.Combine(candidateRoot, path)))
                        changedFolders.Add(folder);
                    else if (local is [_, _, var file] && file == folder + ".dll" && FolderId(seed, folder) is { } id)
                        rebuilt.Add((seed, id));
                    continue;
                }
                refusals.Add("node configuration file " + path + " differs");
                continue;
            }
            // SE-3328: a deployment holds the registry of a new cluster until the first start has made the runtime's
            // own. Nothing reads it after that, so a later candidate without one is no change.
            if (parts is ["seed", "registry", ..]
                && !candidateConfig.Keys.Any(key => key.StartsWith("seed/registry/", StringComparison.Ordinal)))
                continue;
            if (parts is ["seed", _, "Mods", ".quasar-profile-mods"])
                continue; // Names the revision.
            if (parts is ["seed", _, "Mods", var modFolder, .. var inside] && inside.Length != 0
                && modFolder.EndsWith(".sbm", StringComparison.Ordinal) && modFolder[..^4] is var mod
                && activeMods.Contains(mod) && candidateMods.Contains(mod))
            {
                string file = string.Join('/', inside);
                if (ModFileRefusal(file) is { } why) refusals.Add($"mod {mod}: {file} {why}");
                else components.Add("mod:" + mod);
            }
            else if (parts is ["seed", _, "Mods", ..])
            {
                if (activeMods.SequenceEqual(candidateMods)) refusals.Add("the world mods differ (" + path + ")");
            }
            else if (parts is ["seed", "world", ..])
                refusals.Add("the world seed differs (" + path + ")");
            else
                refusals.Add("configuration file " + path + " differs");
        }
        foreach (string folder in changedFolders)
        {
            string? id = seeds.Select(seed => FolderId(seed, folder)).FirstOrDefault(id => id is not null);
            components.Add(id is null ? "plugin:" + folder : Component(id));
        }
        foreach (string seed in seeds)
            foreach (string id in CanonicalDifferences(Path.Combine(activeRoot, seed, "canonical.json"),
                         Path.Combine(candidateRoot, seed, "canonical.json"), id => rebuilt.Contains((seed, id)), refusals))
                components.Add(Component(id));

        if (package)
            components.Add(components.Contains("cluster") ? "cluster" : "gateway");
        if (components.Count == 0 && refusals.Count == 0)
            refusals.Add("the candidate changes nothing a roll carries");
        return new(clusterId, hostId, active.Revision, candidate.Revision, candidateSha256,
            [.. components], [.. refusals], CandidateContract(candidate));
    }

    /// <summary>SE-2104: the compatibility contract of the candidate's cluster build, as the Gateway's admission reads it
    /// (<c>name=writes:from-to;...</c>, cluster Docs/Compatibility.md), from its package's deployment capabilities; null
    /// for a build before the contract.</summary>
    internal static string? CandidateContract(BundleManifest candidate)
    {
        if (candidate.ArtifactRoot is not { } root) return null;
        string path = Path.Combine(root, "Package/cli/deployment-capabilities.json");
        if (!File.Exists(path)) return null;
        if (JsonNode.Parse(File.ReadAllText(path))?["compatibility"]?["surfaces"] is not JsonObject surfaces) return null;
        return string.Join(";", surfaces.Select(surface =>
            $"{surface.Key}={(int)surface.Value!["writes"]!}:{(int)surface.Value["reads"]![0]!}-{(int)surface.Value["reads"]![1]!}"));
    }

    /// <summary>SE-2154: clients and the World Authority load mods by the world's list, which only a full-stop update
    /// (or a World Authority swap) changes, so a roll keeps it.</summary>
    private static string ModListDifference(string[] active, string[] candidate)
    {
        string[] added = [.. candidate.Except(active)], removed = [.. active.Except(candidate)];
        string change = added.Length + removed.Length == 0 ? "reorders them"
            : string.Join(", ", new[] { ("adds", added), ("removes", removed) }
                .Where(item => item.Item2.Length != 0).Select(item => item.Item1 + " " + string.Join(" ", item.Item2)));
        return $"the world mod list differs (the candidate {change}): clients and the World Authority load mods by the "
            + "world's list, so adding, removing or reordering a mod needs the full-stop update";
    }

    /// <summary>SE-2154: why a changed file inside a mod cannot run on nodes next to the mod's previous build, or null
    /// when it can. Scripts and client-side assets can: a node runs its own copy of a script and a server never shows
    /// an asset. Definitions, models (the server builds collision shapes from them) and anything else, like planet
    /// maps or voxel files, decide what nodes simulate, so nodes on both revisions would disagree.</summary>
    internal static string? ModFileRefusal(string file)
    {
        bool Under(string folder) => file.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        string extension = Path.GetExtension(file).ToLowerInvariant();
        if (extension is ".sbc" or ".sbcb5" or ".sbcpb") // The game loads every .sbc below Data, Scripts too.
            return "changes definitions, so nodes on both revisions would disagree on blocks, items or entities";
        if (extension is ".mwm" or ".hkt")
            return "changes a model, and the server builds collision shapes from models";
        if (Under("Data/Scripts") || Under("Textures") || Under("Audio") || Under("Videos") || Under("Fonts")
            || Under("Data/Localization"))
            return null;
        if (!file.Contains('/') && (extension is ".mod" or ".sbmi" or ".txt" or ".md"
            || Path.GetFileNameWithoutExtension(file).Equals("thumb", StringComparison.OrdinalIgnoreCase)))
            return null; // Workshop metadata, thumbnail and readme.
        return "is neither a script nor a client asset, so a roll cannot prove that nodes on both revisions agree on it";
    }

    private static IEnumerable<string> Differing(BundleFile[] active, BundleFile[] candidate)
    {
        var before = active.ToDictionary(file => file.Path, file => file.Sha256, StringComparer.Ordinal);
        var after = candidate.ToDictionary(file => file.Path, file => file.Sha256, StringComparer.Ordinal);
        return before.Keys.Union(after.Keys, StringComparer.Ordinal)
            .Where(path => !before.TryGetValue(path, out string? a) || !after.TryGetValue(path, out string? b)
                || !a.Equals(b, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal);
    }

    /// <summary>SE-2428: a new cluster package is a new installation folder, and launch arguments and environment name
    /// it (<c>-ds64</c>, SPACE_ENGINEERS_ROOT). They are compared with each bundle's artifact root as a placeholder, so
    /// only a change of what the installation holds counts, and that is compared file by file.</summary>
    private static string? LaunchDifference(NodeSpawnSpec active, string? activeRoot, NodeSpawnSpec candidate,
        string? candidateRoot)
    {
        static Func<string?, string?> Relative(string? root) => value =>
            root is null || value is null ? value : value.Replace(root, "{artifactRoot}", StringComparison.Ordinal);
        Func<string?, string?> before = Relative(activeRoot), after = Relative(candidateRoot);
        if (active.Role != candidate.Role || active.NodeId != candidate.NodeId) return "role or node ID";
        if (active.Executable != candidate.Executable || active.WorkingDirectory != candidate.WorkingDirectory)
            return "executable";
        if (!active.Arguments.Select(before).SequenceEqual(candidate.Arguments.Select(after))) return "arguments";
        if (!active.ReservedPorts.SequenceEqual(candidate.ReservedPorts)) return "ports";
        if (active.ConfigurationSeed != candidate.ConfigurationSeed) return "configuration seed";
        if (!SameMap(active.SecretEnvironment, candidate.SecretEnvironment)) return "secret environment";
        string? key = active.Environment.Keys.Union(candidate.Environment.Keys, StringComparer.Ordinal)
            .Where(key => !RevisionBound.Contains(key, StringComparer.Ordinal))
            .FirstOrDefault(key =>
                before(active.Environment.GetValueOrDefault(key)) != after(candidate.Environment.GetValueOrDefault(key)));
        return key is null ? null : "environment " + key;
    }

    // A roll leaves both of these processes running on their old bundle and launch settings until the next start
    // (SE-3036); a new build of them alone is fine then, as the Gateway swap checks their protocol version.
    private static bool SameService(GatewaySpawnSpec? a, GatewaySpawnSpec? b) =>
        a is null || b is null
            ? a == b
            : a.Executable == b.Executable
                && a.WorkingDirectory == b.WorkingDirectory
                && a.Arguments.SequenceEqual(b.Arguments)
                && (a.ReservedPorts ?? []).SequenceEqual(b.ReservedPorts ?? [])
                && SameMap(a.Environment, b.Environment)
                && SameMap(a.SecretEnvironment, b.SecretEnvironment);

    private static bool SameMap(Dictionary<string, string>? a, Dictionary<string, string>? b) =>
        (a ?? []).Count == (b ?? []).Count
        && (a ?? []).All(item => (b ?? []).TryGetValue(item.Key, out string? value) && value == item.Value);

    /// <summary>The plugin IDs whose assembly or configuration differs between two canonical.json files.</summary>
    /// <param name="rebuilt">Whether the plugin's assembly is a rebuild of the same code, so its hash doesn't count.</param>
    private static IEnumerable<string> CanonicalDifferences(string active, string candidate, Func<string, bool> rebuilt,
        ISet<string> refusals)
    {
        Dictionary<string, JsonNode> Plugins(string path) =>
            (JsonNode.Parse(File.ReadAllBytes(path))?["plugins"]?.AsArray() ?? [])
            .Where(entry => entry?["id"] is not null)
            .ToDictionary(entry => entry!["id"]!.GetValue<string>(), entry => entry!, StringComparer.Ordinal);
        if (!File.Exists(active) || !File.Exists(candidate))
        {
            if (File.Exists(active) != File.Exists(candidate))
                refusals.Add("a node's canonical plugin configuration is missing");
            yield break;
        }
        Dictionary<string, JsonNode> before = Plugins(active), after = Plugins(candidate);
        if (!before.Keys.ToHashSet().SetEquals(after.Keys))
        {
            refusals.Add("the plugin set differs");
            yield break;
        }
        foreach ((string id, JsonNode entry) in after)
        {
            if (rebuilt(id))
                before[id]["assemblySha256"] = entry["assemblySha256"]?.DeepClone();
            if (!JsonNode.DeepEquals(entry, before[id]))
                yield return id;
        }
    }
}
