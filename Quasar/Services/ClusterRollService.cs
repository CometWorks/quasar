using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Services;

public sealed record ClusterRollRequest(Guid Id);

/// <summary>
/// SE-2095: rolls a running cluster onto the prepared deployment without stopping it. Every Host stages the candidate
/// next to the active bundle and says what differs; the roll needs no refusal and exactly one changed component over
/// all Hosts (the cluster package, one plugin with its configuration, or one mod's scripts and assets, SE-2154). The Gateway then admits both revisions and
/// runs one round of accelerated rotation, spares first, with health gates between the steps (cluster
/// Docs/Gateway/ManagedDeployment.md "Roll"). The World Authority stays on the active bundle (SE-2096), and confirming
/// or rolling back the roll is SE-2097. A full-stop update replaces the roll.
/// </summary>
public sealed class ClusterRollService(ClusterCatalog catalog, ClusterGatewayClient gateway, ClusterHostClient hosts,
    ClusterOperationStore operations, ILogger<ClusterRollService> logger)
{
    public Task<ClusterOperation> BeginAsync(string clusterId, ClusterRollRequest request, string key, string actor,
        CancellationToken token) =>
        operations.ExecuteAsync(clusterId, "cluster.roll.begin", key, actor, request,
            async ct => new Admin.AdminEnvelope<ClusterRoll>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow,
                await catalog.WithLifecycleAsync(clusterId, cluster => BeginCoreAsync(cluster, request, key, actor, ct), ct)),
            token);

    public Task<ClusterOperation> AbortAsync(string clusterId, Admin.RollAbortRequest request, string key, string actor,
        CancellationToken token) =>
        operations.ExecuteAsync(clusterId, "cluster.roll.abort", key, actor, request,
            async ct =>
            {
                var cluster = catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
                await gateway.MutateAsync(cluster, "roll/abort", HttpMethod.Post,
                    request with { Reason = string.IsNullOrWhiteSpace(request.Reason) ? "aborted in Quasar" : request.Reason },
                    "quasar-roll-abort-" + key, ct);
                logger.LogWarning("Cluster {Cluster} roll aborted by {Actor}: {Reason}", clusterId, actor, request.Reason);
                return new Admin.AdminEnvelope<Admin.RollStatus>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow,
                    (await gateway.GetRollAsync(cluster, ct)).Data);
            }, token);

    public async Task<Admin.RollStatus> StatusAsync(string clusterId, CancellationToken token) =>
        (await gateway.GetRollAsync(catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId), token)).Data;

    private async Task<ClusterRoll> BeginCoreAsync(ClusterDefinition cluster, ClusterRollRequest request, string key,
        string actor, CancellationToken token)
    {
        if (request.Id == Guid.Empty) throw new ArgumentException("A roll needs an operation ID.");
        if (cluster.Roll is { } recorded && recorded.Id == request.Id) return recorded;
        if (cluster.ActiveDeployment is not { } active || cluster.Gateway is null)
            throw new InvalidOperationException("A roll needs a complete managed deployment.");
        if (cluster.GoalState != DedicatedServerGoalState.On)
            throw new InvalidOperationException("A roll needs a running cluster; a stopped one takes the update instead.");
        if (cluster.Update is { Phase: not ClusterUpdatePhase.Complete } || cluster.PendingDeploymentHash is not null
            || cluster.PendingRestoreHash is not null)
            throw new InvalidOperationException(cluster.BusyMessage("rolling"));
        if (!cluster.HasPreparedUpdate || cluster.PreparedDeployment is not { } candidate)
            throw new InvalidOperationException("Stage the change first: a roll carries the prepared deployment.");
        if (cluster.QueuedContentUpdates is not null)
            throw new InvalidOperationException("Queued mod/plugin updates must be staged before a roll.");
        if (cluster.Roll is { } other && other.Revision != candidate.Revision)
            throw new InvalidOperationException(
                $"A roll onto {other.Revision} is recorded. Confirm it or roll it back before another one.");
        var capabilities = (await gateway.GetCapabilitiesAsync(cluster, token)).Data;
        if (capabilities.Features.GetValueOrDefault("roll") != "v1")
            throw new InvalidOperationException("The cluster's release cannot roll online. Update it with a stop instead.");
        var hostIds = active.Hosts.Select(h => h.HostId).Order(StringComparer.Ordinal);
        if (!hostIds.SequenceEqual(candidate.Hosts.Select(h => h.HostId).Order(StringComparer.Ordinal)))
            throw new InvalidOperationException("A roll cannot change the Host inventory.");

        // Every Host classifies before any stages, so a refusal stages nothing.
        var components = new SortedSet<string>(StringComparer.Ordinal);
        var refusals = new List<string>();
        foreach (bool preview in new[] { true, false })
            foreach (var host in active.Hosts)
            {
                var target = cluster.Clone();
                target.HostCommandUrl = host.CommandUrl;
                target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
                var activation = candidate.Hosts.Single(h => h.HostId == host.HostId).Activation;
                var status = (await hosts.StageRollCandidateAsync(target, new(cluster.UniqueName,
                    host.Deployment.BundleManifestSha256, activation.BundleManifestPath, activation.BundleManifestSha256),
                    preview, token)).Data;
                if (status.HostId != host.HostId || status.CandidateRevision != candidate.Revision)
                    throw new InvalidOperationException($"Host {host.HostId} staged a different candidate.");
                if (!preview) continue;
                components.UnionWith(status.Components);
                refusals.AddRange(status.Refusals.Select(refusal => $"{host.HostId}: {refusal}"));
                if (host == active.Hosts[^1] && (refusals.Count != 0 || components.Count != 1))
                    throw new InvalidOperationException(refusals.Count != 0
                        ? "A roll cannot carry this change: " + string.Join("; ", refusals)
                        : $"A roll carries one component at a time; this change has {components.Count}: "
                            + string.Join(", ", components) + ". Update with a stop, or stage them one by one.");
                if (host == active.Hosts[^1] && components.Contains("gateway"))
                    throw new InvalidOperationException(
                        "This change is the Gateway's alone: no node restarts for it. Swap the Gateway instead (gateway-swap).");
            }
        await gateway.MutateAsync(cluster, "roll", HttpMethod.Post, new Admin.RollRequest(candidate.Revision),
            "quasar-roll-" + request.Id.ToString("N"), token);
        var roll = new ClusterRoll(request.Id, candidate.Revision, candidate, [.. components], DateTimeOffset.UtcNow, actor);
        await catalog.RecordRollAsync(cluster.UniqueName, roll, token);
        logger.LogWarning("Cluster {Cluster} rolls online from {Active} onto {Candidate} ({Components}), started by {Actor}",
            cluster.UniqueName, active.Revision, candidate.Revision, string.Join(", ", components), actor);
        return roll;
    }
}
