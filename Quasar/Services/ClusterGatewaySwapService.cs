using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Services;

/// <summary><paramref name="Back"/>: swap back onto the active deployment's bundle (the rollback).</summary>
public sealed record ClusterGatewaySwapRequest(Guid Id, bool Back = false, double? MaxFreezeSeconds = null);

/// <summary>The swap's outcome: the revision the Gateway runs now, its process and the phases of the swap in ms since
/// the freeze (<c>freezeMs</c> is how long global commands waited, about the outage every client had).</summary>
public sealed record ClusterGatewaySwapResult(string Revision, string Instance, IReadOnlyDictionary<string, string>? Phases);

/// <summary>
/// SE-2104: updates the Gateway of a running cluster by a quick reconnect. The nodes and the World Authority keep
/// running. The prepared deployment must differ from the active one in the Gateway (the cluster package without its
/// node plugins) or in the whole cluster package, staged on every Host first as a roll candidate; the Gateway checks the
/// candidate build's compatibility contract against every live node before anything changes.
///
/// The Gateway Host gets the Gateway spec on the candidate bundle and verifies it while the old process runs. The old
/// Gateway freezes the global commands, has the World Authority save, tells the clients to reconnect and exits; the
/// Host starts the candidate at once, which thaws once every node is linked again (cluster Docs/Gateway/GatewaySwap.md).
/// When the candidate does not serve within <see cref="StartLimit"/>, the Host goes back to the old spec.
/// <see cref="ClusterGatewaySwapRequest.Back"/> swaps back the same way. The roll it records stays until a full-stop
/// update or the swap back; confirming it is SE-2097. Warning the players before is the caller's job (SE-2112).
/// </summary>
public sealed class ClusterGatewaySwapService(ClusterCatalog catalog, ClusterGatewayClient gateway,
    ClusterHostClient hosts, ClusterOperationStore operations, ILogger<ClusterGatewaySwapService> logger)
{
    internal static TimeSpan StartLimit { get; set; } = TimeSpan.FromSeconds(90);
    internal static TimeSpan Poll { get; set; } = TimeSpan.FromMilliseconds(250);

    public Task<ClusterOperation> SwapAsync(string clusterId, ClusterGatewaySwapRequest request, string key,
        string actor, CancellationToken token) =>
        operations.ExecuteAsync(clusterId, request.Back ? "cluster.gateway.swap-back" : "cluster.gateway.swap", key,
            actor, request,
            async ct => new Admin.AdminEnvelope<ClusterGatewaySwapResult>(Admin.AdminProtocol.Version,
                DateTimeOffset.UtcNow,
                await catalog.WithLifecycleAsync(clusterId, cluster => SwapCoreAsync(cluster, request, actor, ct), ct)),
            token);

    public async Task<Admin.GatewaySwapStatus> StatusAsync(string clusterId, CancellationToken token) =>
        (await gateway.GetGatewaySwapAsync(catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId),
            token)).Data;

    private async Task<ClusterGatewaySwapResult> SwapCoreAsync(ClusterDefinition cluster,
        ClusterGatewaySwapRequest request, string actor, CancellationToken token)
    {
        if (request.Id == Guid.Empty) throw new ArgumentException("A Gateway swap needs an operation ID.");
        if (cluster.ActiveDeployment is not { } active || cluster.Gateway is not { } running)
            throw new InvalidOperationException("A Gateway swap needs a complete managed deployment.");
        if (cluster.GoalState != DedicatedServerGoalState.On)
            throw new InvalidOperationException("A Gateway swap needs a running cluster; a stopped one takes the update instead.");
        if (cluster.Update is { Phase: not ClusterUpdatePhase.Complete } || cluster.PendingDeploymentHash is not null
            || cluster.PendingRestoreHash is not null)
            throw new InvalidOperationException(cluster.BusyMessage("swapping the Gateway"));
        if ((await gateway.GetCapabilitiesAsync(cluster, token)).Data.Features.GetValueOrDefault("gatewaySwap") != "v1")
            throw new InvalidOperationException("The cluster's Gateway cannot be swapped online. Update it with a stop instead.");
        var host = active.Hosts.Single(item => item.Deployment.Gateway is not null);
        var target = cluster.Clone();
        target.HostCommandUrl = host.CommandUrl;
        target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;

        HostContract.GatewaySpec next;
        ClusterRoll? roll;
        string? compatibility = null;
        if (request.Back)
        {
            // The rollback: onto the bundle the deployment activated, whose build ran before; nothing to check again.
            if (running.ConfigRevision == active.Revision)
                throw new InvalidOperationException("The Gateway already runs the active deployment.");
            var activated = host.Deployment.Gateway!;
            next = running with
            {
                BundleManifestPath = activated.BundleManifestPath,
                BundleManifestSha256 = activated.BundleManifestSha256,
                ConfigRevision = active.Revision,
            };
            // A swap of the Gateway alone is undone; a roll of the whole package keeps its nodes (SE-2097 undoes those).
            roll = cluster.Roll is { Components: ["gateway"] } ? null : cluster.Roll;
        }
        else
        {
            var candidate = cluster.Roll?.Candidate
                ?? (cluster.HasPreparedUpdate ? cluster.PreparedDeployment : null)
                ?? throw new InvalidOperationException("Stage the change first: a Gateway swap carries the prepared deployment.");
            if (running.ConfigRevision == candidate.Revision)
                throw new InvalidOperationException("The Gateway already runs the candidate.");
            var components = new SortedSet<string>(StringComparer.Ordinal);
            var refusals = new List<string>();
            // Every Host classifies before any stages, so a refusal stages nothing. The Gateway's Host verifies the
            // candidate in full; the others keep it staged for the nodes.
            foreach (bool preview in new[] { true, false })
                foreach (var item in active.Hosts)
                {
                    var each = cluster.Clone();
                    each.HostCommandUrl = item.CommandUrl;
                    each.HostCommandTokenEnvironmentVariable = item.TokenEnvironmentVariable;
                    var activation = candidate.Hosts.Single(h => h.HostId == item.HostId).Activation;
                    var status = (await hosts.StageRollCandidateAsync(each, new(cluster.UniqueName,
                        item.Deployment.BundleManifestSha256, activation.BundleManifestPath, activation.BundleManifestSha256),
                        preview, token)).Data;
                    if (status.HostId != item.HostId || status.CandidateRevision != candidate.Revision)
                        throw new InvalidOperationException($"Host {item.HostId} staged a different candidate.");
                    if (!preview) continue;
                    components.UnionWith(status.Components);
                    refusals.AddRange(status.Refusals.Select(refusal => $"{item.HostId}: {refusal}"));
                    if (item == host) compatibility = status.CandidateCompatibility;
                    if (item == active.Hosts[^1] && (refusals.Count != 0 || components.Count != 1
                        || components.Single() is not ("gateway" or "cluster")))
                        throw new InvalidOperationException(refusals.Count != 0
                            ? "A Gateway swap cannot carry this change: " + string.Join("; ", refusals)
                            : "A Gateway swap carries the cluster package alone; this change has "
                                + string.Join(", ", components) + ".");
                }
            if (compatibility is null)
                throw new InvalidOperationException(
                    "The candidate cluster build declares no compatibility contract, so it cannot take over running nodes.");
            var activated = candidate.Hosts.Single(h => h.HostId == host.HostId).Activation;
            next = running with
            {
                BundleManifestPath = activated.BundleManifestPath,
                BundleManifestSha256 = activated.BundleManifestSha256,
                ConfigRevision = candidate.Revision,
            };
            roll = cluster.Roll ?? new ClusterRoll(request.Id, candidate.Revision, candidate, [.. components],
                DateTimeOffset.UtcNow, actor);
        }

        var before = (await gateway.GetGatewaySwapAsync(cluster, token)).Data;
        // The Host keeps the old process (running_spec_mismatch) and verifies the new bundle meanwhile.
        await hosts.ApplyGatewayAsync(target, next with { Goal = HostContract.GatewayGoal.On }, token);
        logger.LogWarning("Cluster {Cluster}: swapping the Gateway from {From} onto {To} ({Actor})",
            cluster.UniqueName, running.ConfigRevision, next.ConfigRevision, actor);
        string operation;
        try
        {
            operation = (await gateway.MutateAsync(cluster, "gateway/swap", HttpMethod.Post,
                new Admin.GatewaySwapRequest(next.ConfigRevision, compatibility, request.MaxFreezeSeconds),
                "quasar-gateway-swap-" + request.Id.ToString("N"), token)).Data.OperationId;
        }
        catch
        {
            await hosts.ApplyGatewayAsync(target, running with { Goal = HostContract.GatewayGoal.On }, token);
            throw;
        }

        // Until the new process serves unfrozen. Each PUT reconciles, so the Host starts it as soon as the old one exits.
        var started = DateTimeOffset.UtcNow;
        Admin.GatewaySwapStatus? now = null;
        while (DateTimeOffset.UtcNow - started < StartLimit)
        {
            await Task.Delay(Poll, token);
            await hosts.ApplyGatewayAsync(target, next with { Goal = HostContract.GatewayGoal.On }, token);
            try
            {
                if (now is null || now.Instance == before.Instance)
                {
                    var record = (await gateway.GetOperationAsync(cluster, operation, token)).Data;
                    if (record.State == Admin.AdminOperationState.Failed)
                    {
                        // The old Gateway thawed and keeps running: nothing changed but the Host's spec.
                        await hosts.ApplyGatewayAsync(target, running with { Goal = HostContract.GatewayGoal.On }, token);
                        throw new InvalidOperationException("The Gateway swap failed: "
                            + (record.Error?.Message ?? "no reason given"));
                    }
                }
                now = (await gateway.GetGatewaySwapAsync(cluster, token)).Data;
                if (now.Instance != before.Instance && !now.Running && !now.Frozen)
                {
                    await catalog.RecordGatewaySwapAsync(cluster.UniqueName, next, roll, token);
                    logger.LogWarning("Cluster {Cluster}: the Gateway runs {Revision} after a {Freeze} ms freeze",
                        cluster.UniqueName, next.ConfigRevision, now.LastSwap?.GetValueOrDefault("freezeMs"));
                    return new(next.ConfigRevision, now.Instance, now.LastSwap);
                }
            }
            catch (ClusterGatewayException) { } // Between the two processes.
            catch (HttpRequestException) { }
        }
        // The new build did not come up (a refused takeover exits 3): back to the old one, which resumes the freeze.
        await hosts.ApplyGatewayAsync(target, running with { Goal = HostContract.GatewayGoal.On }, token);
        logger.LogError("Cluster {Cluster}: the Gateway on {Revision} did not serve within {Limit} s; the Host starts {Old} again",
            cluster.UniqueName, next.ConfigRevision, StartLimit.TotalSeconds, running.ConfigRevision);
        throw new InvalidOperationException(
            $"The Gateway on {next.ConfigRevision} did not serve within {StartLimit.TotalSeconds:0} s; it goes back to {running.ConfigRevision}.");
    }
}
