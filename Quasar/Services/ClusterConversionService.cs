using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Quasar.ClusterDeployment;
using Quasar.Models;
using Quasar.Services.Backup;
using Quasar.Services.PluginSdk;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Services;

public sealed record ClusterConversionHost(string HostId, string CommandUrl, string TokenEnvironmentVariable,
    string ExecutorTokenEnvironmentVariable, string Address, int RegularNodes = 1);
/// <summary><paramref name="HotSpares"/>: how many hot spares the cluster has. Quasar only writes that many spare slots into
/// the specification; the cluster promotes and refills them (cluster ManagedDeployment.md "Hot spares").</summary>
public sealed record ServerToClusterRequest(Guid Id, string Server, string SourceRevision, string BinaryVersion,
    string GatewayHost, int SteamPort, string JoinTokenEnvironmentVariable, string AdminTokensFileEnvironmentVariable,
    string[] InternalNetworks, ClusterConversionHost[] Hosts, string? DependencySha256 = null, long? PackageRevision = null,
    int? NodePortBase = null, int HotSpares = 0, bool Automatic = false, bool CreateCluster = false)
{
    public static ServerToClusterRequest ForServer(Guid id, string server, bool createCluster) =>
        new(id, server, "", "", "", 0, "", "", [], [], Automatic: true, CreateCluster: createCluster);
}
public sealed record ClusterToServerRequest(Guid Id, string UniqueName, string DisplayName, int Port,
    string ConfigProfileId, string SourceLifecycle);
public sealed record ClusterConversionReview(string SourceRevision, string ProfileName, string[] Plugins,
    DateTimeOffset? PluginConfigurationCapturedAt, int ConfigurablePlugins, string[] Warnings);
public sealed record ClusterConversionStatus(Guid Id, string Cluster, string Direction, string Phase, string? Destination,
    string? Error, DateTimeOffset UpdatedAt, int Stage = 0)
{
    internal static int StageCount(string direction) => direction == "to-cluster" ? 8 : 4;
}

/// <summary>Copy-based offline conversion. Source lifecycle locks cover snapshot and destination publication.</summary>
public sealed class ClusterConversionService(ClusterCatalog clusters, DedicatedServerCatalog servers,
    DedicatedServerSupervisor supervisor, ServerRestoreCoordinator stoppedServers, QuasarConfigProfileCatalog profiles,
    PluginConfigService pluginConfigs, ClusterDependencyService dependencies, ClusterHostClient hosts,
    ClusterDeploymentService deployments, ClusterBackupService clusterBackups, QuasarBackupService serverBackups,
    ClusterOperationStore operations, WebServiceOptions options, ClusterWorkshopModStager modStager, ClusterSetupService? setup = null,
    SteamLoginTokenStore? steamLoginTokens = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, ClusterConversionStatus> progress = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> gates = new();
    private string Root => Path.Combine(options.BackupDirectory, "Conversions");
    public event Action? Changed;
    private string Workspace(Guid id) => Path.Combine(Root, id.ToString("N"));

    public ClusterConversionStatus? GetStatus(Guid id)
    {
        if (progress.TryGetValue(id, out var value)) return value;
        string path = Path.Combine(Workspace(id), "progress.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<ClusterConversionStatus>(File.ReadAllBytes(path), Json) : null;
    }

    public (string Cluster, string Direction, JsonElement Request) GetRequest(Guid id)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Workspace(id), "request.json")));
        var root = document.RootElement;
        return (root.GetProperty("cluster").GetString()!, root.GetProperty("direction").GetString()!, root.GetProperty("request").Clone());
    }

    public async Task<string[]> ReviewPluginsAsync(string clusterId, CancellationToken token)
    {
        var cluster = clusters.GetCluster(clusterId) ?? throw new KeyNotFoundException("Cluster was not found.");
        var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
        return ReadPluginPins(Path.Combine(inputs.DependencyDirectory, "payload/CommonPlugins"))
            .Select(p => p.Key + " @ " + p.Value).Order(StringComparer.Ordinal).ToArray();
    }

    // Each bundle's pin: its source commit, or "sha256:<hash>" for a prebuilt plugin pinned by its assembly.
    internal static Dictionary<string, string> ReadPluginPins(string common) => Directory.EnumerateDirectories(common)
        .Select(folder =>
        {
            string assembly = Path.Combine(folder, Path.GetFileName(folder) + ".dll");
            var data = XDocument.Load(Path.ChangeExtension(assembly, ".xml")).Root!;
            return ClusterPluginBundles.IsPinned(data, () => ClusterDeploymentFiles.Hash(File.ReadAllBytes(assembly))) ? data
                : throw new InvalidDataException($"Plugin {Path.GetFileName(folder)} has neither an exact source commit nor a matching assembly pin.");
        })
        .ToDictionary(data => data.Element("Id")!.Value, data => data.Element("Commit")?.Value
            ?? "sha256:" + data.Element(ClusterPluginBundles.AssemblySha256)!.Value, StringComparer.OrdinalIgnoreCase);

    public ClusterConversionReview ReviewServer(string name)
    {
        var server = servers.GetServer(name) ?? throw new KeyNotFoundException("Server was not found.");
        var profile = profiles.GetProfile(server.ConfigProfileId) ?? throw new InvalidOperationException("Source server needs a configuration profile.");
        var snapshot = pluginConfigs.GetLastKnownConfigsForServer(name);
        var warnings = new List<string>();
        if (!string.IsNullOrEmpty(profile.RootSettings.ServerPassword) || profile.RootSettings.GroupId != 0
            || profile.RootSettings.Banned.Count != 0 || profile.RootSettings.Reserved.Count != 0)
            warnings.Add("This cluster package cannot transfer password, group whitelist, bans or reserved slots. Conversion is blocked to preserve access restrictions.");
        if (profile.SessionSettings.OnlineMode != 1)
            warnings.Add("This cluster package does not transfer non-public online modes. Conversion is blocked to preserve access restrictions.");
        if (profile.Plugins.Count > 0 && snapshot is null)
            warnings.Add("No recorded plugin settings. Connect the source Agent once before stopping the server, then review again.");
        if (snapshot?.Plugins.Any(p => string.IsNullOrWhiteSpace(p.ConfigType)
            || (p.AdditionalConfigurations ?? []).Any(c => string.IsNullOrWhiteSpace(c.ConfigType))) == true)
            warnings.Add("A plugin configuration has no unambiguous SDK type. Custom providers or conflicting live configuration copies require review before automatic transfer.");
        if (pluginConfigs.GetEdits(name).Pending.Length != 0)
            warnings.Add("Plugin settings saved while the server was stopped are still pending. Start the server once to apply them, or discard them on the Plugins page.");
        return new(Hash(new { server, profile, snapshot }), profile.Name,
            profile.Plugins.Select(p => p.DisplayName + " (" + p.PluginId + ", " + p.SelectedVersion + ")").ToArray(),
            snapshot?.CapturedAtUtc, snapshot?.Plugins.Length ?? 0, warnings.ToArray());
    }

    public Task<ClusterOperation> ToClusterAsync(string clusterId, ServerToClusterRequest request, string key, string actor, CancellationToken token) =>
        RunAsync(clusterId, request.Id, "to-cluster", key, actor, request,
            ct => ConvertToClusterAsync(clusterId, request, key, actor, ct), token);

    private async Task<ClusterConversionStatus> ConvertToClusterAsync(string clusterId, ServerToClusterRequest request,
        string key, string actor, CancellationToken ct)
    {
        if (Completed(request.Id) is { } completed) return completed;
        if (!stoppedServers.TryBeginRestore(request.Server, out var reservation))
            throw new InvalidOperationException("Source server has another offline operation in progress.");
        using (reservation)
        {
            if (request.Automatic)
            {
                var source = servers.GetServer(request.Server) ?? throw new KeyNotFoundException("Source server was not found.");
                // Refuse known unsafe migrations before interrupting the running source.
                var review = ReviewServer(request.Server);
                if (review.Warnings.Length != 0) throw new InvalidOperationException(string.Join(" ", review.Warnings));
                ValidateAdmission(profiles.GetProfile(source.ConfigProfileId)!);
                if (setup is null) throw new InvalidOperationException("Automatic cluster provisioning is unavailable.");
                if (request.CreateCluster)
                    await setup.CreateConversionTargetAsync(clusterId, source.DisplayName, ct);
                RequireEmptyOrResuming(clusters.GetCluster(clusterId) ?? throw new KeyNotFoundException("Cluster was not found."), request.Id);
                await StageAsync(request.Id, clusterId, "to-cluster", 1, "Saving and stopping the source server", ct);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMinutes(5));
                // StopServerAsync marks the process Stopping before its first await. Do that before
                // publishing Off so reconciliation cannot start a competing stop with a kill timeout.
                var stopping = supervisor.IsServerProcessActive(request.Server)
                    ? supervisor.StopServerAsync(request.Server, returnAfter: null, cancellationToken: deadline.Token)
                    : Task.CompletedTask;
                try
                {
                    if (source.GoalState != DedicatedServerGoalState.Off || source.AutoStart)
                        await servers.SetGoalStateAsync(request.Server, DedicatedServerGoalState.Off, ct);
                }
                finally { await stopping; }
                while (supervisor.IsServerProcessActive(request.Server))
                    await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
            }
            return await clusters.WithLifecycleAsync(clusterId, async cluster =>
            {
                if (Completed(request.Id) is { } done) return done;
                string activationReceipt = Path.Combine(Workspace(request.Id), "activation.json");
                if (File.Exists(activationReceipt))
                {
                    await StageAsync(request.Id, clusterId, "to-cluster", 8, "Activating the stopped destination", ct);
                    var resume = JsonSerializer.Deserialize<ClusterDeploymentRequest>(await File.ReadAllBytesAsync(activationReceipt, ct), Json)!;
                    RequireStopped(servers.GetServer(request.Server) ?? throw new InvalidOperationException("Source server was removed."));
                    if (cluster.ActiveDeployment?.Revision != resume.Revision)
                        await deployments.ActivateCoreAsync(cluster, resume, ct);
                    return await CompleteToClusterAsync(request, clusterId, ct);
                }
                RequireEmpty(cluster);
                if (request.Automatic)
                {
                    string plan = Path.Combine(Workspace(request.Id), "automatic-request.json");
                    // A plan frozen by an earlier Quasar release holds Concealment or another plugin the cluster package
                    // ships, which its preparation refuses. Plan again: preparation exports and freezes anew.
                    if (File.Exists(plan) && ClusterSetupService.ExportHasClusterSuppliedPlugins(Path.Combine(Workspace(request.Id), "plugins")))
                        File.Delete(plan);
                    if (!File.Exists(plan))
                    {
                        var stopped = servers.GetServer(request.Server)!;
                        RequireStopped(stopped);
                        var reviewed = ReviewServer(request.Server);
                        if (reviewed.Warnings.Length != 0) throw new InvalidOperationException(string.Join(" ", reviewed.Warnings));
                        var preparedRequest = await setup!.PrepareConversionAsync(cluster, stopped, profiles.GetProfile(stopped.ConfigProfileId)!,
                            request.Id, reviewed.SourceRevision, Workspace(request.Id),
                            phase => StageAsync(request.Id, clusterId, "to-cluster", 2, phase, ct), ct);
                        await WriteAsync(plan, preparedRequest, ct);
                    }
                    request = JsonSerializer.Deserialize<ServerToClusterRequest>(await File.ReadAllBytesAsync(plan, ct), Json)!;
                    cluster = clusters.GetCluster(clusterId)!;
                }
                var source = servers.GetServer(request.Server) ?? throw new KeyNotFoundException("Source server was not found.");
                RequireStopped(source);
                var review = ReviewServer(source.UniqueName);
                if (review.SourceRevision != request.SourceRevision) throw new InvalidOperationException("Source settings changed; review the conversion again.");
                if (review.Warnings.Length != 0) throw new InvalidOperationException(string.Join(" ", review.Warnings));
                ValidateTopology(cluster, request);
                if (request.DependencySha256 != cluster.DependencyManifestSha256 || request.PackageRevision != cluster.PackageSelection?.Revision)
                    throw new InvalidOperationException("Destination release or dependency snapshot changed; review it again.");
                var profile = profiles.GetProfile(source.ConfigProfileId)!;
                ValidateAdmission(profile);
                var snapshot = pluginConfigs.GetLastKnownConfigsForServer(source.UniqueName);
                string work = Workspace(request.Id);
                await StageAsync(request.Id, clusterId, "to-cluster", 3, "Verifying release and dependencies", ct);
                var installation = await InstallationAsync(cluster, work, ct);
                VerifyPluginSelection(profile, installation.Directory);
                if (request.HotSpares > 0)
                    ClusterDeploymentFiles.RequireHotSpares(Path.Combine(installation.Directory, "Package"));
                await StageAsync(request.Id, clusterId, "to-cluster", 4, "Backing up the stopped source", ct);
                string backupReceipt = Path.Combine(work, "source-backups.json");
                if (!File.Exists(backupReceipt))
                {
                    var (serverArchive, worldArchive) = await serverBackups.WriteConversionBackupsAsync(source.UniqueName, reservation, ct);
                    await WriteAsync(backupReceipt, new { serverArchive, worldArchive, server = source, profile, snapshot }, ct);
                }
                string seed = Path.Combine(work, "source-world");
                await ClusterWorldFiles.CopyAsync(source.GetWorldSavePath(), seed, ct);
                profile.ClusterProfile = true; // Configure the destination copy before staging its world.
                QuasarClusterProfileRules.EnsureRequiredMod(profile);
                string effective = Path.Combine(work, "effective-world");
                if (!Directory.Exists(effective)) await ClusterWorldFiles.CopyAsync(seed, effective, ct);
                await WorldSandboxConfigEditor.WriteProfileAsync(Path.Combine(effective, "Sandbox.sbc"), profile, source.InGameWorldName, ct, clusterNode: true);
                if (File.Exists(Path.Combine(effective, "Sandbox_config.sbc")))
                    await WorldSandboxConfigEditor.WriteProfileAsync(Path.Combine(effective, "Sandbox_config.sbc"), profile, source.InGameWorldName, ct, clusterNode: true);
                await StageAsync(request.Id, clusterId, "to-cluster", 5, "Converting the world", ct);
                string converted = Path.Combine(work, "split-world");
                await ConvertOnceAsync(installation.Directory, "to-split", effective, converted, [], ct);
                string worldArchivePath = Path.Combine(work, "split-world.tar");
                string worldHash = await ClusterWorldFiles.PackAsync(converted, worldArchivePath, ct);
                // The packaged generator refuses a world whose mods have no verified payload: stage them as guided
                // setup does.
                string modWork = Path.Combine(work, "mod-stage"), modArchive = Path.Combine(modWork, "mods.tar");
                ClusterSetupService.DeleteModStage(work);
                await StageAsync(request.Id, clusterId, "to-cluster", 6, "Staging the profile's Workshop mods", ct);
                Directory.CreateDirectory(modWork); ClusterWorldFiles.Private(modWork);
                var mods = await modStager.StageProfileAsync(profile, modWork, ct, null);
                string modHash = await ClusterWorldFiles.PackAsync(mods.Directory, modArchive, ct, requireCheckpoint: false);
                string installationArchive = Path.Combine(work, "installation.tar");
                using (var output = new FileStream(installationArchive, FileMode.Create))
                    await ClusterDeploymentFiles.ExportAsync(installation.Directory, output, ct);
                await StageAsync(request.Id, clusterId, "to-cluster", 7, "Distributing verified inputs to Hosts", ct);
                var preparationHosts = new List<ClusterPreparationHost>();
                var paths = new Dictionary<string, HostContract.HostConversionPaths>();
                foreach (var host in request.Hosts)
                {
                    var target = Target(cluster, host);
                    if (host.HostId == request.GatewayHost)
                        await ClusterSteamClientLibrary.ProvisionAsync(hosts, target, ClusterTestFrontend.FromEnvironment(), null, ct);
                    var installed = await hosts.TransferConversionInputAsync(target, request.Id, "installation", installationArchive, installation.InputsSha256, ct);
                    var world = await hosts.TransferConversionInputAsync(target, request.Id, "world", worldArchivePath, worldHash, ct);
                    var hostMods = await hosts.TransferConversionInputAsync(target, request.Id, "mods", modArchive, modHash, ct);
                    if (installed.HostId != host.HostId || world.HostId != host.HostId || hostMods.HostId != host.HostId)
                        throw new InvalidDataException("Conversion Host identity mismatch.");
                    paths.Add(host.HostId, world);
                    preparationHosts.Add(new(host.HostId, host.CommandUrl, host.TokenEnvironmentVariable,
                        host.ExecutorTokenEnvironmentVariable, installed.Directory, world.Directory, world.ConfigurationDirectory, hostMods.Directory));
                }
                var withMods = JsonNode.Parse(await SpecificationAsync(cluster, source, profile, snapshot, request, converted, paths, ct))!.AsObject();
                QuasarCommandAliases.ApplyToCanonical(withMods["pluginConfigurations"]!.AsObject(), profile);
                ClusterWorkshopModStager.AddToSpecification(withMods, mods, await ClusterWorkshopModStager.ProfileSettingsXmlAsync(
                    Path.Combine(modWork, "profile-patch"), mods.Profile, source.InGameWorldName, ct));
                string specification = withMods.ToJsonString(Json);
                var preparation = new ClusterPreparationRequest(installation.InputsSha256, specification, cluster.GatewayUrl, preparationHosts.ToArray());
                await StageAsync(request.Id, clusterId, "to-cluster", 8, "Preparing and validating the destination", ct);
                // Preparation owns immutable files only; activation below owns publication under this lifecycle lock.
                var prepared = await deployments.PrepareAsync(clusterId, preparation, "convert-prepare-" + request.Id + "-" + key, actor, ct);
                if (prepared.State != ClusterOperationState.Succeeded) throw new InvalidOperationException(prepared.Error?.Message ?? "Host preparation failed.");
                var activation = prepared.Result!.Value.Deserialize<ClusterDeploymentRequest>(Json)!;
                RequireStopped(servers.GetServer(source.UniqueName) ?? throw new InvalidOperationException("Source server was removed."));
                if (ReviewServer(source.UniqueName).SourceRevision != request.SourceRevision) throw new InvalidOperationException("Source settings changed during conversion.");
                profile.ConfigProfileId = "converted-" + request.Id.ToString("N");
                profile.Name = cluster.DisplayName + " (converted)";
                profile.Plugins.RemoveAll(plugin => QuasarClusterProfileRules.IsProvidedPlugin(plugin.PluginId));
                await profiles.UpsertAsync(profile, ct);
                await clusters.RecordConversionProfileAsync(cluster, profile.ConfigProfileId, ct);
                cluster = clusters.GetCluster(clusterId)!;
                await ClusterWorldFiles.VerifyAsync(source.GetWorldSavePath(), await ClusterDeploymentFiles.InspectAsync(seed, ct), ct);
                await WriteAsync(activationReceipt, activation, ct);
                await deployments.ActivateCoreAsync(cluster, activation, ct);
                return await CompleteToClusterAsync(request, clusterId, ct);
            }, ct);
        }
    }

    public Task<ClusterOperation> ToServerAsync(string clusterId, ClusterToServerRequest request, string key, string actor, CancellationToken token) =>
        RunAsync(clusterId, request.Id, "to-server", key, actor, request, ct => clusters.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (Completed(request.Id) is { } done) return done;
            if (cluster.GetLifecycleId() != request.SourceLifecycle || cluster.GoalState != DedicatedServerGoalState.Off
                || !cluster.IsProvenStopped() || cluster.ActiveDeployment is null)
                throw new InvalidOperationException("Conversion requires the reviewed, cleanly stopped cluster.");
            if (!cluster.IsProvenStopped(requireRun: true))
                throw new InvalidOperationException("The cluster has not run since setup, so it has no saved state to convert. Start the cluster once first.");
            if (request.Port is < 1 or > 65535 || !Regex.IsMatch(request.UniqueName, "^[a-zA-Z0-9_-]{1,64}$"))
                throw new InvalidDataException("Choose a valid destination server name and port.");
            var published = servers.GetServer(request.UniqueName);
            string publishedMarker = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "Magnetars", request.UniqueName, ".conversion-id");
            if (published is not null && File.Exists(publishedMarker) && await File.ReadAllTextAsync(publishedMarker, ct) == request.Id.ToString("D"))
            {
                await CarrySteamLoginTokenAsync(SteamLoginTokenOwner.Cluster(clusterId), SteamLoginTokenOwner.Server(request.UniqueName));
                return await CompleteAsync(request.Id, clusterId, "to-server", "/", ct);
            }
            if (servers.GetServers().Any(s => s.ServerPort == request.Port)) throw new InvalidOperationException("Destination port is already assigned.");
            string work = Workspace(request.Id);
            var profile = profiles.GetProfile(request.ConfigProfileId) ?? throw new InvalidOperationException("Choose a destination configuration profile.");
            await StageAsync(request.Id, clusterId, "to-server", 1, "Verifying the converter", ct);
            var installation = await InstallationAsync(cluster, work, ct);
            await StageAsync(request.Id, clusterId, "to-server", 2, "Backing up every stopped Host", ct);
            var backup = await clusterBackups.CaptureCoreAsync(cluster, new(request.Id), ct, purpose: "conversion");
            await StageAsync(request.Id, clusterId, "to-server", 3, "Verifying and assembling the saved world", ct);
            var roots = await clusterBackups.ExtractConversionSnapshotAsync(backup, Path.Combine(work, "snapshot"), ct);
            var gatewayHost = cluster.ActiveDeployment.Hosts.Single(h => h.Deployment.Gateway is not null).HostId;
            string seed = Path.Combine(roots[gatewayHost], "world");
            string[] data = FindSaveStores(roots.Values);
            string world = Path.Combine(work, "vanilla-world");
            await ConvertOnceAsync(installation.Directory, "to-vanilla", seed, world, data, ct);
            var imported = WorldSandboxConfigEditor.ReadConfigProfile(Path.Combine(world, "Sandbox.sbc"), includeOnlineMode: true);
            profile.SessionSettings = imported.Profile.SessionSettings;
            profile.Mods = imported.Profile.Mods;
            profile.Plugins.RemoveAll(p => p.PluginId is "cluster-node" or "cluster-wa" or "direct-transport");
            profile.ClusterProfile = false; // The copy belongs to the new standalone server.
            profile.ConfigProfileId = "converted-" + request.Id.ToString("N");
            profile.Name = request.DisplayName + " (converted)";
            await profiles.UpsertAsync(profile, ct);
            await WriteAsync(Path.Combine(work, "destination-profile.json"), profile, ct);
            await StageAsync(request.Id, clusterId, "to-server", 4, "Creating the stopped standalone server", ct);
            var existing = servers.GetServer(request.UniqueName);
            string marker = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "Magnetars", request.UniqueName, ".conversion-id");
            if (existing is null)
            {
                await servers.CreateExactAsync(new DedicatedServerDefinition { UniqueName = request.UniqueName,
                    DisplayName = request.DisplayName, InGameServerName = request.DisplayName, WorldSaveName = request.UniqueName,
                    ConfigProfileId = profile.ConfigProfileId, ServerPort = request.Port }, async (destination, cancellation) =>
                {
                    string root = DedicatedServerPathResolver.Resolve(destination).ServerRoot;
                    ClusterWorldFiles.Private(root);
                    await ClusterWorldFiles.CopyAsync(world, destination.GetWorldSavePath(), cancellation);
                    // Preserve canonical settings as reviewable data, never pretend per-node/shared stores can be merged.
                    if (cluster.Preparation is { } sourcePreparation)
                    {
                        using var spec = JsonDocument.Parse(sourcePreparation.SpecificationJson);
                        if (spec.RootElement.TryGetProperty("pluginConfigurations", out var configurations))
                            await WriteAsync(Path.Combine(root, "cluster-plugin-configurations.json"), configurations, cancellation);
                    }
                    await File.WriteAllTextAsync(Path.Combine(root, ".conversion-id"), request.Id.ToString("D"), cancellation);
                }, ct);
            }
            else if (!File.Exists(marker) || await File.ReadAllTextAsync(marker, ct) != request.Id.ToString("D"))
                throw new InvalidOperationException("A different server already uses this name.");
            await CarrySteamLoginTokenAsync(SteamLoginTokenOwner.Cluster(clusterId), SteamLoginTokenOwner.Server(request.UniqueName));
            return await CompleteAsync(request.Id, clusterId, "to-server", "/", ct);
        }, ct), token);

    private async Task<ClusterConversionStatus> CompleteToClusterAsync(ServerToClusterRequest request, string clusterId, CancellationToken ct)
    {
        await CarrySteamLoginTokenAsync(SteamLoginTokenOwner.Server(request.Server), SteamLoginTokenOwner.Cluster(clusterId));
        return await CompleteAsync(request.Id, clusterId, "to-cluster", "/clusters/" + Uri.EscapeDataString(clusterId), ct);
    }

    // The destination takes over the source's Steam game server login token, so it keeps the Steam ID players know.
    // The source keeps none: it stays stopped, and two running servers cannot share a token. A destination that
    // already has a token keeps its own.
    private async Task CarrySteamLoginTokenAsync(SteamLoginTokenOwner from, SteamLoginTokenOwner to)
    {
        if (steamLoginTokens is not null)
            await steamLoginTokens.MoveAsync(from, to, CancellationToken.None);
    }

    private async Task<ClusterOperation> RunAsync<T>(string cluster, Guid id, string direction, string key, string actor,
        T request, Func<CancellationToken, Task<ClusterConversionStatus>> action, CancellationToken token)
    {
        if (id == Guid.Empty) throw new InvalidDataException("Conversion ID is required.");
        var gate = gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try { return await operations.ExecuteAsync(cluster, "cluster.convert." + direction, key, actor, request, async ct =>
        {
            string work = Workspace(id); Directory.CreateDirectory(work); ClusterWorldFiles.Private(work);
            string identity = Path.Combine(work, "request.json");
            string content = JsonSerializer.Serialize(new { cluster, direction, request }, Json);
            if (File.Exists(identity))
            {
                using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(identity, ct));
                var root = saved.RootElement;
                if (root.GetProperty("cluster").GetString() != cluster || root.GetProperty("direction").GetString() != direction
                    || JsonSerializer.Serialize(root.GetProperty("request").Deserialize<T>(Json), Json) != JsonSerializer.Serialize(request, Json))
                    throw new ClusterOperationConflictException(409, "conversion_identity_conflict", "Conversion ID is already bound to another request.");
            }
            if (!File.Exists(identity)) await AtomicFileWriter.WriteTextAsync(identity, content, ct);
            try { return new Admin.AdminEnvelope<ClusterConversionStatus>(1, DateTimeOffset.UtcNow, await action(ct)); }
            catch (Exception error)
            {
                var failed = new ClusterConversionStatus(id, cluster, direction, "Failed", null, error.Message, DateTimeOffset.UtcNow, progress.GetValueOrDefault(id)?.Stage ?? 0);
                await WriteAsync(Path.Combine(work, "progress.json"), failed, CancellationToken.None);
                progress[id] = failed; Changed?.Invoke();
                if (error is InvalidOperationException or IOException or InvalidDataException or ArgumentException or KeyNotFoundException)
                    throw new ClusterOperationConflictException(409, "conversion_failed", error.Message);
                throw;
            }
        }, token); }
        finally { gate.Release(); }
    }

    private async Task<HostContract.PreparedClusterDeployment> InstallationAsync(ClusterDefinition cluster, string work, CancellationToken token)
    {
        var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, Json);
        string hash = ClusterDeploymentFiles.Hash(bytes);
        if (cluster.ActiveDeployment is { } active && (cluster.Preparation is not { } preparation
            || preparation.InputsSha256 != hash
            || ClusterDeploymentFiles.Hash(Encoding.UTF8.GetBytes(ClusterDeploymentFiles.Hash(Encoding.UTF8.GetBytes(preparation.SpecificationJson)) + hash)) != active.Revision))
            throw new InvalidOperationException("Select the release and dependencies used by the active deployment before conversion.");
        return await ClusterDeploymentFiles.PrepareAsync(bytes, hash, Path.Combine(work, "installation"), token);
    }

    internal static async Task ConvertOnceAsync(string installation, string command, string source, string destination, string[] roots, CancellationToken token)
    {
        string receipt = destination + ".json";
        if (File.Exists(receipt))
        {
            var pins = JsonSerializer.Deserialize<Dictionary<string, HostContract.DeploymentFile>>(await File.ReadAllBytesAsync(receipt, token), Json)!;
            await ClusterWorldFiles.VerifyAsync(destination, pins, token); return;
        }
        if (Directory.Exists(destination)) Directory.Delete(destination, true); // Uncommitted output only.
        await ClusterWorldConverter.RunAsync(installation, command, source, destination, roots, token);
        await WriteAsync(receipt, await ClusterDeploymentFiles.InspectAsync(destination, token), token);
    }

    private async Task StageAsync(Guid id, string cluster, string direction, int stage, string phase, CancellationToken token)
    {
        var state = new ClusterConversionStatus(id, cluster, direction, phase, null, null, DateTimeOffset.UtcNow, stage);
        await WriteAsync(Path.Combine(Workspace(id), "progress.json"), state, token);
        progress[id] = state; Changed?.Invoke();
    }
    private ClusterConversionStatus? Completed(Guid id)
    {
        string path = Path.Combine(Workspace(id), "completed.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<ClusterConversionStatus>(File.ReadAllBytes(path), Json) : null;
    }
    private async Task<ClusterConversionStatus> CompleteAsync(Guid id, string cluster, string direction, string destination, CancellationToken token)
    {
        var state = new ClusterConversionStatus(id, cluster, direction, "Complete — destination remains stopped", destination, null, DateTimeOffset.UtcNow, ClusterConversionStatus.StageCount(direction));
        await WriteAsync(Path.Combine(Workspace(id), "completed.json"), state, token);
        ClusterSetupService.CleanupTransferFiles(Workspace(id));
        await WriteAsync(Path.Combine(Workspace(id), "progress.json"), state, token);
        progress[id] = state; Changed?.Invoke(); return state;
    }
    private void RequireStopped(DedicatedServerDefinition server)
    {
        if (server.GoalState != DedicatedServerGoalState.Off || supervisor.IsServerProcessActive(server.UniqueName))
            throw new InvalidOperationException("Stop the source server and wait for its process to exit before converting.");
    }
    private void RequireEmptyOrResuming(ClusterDefinition cluster, Guid id)
    {
        if (!File.Exists(Path.Combine(Workspace(id), "activation.json"))) RequireEmpty(cluster);
        else if (cluster.GoalState != DedicatedServerGoalState.Off)
            throw new InvalidOperationException("The destination must remain stopped while conversion resumes.");
    }
    internal static bool IsEmpty(ClusterDefinition cluster) => cluster.GoalState == DedicatedServerGoalState.Off
        && cluster.ActiveDeployment is null && cluster.Gateway is null
        && cluster.PendingDeploymentHash is null && cluster.PendingRestoreHash is null
        && cluster.Update is not { Phase: not ClusterUpdatePhase.Complete };

    internal static void RequireEmpty(ClusterDefinition cluster)
    {
        if (!IsEmpty(cluster))
            throw new InvalidOperationException("Choose an empty stopped cluster. An existing deployment cannot be overwritten by conversion.");
    }
    private static ClusterDefinition Target(ClusterDefinition cluster, ClusterConversionHost host)
    { var target = cluster.Clone(); target.HostCommandUrl = host.CommandUrl; target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable; return target; }
    private static string Hash(object value) => ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(value, Json));
    private static Task WriteAsync<T>(string path, T value, CancellationToken token) => AtomicFileWriter.WriteTextAsync(path, JsonSerializer.Serialize(value, Json), token);

    internal static string[] FindSaveStores(IEnumerable<string> runtimes) => runtimes
        .Where(root => Directory.Exists(Path.Combine(root, "nodes")))
        .SelectMany(root => Directory.EnumerateDirectories(Path.Combine(root, "nodes")))
        .SelectMany(node => new[] { Path.Combine(node, "data/cluster/saves"), Path.Combine(node, "data/saves") })
        .Where(path => Directory.Exists(path) && (Directory.EnumerateDirectories(path, "P-*").Any()
            || Directory.Exists(Path.Combine(path, "GLOBAL"))))
        .Distinct(StringComparer.Ordinal).ToArray();

    internal static void ValidateTopology(ClusterDefinition cluster, ServerToClusterRequest request)
    {
        if (request.Hosts is null || request.Hosts.Any(h => h is null || string.IsNullOrWhiteSpace(h.HostId) || string.IsNullOrWhiteSpace(h.CommandUrl)) || request.Hosts.Length is < 1 or > 64 || request.Hosts.Sum(h => (long)h.RegularNodes) is < 2 or > 254
            || request.Hosts.Select(h => h.HostId).Distinct().Count() != request.Hosts.Length
            || request.Hosts.Select(h => h.CommandUrl.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Hosts.Length
            || !request.Hosts.Any(h => h.HostId == request.GatewayHost) || request.SteamPort is < 1 or > 65535
            || string.IsNullOrWhiteSpace(request.BinaryVersion) || request.InternalNetworks is null || request.InternalNetworks.Length == 0
            || request.NodePortBase is < 1024 or > 65300)
            throw new InvalidDataException("Choose a Gateway Host, at least two regular nodes, game build and internal networks.");
        foreach (var host in request.Hosts)
        {
            if (!Regex.IsMatch(host.HostId, "^[a-zA-Z0-9_-]{1,64}$") || !IPAddress.TryParse(host.Address, out _)
                || host.RegularNodes is < 1 or > 32 || !Uri.TryCreate(host.CommandUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidDataException("Choose a valid Host identity, IP address, command URL and 1–32 regular nodes per host.");
            foreach (string variable in new[] { host.TokenEnvironmentVariable, host.ExecutorTokenEnvironmentVariable }) Variable(variable);
        }
        if (request.HotSpares < 0 || PlaceHotSpares(request).Values.Sum() != request.HotSpares)
            throw new InvalidDataException("Choose 0 or more hot spares that fit next to the regular nodes, 32 nodes per host machine.");
        Variable(request.JoinTokenEnvironmentVariable); Variable(request.AdminTokensFileEnvironmentVariable);
        Variable(cluster.GatewayAdminTokenEnvironmentVariable);
        if (!Uri.TryCreate(cluster.GatewayUrl, UriKind.Absolute, out var gateway) || !IPAddress.TryParse(gateway.Host.Trim('[', ']'), out _))
            throw new InvalidDataException("Cluster Gateway URL must use a routable IP address for conversion.");
    }
    private static void Variable(string variable)
    { if (variable is null || !Regex.IsMatch(variable, "^[a-zA-Z_][a-zA-Z0-9_]{0,127}$")) throw new InvalidDataException("Credentials must name environment variables."); }

    internal static void VerifyPluginSelection(QuasarConfigProfile profile, string installation)
    {
        string common = Path.Combine(installation, "Dependencies/payload/CommonPlugins");
        var pins = ReadPluginPins(common);
        var ids = pins.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = profile.Plugins.Select(p => p.PluginId).Where(id => !ids.Contains(id) && !QuasarClusterProfileRules.IsProvidedPlugin(id)).ToArray();
        if (missing.Length != 0)
            throw new InvalidDataException("Frozen dependency snapshot does not contain every selected source plugin. Missing: " + string.Join(", ", missing));
        if (profile.Plugins.Any(p => p.SelectedVersion.Length == 40 && p.SelectedVersion.All(Uri.IsHexDigit)
            && !pins[p.PluginId].Equals(p.SelectedVersion, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Frozen plugin commit differs from an explicitly pinned source plugin.");
        var selected = profile.Plugins.Select(p => p.PluginId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Any(id => id is not ("linux-compat" or "dotnet-compat" or "error-reporting" or "quasar-agent") && !selected.Contains(id!)))
            throw new InvalidDataException("Frozen dependency snapshot contains additional common plugins; align it with the reviewed source selection.");
    }

    // The Gateway reads admission.json strictly: administrators are SteamID64 numbers and memberLimit is at least 2.
    internal static ulong[] Administrators(QuasarConfigProfile profile) => (profile.RootSettings.Administrators ?? [])
        .Where(a => !string.IsNullOrWhiteSpace(a)).Select(a =>
            ulong.TryParse(a.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong id) && id >> 52 == 0x11
                ? id : throw new InvalidDataException($"Administrator '{a.Trim()}' is not a SteamID64; a cluster accepts only numeric Steam IDs."))
        .Distinct().ToArray();

    /// <summary>The world name players see; the cluster's worldId stays its identity.</summary>
    internal static string WorldName(DedicatedServerDefinition source) =>
        (string.IsNullOrWhiteSpace(source.InGameWorldName) ? source.DisplayName : source.InGameWorldName).Trim();

    internal static int MemberLimit(QuasarConfigProfile profile) => profile.SessionSettings.MaxPlayers >= 2 ? profile.SessionSettings.MaxPlayers
        : throw new InvalidDataException($"Max players is {profile.SessionSettings.MaxPlayers}; a cluster needs at least 2.");

    internal static void ValidateAdmission(QuasarConfigProfile profile) { Administrators(profile); MemberLimit(profile); }

    /// <summary>Spreads the cluster's hot spares over its hosts, one at a time from the Gateway host on, never above 32
    /// nodes on a host. Fewer than asked when they don't fit.</summary>
    internal static Dictionary<string, int> PlaceHotSpares(ServerToClusterRequest request) =>
        PlaceHotSpares(request.Hosts.Select(h => (h.HostId, h.RegularNodes)).ToArray(), request.GatewayHost, request.HotSpares);

    /// <summary>The same placement for hosts given by their regular node counts. Placing one more spare keeps the
    /// earlier ones where they are, so a changed count only adds or removes spares.</summary>
    internal static Dictionary<string, int> PlaceHotSpares(IReadOnlyList<(string HostId, int RegularNodes)> hosts,
        string gatewayHost, int count)
    {
        var spares = hosts.ToDictionary(h => h.HostId, _ => 0);
        var order = hosts.OrderBy(h => h.HostId == gatewayHost ? 0 : 1).ToArray();
        for (int placed = 0, skipped = 0, i = 0; placed < count && skipped < order.Length; i++)
        {
            var host = order[i % order.Length];
            if (host.RegularNodes + spares[host.HostId] >= 32) { skipped++; continue; }
            spares[host.HostId]++; placed++; skipped = 0;
        }
        return spares;
    }

    /// <summary>The hot spare slots of a deployment specification (0 for a missing one or one written before hot spares).</summary>
    internal static int HotSpares(string? specificationJson)
    {
        if (string.IsNullOrEmpty(specificationJson)) return 0;
        using var specification = JsonDocument.Parse(specificationJson);
        return specification.RootElement.TryGetProperty("nodes", out var nodes) ? nodes.EnumerateArray()
            .Count(node => node.TryGetProperty("spare", out var spare) && spare.ValueKind == JsonValueKind.True) : 0;
    }

    /// <summary>The serving regular nodes of a deployment specification per host, in the order of its hosts.</summary>
    internal static IReadOnlyList<(string HostId, int RegularNodes)> RegularNodes(string? specificationJson)
    {
        if (string.IsNullOrEmpty(specificationJson)) return [];
        using var specification = JsonDocument.Parse(specificationJson);
        var root = specification.RootElement;
        if (!root.TryGetProperty("hosts", out var hosts) || !root.TryGetProperty("nodes", out var nodes)) return [];
        return hosts.EnumerateArray().Select(h => h.GetProperty("id").GetString()!).Select(host => (host, nodes.EnumerateArray()
            .Count(n => n.GetProperty("host").GetString() == host && n.GetProperty("role").GetString() == "regular"
                && !(n.TryGetProperty("spare", out var spare) && spare.ValueKind == JsonValueKind.True)))).ToArray();
    }

    internal static async Task<string> SpecificationAsync(ClusterDefinition cluster, DedicatedServerDefinition source,
        QuasarConfigProfile profile, LastKnownPluginConfigSnapshot? snapshot, ServerToClusterRequest request,
        string world, Dictionary<string, HostContract.HostConversionPaths> paths, CancellationToken token,
        ClusterTestFrontend? testFrontend = null)
    {
        var specification = JsonNode.Parse(await ProductionSpecificationAsync(cluster, source, profile, snapshot, request, world, paths, token))!.AsObject();
        AddSharedStorage(specification);
        (testFrontend ?? ClusterTestFrontend.FromEnvironment()).Apply(specification);
        return specification.ToJsonString(Json);
    }

    /// <summary>Where plugins keep the data all nodes share (PluginSdk shared storage). One Host: a directory under its
    /// runtime root, which every node there reads as files. Several Hosts (SE-2296): the same directory on the Gateway
    /// host, served to every node by the cluster's storage service on <c>storageListen</c>, which the Gateway host's
    /// Quasar.Host runs. A specification that already names a <c>sharedStorageRoot</c> for several Hosts is an
    /// operator's shared mount and stays as it is.</summary>
    internal static void AddSharedStorage(JsonObject specification)
    {
        if (specification["hosts"] is not JsonArray { Count: > 0 } hosts)
            return;
        JsonNode? host = hosts.Count == 1
            ? hosts[0]
            : hosts.FirstOrDefault(h => h?["id"]?.GetValue<string>() == specification["gatewayHost"]?.GetValue<string>());
        string root = host?["runRoot"]?.GetValue<string>()
            ?? throw new InvalidDataException("The Host runtime root is missing from the deployment specification.");
        if (!root.StartsWith('/') || root.Length <= 1)
            throw new InvalidDataException("The Host runtime root must be an absolute Linux path.");
        string own = root.TrimEnd('/') + "/plugin-shared";
        // The Gateway host's cluster address is the one its nodes listen on; the World Authority is always there.
        string? backend = specification["nodes"]?.AsArray().OfType<JsonObject>()
            .FirstOrDefault(n => n["host"]?.GetValue<string>() == host!["id"]?.GetValue<string>())?["backend"]?.GetValue<string>();
        string? listen = backend is null || specification["gatewayControl"]?.GetValue<string>() is not { } control ? null
            : new IPEndPoint(IPEndPoint.Parse(backend).Address, StoragePort(IPEndPoint.Parse(control).Port)).ToString();
        if (hosts.Count == 1)
        {
            specification["sharedStorageRoot"] ??= own;
            // Back to one Host: the service Quasar added for several Hosts is not needed any more.
            if (listen is not null && specification["storageListen"]?.GetValue<string>() == listen)
                specification.Remove("storageListen");
            return;
        }
        if (specification["storageListen"] is not null)
            return;
        // Another directory is an operator's shared mount, which needs no service.
        if (specification["sharedStorageRoot"]?.GetValue<string>() is { } given && given != own)
            return;
        specification["sharedStorageRoot"] = own;
        specification["storageListen"] = listen ?? throw new InvalidDataException("The Gateway host has no node in the deployment specification.");
    }

    /// <summary>The storage service's TCP port for a Registry admin (control) port: player port P + 216, right after the
    /// region relays' P+200–P+215.</summary>
    internal static int StoragePort(int controlPort) => controlPort + 200;

    /// <summary>The node slots of a deployment specification: each host's regular nodes and hot spares, and the World
    /// Authority on the Gateway host, with their backend and control endpoints.</summary>
    internal static List<object> Nodes(ServerToClusterRequest request)
    {
        // Regular nodes take catalog slots 1.. across all hosts, the seeded ones included; hot spares come after them, so
        // no spare loads seeded partitions at its start.
        var spares = PlaceHotSpares(request);
        var nodes = new List<object>(); int slot = 1, spareSlot = request.Hosts.Sum(h => h.RegularNodes) + 1;
        static string Endpoint(string address, int port) => new IPEndPoint(IPAddress.Parse(address), port).ToString();
        foreach (var host in request.Hosts)
        {
            for (int i = 0; i < host.RegularNodes + spares[host.HostId]; i++)
            {
                var node = new { slotKey = host.HostId + "-node-" + i, nodeId = host.HostId + "-node-" + i, host = host.HostId,
                    role = "regular", catalogSlot = i < host.RegularNodes ? slot++ : spareSlot++, backend = Endpoint(host.Address, (request.NodePortBase ?? 28417) + i),
                    control = Endpoint(host.Address, (request.NodePortBase is { } port ? port + 100 : 29417) + i) };
                // A spec without spares stays byte-identical to one written before hot spares existed.
                nodes.Add(i < host.RegularNodes ? node : new { node.slotKey, node.nodeId, node.host, node.role, node.catalogSlot,
                    node.backend, node.control, spare = true });
            }
            if (host.HostId == request.GatewayHost) nodes.Add(new { slotKey = "world-authority", nodeId = "world-authority",
                host = host.HostId, role = "WA", catalogSlot = request.Hosts.Sum(h => h.RegularNodes) + spares.Values.Sum() + 1,
                backend = Endpoint(host.Address, request.NodePortBase is { } waPort ? waPort + 64 : 28700),
                control = Endpoint(host.Address, request.NodePortBase is { } waControl ? waControl + 164 : 29700) });
        }
        return nodes;
    }

    private static async Task<string> ProductionSpecificationAsync(ClusterDefinition cluster, DedicatedServerDefinition source,
        QuasarConfigProfile profile, LastKnownPluginConfigSnapshot? snapshot, ServerToClusterRequest request,
        string world, Dictionary<string, HostContract.HostConversionPaths> paths, CancellationToken token)
    {
        var nodes = Nodes(request);
        static string Endpoint(string address, int port) => new IPEndPoint(IPAddress.Parse(address), port).ToString();
        var gateway = new Uri(cluster.GatewayUrl);
        return JsonSerializer.Serialize(new { schemaVersion = 1, clusterId = cluster.UniqueName, worldId = cluster.UniqueName,
            serverName = string.IsNullOrWhiteSpace(source.InGameServerName) ? source.DisplayName : source.InGameServerName,
            worldName = WorldName(source),
            messageOfTheDay = profile.RootSettings.MessageOfTheDay ?? "", messageOfTheDayUrl = profile.RootSettings.MessageOfTheDayUrl ?? "",
            binaryVersion = request.BinaryVersion, memberLimit = MemberLimit(profile),
            administrators = Administrators(profile),
            hosts = request.Hosts.Select(h => new { id = h.HostId, runRoot = paths[h.HostId].RuntimeDirectory,
                executorTokenEnvironmentVariable = h.ExecutorTokenEnvironmentVariable }),
            gatewayHost = request.GatewayHost, gatewayControl = Endpoint(gateway.Host.Trim('[', ']'), gateway.Port),
            steamListen = Endpoint("0.0.0.0", request.SteamPort), internalNetworks = request.InternalNetworks,
            joinTokenEnvironmentVariable = request.JoinTokenEnvironmentVariable,
            adminTokenEnvironmentVariable = cluster.GatewayAdminTokenEnvironmentVariable,
            adminTokensFileEnvironmentVariable = request.AdminTokensFileEnvironmentVariable,
            worldFiles = (await ClusterDeploymentFiles.InspectAsync(world, token)).ToDictionary(p => p.Key, p => p.Value.Sha256), nodes,
            // The cluster package configures the plugins it supplies itself (Concealment) on its own.
            pluginConfigurations = (snapshot?.Plugins ?? []).Where(p => !QuasarClusterProfileRules.IsProvidedPlugin(p.PluginId)).ToDictionary(p => p.PluginId,
                p => (p.AdditionalConfigurations?.Length ?? 0) == 0
                    ? (object)new { configType = p.ConfigType, configuration = JsonNode.Parse(p.ConfigJson) }
                    : new { configurations = new[] { new Magnetar.Protocol.Model.PluginConfigurationData {
                            ConfigType = p.ConfigType, ConfigJson = p.ConfigJson } }
                        .Concat(p.AdditionalConfigurations!).Select(c => new {
                            configType = c.ConfigType, configuration = JsonNode.Parse(c.ConfigJson) }).ToArray() }) }, Json);
    }
}

/// <summary>Test-only client frontends of a managed cluster, taken from the environment of the Quasar process.
/// Production clusters publish the Steam frontend only. A test cluster may add the Gateway's Direct Transport
/// frontend, which admits every client, so headless clients can join it; and it may drop Steam, so the Gateway
/// Host needs no steamclient.so (the cluster bench runs this way). Needs a cluster release that knows
/// <c>directListen</c>.</summary>
public sealed record ClusterTestFrontend(string? DirectListen, bool DisableSteam)
{
    public const string DirectListenVariable = "QUASAR_CLUSTER_TEST_DIRECT_LISTEN", DisableSteamVariable = "QUASAR_CLUSTER_TEST_DISABLE_STEAM";

    public bool UsesSteam => !DisableSteam;

    public static ClusterTestFrontend FromEnvironment() => Create(Environment.GetEnvironmentVariable(DirectListenVariable),
        Environment.GetEnvironmentVariable(DisableSteamVariable));

    internal static ClusterTestFrontend Create(string? directListen, string? disableSteam)
    {
        directListen = string.IsNullOrWhiteSpace(directListen) ? null : directListen.Trim();
        bool noSteam = string.Equals(disableSteam?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        if (directListen is not null && (!IPEndPoint.TryParse(directListen, out var endpoint) || endpoint.Port is < 1024 or > 65535
            || !ClusterHostCatalog.IsClusterAddress(endpoint.Address.ToString())))
            throw new InvalidDataException($"{DirectListenVariable} must be IP:PORT on loopback or a private network; the Direct Transport frontend admits every client.");
        if (noSteam && directListen is null)
            throw new InvalidDataException($"{DisableSteamVariable} needs {DirectListenVariable}: a cluster without any client frontend cannot be joined.");
        return new(directListen, noSteam);
    }

    internal void Apply(System.Text.Json.Nodes.JsonObject specification)
    {
        if (DirectListen is not null) specification["directListen"] = DirectListen;
        if (DisableSteam) specification.Remove("steamListen");
    }
}
