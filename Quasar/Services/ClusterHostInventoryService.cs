using System.Text.Json;
using System.Text.Json.Nodes;
using Magnetar.Protocol.Runtime;
using Quasar.ClusterDeployment;
using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Services;

/// <summary>
/// SE-2631: stages a change of a running cluster's host machines, for example a region host added to a one-host
/// cluster. Like any other inventory change it applies through the stopped-fleet update, which keeps the world: the
/// update stops every node, backs the cluster up, activates the new inventory, starts it and waits for it to serve, and
/// reverts to the backup if it does not. A host machine the update removed is detached once the cluster serves.
/// <para>An added host must be enrolled and have a Host executor that can run what its region gives it. It receives the
/// cluster's installation from Quasar, and the world seed and mod set the Gateway host holds. Every host gets a new
/// credential generation that includes the added host's executor secret.</para>
/// <para>A removed host must be drained first: no partition is owned by a node on it.</para>
/// </summary>
public sealed class ClusterHostInventoryService(ClusterCatalog catalog, ClusterUpdatePreparationService updates,
    ClusterDependencyService dependencies, ClusterHostClient hosts, ClusterHostCatalog enrolled,
    ClusterCredentialStore credentials, ClusterGatewayClient gateway, ILogger<ClusterHostInventoryService> logger,
    ClusterHostTunnels? tunnels = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The cluster's host machines with their regular nodes, and the enrolled ones it does not have yet.</summary>
    public ClusterHostsView GetView(string clusterId)
    {
        var cluster = catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
        var request = updates.BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup first.");
        var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
        string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
        var names = enrolled.GetAll().ToDictionary(h => h.Id, h => h.Name);
        var nodes = spec["nodes"]!.AsArray();
        var hosts = ClusterHostInventory.Hosts(spec).Select(id => new ClusterHostRow(id, names.GetValueOrDefault(id, id),
            nodes.Count(n => n!["host"]!.GetValue<string>() == id && n["role"]!.GetValue<string>() == "regular" && n["spare"]?.GetValue<bool>() != true),
            id == gatewayHost)).OrderBy(h => h.Main ? 0 : 1).ToArray();
        var available = enrolled.GetAll().Where(h => hosts.All(c => c.HostId != h.Id))
            .Select(h => new ClusterEnrolledHost(h.Id, h.Name, tunnels?.IsConnected(h.Id) ?? false)).ToArray();
        ClusterRegionPlan? regions = null;
        try { regions = ClusterRegions.Read(spec); } catch (Exception error) when (error is InvalidDataException or KeyNotFoundException) { }
        return new(hosts, available, regions);
    }

    /// <summary>Checks <paramref name="selection"/> against the cluster without staging anything: the inventory rules,
    /// enrollment, the region layout, and that a removed host is drained. Names the hosts it adds and removes and the
    /// firewall rules of the new layout. A selection the cluster already has staged answers with no change.</summary>
    public async Task<ClusterHostsCheck> CheckAsync(string clusterId, ClusterHostsSelection selection, CancellationToken token)
    {
        var cluster = catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
        if (Staged(cluster, selection) is not null)
            return new([], [], selection.Machines.Select(m => m.HostId).ToArray(), ["This host inventory is already staged."], []);
        var (_, spec, added, removed) = await ValidateAsync(cluster, selection, token);
        ClusterHostInventory.Apply(spec, added.Select(h => new ClusterHostInventory.AddedHost(h.Id, h.Address, "/check", "check",
            selection.Machines.Single(m => m.HostId == h.Id).RegularNodes)).ToArray(), removed);
        ApplyRegions(spec, selection.Regions);
        var warnings = added.Where(h => !(tunnels?.IsConnected(h.Id) ?? true)).Select(h => $"Host machine {h.Name} is not connected.").ToArray();
        return new(added.Select(h => h.Id).ToArray(), removed, ClusterHostInventory.Hosts(spec), warnings,
            selection.Regions is { } plan ? ClusterRegions.FirewallRules(spec, plan) : []);
    }

    /// <summary>The prepared deployment when the cluster's staged change is exactly <paramref name="selection"/>, so a
    /// repeated staging (a deploy run again) answers with it instead of failing on "no change".</summary>
    private ClusterDeploymentRequest? Staged(ClusterDefinition cluster, ClusterHostsSelection selection)
    {
        if (cluster.PreparedDeployment is not { } prepared || cluster.ActiveDeployment is null || prepared.Revision == cluster.ActiveDeployment.Revision
            || updates.BasePreparation(cluster) is not { } request || ClusterDependencyService.DeploymentRevision(request) != prepared.Revision)
            return null;
        var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
        try { ClusterHostInventory.Plan(spec, selection); return null; }
        catch (InvalidOperationException) { } // no change against the staged inventory
        catch (InvalidDataException) { return null; }
        var regions = spec.DeepClone().AsObject();
        try { ClusterRegions.Apply(regions, selection.Regions); }
        catch (InvalidDataException) { return null; }
        return JsonNode.DeepEquals(regions, spec) ? prepared : null;
    }

    public Task<ClusterOperation> StageAsync(string clusterId, ClusterHostsSelection selection, string actor, CancellationToken token) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (Staged(cluster, selection) is { } staged)
            {
                logger.LogInformation("Cluster {Cluster}: this host inventory is already staged as {Revision}.", cluster.UniqueName, staged.Revision);
                var now = DateTimeOffset.UtcNow;
                return new ClusterOperation(Guid.NewGuid().ToString("N"), cluster.UniqueName, "cluster.hosts.prepare", "", "", actor,
                    ClusterOperationState.Succeeded, now, now, JsonSerializer.SerializeToElement(staged, Json), null);
            }
            var (request, spec, added, removed) = await ValidateAsync(cluster, selection, token);
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            byte[] inputBytes = JsonSerializer.SerializeToUtf8Bytes(inputs, Json);
            string inputsHash = ClusterDeploymentFiles.Hash(inputBytes);
            if (inputsHash != request.InputsSha256)
                throw new InvalidOperationException("Stage the selected release before changing host machines.");
            var active = cluster.ActiveDeployment!;
            string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
            var source = request.Hosts.Single(h => h.HostId == gatewayHost);

            // A new credential generation for the new inventory, as a restore makes one: every host learns the added
            // executors' secrets, and the specification names the new set.
            string generation = Guid.NewGuid().ToString("N");
            string owner = "cluster:" + cluster.UniqueName, purpose = "restore:" + generation + ":";
            string Ref(string name) => HostContract.ManagedCredentialReference.Cluster(cluster.UniqueName, purpose + name);
            string Secret(string name) => credentials.Resolve(credentials.Create(owner, purpose + name))!;
            string[] inventory = [.. ClusterHostInventory.Hosts(spec).Where(h => !removed.Contains(h)), .. added.Select(h => h.Id)];
            var values = new HostContract.HostManagedCredentials(cluster.UniqueName, Secret("admin"), Secret("join"),
                inventory.ToDictionary(h => h, h => Secret("executor:" + h)), generation);

            string work = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterUpdates", "hosts-" + generation);
            Directory.CreateDirectory(work);
            ClusterWorldFiles.Private(work);
            try
            {
                var preparationHosts = new List<ClusterPreparationHost>();
                foreach (var old in request.Hosts.Where(h => !removed.Contains(h.HostId)))
                {
                    var revision = ClusterUpdatePreparationService.Endpoint(active, old);
                    var target = Target(cluster, revision.CommandUrl, revision.TokenEnvironmentVariable);
                    await hosts.InstallCredentialsAsync(target, values, token);
                    preparationHosts.Add(old with { CommandUrl = revision.CommandUrl, TokenEnvironmentVariable = revision.TokenEnvironmentVariable,
                        ExecutorTokenEnvironmentVariable = Ref("executor:" + old.HostId) });
                }
                var newHosts = new List<ClusterHostInventory.AddedHost>();
                if (added.Length != 0)
                {
                    var from = Target(cluster, active.Hosts.Single(h => h.HostId == gatewayHost).CommandUrl,
                        active.Hosts.Single(h => h.HostId == gatewayHost).TokenEnvironmentVariable);
                    string worldHash = Path.GetFileName(source.WorldDirectory), modHash = Path.GetFileName(source.ModDirectory);
                    string worldArchive = Path.Combine(work, "world.tar"), modArchive = Path.Combine(work, "mods.tar");
                    await hosts.DownloadConversionInputAsync(from, "worlds", worldHash, worldArchive, token);
                    await hosts.DownloadConversionInputAsync(from, "mods", modHash, modArchive, token);
                    var transfer = Guid.NewGuid();
                    foreach (var host in added)
                    {
                        var target = Target(cluster, host.CommandUrl, host.CredentialReference);
                        await hosts.InstallCredentialsAsync(target, values, token);
                        if (RunsSteamRelay(selection.Regions, gatewayHost, host.Id))
                            await ClusterSteamClientLibrary.ProvisionAsync(hosts, target, ClusterTestFrontend.FromEnvironment(), logger, token);
                        var installation = await ClusterUpdatePreparationService.TransferInstallationAsync(hosts, target, host.Id,
                            request.InputsSha256, transfer, inputBytes, inputsHash, Path.Combine(work, "installation.tar"), token, null);
                        var world = await hosts.TransferConversionInputAsync(target, transfer, "world", worldArchive, worldHash, token);
                        var mods = await hosts.TransferConversionInputAsync(target, transfer, "mods", modArchive, modHash, token);
                        if (installation.HostId != host.Id || world.HostId != host.Id || mods.HostId != host.Id)
                            throw new InvalidDataException("Transfer returned another Host executor identity.");
                        int regularNodes = selection.Machines.Single(m => m.HostId == host.Id).RegularNodes;
                        newHosts.Add(new(host.Id, host.Address, world.RuntimeDirectory, Ref("executor:" + host.Id), regularNodes));
                        preparationHosts.Add(new(host.Id, host.CommandUrl, host.CredentialReference, Ref("executor:" + host.Id),
                            installation.Directory, world.Directory, world.ConfigurationDirectory, mods.Directory));
                    }
                }
                ClusterHostInventory.Apply(spec, newHosts, removed);
                spec["joinTokenEnvironmentVariable"] = Ref("join");
                spec["adminTokenEnvironmentVariable"] = Ref("admin");
                spec["adminTokensFileEnvironmentVariable"] = Ref("token-file");
                foreach (var host in spec["hosts"]!.AsArray())
                    host!["executorTokenEnvironmentVariable"] = Ref("executor:" + host["id"]!.GetValue<string>());
                ApplyRegions(spec, selection.Regions);
                logger.LogInformation("Cluster {Cluster}: staging host machines {Hosts} (added {Added}, removed {Removed}).",
                    cluster.UniqueName, string.Join(", ", inventory), string.Join(", ", added.Select(h => h.Id)), string.Join(", ", removed));
                return await updates.PrepareSpecificationAsync(cluster, request with { Hosts = preparationHosts.ToArray() }, spec, actor, token);
            }
            finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
        }, token);

    private async Task<(ClusterPreparationRequest Request, JsonObject Spec, EnrolledClusterHost[] Added, string[] Removed)> ValidateAsync(
        ClusterDefinition cluster, ClusterHostsSelection selection, CancellationToken token)
    {
        if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
            || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
            throw new InvalidOperationException(cluster.BusyMessage("changing host machines"));
        if (cluster.Roll is not null) throw new InvalidOperationException("Finish or abandon the online roll before changing host machines.");
        var request = updates.BasePreparation(cluster) ?? throw new InvalidOperationException("Complete guided setup before changing host machines.");
        var spec = JsonNode.Parse(request.SpecificationJson)!.AsObject();
        string[] addedIds, removed;
        try { (addedIds, removed) = ClusterHostInventory.Plan(spec, selection); }
        catch (InvalidDataException error) { throw new InvalidOperationException(error.Message); }
        var added = addedIds.Select(id => enrolled.GetAll().SingleOrDefault(h => h.Id == id)
            ?? throw new InvalidOperationException($"Host machine {id} is not enrolled. Enroll its Host executor first.")).ToArray();
        if (selection.Regions is not null)
        {
            // The region rules on the new inventory, before anything is transferred.
            var check = spec.DeepClone().AsObject();
            ClusterHostInventory.Apply(check, added.Select(h => new ClusterHostInventory.AddedHost(h.Id, h.Address, "/check", "check",
                selection.Machines.Single(m => m.HostId == h.Id).RegularNodes)).ToArray(), removed);
            ApplyRegions(check, selection.Regions);
            ClusterDeploymentFiles.RequireRegions((await dependencies.GetDeploymentInputsAsync(cluster, token)).PackageDirectory);
        }
        string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
        foreach (var host in added)
        {
            var status = (await hosts.GetStatusAsync(Target(cluster, host.CommandUrl, host.CredentialReference), token)).Data;
            if (status.HostId != host.Id || string.IsNullOrWhiteSpace(status.ExecutorId) || status.Attachments is null)
                throw new InvalidOperationException($"Host executor '{host.Name}' does not match its enrollment or has no executor identity.");
            if (status.Attachments.Any(a => a.ClusterId == cluster.UniqueName))
                throw new InvalidOperationException($"Host machine '{host.Name}' still has this cluster attached from before; detach it there first.");
            bool relay = selection.Regions?.Hosts?.Any(h => h?.HostId == host.Id && h.Relay is not null) == true;
            if (!status.GatewayStopFencing || RunsSteamRelay(selection.Regions, gatewayHost, host.Id) && !status.SteamClientLibrary
                || relay && status.Relays is null)
                throw new InvalidOperationException($"Host executor '{host.Name}' lacks a required cluster capability. Update the Host executor (Quasar.Host) on that host machine.");
        }
        if (removed.Length != 0) await RequireDrainedAsync(cluster, removed, token);
        // SE-2296: several hosts share the plugins' storage through the service the main host runs beside the Gateway.
        if (selection.Machines.Length > 1)
        {
            var main = cluster.ActiveDeployment!.Hosts.Single(h => h.HostId == gatewayHost);
            if ((await hosts.GetStatusAsync(Target(cluster, main.CommandUrl, main.TokenEnvironmentVariable), token)).Data.Storages is null)
                throw new InvalidOperationException($"The Host executor on the main host {gatewayHost} cannot run the cluster's shared storage service. Update Quasar.Host there first.");
        }
        return (request, spec, added, removed);
    }

    /// <summary>A removed host's nodes own no partition. Its saves then hold nothing a node elsewhere has not saved newer.</summary>
    private async Task RequireDrainedAsync(ClusterDefinition cluster, string[] removed, CancellationToken token)
    {
        Admin.NodeStatus[] nodes;
        Admin.PartitionSummary[] partitions;
        try
        {
            nodes = (await gateway.GetNodesAsync(cluster, token)).Data;
            partitions = (await gateway.GetPartitionsAsync(cluster, token)).Data;
        }
        catch (Exception error) when (error is HttpRequestException or ClusterGatewayException or TaskCanceledException)
        {
            throw new InvalidOperationException($"Removing host machines needs the running cluster to show they are drained: {error.Message}");
        }
        foreach (string host in removed)
        {
            var onHost = nodes.Where(n => n.Host == host).Select(n => n.Node).ToHashSet(StringComparer.Ordinal);
            int owned = partitions.Count(p => !p.Retired && p.Node is { } node && onHost.Contains(node));
            if (owned != 0)
                throw new InvalidOperationException($"Host machine {host} is not drained: its nodes own {owned} partition(s). Close its nodes and wait until they hand their partitions over.");
        }
    }

    private static void ApplyRegions(JsonObject spec, ClusterRegionPlan? plan)
    {
        try { ClusterRegions.Apply(spec, plan); }
        catch (InvalidDataException error) { throw new InvalidOperationException(error.Message); }
    }

    private static bool RunsSteamRelay(ClusterRegionPlan? plan, string gatewayHost, string hostId) => hostId != gatewayHost
        && plan?.Hosts?.SingleOrDefault(h => h?.HostId == hostId)?.Relay?.SteamPort is not null
        && ClusterTestFrontend.FromEnvironment().UsesSteam;

    private static ClusterDefinition Target(ClusterDefinition cluster, string commandUrl, string tokenEnvironmentVariable)
    {
        var target = cluster.Clone();
        target.HostCommandUrl = commandUrl.TrimEnd('/');
        target.HostCommandTokenEnvironmentVariable = tokenEnvironmentVariable;
        return target;
    }
}
