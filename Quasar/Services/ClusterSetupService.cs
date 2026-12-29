using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Quasar.ClusterDeployment;
using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Services;

/// <summary>Durable, copy-based creation using the same verified preparation and activation as conversion.</summary>
public sealed class ClusterSetupService(ClusterCatalog catalog, ClusterHostCatalog machines, ClusterHostClient hosts,
    ClusterCredentialStore credentials, ClusterPackageService packages, ClusterDependencyService dependencies,
    ManagedDedicatedServerRuntimeResolver runtime, DedicatedServerRuntimePreparer preparer,
    QuasarWorldTemplateCatalog worlds, QuasarConfigProfileCatalog profiles, ClusterDeploymentService deployments,
    ClusterOperationStore operations, DedicatedServerCatalog servers, ClusterWorkshopModStager modStager,
    ILogger<ClusterSetupService>? logger = null, ClusterLocalHost? localHost = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const string RuntimeProvisioningPhase = "Provisioning Dedicated Server and Magnetar";
    public const string FrozenSnapshotPhase = "Verifying the frozen runtime snapshot";
    public const string DiscardedPhase = "Setup discarded";
    internal TimeSpan HostStartWait { get; init; } = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();
    private static string Workspace(string id)
    {
        ValidateId(id);
        return Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterSetup", id);
    }
    public ClusterSetupStatus? GetStatus(string id)
    {
        string path = Path.Combine(Workspace(id), "status.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<ClusterSetupStatus>(File.ReadAllBytes(path), Json) : null;
    }
    /// <summary>Setups that have not reached "Ready to start": still running, interrupted or failed. Newest first.</summary>
    public IReadOnlyList<ClusterSetupStatus> GetUnfinished()
    {
        string root = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterSetup");
        if (!Directory.Exists(root)) return [];
        var unfinished = new List<ClusterSetupStatus>();
        foreach (string directory in Directory.EnumerateDirectories(root))
        {
            string id = Path.GetFileName(directory);
            if (!Regex.IsMatch(id, "^[a-zA-Z0-9_-]{1,64}$")) continue;
            try { if (GetStatus(id) is { } status && status.Phase is not ("Ready to start" or DiscardedPhase)) unfinished.Add(status); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            { logger?.LogWarning(error, "Could not read the setup status of cluster {ClusterId}", id); }
        }
        return unfinished.OrderByDescending(status => status.UpdatedAt).ToList();
    }
    /// <summary>Ends an unfinished setup so another one can start. Without a registration nothing was handed to a
    /// host machine yet, so the workspace is removed and the ID can be used again. A registered (or deleted) cluster
    /// keeps its ID and records: its setup is only marked discarded, and the registration stays for the operator to delete.</summary>
    /// <returns>True when the workspace was removed and the cluster ID is free again.</returns>
    public async Task<bool> DiscardAsync(string id, CancellationToken token)
    {
        ValidateId(id);
        var gate = gates.GetOrAdd(id, _ => new(1, 1));
        if (!await gate.WaitAsync(0, token)) throw new InvalidOperationException("Setup is still running for this cluster. Wait for it to stop before discarding it.");
        try
        {
            var status = GetStatus(id) ?? throw new InvalidOperationException("This cluster ID has no unfinished setup.");
            if (status.Phase == "Ready to start") throw new InvalidOperationException("This setup has finished. Delete the cluster from its page instead.");
            if (status.Phase == DiscardedPhase) return false;
            string work = Workspace(id);
            bool known = catalog.GetCluster(id) is not null
                || catalog.GetDeletedClusters().Any(d => d.Cluster.UniqueName.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (!known)
            {
                ClusterStagingSweep.DeleteTree(work);
                logger?.LogInformation("Cluster {Cluster} setup was discarded before registration; its workspace was removed.", id);
                return true;
            }
            CleanupTransferFiles(work);
            await WriteAsync(Path.Combine(work, "status.json"), status with { Phase = DiscardedPhase, UpdatedAt = DateTimeOffset.UtcNow }, token);
            logger?.LogInformation("Cluster {Cluster} setup was discarded; its registration is kept.", id);
            return false;
        }
        finally { gate.Release(); }
    }
    public async Task<ClusterOperation> RunAsync(ClusterSetupRequest request, string key, string actor, CancellationToken token,
        IProgress<ManagedRuntimeInstallProgress>? runtimeProgress = null)
    {
        ValidateId(request.UniqueName);
        var gate = gates.GetOrAdd(request.UniqueName, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            return await operations.ExecuteAsync<ClusterSetupRequest, ClusterSetupStatus>(request.UniqueName, "cluster.setup", key, actor, request, async ct =>
            {
                string work = Workspace(request.UniqueName);
                bool bound = false;
                try
                {
                    using var hostUse = await machines.UseAsync(request.Machines?.Select(m => m.HostId) ?? [], ct);
                    var selected = Validate(request, machines.GetAll());
                    CheckReservedPorts(request, selected);
                    var gateway = selected.Single(h => h.Id == request.GatewayHost);
                    string origin = new UriBuilder("http", gateway.Address, request.PlayerPort + 16).Uri.AbsoluteUri.TrimEnd('/');
                    Directory.CreateDirectory(work); ClusterWorldFiles.Private(work);
                    string identity = Path.Combine(work, "request.json");
                    if (File.Exists(identity))
                    {
                        if (GetStatus(request.UniqueName)?.Phase == DiscardedPhase)
                            throw new InvalidOperationException("This setup was discarded. Choose a new cluster ID.");
                        // Compared as re-serialized requests: a request saved before a field was added still matches.
                        if (JsonSerializer.Serialize(Read<ClusterSetupRequest>(identity), Json) != JsonSerializer.Serialize(request, Json))
                            throw new InvalidOperationException("This setup is already bound to another request. Resume its original settings or choose a new cluster ID.");
                        if (catalog.GetCluster(request.UniqueName)?.ActiveDeployment is not null && GetStatus(request.UniqueName)?.Phase == "Ready to start")
                        {
                            bound = true;
                            await WaitForHostsAsync(request, selected, ct, phase => StageAsync(request, 10, phase, null, ct));
                            return Envelope(await StageAsync(request, 10, "Ready to start", null, ct));
                        }
                    }
                    else
                    {
                        if (catalog.GetCluster(request.UniqueName) is not null) throw new InvalidOperationException("This cluster ID already belongs to an existing registration. Choose a new ID.");
                        // One setup at a time, also through the API: finish or discard the open one first.
                        if (GetUnfinished().FirstOrDefault(s => !s.Request.UniqueName.Equals(request.UniqueName, StringComparison.OrdinalIgnoreCase)) is { } open)
                            throw new InvalidOperationException($"Cluster setup '{open.Request.DisplayName}' ({open.Request.UniqueName}) has not finished. Resume or discard it before starting another.");
                        var profile = profiles.GetProfile(request.ConfigProfileId) ?? throw new InvalidOperationException("Choose a configuration profile.");
                        if (!profile.ClusterProfile) throw new InvalidOperationException($"Profile {profile.Name} is not a cluster profile. Mark it as a cluster profile under Configs, or choose another.");
                        if (worlds.GetTemplate(request.WorldTemplateId) is null) throw new InvalidOperationException("Choose a world template.");
                        try { ClusterConversionService.ValidateAdmission(profile); }
                        catch (InvalidDataException error) { throw new InvalidOperationException("Configuration profile cannot be used for a cluster: " + error.Message); }
                        // Only the snapshot changes: it becomes the cluster's own profile, which remembers the offer.
                        var added = QuasarDefaultPlugins.Apply(profile, request.DefaultPlugins);
                        if (added.Count != 0)
                            logger?.LogInformation("Cluster {Cluster} setup enables the default plugins {Plugins} in its copy of profile {Profile}.",
                                request.UniqueName, string.Join(", ", added.Select(p => p.DisplayName)), request.ConfigProfileId);
                        await WriteAsync(Path.Combine(work, "profile.json"), profile, ct);
                        await WriteAsync(identity, request, ct);
                    }
                    bound = true;
                    // SE-2198: refuse a region layout that breaks the §3 rules before anything is prepared.
                    if (request.Regions is { } regions)
                        ClusterRegions.Validate(RegionSkeleton(request, selected,
                            ClusterConversionService.MemberLimit(Read<QuasarConfigProfile>(Path.Combine(work, "profile.json")))), regions);
                    await WaitForHostsAsync(request, selected, ct);
                    string adminReference = credentials.Create("cluster:" + request.UniqueName, "admin");
                    await catalog.CreateAsync(new(request.UniqueName, request.DisplayName, origin, adminReference), ct);
                    return await catalog.WithLifecycleAsync(request.UniqueName, async cluster =>
                    {
                        if (cluster.GoalState != DedicatedServerGoalState.Off) throw new InvalidOperationException("Setup requires the cluster to remain stopped.");
                        string activationFile = Path.Combine(work, "activation.json");
                        if (File.Exists(activationFile))
                        {
                            await StageAsync(request, 10, "Activating the stopped cluster", null, ct);
                            var resume = Read<ClusterDeploymentRequest>(activationFile);
                            if (cluster.ActiveDeployment?.Revision != resume.Revision) await deployments.ActivateCoreAsync(cluster, resume, ct);
                            await CheckHostsAsync(request, selected, ct, phase => StageAsync(request, 10, phase, null, ct));
                            return Envelope(await StageAsync(request, 10, "Ready to start", null, ct));
                        }
                        if (cluster.ActiveDeployment is not null || cluster.Gateway is not null)
                            throw new InvalidOperationException("This registration already has a deployment. Use its update controls.");
                        var savedProfile = Read<QuasarConfigProfile>(Path.Combine(work, "profile.json"));
                        QuasarClusterProfileRules.EnsureRequiredMod(savedProfile);
                        ClusterConversionService.ValidateAdmission(savedProfile);
                        var prepared = await PrepareInputsAsync(cluster, request, work, runtimeProgress, ct);
                        cluster = catalog.GetCluster(cluster.UniqueName)!;
                        string seed = Path.Combine(work, "source-world");
                        await ClusterWorldFiles.VerifyAsync(seed,
                            Read<Dictionary<string, HostContract.DeploymentFile>>(Path.Combine(work, "source-world.json")), ct);
                        string modWork = Path.Combine(work, "mod-stage");
                        var mods = new ClusterWorkshopModStager.StagedProfileMods(prepared.ModProfile, Path.Combine(modWork, "mods"),
                            prepared.ModFiles.ToDictionary(p => p.Key, p => p.Value.Sha256), prepared.ModVersions);
                        var inputs = prepared.Inputs;
                        await StageAsync(request, 6, "Verifying the pinned deployment installation", null, ct);
                        byte[] inputBytes = JsonSerializer.SerializeToUtf8Bytes(inputs, Json);
                        var installed = await ClusterDeploymentFiles.PrepareAsync(inputBytes, ClusterDeploymentFiles.Hash(inputBytes), Path.Combine(work, "installation"), ct);
                        await StageAsync(request, 6, "Converting a copy of the world", null, ct);
                        string world = Path.Combine(work, "split-world");
                        await ClusterConversionService.ConvertOnceAsync(installed.Directory, "to-split", seed, world, [], ct);
                        await StageAsync(request, 7, "Packaging verified setup inputs", null, ct);
                        string worldArchive = Path.Combine(work, "world.tar"), installationArchive = Path.Combine(work, "installation.tar");
                        string worldHash = await ClusterWorldFiles.PackAsync(world, worldArchive, ct);
                        using (var output = File.Create(installationArchive)) await ClusterDeploymentFiles.ExportAsync(installed.Directory, output, ct);
                        string modArchive = Path.Combine(modWork, "mods.tar");
                        string modHash = await ClusterWorldFiles.PackAsync(mods.Directory, modArchive, ct, requireCheckpoint: false);
                        string joinReference = credentials.Create("cluster:" + cluster.UniqueName, "join");
                        var executorSecrets = selected.ToDictionary(h => h.Id, h => credentials.Resolve(credentials.Create("cluster:" + cluster.UniqueName, "executor:" + h.Id))!);
                        var secretSet = new HostContract.HostManagedCredentials(cluster.UniqueName, credentials.Resolve(adminReference)!, credentials.Resolve(joinReference)!, executorSecrets);
                        var conversionHosts = selected.Select(h => new ClusterConversionHost(h.Id, h.CommandUrl, h.CredentialReference,
                            HostContract.ManagedCredentialReference.Cluster(cluster.UniqueName, "executor:" + h.Id), h.Address,
                            request.Machines.Single(m => m.HostId == h.Id).RegularNodes)).ToArray();
                        var topology = new ServerToClusterRequest(GuidFrom(cluster.UniqueName), "", "", NodeBinaryVersion(installed.Directory),
                            gateway.Id, request.PlayerPort, joinReference, HostContract.ManagedCredentialReference.Cluster(cluster.UniqueName, "token-file"),
                            selected.Select(h => h.Address + (IPAddress.Parse(h.Address).AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "/32" : "/128")).ToArray(),
                            conversionHosts, cluster.DependencyManifestSha256, cluster.PackageSelection!.Revision, NodePortBase(request.PlayerPort), request.HotSpares);
                        ClusterConversionService.ValidateTopology(cluster, topology);
                        await StageAsync(request, 8, "Distributing verified files and generated credentials", null, ct);
                        var paths = new Dictionary<string, HostContract.HostConversionPaths>();
                        var preparationHosts = new List<ClusterPreparationHost>();
                        foreach (var machine in selected)
                        {
                            var target = Target(cluster, machine);
                            await hosts.InstallCredentialsAsync(target, secretSet, ct);
                            // SE-2198: a region relay with a Steam entry logs on from its own host, so it needs the library too.
                            if (machine.Id == gateway.Id || RunsSteamRelay(request, machine.Id))
                                await ClusterSteamClientLibrary.ProvisionAsync(hosts, target, ClusterTestFrontend.FromEnvironment(), logger, ct);
                            var remote = await hosts.TransferConversionInputAsync(target, topology.Id, "installation", installationArchive, installed.InputsSha256, ct);
                            var remoteWorld = await hosts.TransferConversionInputAsync(target, topology.Id, "world", worldArchive, worldHash, ct);
                            var remoteMods = await hosts.TransferConversionInputAsync(target, topology.Id, "mods", modArchive, modHash, ct);
                            if (remote.HostId != machine.Id || remoteWorld.HostId != machine.Id || remoteMods.HostId != machine.Id)
                                throw new InvalidDataException("Transfer returned another Host executor identity.");
                            paths.Add(machine.Id, remoteWorld);
                            preparationHosts.Add(new(machine.Id, machine.CommandUrl, machine.CredentialReference,
                                HostContract.ManagedCredentialReference.Cluster(cluster.UniqueName, "executor:" + machine.Id), remote.Directory, remoteWorld.Directory, remoteWorld.ConfigurationDirectory,
                                remoteMods.Directory));
                        }
                        var source = new DedicatedServerDefinition { DisplayName = request.DisplayName, InGameServerName = request.DisplayName,
                            InGameWorldName = request.WorldName };
                        var specification = JsonNode.Parse(await ClusterConversionService.SpecificationAsync(cluster, source, savedProfile, null, topology, world, paths, ct))!;
                        specification["pluginConfigurations"] = prepared.PluginConfigurations.DeepClone();
                        ClusterRegions.Apply(specification.AsObject(), request.Regions);
                        QuasarCommandAliases.ApplyToCanonical(specification["pluginConfigurations"]!.AsObject(), savedProfile);
                        ClusterWorkshopModStager.AddToSpecification(specification.AsObject(), mods,
                            await ClusterWorkshopModStager.ProfileSettingsXmlAsync(Path.Combine(modWork, "profile-patch"), mods.Profile, request.WorldName, ct));
                        await StageAsync(request, 9, "Preparing the stopped cluster", null, ct);
                        var preparation = new ClusterPreparationRequest(installed.InputsSha256, specification.ToJsonString(), origin, preparationHosts.ToArray());
                        var result = await deployments.PrepareAsync(cluster.UniqueName, preparation, "setup-prepare-" + key, actor, ct);
                        if (result.State != ClusterOperationState.Succeeded) throw new InvalidOperationException(result.Error?.Message ?? "Host executor preparation failed.");
                        var activation = result.Result!.Value.Deserialize<ClusterDeploymentRequest>(Json)!;
                        savedProfile.ConfigProfileId = "cluster-" + GuidFrom(cluster.UniqueName).ToString("N");
                        savedProfile.Name = request.DisplayName + " (cluster)";
                        savedProfile.ClusterProfile = true;
                        savedProfile.Plugins.RemoveAll(plugin => QuasarClusterProfileRules.IsProvidedPlugin(plugin.PluginId));
                        await profiles.UpsertAsync(savedProfile, ct);
                        await catalog.RecordConversionProfileAsync(cluster, savedProfile.ConfigProfileId, ct, request.WorldTemplateId);
                        cluster = catalog.GetCluster(cluster.UniqueName)!;
                        await WriteAsync(activationFile, activation, ct);
                        await StageAsync(request, 10, "Activating the stopped cluster", null, ct);
                        await deployments.ActivateCoreAsync(cluster, activation, ct);
                        await CheckHostsAsync(request, selected, ct, phase => StageAsync(request, 10, phase, null, ct));
                        return Envelope(await StageAsync(request, 10, "Ready to start", null, ct));
                    }, ct);
                }
                // InvalidDataException covers the world converter, Magnetar export and identity checks above;
                // uncaught it left the status on its last phase and ended the operator's Blazor circuit.
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException or KeyNotFoundException or HttpRequestException or OperationCanceledException
                    or ClusterHostException or ClusterPackageException or JsonException or System.Xml.XmlException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    var previous = GetStatus(request.UniqueName);
                    string? failedPhase = previous?.FailedPhase ?? previous?.Phase;
                    if (bound) await StageAsync(request, previous?.Stage ?? 0, "Setup interrupted", error.Message, CancellationToken.None, failedPhase);
                    logger?.LogError(error, "Cluster {Cluster} setup failed during {Phase}. Resume setup to reuse verified inputs.",
                        request.UniqueName, failedPhase);
                    throw new ClusterOperationConflictException(409, "setup_failed", error.Message);
                }
            }, token);
        }
        finally { gate.Release(); }
    }
    internal sealed record PreparedSetupInputs(HostContract.ClusterDeploymentInputs Inputs,
        QuasarConfigProfile ModProfile, Dictionary<string, long> ModVersions,
        Dictionary<string, HostContract.DeploymentFile> ModFiles, JsonObject PluginConfigurations, string ProfileSha256);

    internal async Task<PreparedSetupInputs> PrepareInputsAsync(ClusterDefinition cluster, ClusterSetupRequest request,
        string work, IProgress<ManagedRuntimeInstallProgress>? runtimeProgress, CancellationToken token)
    {
        string receipt = Path.Combine(work, "prepared-inputs.json");
        string exported = Path.Combine(work, "plugins");
        string exportReceipt = Path.Combine(work, "plugin-export.json");
        if (ExportHasClusterSuppliedPlugins(exported))
        {
            // Earlier Quasar releases exported a profile's Concealment (or another plugin the cluster package ships) into
            // CommonPlugins, and the package's preparation refuses it ("extra plugins cannot replace required
            // infrastructure"). The export and the inputs frozen from it were never published: prepare them again.
            logger?.LogWarning("Cluster {Cluster} setup prepares its plugins again: the earlier export held plugins the cluster package supplies itself.", request.UniqueName);
            File.Delete(receipt);
            File.Delete(exportReceipt);
        }
        if (File.Exists(receipt))
        {
            await StageAsync(request, 5, "Verifying prepared setup inputs", null, token);
            var prepared = Read<PreparedSetupInputs>(receipt);
            var current = await dependencies.GetDeploymentInputsAsync(cluster, token);
            await VerifyPreparedInputsAsync(prepared, current, work, token);
            return prepared;
        }
        await StageAsync(request, 2, RuntimeProvisioningPhase, null, token);
        var ready = await runtime.EnsureManagedRuntimeReadyAsync(runtimeProgress, token);
        if (!ready.IsReady) throw new InvalidOperationException(ready.FailureMessage);
        await runtime.UpdateManagedDedicatedServerForClusterAsync(runtimeProgress, token);
        string installedSdk = Path.Combine(runtime.ResolveInstalledMagnetarInstallDirectory(), "Libraries/MagnetarInterim/PluginSdk.dll");
        string installedSdkHash = ClusterDeploymentFiles.Hash(await File.ReadAllBytesAsync(installedSdk, token));
        cluster = await EnsureCompatiblePackageAsync(cluster, installedSdk,
            phase => StageAsync(request, 2, phase, null, token), token);
        if (request.HotSpares > 0)
            ClusterDeploymentFiles.RequireHotSpares((await packages.GetInstalledAsync(
                new(cluster.PackageSelection!.Version, cluster.PackageSelection.Sha256), token)).PackagePath);
        if (request.Regions is not null)
            ClusterDeploymentFiles.RequireRegions((await packages.GetInstalledAsync(
                new(cluster.PackageSelection!.Version, cluster.PackageSelection.Sha256), token)).PackagePath);
        var savedProfile = Read<QuasarConfigProfile>(Path.Combine(work, "profile.json"));
        QuasarClusterProfileRules.EnsureRequiredMod(savedProfile);
        ClusterConversionService.ValidateAdmission(savedProfile);
        await StageAsync(request, 3, "Preparing the source world", null, token);
        string seed = Path.Combine(work, "source-world");
        string sourceReceipt = Path.Combine(work, "source-world.json");
        if (!File.Exists(sourceReceipt))
        {
            if (Directory.Exists(seed)) Directory.Delete(seed, true); // Unpublished copy; never the template.
            await ClusterWorldFiles.CopyAsync(worlds.GetWorldDirectory(request.WorldTemplateId), seed, token);
            await WorldSandboxConfigEditor.WriteProfileAsync(Path.Combine(seed, "Sandbox.sbc"), savedProfile, request.WorldName, token, clusterNode: true);
            if (File.Exists(Path.Combine(seed, "Sandbox_config.sbc")))
                await WorldSandboxConfigEditor.WriteProfileAsync(Path.Combine(seed, "Sandbox_config.sbc"), savedProfile, request.WorldName, token, clusterNode: true);
            await WriteAsync(sourceReceipt, await ClusterDeploymentFiles.InspectAsync(seed, token), token);
        }
        await ClusterWorldFiles.VerifyAsync(seed, Read<Dictionary<string, HostContract.DeploymentFile>>(sourceReceipt), token);
        // The packaged generator refuses a world whose mods have no verified payload, and nodes never
        // download mods. Stage the same profile that was used to write the checkpoint.
        string modWork = Path.Combine(work, "mod-stage");
        DeleteModStage(work);
        await StageAsync(request, 3, "Staging the profile's Workshop mods", null, token);
        Directory.CreateDirectory(modWork); ClusterWorldFiles.Private(modWork);
        var mods = await modStager.StageProfileAsync(savedProfile, modWork, token, null);
        if (File.Exists(exportReceipt))
        {
            await ClusterWorldFiles.VerifyAsync(exported, Read<Dictionary<string, HostContract.DeploymentFile>>(exportReceipt), token);
            var previous = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(exported, "preparation.json"), token))!.AsObject();
            if (previous["schemaVersion"]?.GetValue<int>() != 1) throw new InvalidDataException("Unsupported Magnetar preparation format.");
            if (previous["pluginSdkSha256"]?.GetValue<string>() != installedSdkHash)
                File.Delete(exportReceipt); // The export is unpublished; retry prepares it with the current SDK.
        }
        // A snapshot frozen before this export holds plugins another Magnetar built. The PluginSdk
        // contract can keep the package selected across a Magnetar update, so freeze again.
        bool refreeze = false;
        if (!File.Exists(exportReceipt))
        {
            refreeze = cluster.DependencyManifestSha256 is not null;
            await StageAsync(request, 4, "Preparing identical plugins and canonical configuration", null, token);
            await ExportPluginsAsync(request, savedProfile, work, exported, token);
            await WriteAsync(exportReceipt, await ClusterDeploymentFiles.InspectAsync(exported, token), token);
        }
        await ClusterWorldFiles.VerifyAsync(exported, Read<Dictionary<string, HostContract.DeploymentFile>>(exportReceipt), token);
        var pluginData = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(exported, "preparation.json"), token))!.AsObject();
        if (pluginData["schemaVersion"]?.GetValue<int>() != 1) throw new InvalidDataException("Unsupported Magnetar preparation format.");
        if (pluginData["pluginSdkSha256"]?.GetValue<string>() != installedSdkHash)
            throw new InvalidDataException("Magnetar changed during plugin preparation. Resume setup to select a matching release and prepare again.");
        if (cluster.DependencyManifestSha256 is null || refreeze)
        {
            await StageAsync(request, 5, "Freezing the common runtime snapshot", null, token);
            cluster = await FreezeDependenciesAsync(cluster, exported, installedSdk, installedSdkHash, token);
        }
        else await StageAsync(request, 5, FrozenSnapshotPhase, null, token); // A failure here is not the mod staging (DIS-0190).
        var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
        var result = new PreparedSetupInputs(inputs, mods.Profile, mods.Versions,
            await ClusterDeploymentFiles.InspectAsync(mods.Directory, token),
            pluginData["pluginConfigurations"]?.DeepClone()?.AsObject()
                ?? throw new InvalidDataException("Magnetar did not export canonical plugin configurations."),
            ClusterDeploymentFiles.Hash(await File.ReadAllBytesAsync(Path.Combine(work, "profile.json"), token)));
        await WriteAsync(receipt, result, token);
        return result;
    }

    private static async Task VerifyPreparedInputsAsync(PreparedSetupInputs prepared,
        HostContract.ClusterDeploymentInputs current, string work, CancellationToken token)
    {
        if (ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(current, Json))
                != ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(prepared.Inputs, Json))
            || ClusterDeploymentFiles.Hash(await File.ReadAllBytesAsync(Path.Combine(work, "profile.json"), token)) != prepared.ProfileSha256)
            throw new InvalidDataException("Prepared setup inputs no longer match the selected release, dependencies or copied profile. Restore the original setup inputs before resuming.");
        string mods = Path.Combine(work, "mod-stage", "mods");
        ClusterDeploymentFiles.VerifyFiles(prepared.ModFiles, await ClusterDeploymentFiles.InspectAsync(mods, token), mods);
    }

    private static Admin.AdminEnvelope<ClusterSetupStatus> Envelope(ClusterSetupStatus state) => new(1, DateTimeOffset.UtcNow, state);
    private static Task WriteAsync<T>(string path, T value, CancellationToken token) => AtomicFileWriter.WriteTextAsync(path, JsonSerializer.Serialize(value, Json), token);
    private static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json)!;
    private static Guid GuidFrom(string id) => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("setup:" + id)).AsSpan(0, 16));
    private async Task<ClusterSetupStatus> StageAsync(ClusterSetupRequest request, int stage, string phase, string? error, CancellationToken token, string? failedPhase = null)
    {
        var state = new ClusterSetupStatus(request, phase, error, DateTimeOffset.UtcNow, failedPhase, stage);
        await WriteAsync(Path.Combine(Workspace(request.UniqueName), "status.json"), state, token);
        if (phase == "Ready to start") CleanupTransferFiles(Workspace(request.UniqueName));
        return state;
    }
    internal static void CleanupTransferFiles(string work)
    {
        foreach (string name in new[] { "installation.tar", "world.tar", "split-world.tar" }) File.Delete(Path.Combine(work, name));
        string installation = Path.Combine(work, "installation");
        if (Directory.Exists(installation)) { ClusterWorldFiles.Private(installation); Directory.Delete(installation, true); }
        DeleteModStage(work);
        File.Delete(Path.Combine(work, "prepared-inputs.json"));
    }
    internal static void DeleteModStage(string work)
    {
        string stage = Path.Combine(work, "mod-stage");
        if (Directory.Exists(stage)) { ClusterWorldFiles.Private(stage); Directory.Delete(stage, true); }
    }
    private static ClusterDefinition Target(ClusterDefinition cluster, EnrolledClusterHost host)
    { var copy = cluster.Clone(); copy.HostCommandUrl = host.CommandUrl; copy.HostCommandTokenEnvironmentVariable = host.CredentialReference; return copy; }
    internal static void ValidateId(string id)
    { if (string.IsNullOrWhiteSpace(id) || !Regex.IsMatch(id, "^[a-zA-Z0-9_-]{1,64}$")) throw new ArgumentException("Use a cluster ID with 1–64 letters, numbers, hyphens or underscores."); }
    /// <summary>With no cluster on this PC the local Host stays stopped until a request needs it. That request fails, so wait for the Host it started.</summary>
    private async Task WaitForHostsAsync(ClusterSetupRequest request, EnrolledClusterHost[] selected, CancellationToken token, Func<string, Task>? report = null)
    {
        DateTimeOffset end = DateTimeOffset.UtcNow + HostStartWait;
        while (true)
        {
            try
            {
                await CheckHostsAsync(request, selected, token, report);
                return;
            }
            catch (ClusterHostException error) when (error.Code == "host_unavailable" && DateTimeOffset.UtcNow < end)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
    }
    private async Task CheckHostsAsync(ClusterSetupRequest request, EnrolledClusterHost[] selected, CancellationToken token, Func<string, Task>? report = null)
    {
        if (report is null) await StageAsync(request, 1, "Checking cluster hosts", null, token);
        else await report("Checking cluster hosts");
        foreach (var host in selected)
        {
            var status = (await hosts.GetStatusAsync(Target(new() { UniqueName = request.UniqueName }, host), token)).Data;
            if (status.HostId != host.Id || string.IsNullOrWhiteSpace(status.ExecutorId) || status.Attachments is null)
                throw new InvalidDataException($"Host executor '{host.Name}' does not match its enrollment or has no executor identity.");
            if (!status.GatewayStopFencing || (host.Id == request.GatewayHost || RunsSteamRelay(request, host.Id)) && !status.SteamClientLibrary
                || RunsRelay(request, host.Id) && status.Relays is null
                // SE-2296: with several Hosts the Gateway host runs the shared storage service.
                || host.Id == request.GatewayHost && selected.Length > 1 && status.Storages is null)
                throw new InvalidOperationException($"Host executor '{host.Name}' lacks a required cluster capability. Update the Host executor (Quasar.Host) on that host machine, then resume setup.");
            var active = catalog.GetCluster(request.UniqueName)?.ActiveDeployment;
            var deployment = active?.Hosts.SingleOrDefault(h => h.HostId == host.Id)?.Deployment;
            if (active is not null && deployment is null)
                throw new InvalidOperationException($"Host machine '{host.Name}' is missing from this cluster deployment.");
            if (deployment is not null && !status.Attachments.Any(a => a.ClusterId == request.UniqueName
                && a.ActualizationConfigured && a.BundleManifestSha256 == deployment.BundleManifestSha256
                && a.RunRoot == deployment.Attachment.RunRoot))
                throw new InvalidOperationException($"Host executor '{host.Name}' has not configured this cluster deployment. Resume setup after the Host executor is ready.");
        }
    }
    /// <summary>Ports guided setup derives from the player port P: Registry admin P+16; node backends from P+1100,
    /// controls from P+1200, WA P+1164/P+1264. P+100 stays free for the Direct Transport frontend (Steam 27016, DT 27116),
    /// P+200–P+215 for the region relays' connections to the Registry, one port each (SE-2198), P+216 for the shared
    /// storage service of a deployment with several Hosts (SE-2296).</summary>
    internal static int NodePortBase(int playerPort) => playerPort + 1100;
    internal static (int First, int Last)[] ReservedPorts(int playerPort) =>
        [(playerPort, playerPort + 16), (playerPort + 200, playerPort + 216), (NodePortBase(playerPort), NodePortBase(playerPort) + 164)];
    internal static bool IsReserved(int playerPort, int port) => ReservedPorts(playerPort).Any(r => port >= r.First && port <= r.Last);
    private void CheckReservedPorts(ClusterSetupRequest request, EnrolledClusterHost[] selected)
    {
        if (ClusterTestFrontend.FromEnvironment().DirectListen is { } direct && IsReserved(request.PlayerPort, IPEndPoint.Parse(direct).Port))
            throw new InvalidOperationException($"{ClusterTestFrontend.DirectListenVariable} {direct} is inside this cluster's reserved ports. Choose a different public server port.");
        var addresses = selected.Select(h => IPAddress.Parse(h.Address)).ToHashSet();
        var local = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).ToHashSet();
        if (addresses.Any(a => IPAddress.IsLoopback(a) || local.Contains(a)) && servers.GetServers()
            .Any(s => new[] { s.ServerPort, s.ServerPort + 1000, s.ServerPort + 2000 }.Any(port => IsReserved(request.PlayerPort, port))))
            throw new InvalidOperationException("This port range overlaps a local standalone server. Choose a different public server port.");
        foreach (var other in catalog.GetClusters().Where(c => !c.UniqueName.Equals(request.UniqueName, StringComparison.OrdinalIgnoreCase)))
        {
            bool gatewayHere = selected.Any(h => h.CommandUrl == other.HostCommandUrl)
                || Uri.TryCreate(other.GatewayUrl, UriKind.Absolute, out var gateway) && IPAddress.TryParse(gateway.Host.Trim('[', ']'), out var address) && addresses.Contains(address);
            if (gatewayHere && other.Gateway is null && other.GatewayAdminTokenEnvironmentVariable.StartsWith("QSR_MANAGED_", StringComparison.Ordinal)
                && Uri.TryCreate(other.GatewayUrl, UriKind.Absolute, out var reserved)
                && ReservedPorts(request.PlayerPort).Any(a => ReservedPorts(reserved.Port - 16).Any(b => a.First <= b.Last && b.First <= a.Last)))
                throw new InvalidOperationException($"This port range overlaps cluster '{other.DisplayName}'. Choose a different public server port.");
            if (gatewayHere && other.Gateway?.Ports.Any(port => IsReserved(request.PlayerPort, port)) == true)
                throw new InvalidOperationException($"This port range overlaps Cluster Gateway '{other.DisplayName}'. Choose a different public server port.");
            if (GetStatus(other.UniqueName)?.Request is { } setup && setup.Machines.Any(m => selected.Any(h => h.Id == m.HostId))
                && ReservedPorts(request.PlayerPort).Any(a => ReservedPorts(setup.PlayerPort).Any(b => a.First <= b.Last && b.First <= a.Last)))
                throw new InvalidOperationException($"This port range overlaps cluster '{other.DisplayName}' on a selected host machine. Choose a different public server port.");
            if (other.Preparation is not { } preparation) continue;
            var specification = JsonNode.Parse(preparation.SpecificationJson)!;
            var endpoints = specification["nodes"]!.AsArray().SelectMany(n => new[] { n!["backend"]!.GetValue<string>(), n["control"]!.GetValue<string>() })
                .Append(specification["gatewayControl"]!.GetValue<string>());
            if (endpoints.Any(e => IPEndPoint.TryParse(e, out var endpoint) && addresses.Contains(endpoint.Address)
                && IsReserved(request.PlayerPort, endpoint.Port)))
                throw new InvalidOperationException($"This port range overlaps cluster '{other.DisplayName}'. Choose a different public server port.");
        }
    }
    /// <summary>The parts of the deployment specification the region rules look at, as guided setup will write them:
    /// hosts, Gateway host, frontends, server name, player cap and node endpoints.</summary>
    internal static System.Text.Json.Nodes.JsonObject RegionSkeleton(ClusterSetupRequest request, EnrolledClusterHost[] selected, int memberLimit)
    {
        var topology = new ServerToClusterRequest(Guid.Empty, "", "", "", request.GatewayHost, request.PlayerPort, "", "", [],
            selected.Select(h => new ClusterConversionHost(h.Id, h.CommandUrl, "", "", h.Address,
                request.Machines.Single(m => m.HostId == h.Id).RegularNodes)).ToArray(),
            NodePortBase: NodePortBase(request.PlayerPort), HotSpares: request.HotSpares);
        var gateway = selected.Single(h => h.Id == request.GatewayHost);
        var spec = JsonNode.Parse(JsonSerializer.Serialize(new { hosts = selected.Select(h => new { id = h.Id }), gatewayHost = request.GatewayHost,
            gatewayControl = new IPEndPoint(IPAddress.Parse(gateway.Address), request.PlayerPort + 16).ToString(),
            steamListen = "0.0.0.0:" + request.PlayerPort, serverName = request.DisplayName, memberLimit,
            nodes = ClusterConversionService.Nodes(topology) }, Json))!.AsObject();
        ClusterTestFrontend.FromEnvironment().Apply(spec);
        return spec;
    }

    /// <summary>SE-2198: what the setup page shows before a multi-region setup starts. Throws for a layout the cluster
    /// would refuse; returns the SE-2088 warnings and the firewall rules the operator has to add.</summary>
    public async Task<(string[] Warnings, string[] FirewallRules)> CheckRegionsAsync(ClusterSetupRequest request, CancellationToken token)
    {
        if (request.Regions is not { } plan) return ([], []);
        var selected = Validate(request, machines.GetAll());
        // Without a profile yet, the reserves are checked against the player cap at deploy.
        var spec = RegionSkeleton(request, selected, profiles.GetProfile(request.ConfigProfileId ?? "") is { } profile
            ? ClusterConversionService.MemberLimit(profile) : int.MaxValue);
        ClusterRegions.Apply(spec, plan);
        return ([.. ClusterRegions.ReserveWarnings(spec, plan), .. await ClusterRegions.ProbeSteamAsync(plan, spec, token)],
            ClusterRegions.FirewallRules(spec, plan));
    }

    private static bool RunsRelay(ClusterSetupRequest request, string hostId) => hostId != request.GatewayHost
        && request.Regions?.Hosts?.Any(h => h?.HostId == hostId && h.Relay is not null) == true;
    private static bool RunsSteamRelay(ClusterSetupRequest request, string hostId) => RunsRelay(request, hostId)
        && request.Regions!.Hosts.Single(h => h.HostId == hostId).Relay!.SteamPort is not null
        && ClusterTestFrontend.FromEnvironment().UsesSteam;

    internal static EnrolledClusterHost[] Validate(ClusterSetupRequest request, IReadOnlyList<EnrolledClusterHost> enrolled)
    {
        ValidateId(request.UniqueName);
        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.PlayerPort is < 1024 or > 64000 || request.Machines is null || request.Machines.Length is < 1 or > 64
            || request.Machines.Any(m => m is null || m.RegularNodes is < 1 or > 32) || request.Machines.Sum(m => (long)m.RegularNodes) is < 2 or > 254
            || request.Machines.Select(m => m.HostId).Distinct().Count() != request.Machines.Length)
            throw new ArgumentException("Choose a Server name, Public server port 1024–64000, and 1–32 regular nodes per host machine, with at least two in total.");
        if (request.HotSpares < 0 || request.HotSpares > request.Machines.Sum(m => 32 - m.RegularNodes))
            throw new ArgumentException("Choose 0 or more hot spares that fit next to the regular nodes, 32 nodes per host machine.");
        var selected = request.Machines.Select(m => enrolled.SingleOrDefault(h => h.Id == m.HostId) ?? throw new ArgumentException("Enroll every selected host machine first.")).ToArray();
        if (!selected.Any(h => h.Id == request.GatewayHost) || selected.Select(h => IPAddress.Parse(h.Address)).Distinct().Count() != selected.Length
            || selected.Length > 1 && selected.Any(h => IPAddress.IsLoopback(IPAddress.Parse(h.Address))))
            throw new ArgumentException("Choose the Cluster Gateway host machine and distinct LAN/VPN addresses. Remote placements cannot use loopback addresses.");
        if (request.Regions is { } regions && (regions.Hosts is null || regions.Hosts.Any(h => h is null)
            || !regions.Hosts.Select(h => h.HostId).Order(StringComparer.Ordinal).SequenceEqual(request.Machines.Select(m => m.HostId).Order(StringComparer.Ordinal))))
            throw new ArgumentException("Give every selected host machine exactly one region.");
        return selected;
    }

    private readonly SemaphoreSlim conversionPlanning = new(1, 1);

    internal async Task CreateConversionTargetAsync(string id, string name, CancellationToken token)
    {
        string admin = credentials.Create("cluster:" + id, "admin");
        if (catalog.GetCluster(id) is { } existing)
        {
            if (existing.GatewayAdminTokenEnvironmentVariable != admin)
                throw new InvalidOperationException("A different cluster already uses this ID.");
            return;
        }
        await catalog.CreateAsync(new(id, name, "http://127.0.0.1:28016", admin), token);
    }

    // Automatic conversion uses one host: all nodes share its durable plugin storage without a manual mount.
    // The saved placement and immutable forward request keep retries on the same hosts, ports and inputs.
    internal async Task<ServerToClusterRequest> PrepareConversionAsync(ClusterDefinition cluster, DedicatedServerDefinition source,
        QuasarConfigProfile profile, Guid id, string sourceRevision, string work, Func<string, Task> report, CancellationToken token)
    {
        localHost?.Request();
        string placementFile = Path.Combine(work, "placement.json");
        ClusterSetupRequest placement;
        await conversionPlanning.WaitAsync(token);
        try
        {
            if (File.Exists(placementFile)) placement = Read<ClusterSetupRequest>(placementFile);
            else
            {
                var enrolled = machines.GetAll();
                var gatewayAddress = new Uri(cluster.GatewayUrl).Host.Trim('[', ']');
                var machine = enrolled.FirstOrDefault(h => h.Address == gatewayAddress)
                    ?? enrolled.FirstOrDefault(h => h.Id == ClusterLocalHost.HostId) ?? enrolled.FirstOrDefault()
                    ?? throw new InvalidOperationException("No cluster host is available. Install Quasar on Linux x64 or enroll a Linux host on Hosts, then retry.");
                placement = new(cluster.UniqueName, source.DisplayName, "", source.ConfigProfileId, machine.Id, 28000,
                    [new(machine.Id, 2)], HotSpares: 1, DefaultPlugins: false);
                placement = placement with { PlayerPort = FindConversionPort(placement, [machine]) };
                await WriteAsync(placementFile, placement, token);
            }
            var gateway = machines.Get(placement.GatewayHost) ?? throw new InvalidOperationException("The conversion's host enrollment was removed.");
            string origin = new UriBuilder("http", gateway.Address, placement.PlayerPort + 16).Uri.AbsoluteUri.TrimEnd('/');
            cluster = await catalog.ConfigureConversionAsync(cluster, origin, credentials.Create("cluster:" + cluster.UniqueName, "admin"), token);
        }
        finally { conversionPlanning.Release(); }
        var selected = Validate(placement, machines.GetAll());
        CheckReservedPorts(placement, selected);
        await WaitForHostsAsync(placement, selected, token, report);
        await report("Provisioning Dedicated Server and Magnetar");
        var ready = await runtime.EnsureManagedRuntimeReadyAsync(cancellationToken: token);
        if (!ready.IsReady) throw new InvalidOperationException(ready.FailureMessage);
        await runtime.UpdateManagedDedicatedServerForClusterAsync(null, token);
        string sdk = Path.Combine(runtime.ResolveInstalledMagnetarInstallDirectory(), "Libraries/MagnetarInterim/PluginSdk.dll");
        string sdkHash = ClusterDeploymentFiles.Hash(await File.ReadAllBytesAsync(sdk, token));
        cluster = await EnsureCompatiblePackageAsync(cluster, sdk, report, token);
        await report("Preparing the source server's plugins");
        string exported = Path.Combine(work, "plugins");
        var excluded = await ExportProfilePluginsAsync(cluster.UniqueName, source.DisplayName, source.ConfigProfileId,
            source.GetWorldSavePath(), profile, work, exported, token);
        if (excluded.Count != 0)
            throw new InvalidOperationException("Conversion cannot preserve plugins without source provenance: " + string.Join(", ", excluded));
        var pluginData = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(exported, "preparation.json"), token))!;
        if (pluginData["schemaVersion"]?.GetValue<int>() != 1 || pluginData["pluginSdkSha256"]?.GetValue<string>() != sdkHash)
            throw new InvalidDataException("Magnetar changed during plugin preparation. Resume conversion to prepare matching plugins.");
        await report("Freezing the source server's runtime and plugins");
        cluster = await FreezeDependenciesAsync(cluster, exported, sdk, sdkHash, token);
        var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, Json);
        var installed = await ClusterDeploymentFiles.PrepareAsync(bytes, ClusterDeploymentFiles.Hash(bytes), Path.Combine(work, "installation"), token);
        string join = credentials.Create("cluster:" + cluster.UniqueName, "join");
        var executors = selected.ToDictionary(h => h.Id, h => credentials.Resolve(credentials.Create("cluster:" + cluster.UniqueName, "executor:" + h.Id))!);
        var secrets = new HostContract.HostManagedCredentials(cluster.UniqueName,
            credentials.Resolve(cluster.GatewayAdminTokenEnvironmentVariable)!, credentials.Resolve(join)!, executors);
        foreach (var machine in selected) await hosts.InstallCredentialsAsync(Target(cluster, machine), secrets, token);
        return new(id, source.UniqueName, sourceRevision, NodeBinaryVersion(installed.Directory), placement.GatewayHost, placement.PlayerPort,
            join, HostContract.ManagedCredentialReference.Cluster(cluster.UniqueName, "token-file"),
            selected.Select(h => h.Address + (IPAddress.Parse(h.Address).AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "/32" : "/128")).ToArray(),
            selected.Select(h => new ClusterConversionHost(h.Id, h.CommandUrl, h.CredentialReference,
                HostContract.ManagedCredentialReference.Cluster(cluster.UniqueName, "executor:" + h.Id), h.Address, 2)).ToArray(),
            cluster.DependencyManifestSha256, cluster.PackageSelection!.Revision, NodePortBase(placement.PlayerPort), placement.HotSpares);
    }

    internal int FindConversionPort(ClusterSetupRequest request, EnrolledClusterHost[] selected)
    {
        for (int port = 28000; port <= 64000; port++)
        {
            try { CheckReservedPorts(request with { PlayerPort = port }, selected); return port; }
            catch (InvalidOperationException) { } // Try the next unallocated range.
        }
        throw new InvalidOperationException("No free cluster port range is available on this host.");
    }

    private async Task<ClusterDefinition> FreezeDependenciesAsync(ClusterDefinition cluster, string exported,
        string installedSdk, string installedSdkHash, CancellationToken token)
    {
        string ds = runtime.ResolveInstalledDedicatedServer64Path();
        var sources = new Dictionary<string, string> { ["DedicatedServer/DedicatedServer64"] = ds,
            ["DedicatedServer/Content"] = Path.Combine(Path.GetDirectoryName(ds)!, "Content"),
            ["Magnetar"] = runtime.ResolveInstalledMagnetarInstallDirectory(),
            ["CommonPlugins"] = Path.Combine(exported, "CommonPlugins"), ["DirectTransport"] = Path.Combine(exported, "DirectTransport") };
        if (ClusterDeploymentFiles.Hash(await File.ReadAllBytesAsync(installedSdk, token)) != installedSdkHash)
            throw new InvalidDataException("Magnetar changed during preparation. Resume to select a compatible cluster release.");
        var candidate = await dependencies.InspectAsync(cluster, sources, token);
        var selection = new ClusterDependencyRequest(candidate.ManifestSha256, cluster.PackageSelection!.Revision, cluster.DependencyManifestSha256);
        await dependencies.StageAsync(cluster, selection, sources, token);
        await catalog.SelectDependenciesAsync(cluster.UniqueName, selection, token);
        return catalog.GetCluster(cluster.UniqueName)!;
    }

    private async Task<ClusterDefinition> EnsureCompatiblePackageAsync(ClusterDefinition cluster,
        string installedSdk, Func<string, Task> report, CancellationToken token)
    {
        string gameVersion = runtime.GetInstalledVersions().DedicatedServerVersion;
        if (cluster.PackageSelection is { } selected)
        {
            var installed = await packages.GetInstalledAsync(new(selected.Version, selected.Sha256), token);
            if (ClusterDeploymentFiles.PluginSdkMismatch(installed.PackagePath, installedSdk) is null)
            {
                // A release built for another game version fails every node on its patches; there is no other to pick.
                if (ClusterDeploymentFiles.GameVersionMismatch(installed.PackagePath, gameVersion) is { } gameMismatch)
                    throw new InvalidOperationException($"Cluster release {selected.Version} cannot run on the installed Dedicated Server: {gameMismatch}");
                return cluster;
            }
        }

        await report("Downloading a cluster release compatible with Magnetar");
        var release = await packages.GetReleaseAsync(null, token);
        var package = await packages.StageAsync(new(release.Version, release.Sha256), token);
        if (ClusterDeploymentFiles.PluginSdkMismatch(package.PackagePath, installedSdk) is { } mismatch)
            throw new InvalidOperationException($"Cluster release {release.Version} cannot run on the installed Magnetar: {mismatch} "
                + "Resume after a compatible release is published.");
        if (ClusterDeploymentFiles.GameVersionMismatch(package.PackagePath, gameVersion) is { } game)
            throw new InvalidOperationException($"Cluster release {release.Version} cannot run on the installed Dedicated Server: {game} "
                + "Resume after a matching release is published.");
        await catalog.SelectPackageAsync(cluster.UniqueName, cluster.PackageSelection?.Revision ?? 0,
            package, "guided-setup-" + release.Version, token);
        return catalog.GetCluster(cluster.UniqueName)!;
    }

    private async Task ExportPluginsAsync(ClusterSetupRequest request, QuasarConfigProfile profile, string work, string destination, CancellationToken token)
    {
        var excluded = await ExportProfilePluginsAsync(request.UniqueName, request.DisplayName, request.ConfigProfileId,
            Path.Combine(work, "source-world"), profile, work, destination, token);
        if (DevBuilds(destination, Path.Combine(work, "preparation/Magnetar")) is { Length: > 0 } devBuilds)
            await StageAsync(request, 4, "Preparing identical plugins and canonical configuration (dev overrides, not the hub pins: "
                + string.Join("; ", devBuilds) + ")", null, token);
        if (excluded.Count != 0)
        {
            string names = string.Join(", ", excluded);
            logger?.LogWarning("Cluster {Cluster} setup leaves out local plugins without provenance metadata: {Plugins}. Cluster nodes run only plugins with a pinned source; a UI-plugin companion has one only when its plugin was installed from Quasar Hub.", request.UniqueName, names);
            await StageAsync(request, 4, "Preparing identical plugins and canonical configuration (left out, no provenance metadata: " + names + ")", null, token);
        }
    }

    /// <summary>True when a plugin export holds a plugin the cluster package supplies itself.</summary>
    internal static bool ExportHasClusterSuppliedPlugins(string exported)
    {
        string common = Path.Combine(exported, "CommonPlugins");
        return Directory.Exists(common)
            && Directory.EnumerateDirectories(common).Any(bundle => QuasarClusterProfileRules.IsProvidedPlugin(Path.GetFileName(bundle)));
    }

    internal async Task<IReadOnlyList<string>> ExportProfilePluginsAsync(string clusterId, string displayName,
        string profileId, string sourceWorld, QuasarConfigProfile profile, string work, string destination, CancellationToken token)
    {
        string magnetar = runtime.GetInstalledVersions().MagnetarPath;
        await RequirePreparationCommandAsync(magnetar, token);
        var selectedProfile = JsonSerializer.Deserialize<QuasarConfigProfile>(JsonSerializer.Serialize(profile, Json), Json)!;
        // The cluster package ships Direct Transport, Concealment and its role plugins; a profile copy of them would
        // make preparation fail ("extra plugins cannot replace required infrastructure"). Magnetar's managed exporter
        // adds direct-transport itself from its pinned Magnetar Hub entry, never a developer checkout.
        selectedProfile.Plugins.RemoveAll(p => QuasarClusterProfileRules.IsProvidedPlugin(p.PluginId));
        // The ordinary runtime preparer edits world configuration. Keep those edits out of the pinned seed.
        string preparationWorld = Path.Combine(work, "preparation/world");
        if (Directory.Exists(preparationWorld)) Directory.Delete(preparationWorld, true);
        await ClusterWorldFiles.CopyAsync(sourceWorld, preparationWorld, token);
        var source = new DedicatedServerDefinition { UniqueName = "setup-" + clusterId, DisplayName = displayName,
            InGameServerName = displayName, ConfigProfileId = profileId,
            DedicatedServerAppDataPath = Path.Combine(work, "preparation/DedicatedServer"), MagnetarAppDataPath = Path.Combine(work, "preparation/Magnetar"),
            WorldPath = Path.Combine(work, "preparation"), WorldSaveName = "world" };
        var prepared = await preparer.PrepareAsync(source, runtime.ResolveInstalledDedicatedServer64Path(), MagnetarLaunchArgumentStyle.Current, token, selectedProfile, magnetar);
        if (prepared.UnresolvedPluginIds is { Count: > 0 } unresolved)
            throw new InvalidOperationException("No plugin hub or dev folder lists the selected plugins " + string.Join(", ", unresolved)
                + ". Register the hub that lists them in Configs → Developer, or remove them from the profile.");
        PrepareAgentMetadata(prepared.MagnetarAppDataPath);
        PrepareCompanionMetadata(prepared.MagnetarAppDataPath, preparer.GetOwnedCompanions());
        RemoveDirectTransportDevSource(prepared.MagnetarAppDataPath);
        UseReleaseBuilds(prepared.MagnetarAppDataPath);
        var excluded = ExcludeLocalPluginsWithoutProvenance(prepared.MagnetarAppDataPath);
        if (Directory.Exists(destination)) Directory.Delete(destination, true); // Export has no committed receipt yet.
        await RunMagnetarAsync(magnetar, ["-prepareManaged", destination, "-config", prepared.MagnetarAppDataPath,
            "-profile", Path.Combine(prepared.MagnetarAppDataPath, "Profiles/Current.xml"),
            "-ds64", prepared.DedicatedServer64Path, "-consent", "deny", "-noupdate"], prepared.GitHubToken, token);
        RequireStagedPrebuilts(destination, prepared.MagnetarAppDataPath);
        if (DevBuilds(destination, prepared.MagnetarAppDataPath) is { Length: > 0 } devBuilds)
            logger?.LogWarning("Cluster {Cluster} plugins are dev overrides, built from dev folders instead of their hub pins: {Plugins}. "
                + "Remove the dev folders in Configs → Developer and stage the profile again to return to the hub builds.", clusterId, string.Join("; ", devBuilds));
        return excluded;
    }
    // The exported plugins Magnetar built from a dev folder, as "id commit from folder".
    internal static string[] DevBuilds(string exported, string config)
    {
        var folders = (XDocument.Load(Path.Combine(config, "Sources/sources.xml")).Root?.Element("LocalPluginSources")?.Elements("LocalPlugin") ?? [])
            .GroupBy(source => source.Element("Name")?.Value.Trim() ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().Element("Folder")?.Value, StringComparer.OrdinalIgnoreCase);
        return (JsonNode.Parse(File.ReadAllText(Path.Combine(exported, "preparation.json")))?["plugins"]?.AsArray() ?? [])
            .Where(plugin => plugin?["source"]?.GetValue<string>() == "dev-folder")
            .Select(plugin => (Id: plugin!["id"]?.GetValue<string>() ?? "", Commit: plugin["commit"]?.GetValue<string>() ?? ""))
            .Select(plugin => $"{plugin.Id} {plugin.Commit[..Math.Min(12, plugin.Commit.Length)]}"
                + (folders.GetValueOrDefault(plugin.Id) is { } folder ? " from " + folder : ""))
            .ToArray();
    }
    // Magnetar exports every local plugin it finds. Only the prebuilt plugins Quasar staged, with the assembly
    // hashes it verified, may come out as prebuilt, and each of them must. Magnetar loads a plugin before it
    // copies the plugin's folder, so each exported bundle must still hold exactly the files Quasar verified:
    // the same bytes, apart from the manifest Magnetar rewrites and the source-metadata.xml it adds.
    internal static void RequireStagedPrebuilts(string exported, string config)
    {
        var staged = QuasarPrebuiltPlugin.ReadStaged(config);
        var prebuilt = (JsonNode.Parse(File.ReadAllText(Path.Combine(exported, "preparation.json")))?["plugins"]?.AsArray() ?? [])
            .Where(plugin => plugin?["source"]?.GetValue<string>() == "prebuilt")
            .Select(plugin => (Id: plugin!["id"]?.GetValue<string>() ?? "", Sha256: plugin["assemblySha256"]?.GetValue<string>()))
            .ToArray();
        var unexpected = prebuilt.Where(plugin => staged.GetValueOrDefault(plugin.Id)?.GetValueOrDefault(plugin.Id + ".dll") != plugin.Sha256)
            .Select(plugin => plugin.Id)
            .Concat(staged.Keys.Where(id => !prebuilt.Any(plugin => string.Equals(plugin.Id, id, StringComparison.OrdinalIgnoreCase))))
            .Concat(staged.Where(pair => prebuilt.Any(plugin => string.Equals(plugin.Id, pair.Key, StringComparison.OrdinalIgnoreCase))
                    && !ShipsStagedFiles(Path.Combine(exported, "CommonPlugins", pair.Key), pair.Key, pair.Value))
                .Select(pair => pair.Key + " (its exported files differ from the ones staged)"))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        if (unexpected.Length != 0)
            throw new InvalidDataException("Magnetar's plugin export does not match the prebuilt plugins Quasar staged: "
                + string.Join(", ", unexpected) + ". Check the plugins in " + QuasarPrebuiltPlugin.FileName + " and in "
                + Path.Combine(config, "Local") + ", then stage again.");
    }
    private static bool ShipsStagedFiles(string bundle, string id, IReadOnlyDictionary<string, string> files)
    {
        if (!Directory.Exists(bundle)) return false;
        var shipped = Directory.EnumerateFiles(bundle, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(bundle, file).Replace(Path.DirectorySeparatorChar, '/')).ToHashSet(StringComparer.Ordinal);
        return shipped.SetEquals(files.Keys.Append("source-metadata.xml")) && files.Where(file => file.Key != id + ".xml")
            .All(file => ClusterDeploymentFiles.Hash(File.ReadAllBytes(Path.Combine(bundle, file.Key))) == file.Value);
    }
    internal static void RemoveDirectTransportDevSource(string config)
    {
        string path = Path.Combine(config, "Sources/sources.xml");
        var sources = XDocument.Load(path);
        foreach (var source in sources.Root?.Element("LocalPluginSources")?.Elements("LocalPlugin")
            .Where(source => string.Equals(source.Element("Name")?.Value, "direct-transport", StringComparison.OrdinalIgnoreCase))
            .ToArray() ?? []) source.Remove();
        sources.Save(path);
    }
    // Every node runs the frozen export, so dev folders build release there whatever their
    // Debug build setting for regular servers. A dev folder that overrides a core plugin
    // (linux-compat, dotnet-compat, error-reporting) is never in the profile, and Magnetar
    // builds an unlisted dev folder as debug, so it gets a release entry of its own.
    internal static void UseReleaseBuilds(string config)
    {
        string path = Path.Combine(config, "Profiles/Current.xml"), sources = Path.Combine(config, "Sources/sources.xml");
        var profile = XDocument.Load(path);
        var devFolder = profile.Root!.Element("DevFolder") ?? new XElement("DevFolder");
        if (devFolder.Parent is null) profile.Root.Add(devFolder);
        var listed = devFolder.Elements("LocalFolderConfig").Select(c => c.Element("Id")?.Value.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string id in CoreDevOverrides(sources).Where(id => !listed.Contains(id)))
            devFolder.Add(new XElement("LocalFolderConfig", new XElement("Id", id), new XElement("DebugBuild", "false")));
        foreach (var debugBuild in devFolder.Elements("LocalFolderConfig").Elements("DebugBuild"))
            debugBuild.Value = "false";
        profile.Save(path);
    }
    // Core plugin ids that a registered dev folder overrides in this Magnetar config.
    internal static string[] CoreDevOverrides(string sources) => !File.Exists(sources) ? [] :
        XDocument.Load(sources).Root?.Element("LocalPluginSources")?.Elements("LocalPlugin")
            .Select(source => source.Element("Name")?.Value.Trim() ?? "")
            .Where(id => QuasarPluginCatalogService.CorePluginIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
    // The Registry admits a node only when its MySandboxGame.BuildVersion equals the specification's
    // binaryVersion. That is the assembly version of Sandbox.Game.dll ("0.1.1.0"), not the game version
    // Magnetar reports ("1210014"); with the latter every node was rejected with "binary version".
    internal static string NodeBinaryVersion(string installation)
    {
        string assembly = Path.Combine(installation, "Dependencies/payload/DedicatedServer/DedicatedServer64/Sandbox.Game.dll");
        if (!File.Exists(assembly)) throw new InvalidDataException("The frozen Dedicated Server has no Sandbox.Game.dll; its build version cannot be determined.");
        return System.Reflection.AssemblyName.GetAssemblyName(assembly).Version?.ToString()
            ?? throw new InvalidDataException("Sandbox.Game.dll has no assembly version.");
    }
    // informationalVersion is the build version that carries the source commit. It defaults to this
    // assembly's own; a caller can supply one so the result does not depend on how this build was made.
    /// <summary>The source commit of this Quasar build, which is the commit its bundled Agent is pinned to; null for a
    /// build without commit provenance.</summary>
    internal static string? AgentCommit(string? informationalVersion = null)
    {
        string version = informationalVersion
            ?? System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(
                typeof(ClusterSetupService).Assembly)?.InformationalVersion ?? "";
        var commit = Regex.Match(version, "(?:\\+|\\.)[a-fA-F0-9]{40}(?:$|[^a-fA-F0-9])");
        return commit.Success ? Regex.Match(commit.Value, "[a-fA-F0-9]{40}").Value : null;
    }

    /// <summary>The commits whose Agent source equals this build's (see RecordQuasarAgentSourceCommits in
    /// Quasar.csproj); empty for a build made without git history.</summary>
    internal static IReadOnlySet<string> AgentSourceCommits(string? metadata = null) =>
        (metadata ?? System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(
                typeof(ClusterSetupService).Assembly).FirstOrDefault(a => a.Key == "QuasarAgentSourceCommits")?.Value ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(c => Regex.IsMatch(c, "^[a-fA-F0-9]{40}$"))
            .Select(c => c.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    internal static void PrepareAgentMetadata(string config, string? informationalVersion = null)
    {
        string local = Path.Combine(config, "Local"), assembly = Path.Combine(local, "Quasar.Agent.dll");
        if (!File.Exists(assembly)) throw new InvalidDataException("The Quasar release is missing its Agent plugin.");
        // Agent version attributes are deliberately omitted for content-based drift detection.
        // The worker and its bundled Agent are built from the same release source checkout.
        string sha = AgentCommit(informationalVersion)
            ?? throw new InvalidDataException("The Quasar build has no source commit provenance. Install a published Quasar build before guided setup.");
        string folder = Path.Combine(local, "Quasar.Agent"); Directory.CreateDirectory(folder);
        foreach (string file in new[] { "Quasar.Agent.dll", "Magnetar.Protocol.dll", "0Harmony.dll" })
            File.Copy(Path.Combine(local, file), Path.Combine(folder, file), true);
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        new XDocument(new XElement("PluginData", new XAttribute(XNamespace.Xmlns + "xsi", xsi), new XAttribute(xsi + "type", "GitHubPlugin"),
            new XElement("Id", "quasar-agent"), new XElement("FriendlyName", "Quasar Agent"), new XElement("RepoId", "CometWorks/quasar"),
            new XElement("Commit", sha), new XElement("Runtimes", "CoreCLR"), new XElement("Platforms", "Linux"))).Save(Path.Combine(folder, "Quasar.Agent.xml"));
        File.Delete(assembly);
        var current = XDocument.Load(Path.Combine(config, "Profiles/Current.xml"));
        foreach (var item in current.Root!.Element("Local")!.Elements().Where(e => e.Value == "Quasar.Agent.dll")) item.Value = "quasar-agent";
        current.Save(Path.Combine(config, "Profiles/Current.xml"));
    }
    // A UI-plugin companion is pinned to its plugin's Quasar Hub repository at the installed commit, the
    // source Quasar built it from. Like the Agent it moves into its own bundle folder, with the shared
    // Magnetar.Protocol and Harmony assemblies the runtime preparer deploys only once into Local/.
    // Companions of UI plugins without a Quasar Hub install record (dev folders) are left as they are,
    // so ExcludeLocalPluginsWithoutProvenance names them.
    internal static void PrepareCompanionMetadata(string config, IEnumerable<UiPluginCompanion> companions)
    {
        string local = Path.Combine(config, "Local"), profile = Path.Combine(config, "Profiles/Current.xml");
        var current = XDocument.Load(profile);
        var items = current.Root!.Element("Local")?.Elements().ToArray() ?? [];
        foreach (var companion in companions)
        {
            string entry = Path.GetFileName(companion.EntryAssemblyPath), name = Path.GetFileNameWithoutExtension(entry);
            var item = items.FirstOrDefault(i => string.Equals(i.Value.Trim(), entry, StringComparison.OrdinalIgnoreCase));
            var install = Plugins.QuasarUiPluginHubCatalogService.ReadInstallMetadata(companion.PluginDirectory);
            if (item is null || install is null || !File.Exists(Path.Combine(local, entry)) || !Directory.Exists(companion.OutputDirectory)
                || !Regex.IsMatch(install.Commit, "^[a-fA-F0-9]{40}$") || !Regex.IsMatch(install.RepoId, "^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")
                || !Regex.IsMatch(companion.Id, "^[A-Za-z0-9_.-]+$") || companion.Id is "." or ".." or "quasar-agent")
                continue;
            string folder = Path.Combine(local, name);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
            foreach (string file in Directory.GetFiles(companion.OutputDirectory).Select(path => Path.GetFileName(path))
                         .Where(file => !DedicatedServerRuntimePreparer.ShouldSkipCompanionDeploymentFile(file))
                         .Concat(["Magnetar.Protocol.dll", "0Harmony.dll"]))
                if (File.Exists(Path.Combine(local, file))) File.Copy(Path.Combine(local, file), Path.Combine(folder, file));
            XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
            new XDocument(new XElement("PluginData", new XAttribute(XNamespace.Xmlns + "xsi", xsi), new XAttribute(xsi + "type", "GitHubPlugin"),
                new XElement("Id", companion.Id), new XElement("FriendlyName", companion.PluginDisplayName + " (Magnetar companion)"),
                new XElement("RepoId", install.RepoId), new XElement("Commit", install.Commit.ToLowerInvariant()),
                new XElement("Runtimes", "CoreCLR"), new XElement("Platforms", "Linux"))).Save(Path.Combine(folder, name + ".xml"));
            File.Delete(Path.Combine(local, entry));
            item.Value = companion.Id;
        }
        current.Save(profile);
    }
    // Managed preparation accepts a local binary only with GitHubPlugin provenance metadata next to it
    // (<name>.xml or <name>.dll.xml), and Magnetar fails the whole preparation on the first one without.
    // What is still without metadata here, a UI-plugin companion not installed from Quasar Hub, is left
    // out of the cluster profile and named to the operator.
    internal static IReadOnlyList<string> ExcludeLocalPluginsWithoutProvenance(string config)
    {
        string local = Path.Combine(config, "Local"), profile = Path.Combine(config, "Profiles/Current.xml");
        var current = XDocument.Load(profile);
        var excluded = new List<string>();
        foreach (var item in current.Root!.Element("Local")?.Elements().ToArray() ?? [])
        {
            string name = item.Value.Trim();
            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name != Path.GetFileName(name)) continue;
            string assembly = Path.Combine(local, name);
            if (File.Exists(Path.ChangeExtension(assembly, ".xml")) || File.Exists(assembly + ".xml")) continue;
            item.Remove();
            excluded.Add(Path.GetFileNameWithoutExtension(name));
        }
        if (excluded.Count != 0) current.Save(profile);
        return excluded;
    }
    internal static async Task RequirePreparationCommandAsync(string executable, CancellationToken token)
    {
        string help = await RunMagnetarAsync(executable, ["-help"], null, token);
        if (!help.Contains("-prepareManaged", StringComparison.Ordinal))
            throw new InvalidOperationException("The installed Magnetar release does not support managed plugin preparation. Update Magnetar to a release providing -prepareManaged, then resume this setup. No game server was started.");
    }
    private static async Task<string> RunMagnetarAsync(string executable, string[] arguments, string? githubToken, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        foreach (string name in start.Environment.Keys.Where(k => k.StartsWith("CLUSTER_", StringComparison.Ordinal) || k.StartsWith("QSR_MANAGED_", StringComparison.Ordinal)).ToArray()) start.Environment.Remove(name);
        if (!string.IsNullOrEmpty(githubToken)) start.Environment["PULSAR_GITHUB_TOKEN"] = githubToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromMinutes(15));
        using var process = Process.Start(start) ?? throw new IOException("Could not start Magnetar preparation.");
        var output = DrainAsync(process.StandardOutput, deadline.Token); var error = DrainAsync(process.StandardError, deadline.Token);
        try { await process.WaitForExitAsync(deadline.Token); }
        catch { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None); } throw; }
        string text = await output, failure = await error;
        if (process.ExitCode != 0) throw new InvalidOperationException("Magnetar preparation failed: " + failure + text);
        return text;
    }
    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token)
    {
        char[] buffer = new char[8192]; string tail = ""; int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        { tail += new string(buffer, 0, count); if (tail.Length > 16384) tail = tail[^16384..]; }
        return tail;
    }
}
