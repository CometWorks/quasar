using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Quasar.ClusterDeployment;
using Quasar.Models;

namespace Quasar.Services;

/// <summary>Builds a candidate with the selected installation and the cluster's retained world seed and topology.</summary>
public sealed class ClusterUpdatePreparationService(ClusterCatalog catalog, ClusterDependencyService dependencies,
    ClusterHostClient hosts, ClusterDeploymentService deployments, QuasarConfigProfileCatalog profiles,
    ClusterSetupService setup, ClusterWorkshopModStager modStager,
    ManagedDedicatedServerRuntimeResolver runtime, ClusterPackageService packages,
    ILogger<ClusterUpdatePreparationService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string PluginSdkPath = "Libraries/MagnetarInterim/PluginSdk.dll";

    public Task<ClusterOperation> StageProfileSelectionAsync(string clusterId, string profileId,
        string actor, CancellationToken token, IProgress<string>? progress = null) => catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                throw new InvalidOperationException(cluster.BusyMessage("changing profiles"));
            var activeDeployment = cluster.ActiveDeployment;
            var queued = cluster.QueuedContentUpdates;
            if (queued is not null && queued.DeploymentRevision != activeDeployment.Revision)
                throw new InvalidOperationException("Queued content belongs to another deployment. Check and queue content updates again.");
            var current = string.IsNullOrEmpty(cluster.ConfigProfileId) ? new QuasarConfigProfile()
                : profiles.GetProfile(cluster.ConfigProfileId)
                    ?? throw new InvalidOperationException("The active profile is unavailable; its deployed settings cannot be checked.");
            var selected = profiles.GetProfile(profileId)
                ?? throw new InvalidOperationException("Choose an existing configuration profile.");
            if (!selected.ClusterProfile && !string.Equals(profileId, cluster.ConfigProfileId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a cluster profile. Mark the profile as a cluster profile under Configs first.");
            EnsureCompatibleProfileSelection(current, selected);
            string selectedHash = ProfileHash(selected);
            var request = BasePreparation(cluster, progress) ?? throw new InvalidOperationException("Complete guided setup before changing profiles.");
            string work = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterUpdates", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            ClusterWorldFiles.Private(work);
            try
            {
                OperationStageProgress.Report(progress, 1, 5, "Verifying the selected release and dependency pins…");
                var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
                ClusterDeploymentFiles.RequireProfileUpdates(inputs.PackageDirectory);
                // The retained seed/topology can belong to the old release. This path rebuilds
                // content and canonical plugin configuration against the selected installation.
                if (activeDeployment.Provenance is null)
                    await catalog.RecordActiveProvenanceAsync(cluster, token);

                OperationStageProgress.Report(progress, 2, 5, "Preparing Workshop mods and plugins…");
                var staged = await modStager.StageProfileAsync(selected, work, token, progress, queued);
                var effective = staged.Profile;
                string mods = staged.Directory;
                string modArchive = Path.Combine(work, "mods.tar");

                string sourceWorld = Path.Combine(work, "profile-source");
                // Specifications from before SE-755 have no worldName; their nodes showed the cluster id.
                string worldName = JsonNode.Parse(request.SpecificationJson)?["worldName"]?.GetValue<string>() ?? cluster.DisplayName;
                string patch = await ClusterWorkshopModStager.ProfileSettingsXmlAsync(sourceWorld, effective, worldName, token);
                string exported = Path.Combine(work, "exported");
                progress?.Report("Preparing pinned plugins and their configuration...");
                var excluded = await setup.ExportProfilePluginsAsync(cluster.UniqueName, cluster.DisplayName,
                    selected.ConfigProfileId, sourceWorld, effective, work, exported, token);
                if (excluded.Count != 0)
                    throw new InvalidOperationException("Selected plugins lack pinned provenance: " + string.Join(", ", excluded));
                if (ClusterSetupService.DevBuilds(exported, Path.Combine(work, "preparation/Magnetar")) is { Length: > 0 } devBuilds)
                    progress?.Report("Dev overrides, built from dev folders instead of their hub pins: " + string.Join("; ", devBuilds));
                var sources = await dependencies.ReusableSourcesAsync(cluster, token);
                // SE-2429: the dev-folder builds the cluster runs, from the active deployment's dependency snapshot.
                var running = catalog.GetCluster(clusterId)?.ActiveDeployment?.Provenance is { } provenance
                    ? await dependencies.RunningSourcesAsync(provenance, token) : null;
                var exportedData = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(exported, "preparation.json"), token))!.AsObject();
                if (queued is not null) ValidateQueuedPlugins(queued, exportedData);
                string? exporterSdk = exportedData["pluginSdkSha256"]?.GetValue<string>();
                KeepFrozenBuilds(exported, sources, exporterSdk, running);
                sources["Magnetar"] = ExportingMagnetar(inputs.PackageDirectory, sources["Magnetar"],
                    runtime.ResolveInstalledMagnetarInstallDirectory(), exporterSdk);
                sources["CommonPlugins"] = Path.Combine(exported, "CommonPlugins");
                sources["DirectTransport"] = Path.Combine(exported, "DirectTransport");
                var candidate = await dependencies.InspectAsync(cluster, sources, token);
                await dependencies.StageAsync(cluster, new(candidate.ManifestSha256, cluster.PackageSelection!.Revision, null), sources, token);
                var stagedCluster = cluster.Clone();
                stagedCluster.DependencyManifestSha256 = candidate.ManifestSha256;
                inputs = await dependencies.GetDeploymentInputsAsync(stagedCluster, token);
                // The exported plugins must be frozen with the Magnetar that built them, whichever was chosen.
                if (inputs.Files["Dependencies/payload/Magnetar/" + PluginSdkPath].Sha256 != exporterSdk)
                    throw new InvalidOperationException("Magnetar changed during plugin preparation. Stage again.");
                byte[] inputBytes = JsonSerializer.SerializeToUtf8Bytes(inputs, Json);
                string inputsHash = ClusterDeploymentFiles.Hash(inputBytes);
                string archive = Path.Combine(work, "installation.tar");

                var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
                spec["memberLimit"] = ClusterConversionService.MemberLimit(effective);
                spec["administrators"] = JsonSerializer.SerializeToNode(ClusterConversionService.Administrators(effective), Json);
                spec["selectedConfigProfileId"] = effective.ConfigProfileId;
                spec["worldName"] = worldName;
                spec["messageOfTheDay"] = effective.RootSettings.MessageOfTheDay ?? "";
                spec["messageOfTheDayUrl"] = effective.RootSettings.MessageOfTheDayUrl ?? "";
                ClusterWorkshopModStager.AddToSpecification(spec, staged, patch);
                var canonical = exportedData["pluginConfigurations"]?.DeepClone() as JsonObject
                    ?? throw new InvalidDataException("Magnetar did not export plugin configuration.");
                PreservePluginValues(spec["pluginConfigurations"] as JsonObject, canonical);
                QuasarCommandAliases.ApplyToCanonical(canonical, effective);
                spec["pluginConfigurations"] = canonical;
                string json = spec.ToJsonString();
                var transfer = Guid.NewGuid();
                var preparationHosts = new List<ClusterPreparationHost>();
                OperationStageProgress.Report(progress, 3, 5, "Transferring deployment files to the hosts…");
                foreach (var old in request.Hosts)
                {
                    var active = Endpoint(activeDeployment, old);
                    var target = cluster.Clone();
                    target.HostCommandUrl = active.CommandUrl;
                    target.HostCommandTokenEnvironmentVariable = active.TokenEnvironmentVariable;
                    var installation = await TransferInstallationAsync(hosts, target, old.HostId, request.InputsSha256,
                        transfer, inputBytes, inputsHash, archive, token, progress);
                    string previousModsHash = Path.GetFileName(old.ModDirectory) ?? "";
                    var previousMods = await hosts.GetModInputsAsync(target, previousModsHash, token);
                    string modHash = await ClusterWorldFiles.PackAsync(mods, modArchive, token, requireCheckpoint: false, previous: previousMods);
                    progress?.Report($"Transferring {new FileInfo(modArchive).Length / 1048576d:N1} MiB of changed mod files to {old.HostId}...");
                    var payload = await hosts.TransferConversionInputAsync(target, transfer, "mods", modArchive, modHash, token,
                        previousMods is null ? null : previousModsHash);
                    if (installation.HostId != old.HostId || payload.HostId != old.HostId)
                        throw new InvalidDataException("Transfer returned another Host identity.");
                    preparationHosts.Add(old with { CommandUrl = active.CommandUrl,
                        TokenEnvironmentVariable = active.TokenEnvironmentVariable, InstallationDirectory = installation.Directory,
                        ModDirectory = payload.Directory,
                        ConfigurationDirectory = ConfigurationDirectory(old.ConfigurationDirectory, json, inputsHash) });
                }
                request = request with { InputsSha256 = inputsHash, SpecificationJson = json, Hosts = preparationHosts.ToArray() };
                await catalog.SelectDependenciesAsync(clusterId,
                    new(candidate.ManifestSha256, cluster.PackageSelection.Revision, cluster.DependencyManifestSha256), token);
                cluster = catalog.GetCluster(clusterId)!;
                OperationStageProgress.Report(progress, 4, 5, "Preparing and validating the combined deployment on every Host...");
                var result = await deployments.PrepareAsync(clusterId, request, Guid.NewGuid().ToString("N"), actor, token);
                if (result.State == ClusterOperationState.Succeeded)
                {
                    var deployment = result.Result!.Value.Deserialize<ClusterDeploymentRequest>(Json)
                        ?? throw new InvalidDataException("Host preparation returned no deployment.");
                    OperationStageProgress.Report(progress, 5, 5, "Recording the prepared deployment…");
                    // Recorded also when refused: it holds the earlier staged changes for the next staging. Its profile
                    // hash keeps it from activating, and the queue stays for that staging.
                    bool unchanged = profiles.GetProfile(profileId) is { } latest && ProfileHash(latest) == selectedHash;
                    await catalog.RecordSelectedReleasePreparationAsync(cluster, deployment, token, selected.ConfigProfileId, selectedHash,
                        preparedContentUpdates: unchanged ? queued : null);
                    if (!unchanged)
                        throw new InvalidOperationException("The selected profile changed during preparation. Stage it again.");
                }
                return result;
            }
            finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
        }, token);

    /// <summary>
    /// The Magnetar to freeze with plugins exported by the Magnetar whose PluginSdk hashes to
    /// <paramref name="exporterSdkSha256"/>: the snapshot's own when it is that Magnetar. After managed
    /// Magnetar updated itself the installed one is the exporter, and it replaces the snapshot's when
    /// both it and the cluster release declare a PluginSdk contract and its contract satisfies the release's.
    /// </summary>
    /// <summary>SE-2154: Magnetar's export compiles every plugin again, and two builds of the same source differ in their
    /// bytes. An exported plugin built from the same pinned GitHub commit as the frozen one, by the frozen Magnetar, with
    /// every file but its assemblies unchanged, keeps the frozen build. Otherwise staging a mod update would change every
    /// plugin and the installation with it, and a roll could not carry the update.
    /// SE-2429: a dev-folder build keeps the build the cluster runs (<paramref name="running"/>, the active deployment's
    /// snapshot) on the same terms: its metadata names the commit, and Magnetar exports a dev folder only from a clean
    /// checkout, so the same commit is the same source. A new commit, or no active deployment, takes the new build.</summary>
    internal static void KeepFrozenBuilds(string exported, IReadOnlyDictionary<string, string> frozen, string? exporterSdk,
        IReadOnlyDictionary<string, string>? running = null)
    {
        bool Fits(IReadOnlyDictionary<string, string>? sources) => sources is not null && exporterSdk is not null
            && File.Exists(Path.Combine(sources["Magnetar"], PluginSdkPath))
            && ClusterDeploymentFiles.Hash(File.ReadAllBytes(Path.Combine(sources["Magnetar"], PluginSdkPath))) == exporterSdk;
        IReadOnlyDictionary<string, string>? hub = Fits(frozen) ? frozen : null, dev = Fits(running) ? running : null;
        var devIds = (JsonNode.Parse(File.ReadAllText(Path.Combine(exported, "preparation.json")))?["plugins"]?.AsArray() ?? [])
            .Where(plugin => plugin?["source"]?.GetValue<string>() == "dev-folder")
            .Select(plugin => plugin!["id"]?.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string common = Path.Combine(exported, "CommonPlugins");
        var folders = (Directory.Exists(common) ? Directory.GetDirectories(common) : [])
            .Select(folder => (folder, Path.Combine("CommonPlugins", Path.GetFileName(folder))))
            .Append((Path.Combine(exported, "DirectTransport"), "DirectTransport"));
        foreach (var (folder, relative) in folders)
        {
            var from = devIds.Contains(PluginId(folder)) ? dev : hub;
            if (from is null) continue;
            string old = relative == "DirectTransport" ? from["DirectTransport"]
                : Path.Combine(from["CommonPlugins"], Path.GetFileName(folder));
            if (!SameSource(folder, old)) continue;
            Directory.Delete(folder, true);
            foreach (string file in Directory.EnumerateFiles(old, "*", SearchOption.AllDirectories))
            {
                string copy = Path.Combine(folder, Path.GetRelativePath(old, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
        }
    }

    private static string? PluginId(string folder)
    {
        string metadata = Path.Combine(folder, "source-metadata.xml");
        return File.Exists(metadata) ? XDocument.Load(metadata).Root?.Element("Id")?.Value : null;
    }

    private static bool SameSource(string exported, string frozen)
    {
        string metadata = Path.Combine(exported, "source-metadata.xml");
        if (!Directory.Exists(exported) || !Directory.Exists(frozen) || !File.Exists(metadata)) return false;
        var root = XDocument.Load(metadata).Root;
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        if (root?.Attribute(xsi + "type")?.Value != "GitHubPlugin" || string.IsNullOrWhiteSpace(root.Element("Commit")?.Value))
            return false;
        string[] Files(string directory) => [.. Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(directory, file)).Order(StringComparer.Ordinal)];
        string[] names = Files(exported);
        return names.SequenceEqual(Files(frozen)) && names
            .Where(name => !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
            .All(name => File.ReadAllBytes(Path.Combine(exported, name)).AsSpan()
                .SequenceEqual(File.ReadAllBytes(Path.Combine(frozen, name))));
    }

    internal static string ExportingMagnetar(string package, string snapshotMagnetar, string installedMagnetar,
        string? exporterSdkSha256)
    {
        static string SdkHash(string magnetar) => ClusterDeploymentFiles.Hash(File.ReadAllBytes(Path.Combine(magnetar, PluginSdkPath)));
        if (exporterSdkSha256 == SdkHash(snapshotMagnetar)) return snapshotMagnetar;
        const string different = "Magnetar's plugin exporter and the selected dependency snapshot use different PluginSdk builds.";
        if (exporterSdkSha256 != SdkHash(installedMagnetar))
            throw new InvalidOperationException(different + " Magnetar changed during plugin preparation. Stage again.");
        string sdk = Path.Combine(installedMagnetar, PluginSdkPath);
        if (ClusterDeploymentFiles.GetPluginSdkPin(package).Contract is null || PluginSdkContract.Read(sdk) is null)
            throw new InvalidOperationException(different + " Stage a matching release first.");
        if (ClusterDeploymentFiles.PluginSdkMismatch(package, sdk) is { } mismatch)
            throw new InvalidOperationException($"{different} The installed Magnetar cannot replace the snapshot's: {mismatch}");
        return installedMagnetar;
    }

    internal static void ValidateQueuedMods(ClusterContentUpdateQueue queued, IReadOnlyList<QuasarModSelection> mods,
        IReadOnlyDictionary<long, WorkshopUpdateObservation> observations)
    {
        foreach (var target in queued.Items)
        {
            if (target.Kind == "plugin") continue;
            if (target.Kind != "mod" || !long.TryParse(target.Id, out long id)
                || !mods.Any(m => m.WorkshopId == id)
                || !observations.TryGetValue(id, out var observed) || observed.Error is not null
                || observed.UpdatedTimestamp?.ToString(System.Globalization.CultureInfo.InvariantCulture) != target.TargetVersion)
                throw new InvalidOperationException($"Queued content {target.Name} is unavailable or changed. Check and queue content updates again before staging.");
        }
    }

    internal static void ValidateQueuedPlugins(ClusterContentUpdateQueue queued, JsonObject exported)
    {
        foreach (var target in queued.Items.Where(t => t.Kind == "plugin"))
        {
            var plugin = (exported["plugins"] as JsonArray)?.OfType<JsonObject>()
                .SingleOrDefault(p => p["id"]?.GetValue<string>() == target.Id);
            if (!ClusterPackageService.IsHash(target.TargetVersion, 40)
                || !string.Equals(plugin?["commit"]?.GetValue<string>(), target.TargetVersion, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Exported plugin {target.Name} does not match its queued commit. Check the selected profile version and queue content updates again.");
        }
    }

    internal static string ProfileHash(QuasarConfigProfile profile)
    {
        // The cluster mark is not profile content. Hashing without it keeps the hashes of updates staged before a
        // profile was marked, and of every profile saved before the mark existed (an unmarked profile omits it).
        if (profile.ClusterProfile)
        {
            profile = JsonSerializer.Deserialize<QuasarConfigProfile>(JsonSerializer.SerializeToUtf8Bytes(profile, Json), Json)!;
            profile.ClusterProfile = false;
        }
        return ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(profile, Json));
    }

    internal static bool MatchesPreparedProfile(QuasarConfigProfile profile, string hash)
    {
        if (ProfileHash(profile) == hash) return true;
        // A pre-migration candidate already staged this exact companion at the end of the list.
        if (!profile.ClusterProfile || profile.Mods.LastOrDefault() is not
            { WorkshopId: QuasarClusterProfileRules.MagnetarModId, DisplayName: "MagnetarMod", IsDependency: false }) return false;
        var legacy = JsonSerializer.Deserialize<QuasarConfigProfile>(JsonSerializer.SerializeToUtf8Bytes(profile, Json), Json)!;
        legacy.Mods.RemoveAt(legacy.Mods.Count - 1);
        return ProfileHash(legacy) == hash;
    }

    internal static bool RequiresProfileMigration(ClusterDefinition cluster, string revision)
    {
        if (cluster.Preparation is not { } preparation
            || ClusterDependencyService.DeploymentRevision(preparation) != revision) return false;
        using var spec = JsonDocument.Parse(preparation.SpecificationJson);
        return spec.RootElement.TryGetProperty("profileSettingsXml", out _)
            || spec.RootElement.TryGetProperty("modFiles", out _);
    }

    internal static void EnsureCompatibleProfileSelection(QuasarConfigProfile current, QuasarConfigProfile selected)
    {
        ClusterConversionService.ValidateAdmission(selected);
        static JsonObject Settings(object value) => JsonSerializer.SerializeToNode(value, Json)!.AsObject();
        var currentRoot = Settings(current.RootSettings);
        var selectedRoot = Settings(selected.RootSettings);
        currentRoot.Remove("administrators");
        selectedRoot.Remove("administrators");
        if (!JsonNode.DeepEquals(currentRoot, selectedRoot))
            throw new InvalidOperationException("Cluster network and dedicated-server root settings cannot change through a preserved-world profile update. Change session settings, administrators, mods or plugins instead.");
    }

    private static void PreservePluginValues(JsonObject? previous, JsonObject canonical)
    {
        if (previous is null) return;
        foreach (var (id, plugin) in canonical)
        {
            if (plugin is not JsonObject next || previous[id] is not JsonObject old) continue;
            static IEnumerable<JsonObject> Configs(JsonObject value) => value["configurations"] is JsonArray array
                ? array.OfType<JsonObject>() : [value];
            foreach (var config in Configs(next))
            {
                string? type = config["configType"]?.GetValue<string>();
                var saved = Configs(old).FirstOrDefault(c => c["configType"]?.GetValue<string>() == type);
                if (saved?["configuration"]?["values"] is JsonObject values && config["configuration"] is JsonObject target
                    && saved["configuration"]?["schema"] is JsonNode oldSchema && target["schema"] is JsonNode newSchema
                    && JsonNode.DeepEquals(oldSchema, newSchema))
                    target["values"] = values.DeepClone();
            }
        }
    }

    public Task<ClusterOperation> StagePluginConfigurationAsync(string clusterId, string pluginId,
        string configType, string values, string actor, CancellationToken token) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                throw new InvalidOperationException(cluster.BusyMessage("changing configuration"));
            var request = BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup before changing plugin configuration.");
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            if (ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)) != request.InputsSha256)
                throw new InvalidOperationException("Stage the selected release before changing its plugin configuration.");
            var spec = JsonNode.Parse(request.SpecificationJson)!;
            SetPluginValues(spec, pluginId, configType, values);
            return await PrepareSpecificationAsync(cluster, request, spec, actor, token);
        }, token);

    /// <summary>Stages a deployment with <paramref name="hotSpares"/> hot spares. A spare is an extra regular slot of
    /// the approved inventory, so the change takes a new preparation and applies through the stopped-fleet update.</summary>
    public Task<ClusterOperation> StageHotSparesAsync(string clusterId, int hotSpares, string actor, CancellationToken token) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                throw new InvalidOperationException(cluster.BusyMessage("changing hot spares"));
            var request = BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup before changing hot spares.");
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            if (ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)) != request.InputsSha256)
                throw new InvalidOperationException("Stage the selected release before changing hot spares.");
            if (hotSpares > 0) ClusterDeploymentFiles.RequireHotSpares(inputs.PackageDirectory);
            var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
            SetHotSpares(spec, hotSpares);
            return await PrepareSpecificationAsync(cluster, request, spec, actor, token);
        }, token);

    /// <summary>SE-2198: stages the cluster's region layout (null: one region). Its hosts stay; which of them runs a region
    /// relay, the reserves and the link settings change, and apply through the stopped-fleet update like any other
    /// deployment change, which also updates every relay in the same rollout.</summary>
    public Task<ClusterOperation> StageRegionsAsync(string clusterId, ClusterRegionPlan? plan, string actor, CancellationToken token) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                throw new InvalidOperationException(cluster.BusyMessage("changing regions"));
            var request = BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup before changing regions.");
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            if (ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)) != request.InputsSha256)
                throw new InvalidOperationException("Stage the selected release before changing regions.");
            if (plan is not null) ClusterDeploymentFiles.RequireRegions(inputs.PackageDirectory);
            var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
            try { ClusterRegions.Apply(spec, plan); }
            catch (InvalidDataException error) { throw new InvalidOperationException(error.Message); }
            // A region relay with a Steam entry logs on from its own host, which needs the Steam client library.
            string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
            foreach (var relay in plan?.Hosts.Where(h => h.HostId != gatewayHost && h.Relay is not null) ?? [])
            {
                var host = request.Hosts.Single(h => h.HostId == relay.HostId);
                var target = cluster.Clone();
                target.HostCommandUrl = host.CommandUrl;
                target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
                if ((await hosts.GetStatusAsync(target, token)).Data.Relays is null)
                    throw new InvalidOperationException($"The Host executor on {relay.HostId} cannot run a region relay. Update Quasar.Host there.");
                if (relay.Relay!.SteamPort is not null)
                    await ClusterSteamClientLibrary.ProvisionAsync(hosts, target, ClusterTestFrontend.FromEnvironment(), logger, token);
            }
            return await PrepareSpecificationAsync(cluster, request, spec, actor, token);
        }, token);

    /// <summary>SE-2155: stages a deployment with or without the warm standby World Authority, a second World Authority
    /// slot. Like a hot spare it changes the approved inventory, so it applies through the stopped-fleet update; from
    /// then on a roll restarts the standby on the candidate and the Gateway's swap moves the World Authority to it.</summary>
    public Task<ClusterOperation> StageStandbyWorldAuthorityAsync(string clusterId, bool standby, string actor,
        CancellationToken token) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                throw new InvalidOperationException(cluster.BusyMessage("changing the standby World Authority"));
            var request = BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup before changing the standby World Authority.");
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            if (ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)) != request.InputsSha256)
                throw new InvalidOperationException("Stage the selected release before changing the standby World Authority.");
            if (standby) ClusterDeploymentFiles.RequireStandbyWorldAuthority(inputs.PackageDirectory);
            var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
            SetStandbyWorldAuthority(spec, standby);
            return await PrepareSpecificationAsync(cluster, request, spec, actor, token);
        }, token);

    internal const string StandbySlot = "world-authority-standby";

    /// <summary>Adds the standby World Authority slot next to the World Authority's, on the same host with the next free
    /// backend port above the World Authority's and the next free control port below its own (setup reserves the ports
    /// up to the World Authority's control port), and the next catalog slot; or removes it. Both World Authority slots start parked and the first to ask is
    /// promoted, so which one serves changes with every swap; a removed standby slot takes its mod Storage with it when it
    /// was the one that served last.</summary>
    internal static void SetStandbyWorldAuthority(JsonObject specification, bool standby)
    {
        var nodes = specification["nodes"]!.AsArray();
        var authorities = nodes.Where(n => n!["role"]!.GetValue<string>() == "WA").ToArray();
        if (authorities.Length == 2 == standby)
            throw new InvalidOperationException(standby ? "The cluster already has a standby World Authority."
                : "The cluster has no standby World Authority.");
        if (!standby)
        {
            nodes.Remove(authorities.SingleOrDefault(n => n!["slotKey"]!.GetValue<string>() == StandbySlot)
                ?? throw new InvalidOperationException("This cluster's standby World Authority was not added by Quasar."));
            return;
        }
        var authority = authorities.Single()!;
        string host = HostOf(authority);
        var used = nodes.Where(n => HostOf(n!) == host)
            .SelectMany(n => new[] { n!["backend"]!.GetValue<string>(), n["control"]!.GetValue<string>() })
            .Select(IPEndPoint.Parse).ToHashSet();
        IPEndPoint Next(IPEndPoint endpoint, int step)
        {
            var next = new IPEndPoint(endpoint.Address, endpoint.Port + step);
            while (used.Contains(next)) next = new IPEndPoint(next.Address, next.Port + step);
            used.Add(next);
            return next;
        }
        var slot = authority.DeepClone().AsObject();
        slot["slotKey"] = StandbySlot;
        slot["nodeId"] = StandbySlot;
        slot["catalogSlot"] = nodes.Max(n => n!["catalogSlot"]!.GetValue<int>()) + 1;
        slot["backend"] = Next(IPEndPoint.Parse(authority["backend"]!.GetValue<string>()), 1).ToString();
        slot["control"] = Next(IPEndPoint.Parse(authority["control"]!.GetValue<string>()), -1).ToString();
        nodes.Insert(nodes.IndexOf(authority) + 1, slot);
    }

    /// <summary>Stages a deployment with <paramref name="regularNodes"/> regular nodes on <paramref name="hostId"/> (the
    /// only host when null), keeping the world. Like a hot spare change it applies through the stopped-fleet update, and
    /// the Gateway's balancer moves partitions onto new nodes once they serve.</summary>
    public Task<ClusterOperation> StageRegularNodesAsync(string clusterId, string? hostId, int regularNodes, string actor,
        CancellationToken token) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                throw new InvalidOperationException(cluster.BusyMessage("changing regular nodes"));
            var request = BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup before changing regular nodes.");
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            if (ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)) != request.InputsSha256)
                throw new InvalidOperationException("Stage the selected release before changing regular nodes.");
            var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
            SetRegularNodes(spec, string.IsNullOrWhiteSpace(hostId) ? null : hostId.Trim(), regularNodes);
            return await PrepareSpecificationAsync(cluster, request, spec, actor, token);
        }, token);

    /// <summary>Stages a deployment with new in-game server and world names, the cluster's identity unchanged. Applies
    /// through the stopped-fleet update like any other preparation; a blank name stays as it is. The names stay staged
    /// until the next activation, whatever is selected or staged before it.</summary>
    public Task<ClusterOperation> StageNamesAsync(string clusterId, string? serverName, string? worldName, string actor,
        CancellationToken token) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                throw new InvalidOperationException(cluster.BusyMessage("renaming"));
            if (string.IsNullOrWhiteSpace(serverName) && string.IsNullOrWhiteSpace(worldName))
                throw new ArgumentException("Give a server name, a world name or both.");
            var request = BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup before renaming.");
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            if (ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)) != request.InputsSha256)
                throw new InvalidOperationException("Stage the selected release before renaming.");
            var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
            string? server = string.IsNullOrWhiteSpace(serverName) ? null : serverName.Trim();
            string? world = string.IsNullOrWhiteSpace(worldName) ? null : worldName.Trim();
            SetNames(spec, server, world);
            return await PrepareSpecificationAsync(cluster, request, spec, actor, token,
                new(server ?? cluster.StagedNames?.ServerName, world ?? cluster.StagedNames?.WorldName));
        }, token);

    /// <summary>Sets the names in a specification, including the world's SessionName in its profile patch. A specification
    /// from before profile patches has none, so its world keeps the old name until the profile is staged.</summary>
    internal static void SetNames(JsonObject specification, string? serverName, string? worldName)
    {
        if (serverName is not null) specification["serverName"] = serverName;
        if (worldName is null) return;
        specification["worldName"] = worldName;
        if (specification["profileSettingsXml"]?.GetValue<string>() is { } patch)
            specification["profileSettingsXml"] = ClusterWorkshopModStager.RenameProfileSettingsXml(patch, worldName);
    }

    internal const int MaxWorldFiles = 1000;
    internal const long MaxWorldFileBytes = 16L * 1024 * 1024;

    /// <summary>The world seed's <c>Storage/</c> files (mod world storage) the next re-prepare builds on: path to SHA-256.</summary>
    public IReadOnlyDictionary<string, string> GetWorldFiles(string clusterId)
    {
        var cluster = catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
        var request = BasePreparation(cluster) ?? throw new InvalidOperationException("The cluster has no saved preparation.");
        return SeedPins(JsonNode.Parse(request.SpecificationJson)!.AsObject())
            .Where(p => p.Key.StartsWith("Storage/", StringComparison.Ordinal))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Stages world <c>Storage/</c> files, for example a mod's configuration (MES), as a new revision of the cluster's
    /// world seed (#1313). Each Host receives only the changed files on top of its copy of the seed. The managed update
    /// that activates the candidate copies the files whose seed pins changed into the Gateway's world and every node's
    /// preserved world; later updates keep the seed, so they carry the files without copying them again.
    /// </summary>
    public Task<ClusterOperation> StageWorldFilesAsync(string clusterId, IReadOnlyDictionary<string, byte[]> files,
        string actor, CancellationToken token) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                throw new InvalidOperationException(cluster.BusyMessage("changing world files"));
            ValidateWorldFiles(files);
            var request = BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup before changing world files.");
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            if (ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)) != request.InputsSha256)
                throw new InvalidOperationException("Stage the selected release before changing world files.");
            var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
            var seed = SeedPins(spec);
            if (files.All(f => seed.TryGetValue(f.Key, out var pin) && pin == ClusterDeploymentFiles.Hash(f.Value)))
                throw new InvalidOperationException("The world already has these files.");
            string work = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterUpdates", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            ClusterWorldFiles.Private(work);
            try
            {
                var transfer = Guid.NewGuid();
                var preparationHosts = new List<ClusterPreparationHost>();
                string? worldHash = null;
                foreach (var old in request.Hosts)
                {
                    var active = Endpoint(cluster.ActiveDeployment, old);
                    var target = cluster.Clone();
                    target.HostCommandUrl = active.CommandUrl;
                    target.HostCommandTokenEnvironmentVariable = active.TokenEnvironmentVariable;
                    string previousHash = Path.GetFileName(old.WorldDirectory);
                    var previous = await hosts.GetWorldInputsAsync(target, previousHash, token)
                        ?? throw new InvalidOperationException($"Host {old.HostId} cannot update world files: update its Host executor first.");
                    if (previous.Count != seed.Count || previous.Any(p => !seed.TryGetValue(p.Key, out var pin) || pin != p.Value.Sha256))
                        throw new InvalidDataException($"Host {old.HostId}'s world seed differs from the saved preparation.");
                    string archive = Path.Combine(work, "world.tar");
                    string hash = await ClusterWorldFiles.PackOverlayAsync(previous, files, archive, token);
                    if (worldHash is not null && hash != worldHash) throw new InvalidDataException("Hosts hold different world seeds.");
                    worldHash = hash;
                    var payload = await hosts.TransferConversionInputAsync(target, transfer, "world", archive, hash, token, previousHash);
                    if (payload.HostId != old.HostId) throw new InvalidDataException("Transfer returned another Host identity.");
                    preparationHosts.Add(old with { WorldDirectory = payload.Directory });
                }
                foreach (var (name, bytes) in files) seed[name] = ClusterDeploymentFiles.Hash(bytes);
                spec["worldFiles"] = JsonSerializer.SerializeToNode(seed, Json);
                return await PrepareSpecificationAsync(cluster, request with { Hosts = preparationHosts.ToArray() }, spec, actor, token);
            }
            finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
        }, token);

    private static SortedDictionary<string, string> SeedPins(JsonObject spec) =>
        new(spec["worldFiles"]?.Deserialize<Dictionary<string, string>>(Json)
            ?? throw new InvalidDataException("The saved preparation has no world seed pins."), StringComparer.Ordinal);

    /// <summary>World files must be mod world storage, <c>Storage/&lt;mod folder&gt;/...</c>: the seed's checkpoint and
    /// sectors are the world itself, and session settings and mods come from the profile.</summary>
    internal static void ValidateWorldFiles(IReadOnlyDictionary<string, byte[]> files)
    {
        if (files.Count is 0 or > MaxWorldFiles)
            throw new ArgumentException($"Choose 1 to {MaxWorldFiles} world files.");
        if (files.Values.Sum(f => (long)f.Length) > MaxWorldFileBytes)
            throw new ArgumentException($"World files exceed {MaxWorldFileBytes / 1048576} MiB.");
        foreach (string name in files.Keys)
        {
            var parts = name.Split('/');
            if (parts.Length < 3 || parts[0] != "Storage" || name.Contains('\\') || name.Contains(':')
                || parts.Any(p => p is "" or "." or ".." || p.Any(char.IsControl)))
                throw new ArgumentException("World files must be under Storage/<mod folder>/: " + name);
        }
    }

    /// <summary>
    /// Adds or removes spare slots until <paramref name="specification"/> has <paramref name="count"/> hot spares, placed
    /// the way setup places them. Quasar names a host's slots <c>host-node-i</c> on consecutive ports, the spares after the
    /// regular nodes; a removed spare is the last slot of its host, and a new one takes the next slot and catalog slot.
    /// </summary>
    internal static void SetHotSpares(JsonObject specification, int count)
    {
        var nodes = specification["nodes"]!.AsArray();
        var regular = specification["hosts"]!.AsArray().Select(h => h!["id"]!.GetValue<string>())
            .Select(host => (host, nodes.Count(n => HostOf(n!) == host && n!["role"]!.GetValue<string>() == "regular" && !Spare(n)))).ToArray();
        int current = nodes.Count(n => Spare(n!));
        if (count == current) throw new InvalidOperationException($"The cluster already has {count} hot spare(s).");
        var wanted = ClusterConversionService.PlaceHotSpares(regular, specification["gatewayHost"]!.GetValue<string>(), count);
        if (count < 0 || wanted.Values.Sum() != count)
            throw new InvalidDataException("Choose 0 or more hot spares that fit next to the regular nodes, 32 nodes per host machine.");
        int catalogSlot = nodes.Max(n => n!["catalogSlot"]!.GetValue<int>());
        foreach (var (host, regularNodes) in regular)
        {
            int spares = nodes.Count(n => HostOf(n!) == host && Spare(n!));
            var slots = QuasarSlots(nodes, host, regularNodes, spares);
            for (int i = regularNodes + spares - 1; i >= regularNodes + wanted[host]; i--) nodes.Remove(slots[i]);
            for (int i = regularNodes + spares; i < regularNodes + wanted[host]; i++)
            {
                var slot = NewSlot(slots[0], host, i, ++catalogSlot);
                slot["spare"] = true;
                nodes.Insert(nodes.IndexOf(slots[^1]) + 1, slot);
                slots.Add(slot);
            }
        }
    }

    /// <summary>
    /// Gives <paramref name="hostId"/> (the only host when null) <paramref name="count"/> regular nodes and keeps its hot
    /// spares, laid out the way setup lays them out: slots <c>host-node-0</c> to <c>count-1</c> serve, the next ones are
    /// the spares. Existing slots keep their ids, ports and catalog slots, so a slot can turn from spare to regular or
    /// back; new slots take the next ports and catalog slots, and the host's last slots are the ones removed. Spares keep
    /// catalog slots after every serving node's, which the cluster's preparation requires, so a spare whose number would
    /// come too early gets a new one. The stopped-fleet update that applies it ends every node cleanly first, and the
    /// saves of a removed slot are served by a live node of the same host (cluster #1210).
    /// </summary>
    internal static void SetRegularNodes(JsonObject specification, string? hostId, int count)
    {
        var nodes = specification["nodes"]!.AsArray();
        var hosts = specification["hosts"]!.AsArray().Select(h => h!["id"]!.GetValue<string>()).ToArray();
        string host = hostId ?? (hosts.Length == 1 ? hosts[0]
            : throw new ArgumentException("This cluster has more than one host machine: name the host whose regular nodes change."));
        if (!hosts.Contains(host)) throw new ArgumentException($"The cluster has no host machine {host}.");
        int regularNodes = nodes.Count(n => HostOf(n!) == host && n!["role"]!.GetValue<string>() == "regular" && !Spare(n));
        int spares = nodes.Count(n => HostOf(n!) == host && Spare(n!));
        if (count == regularNodes) throw new InvalidOperationException($"Host {host} already has {count} regular node(s).");
        if (count < 1 || count + spares > 32)
            throw new InvalidDataException($"Choose 1 or more regular nodes that fit next to the {spares} hot spare(s), 32 nodes per host machine.");
        var slots = QuasarSlots(nodes, host, regularNodes, spares);
        if (slots.Count == 0)
            throw new InvalidOperationException("This cluster's nodes were not laid out by Quasar's setup, so its node counts cannot be changed here.");
        int total = count + spares, catalogSlot = nodes.Max(n => n!["catalogSlot"]!.GetValue<int>());
        for (int i = slots.Count - 1; i >= total; i--) { nodes.Remove(slots[i]); slots.RemoveAt(i); }
        for (int i = slots.Count; i < total; i++)
        {
            var slot = NewSlot(slots[0], host, i, ++catalogSlot);
            nodes.Insert(nodes.IndexOf(slots[^1]) + 1, slot);
            slots.Add(slot);
        }
        for (int i = 0; i < total; i++)
            if (i < count) slots[i].AsObject().Remove("spare"); else slots[i]["spare"] = true;
        int lastServing = nodes.Where(n => n!["role"]!.GetValue<string>() == "regular" && !Spare(n!)).Max(n => n!["catalogSlot"]!.GetValue<int>());
        if (nodes.Where(n => Spare(n!)).Any(n => n!["catalogSlot"]!.GetValue<int>() < lastServing))
            foreach (var spare in nodes.Where(n => Spare(n!)).ToArray()) spare!["catalogSlot"] = ++catalogSlot;
    }

    private static bool Spare(JsonNode node) => node["spare"]?.GetValue<bool>() == true;
    private static string HostOf(JsonNode node) => node["host"]!.GetValue<string>();

    /// <summary>The host's <c>host-node-i</c> slots in order, checked to be laid out by setup: the regular nodes first,
    /// then the spares.</summary>
    private static List<JsonNode> QuasarSlots(JsonArray nodes, string host, int regularNodes, int spares)
    {
        var slots = new List<JsonNode>();
        for (int i = 0; i < regularNodes + spares; i++)
        {
            var slot = nodes.SingleOrDefault(n => n!["slotKey"]!.GetValue<string>() == $"{host}-node-{i}" && HostOf(n) == host);
            if (slot is null || Spare(slot) != i >= regularNodes)
                throw new InvalidOperationException("This cluster's nodes were not laid out by Quasar's setup, so its node counts cannot be changed here.");
            slots.Add(slot);
        }
        return slots;
    }

    /// <summary>A new regular slot <c>host-node-i</c> on the ports of slot 0 plus <paramref name="index"/>.</summary>
    private static JsonObject NewSlot(JsonNode first, string host, int index, int catalogSlot)
    {
        var backend = System.Net.IPEndPoint.Parse(first["backend"]!.GetValue<string>());
        var control = System.Net.IPEndPoint.Parse(first["control"]!.GetValue<string>());
        return new JsonObject { ["slotKey"] = $"{host}-node-{index}", ["nodeId"] = $"{host}-node-{index}",
            ["host"] = host, ["role"] = "regular", ["catalogSlot"] = catalogSlot,
            ["backend"] = new System.Net.IPEndPoint(backend.Address, backend.Port + index).ToString(),
            ["control"] = new System.Net.IPEndPoint(control.Address, control.Port + index).ToString() };
    }

    internal async Task<ClusterOperation> PrepareSpecificationAsync(ClusterDefinition cluster, ClusterPreparationRequest request,
        JsonNode spec, string actor, CancellationToken token, ClusterStagedNames? stagedNames = null)
    {
        string json = spec.ToJsonString();
        request = request with { SpecificationJson = json, Hosts = request.Hosts.Select(h => h with {
            ConfigurationDirectory = ConfigurationDirectory(h.ConfigurationDirectory, json, request.InputsSha256) }).ToArray() };
        var result = await deployments.PrepareAsync(cluster.UniqueName, request, Guid.NewGuid().ToString("N"), actor, token);
        if (result.State == ClusterOperationState.Succeeded)
        {
            var deployment = result.Result!.Value.Deserialize<ClusterDeploymentRequest>(Json)
                ?? throw new InvalidDataException("Host preparation returned no deployment.");
            await catalog.RecordSelectedReleasePreparationAsync(cluster, deployment, token,
                cluster.PreparedProfile?.ProfileId, cluster.PreparedProfile?.ProfileSha256, stagedNames: stagedNames);
        }
        return result;
    }

    /// <summary>
    /// The generated configuration directory next to <paramref name="current"/> for a specification and installation
    /// inputs, keyed like the deployment revision: SHA-256 of the specification's hash plus the inputs hash. Keying on the
    /// specification alone gave a rebuilt dev-folder plugin (new inputs, same specification) the active deployment's
    /// directory, which the Host refuses to overwrite (#1359).
    /// </summary>
    internal static string ConfigurationDirectory(string current, string specificationJson, string inputsSha256) =>
        Path.Combine(Path.GetDirectoryName(current)!, "config-" + ClusterDeploymentFiles.Hash(System.Text.Encoding.UTF8.GetBytes(
            ClusterDeploymentFiles.Hash(System.Text.Encoding.UTF8.GetBytes(specificationJson)) + inputsSha256)));

    internal static void SetPluginValues(System.Text.Json.Nodes.JsonNode specification, string pluginId, string configType, string values)
    {
        var plugin = specification["pluginConfigurations"]?[pluginId]
            ?? throw new InvalidDataException($"The saved preparation has no configuration for plugin {pluginId}.");
        var config = plugin["configurations"] is System.Text.Json.Nodes.JsonArray configs
            ? configs.SingleOrDefault(c => c?["configType"]?.GetValue<string>() == configType)
                ?? throw new InvalidDataException($"Plugin {pluginId} has no configuration of type {configType}.") : plugin;
        config["configuration"]!["values"] = JsonNode.Parse(values) as JsonObject
            ?? throw new InvalidDataException("Plugin settings must be a JSON object.");
    }

    /// <summary>
    /// The preparation a re-prepare builds on. The saved <see cref="ClusterDefinition.Preparation"/> is whatever was
    /// prepared last, so it can be a failed restore's backup specification or a rolled-back update's. It is the base
    /// only while it describes the active deployment or the change from Quasar's own staging, which a dependency or
    /// package selection or a failed staging doesn't discard; otherwise the active
    /// deployment's recorded preparation is, and the switch is reported with any frontend it keeps. Staged names apply
    /// to either.
    /// </summary>
    internal ClusterPreparationRequest? BasePreparation(ClusterDefinition cluster, IProgress<string>? progress = null) =>
        WithStagedNames(UnnamedBasePreparation(cluster, progress), cluster.StagedNames);

    private static ClusterPreparationRequest? WithStagedNames(ClusterPreparationRequest? request, ClusterStagedNames? names)
    {
        if (request is null || names is null) return request;
        var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
        if ((names.ServerName is null || spec["serverName"]?.GetValue<string>() == names.ServerName)
            && (names.WorldName is null || spec["worldName"]?.GetValue<string>() == names.WorldName)) return request;
        SetNames(spec, names.ServerName, names.WorldName);
        return request with { SpecificationJson = spec.ToJsonString() };
    }

    private ClusterPreparationRequest? UnnamedBasePreparation(ClusterDefinition cluster, IProgress<string>? progress)
    {
        var saved = cluster.Preparation;
        if (saved is null || cluster.ActiveDeployment?.Provenance?.Preparation is not { } active || saved == active) return saved;
        string revision = ClusterDependencyService.DeploymentRevision(saved);
        if (revision == cluster.ActiveDeployment.Revision || revision == cluster.StagedRevision
            // A catalog from before StagedRevision.
            || cluster.PreparedForSelectedRelease && revision == cluster.PreparedDeployment?.Revision) return saved;
        string message = $"The saved preparation (revision {revision[..Math.Min(8, revision.Length)]}) is not the active deployment's, "
            + "for example after a failed restore or a rollback. Building on the active deployment's preparation instead.";
        string frontends = string.Join(" ", FrontendDifferences(saved, active)
            .Select(d => $"{d.Name} stays {d.Active ?? "unset"} (the saved preparation had {d.Saved ?? "unset"})."));
        if (frontends.Length != 0) message += " " + frontends;
        logger.LogWarning("Cluster {Cluster}: {Message}", cluster.UniqueName, message);
        progress?.Report(message);
        return active;
    }

    internal static IEnumerable<(string Name, string? Saved, string? Active)> FrontendDifferences(
        ClusterPreparationRequest saved, ClusterPreparationRequest active)
    {
        var before = JsonNode.Parse(saved.SpecificationJson)!.AsObject();
        var after = JsonNode.Parse(active.SpecificationJson)!.AsObject();
        foreach (var (name, key) in new[] { ("Steam", "steamListen"), ("Direct Transport", "directListen") })
        {
            string? old = before[key]?.ToString(), current = after[key]?.ToString();
            if (old != current) yield return (name, old, current);
        }
    }

    /// <summary>
    /// <b>Stage latest release</b> for the UI and the API: selects the latest cluster release, freezes its dependencies
    /// and prepares every Host from the active deployment's world seed and topology. Freezing reuses the selected
    /// snapshot's DS, Magnetar, Direct Transport and common plugins when their PluginSdk and Space Engineers version
    /// satisfy the new release, so a cluster set up by guided setup needs no configured dependency sources.
    /// </summary>
    public async Task<ClusterOperation> StageLatestReleaseAsync(string clusterId, string actor, CancellationToken token,
        IProgress<string>? progress = null, bool mayEditConfigs = false)
    {
        using var storage = await ClusterStorageActivity.BeginAsync(token);
        var prior = catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
        EnsureMayStageProfileWithRelease(prior, mayEditConfigs);
        OperationStageProgress.Report(progress, 1, 7, "Checking and staging the latest cluster release...");
        var release = await packages.GetReleaseAsync(null, token);
        bool changingPackage = prior.PackageSelection?.Version != release.Version || prior.PackageSelection.Sha256 != release.Sha256;
        var reusable = changingPackage && prior.DependencyManifestSha256 is not null
            ? await dependencies.ReusableSourcesAsync(prior, token) : null;
        if (!await SelectReleaseAsync(clusterId, release, reusable, token)) reusable = null;
        if (catalog.GetCluster(clusterId)!.DependencyManifestSha256 is null)
        {
            OperationStageProgress.Report(progress, 2, 7, "Freezing the selected release's runtime dependencies...");
            await FreezeDependenciesAsync(clusterId, reusable, token);
        }
        return await PrepareAsync(clusterId, actor, token, OperationStageProgress.After(progress, 2), mayEditConfigs);
    }

    /// <summary>The profile a release staging stages with it: the staged profile, else the cluster's own when content
    /// is queued, else none.</summary>
    internal static string? ProfileToStageWithRelease(ClusterDefinition cluster) =>
        cluster.PreparedProfile?.ProfileId ?? (cluster.QueuedContentUpdates is not null ? cluster.ConfigProfileId : null);

    internal static void EnsureMayStageProfileWithRelease(ClusterDefinition cluster, bool mayEditConfigs)
    {
        if (!mayEditConfigs && ProfileToStageWithRelease(cluster) is not null)
            throw new InvalidOperationException(
                "Configuration editing permission is required to stage a release together with staged profile changes or queued content.");
    }

    /// <summary>Stages and selects <paramref name="release"/> (the latest one when null) unless it is selected already.
    /// Returns whether the <paramref name="reusable"/> snapshot sources fit its PluginSdk and Space Engineers version.</summary>
    public async Task<bool> SelectReleaseAsync(string clusterId, ClusterPackageRelease? release,
        Dictionary<string, string>? reusable, CancellationToken token, IProgress<string>? progress = null)
    {
        OperationStageProgress.Report(progress, 1, 3, "Checking the available release…");
        release ??= await packages.GetReleaseAsync(null, token);
        var cluster = catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
        if (cluster.PackageSelection is { } selected && selected.Version == release.Version && selected.Sha256 == release.Sha256)
            return reusable is not null;
        OperationStageProgress.Report(progress, 2, 3, "Staging and checking the release package…");
        var package = await packages.StageAsync(new(release.Version, release.Sha256), token);
        // The snapshot's server must also be the one the release was built for, else freeze the installed one (SE-1992).
        bool reuse = reusable is not null
            && ClusterDeploymentFiles.PluginSdkMismatch(package.PackagePath, Path.Combine(reusable["Magnetar"], PluginSdkPath)) is null
            && ClusterDeploymentFiles.GameVersionMismatch(package.PackagePath,
                SpaceEngineersGameVersion.Read(reusable["DedicatedServer/DedicatedServer64"])) is null;
        if (!reuse)
        {
            string installedSdk = Path.Combine(runtime.ResolveInstalledMagnetarInstallDirectory(), PluginSdkPath);
            if (ClusterDeploymentFiles.PluginSdkMismatch(package.PackagePath, installedSdk) is { } mismatch)
                throw new InvalidOperationException($"Cluster release {release.Version} cannot run on the installed Magnetar: {mismatch} A compatible Magnetar installation or existing dependency snapshot is required.");
            string installedServer = SpaceEngineersGameVersion.Read(runtime.ResolveInstalledDedicatedServer64Path());
            if (ClusterDeploymentFiles.GameVersionMismatch(package.PackagePath, installedServer) is { } game)
                throw new InvalidOperationException($"Cluster release {release.Version} cannot run on the installed Dedicated Server: {game}");
        }
        OperationStageProgress.Report(progress, 3, 3, "Saving the release selection…");
        await catalog.SelectPackageAsync(clusterId, cluster.PackageSelection?.Revision ?? 0, package,
            "release-" + Guid.NewGuid().ToString("N"), token);
        return reuse;
    }

    /// <summary>Freezes the selected release's dependencies from <paramref name="sources"/>, or from the configured
    /// dependency sources when null.</summary>
    public async Task FreezeDependenciesAsync(string clusterId, Dictionary<string, string>? sources, CancellationToken token, IProgress<string>? progress = null)
    {
        using var storage = await ClusterStorageActivity.BeginAsync(token);
        var cluster = catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
        OperationStageProgress.Report(progress, 1, 3, "Inspecting the selected dependencies…");
        var candidate = await dependencies.InspectAsync(cluster, sources, token);
        var request = new ClusterDependencyRequest(candidate.ManifestSha256, cluster.PackageSelection!.Revision, cluster.DependencyManifestSha256);
        OperationStageProgress.Report(progress, 2, 3, "Staging the dependency snapshot…");
        await dependencies.StageAsync(cluster, request, sources, token);
        OperationStageProgress.Report(progress, 3, 3, "Recording the frozen snapshot…");
        await catalog.SelectDependenciesAsync(clusterId, request, token);
    }

    public async Task<ClusterOperation> PrepareAsync(string clusterId, string actor, CancellationToken token,
        IProgress<string>? progress = null, bool mayEditConfigs = false)
    {
        using var storage = await ClusterStorageActivity.BeginAsync(token);
        var cluster = catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
        // A staged profile or queued content goes out with the release: the profile staging builds the selected
        // release with the profile's mods, plugins (exported by the release's Magnetar) and plugin configuration.
        EnsureMayStageProfileWithRelease(cluster, mayEditConfigs);
        if (ProfileToStageWithRelease(cluster) is { } profileId)
        {
            progress?.Report("Staging the configuration profile together with the selected release...");
            return await StageProfileSelectionAsync(clusterId, profileId, actor, token, progress);
        }
        var previous = BasePreparation(cluster, progress) ?? throw new InvalidOperationException("No saved preparation exists. Import a deployment request first.");
        if (cluster.ActiveDeployment is null || cluster.PackageSelection is null || cluster.DependencyManifestSha256 is null)
            throw new InvalidOperationException("Select a cluster package and freeze its dependencies first.");
        if (cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
            || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
            throw new InvalidOperationException(cluster.BusyMessage("staging a release"));
        // SE-2631: a staged host machine change carries its new hosts' endpoints; any other difference is a stale import.
        if (cluster.ActiveDeployment.Hosts.Any(active => previous.Hosts.All(host => host.HostId != active.HostId))
                && previous == cluster.Preparation && ClusterDependencyService.DeploymentRevision(previous) != cluster.StagedRevision)
            throw new InvalidOperationException("Saved preparation has a different Host inventory. Import a current deployment request.");

        OperationStageProgress.Report(progress, 1, 5, "Verifying the selected release and dependency pins…");
        var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
        OperationStageProgress.Report(progress, 2, 5, "Building the deployment inputs…");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, Json);
        string hash = ClusterDeploymentFiles.Hash(bytes);
        string workspace = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterUpdates", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(workspace);
            ClusterWorldFiles.Private(workspace);
            string archive = Path.Combine(workspace, "installation.tar");
            var transfer = Guid.NewGuid();
            var preparationHosts = new List<ClusterPreparationHost>();
            OperationStageProgress.Report(progress, 3, 5, "Transferring deployment files to the hosts…");
            foreach (var old in previous.Hosts)
            {
                var active = Endpoint(cluster.ActiveDeployment, old);
                var target = cluster.Clone();
                target.HostCommandUrl = active.CommandUrl;
                target.HostCommandTokenEnvironmentVariable = active.TokenEnvironmentVariable;
                var remote = await TransferInstallationAsync(hosts, target, old.HostId, previous.InputsSha256,
                    transfer, bytes, hash, archive, token, progress);
                if (remote.HostId != old.HostId) throw new InvalidDataException("Transfer returned another Host identity.");
                preparationHosts.Add(old with { CommandUrl = active.CommandUrl,
                    TokenEnvironmentVariable = active.TokenEnvironmentVariable,
                    InstallationDirectory = remote.Directory, ConfigurationDirectory = remote.ConfigurationDirectory });
            }
            var specification = JsonNode.Parse(previous.SpecificationJson)!.AsObject();
            ClusterConversionService.AddSharedStorage(specification);
            var request = previous with { InputsSha256 = hash, SpecificationJson = specification.ToJsonString(Json),
                Hosts = preparationHosts.ToArray() };
            if (catalog.GetCluster(clusterId)?.PackageSelection != cluster.PackageSelection
                || catalog.GetCluster(clusterId)?.DependencyManifestSha256 != cluster.DependencyManifestSha256)
                throw new InvalidOperationException("Package inputs changed during transfer. Prepare again.");
            OperationStageProgress.Report(progress, 4, 5, "Preparing and validating the selected deployment on every Host...");
            var result = await deployments.PrepareAsync(clusterId, request, Guid.NewGuid().ToString("N"), actor, token);
            if (result.State == ClusterOperationState.Succeeded)
            {
                var deployment = result.Result!.Value.Deserialize<ClusterDeploymentRequest>(Json)
                    ?? throw new InvalidDataException("Host preparation returned no deployment.");
                OperationStageProgress.Report(progress, 5, 5, "Recording the prepared deployment…");
                await catalog.RecordSelectedReleasePreparationAsync(cluster, deployment, token,
                    cluster.PreparedProfile?.ProfileId, cluster.PreparedProfile?.ProfileSha256);
            }
            return result;
        }
        finally
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    /// <summary>Where to reach a host of a preparation: its active revision's endpoint, or for a host machine a staged
    /// change adds (SE-2631), the endpoint staged with it.</summary>
    internal static (string CommandUrl, string TokenEnvironmentVariable) Endpoint(ClusterActiveRevision active, ClusterPreparationHost host) =>
        active.Hosts.SingleOrDefault(h => h.HostId == host.HostId) is { } revision
            ? (revision.CommandUrl, revision.TokenEnvironmentVariable) : (host.CommandUrl, host.TokenEnvironmentVariable);

    // Also used by a restore onto the cluster's current dependency freeze (SE-1988).
    internal static async Task<global::Quasar.Host.Contract.V1.HostConversionPaths> TransferInstallationAsync(
        ClusterHostClient hosts, ClusterDefinition target, string hostId, string previousHash, Guid transfer, byte[] inputs, string hash,
        string archive, CancellationToken token, IProgress<string>? progress)
    {
        progress?.Report($"Checking reusable deployment files on {hostId}...");
        var previous = await hosts.GetDeploymentInputsAsync(target, previousHash, token);
        await using (var output = File.Create(archive))
            await ClusterDeploymentFiles.ExportInputsAsync(inputs, hash, output, token, previous?.Files, progress);
        long bytes = new FileInfo(archive).Length;
        progress?.Report($"Transferring {bytes / 1048576d:N1} MiB of new or changed files to {hostId}...");
        return await hosts.TransferConversionInputAsync(target, transfer, "installation", archive, hash, token,
            previous is null ? null : previousHash);
    }
}
