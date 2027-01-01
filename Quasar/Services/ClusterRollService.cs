using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Services;

public sealed record ClusterRollRequest(Guid Id);

public sealed record ClusterRollCheck(string Candidate, string[] Components);

/// <summary>
/// SE-2095: rolls a running cluster onto the prepared deployment without stopping it. Every Host stages the candidate
/// next to the active bundle and says what differs; the roll needs no refusal and exactly one changed component over
/// all Hosts (the cluster package, one plugin with its configuration, or one mod's scripts and assets, SE-2154). The Gateway then admits both revisions and
/// runs one round of accelerated rotation, spares first, with health gates between the steps (cluster
/// Docs/Gateway/ManagedDeployment.md "Roll"). The World Authority moves by a swap onto the warm standby (SE-2096,
/// SE-2155). SE-2097: confirming makes the candidate the active deployment on the Gateway and every Host; rolling back
/// runs the round in reverse and then drops the candidate. A full-stop update replaces the roll.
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

    /// <summary>SE-2097: the Gateway confirms the Rolled candidate (it refuses while the World Authority does not run
    /// it), every Host promotes it to its active bundle, and Quasar records it as the active deployment. Each step is
    /// idempotent, so a retry after a failure finishes the confirm.</summary>
    public Task<ClusterOperation> ConfirmAsync(string clusterId, string key, string actor, CancellationToken token) =>
        operations.ExecuteAsync(clusterId, "cluster.roll.confirm", key, actor, new { },
            async ct => new Admin.AdminEnvelope<ClusterActiveRevision>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow,
                await catalog.WithLifecycleAsync(clusterId, cluster => ConfirmCoreAsync(cluster, actor, ct), ct)),
            token);

    /// <summary>SE-2097: starts rolling the recorded roll back (the Gateway refuses while the World Authority runs the
    /// candidate: swap it back first). Once the Gateway reports RolledBack, the same call drops the candidate from every
    /// Host and the roll record; until then it answers the round's state.</summary>
    public Task<ClusterOperation> RollbackAsync(string clusterId, Admin.RollAbortRequest request, string key, string actor,
        CancellationToken token) =>
        operations.ExecuteAsync(clusterId, "cluster.roll.rollback", key, actor, request,
            async ct => new Admin.AdminEnvelope<Admin.RollStatus>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow,
                await catalog.WithLifecycleAsync(clusterId, cluster => RollbackCoreAsync(cluster, request, key, actor, ct), ct)),
            token);

    private async Task RequireRollBackAsync(ClusterDefinition cluster, CancellationToken token)
    {
        var capabilities = (await gateway.GetCapabilitiesAsync(cluster, token)).Data;
        if (capabilities.Features.GetValueOrDefault("rollBack") != "v1")
            throw new InvalidOperationException("The cluster's release cannot confirm or roll back a roll. Update it with a stop instead.");
    }

    internal static void RequireStaged(
        HostContract.HostStatus status,
        string clusterId,
        string hostId,
        string active,
        string candidate
    )
    {
        var attached = status.Attachments.SingleOrDefault(a => a.ClusterId == clusterId);
        if (
            status.HostId != hostId
            || attached is not { ActualizationConfigured: true }
            || !string.Equals(
                attached.BundleManifestSha256,
                active,
                StringComparison.OrdinalIgnoreCase
            )
            || !string.Equals(
                attached.CandidateBundleManifestSha256,
                candidate,
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidOperationException(
                $"Host {hostId} has not verified the active and staged bundles. Check its attachment and Host version before confirming."
            );
    }

    private async Task<ClusterActiveRevision> ConfirmCoreAsync(ClusterDefinition cluster, string actor, CancellationToken token)
    {
        if (cluster.Roll is not { } roll || cluster.ActiveDeployment is not { } active)
            throw new InvalidOperationException("No roll is recorded.");
        await RequireRollBackAsync(cluster, token);
        // SE-2104: a change that is the Gateway's alone rolled no nodes; the Gateway swap carried it.
        if (GatewayOnly(roll) && cluster.Gateway?.ConfigRevision != roll.Revision)
            throw new InvalidOperationException(
                $"The Gateway does not run {roll.Revision}: swap it onto the candidate first (gateway-swap).");
        var status = (await gateway.GetRollAsync(cluster, token)).Data;
        if (status.State != Admin.RollState.Confirmed || status.Candidate != roll.Revision)
        {
            // Once the Registry confirms, a retry must allow Hosts already promoted on the previous attempt.
            foreach (var host in active.Hosts)
            {
                var target = cluster.Clone();
                target.HostCommandUrl = host.CommandUrl;
                target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
                var activation = roll
                    .Candidate.Hosts.Single(h => h.HostId == host.HostId)
                    .Activation;
                RequireStaged(
                    (await hosts.GetStatusAsync(target, token)).Data,
                    cluster.UniqueName,
                    host.HostId,
                    host.Deployment.BundleManifestSha256,
                    activation.BundleManifestSha256
                );
            }
            await MutateAsync(cluster, "roll/confirm", new { }, "quasar-roll-confirm-" + roll.Id.ToString("N"), token);
        }
        var promoted = new List<ClusterHostRevision>();
        foreach (var host in active.Hosts)
        {
            var target = cluster.Clone();
            target.HostCommandUrl = host.CommandUrl;
            target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
            var activation = roll.Candidate.Hosts.Single(h => h.HostId == host.HostId).Activation;
            var deployment = (await hosts.PromoteRollCandidateAsync(target, new(cluster.UniqueName,
                host.Deployment.BundleManifestSha256, activation.BundleManifestSha256), token)).Data;
            if (deployment.Revision != roll.Revision)
                throw new InvalidOperationException($"Host {host.HostId} promoted {deployment.Revision}, not {roll.Revision}.");
            promoted.Add(host with { Deployment = deployment });
        }
        var confirmed = new ClusterActiveRevision(roll.Revision, [.. promoted], DateTimeOffset.UtcNow,
            cluster.PreparedForSelectedRelease ? cluster.PackageSelection?.Version ?? active.PackageVersion : active.PackageVersion)
        {
            Provenance = cluster.Preparation is { } preparation
                && ClusterDependencyService.DeploymentRevision(preparation) == roll.Revision
                && cluster.PackageSelection is { } selection && cluster.DependencyManifestSha256 is { } dependencies
                    ? new ClusterDeploymentProvenance(selection, dependencies, preparation)
                    : active.Provenance,
        };
        await catalog.RecordRollConfirmedAsync(cluster.UniqueName, confirmed, token);
        logger.LogWarning("Cluster {Cluster} confirmed its roll: {Candidate} replaces {Active} ({Components}), by {Actor}",
            cluster.UniqueName, roll.Revision, active.Revision, string.Join(", ", roll.Components), actor);
        return confirmed;
    }

    private async Task<Admin.RollStatus> RollbackCoreAsync(ClusterDefinition cluster, Admin.RollAbortRequest request,
        string key, string actor, CancellationToken token)
    {
        if (cluster.Roll is not { } roll || cluster.ActiveDeployment is not { } active)
            throw new InvalidOperationException("No roll is recorded.");
        await RequireRollBackAsync(cluster, token);
        var status = (await gateway.GetRollAsync(cluster, token)).Data;
        if (status.State == Admin.RollState.Confirmed && status.Candidate == roll.Revision)
            throw new InvalidOperationException($"The roll onto {roll.Revision} is confirmed at the Gateway; finish the confirm.");
        // SE-2104: a Gateway swapped onto the candidate goes back first (gateway-swap-back); a swap of the Gateway alone
        // rolled no nodes, and its swap back drops the record.
        if (cluster.Gateway?.ConfigRevision == roll.Revision)
            throw new InvalidOperationException(
                $"The Gateway runs the candidate {roll.Revision}: swap it back first (gateway-swap-back).");
        if (!GatewayOnly(roll) && status.State != Admin.RollState.RolledBack)
        {
            if (!status.Back || status.State != Admin.RollState.Rolling)
            {
                await MutateAsync(cluster, "roll/rollback",
                    request with { Reason = string.IsNullOrWhiteSpace(request.Reason) ? "rolled back in Quasar" : request.Reason },
                    "quasar-roll-rollback-" + key, token);
                logger.LogWarning("Cluster {Cluster} rolls back from {Candidate} onto {Active}, by {Actor}: {Reason}",
                    cluster.UniqueName, roll.Revision, active.Revision, actor, request.Reason);
            }
            return (await gateway.GetRollAsync(cluster, token)).Data;
        }
        // Rolled back: no slot spawns from the candidate any more. A Host refuses while a process still runs from it
        // (the parked standby restarting); a retry clears it then.
        foreach (var host in active.Hosts)
        {
            var target = cluster.Clone();
            target.HostCommandUrl = host.CommandUrl;
            target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
            await hosts.StageRollCandidateAsync(target, new(cluster.UniqueName, host.Deployment.BundleManifestSha256, null, null),
                preview: false, token);
        }
        await catalog.RecordRollAsync(cluster.UniqueName, null, token);
        logger.LogWarning("Cluster {Cluster} rolled back from {Candidate}; the Hosts dropped it", cluster.UniqueName, roll.Revision);
        return status;
    }

    private static bool GatewayOnly(ClusterRoll roll) => roll.Components is ["gateway"];

    private async Task MutateAsync(ClusterDefinition cluster, string route, object body, string key, CancellationToken token)
    {
        var operation = (await gateway.MutateAsync(cluster, route, HttpMethod.Post, body, key, token)).Data;
        if (operation.State == Admin.AdminOperationState.Failed)
            throw new InvalidOperationException(operation.Error?.Message ?? route + " failed at the Gateway.");
    }

    public async Task<Admin.RollStatus> StatusAsync(string clusterId, CancellationToken token) =>
        (await gateway.GetRollAsync(catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId), token)).Data;

    private async Task<ClusterRoll> BeginCoreAsync(ClusterDefinition cluster, ClusterRollRequest request, string key,
        string actor, CancellationToken token)
    {
        if (request.Id == Guid.Empty) throw new ArgumentException("A roll needs an operation ID.");
        if (cluster.Roll is { } recorded && recorded.Id == request.Id) return recorded;
        var (active, candidate, components) = await RequireRollableAsync(cluster, token);
        foreach (var host in active.Hosts)
            await ClassifyAsync(cluster, host, candidate, preview: false, token);
        await gateway.MutateAsync(cluster, "roll", HttpMethod.Post, new Admin.RollRequest(candidate.Revision),
            "quasar-roll-" + request.Id.ToString("N"), token);
        var roll = new ClusterRoll(request.Id, candidate.Revision, candidate, components, DateTimeOffset.UtcNow, actor);
        await catalog.RecordRollAsync(cluster.UniqueName, roll, token);
        logger.LogWarning("Cluster {Cluster} rolls online from {Active} onto {Candidate} ({Components}), started by {Actor}",
            cluster.UniqueName, active.Revision, candidate.Revision, string.Join(", ", components), actor);
        return roll;
    }

    /// <summary>What a roll onto the prepared deployment would change, without starting it: the component, or an
    /// exception with every reason against the roll. Changes nothing, so an update can ask before it warns players.</summary>
    public Task<ClusterRollCheck> CheckAsync(string clusterId, CancellationToken token) =>
        CheckAsync(catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId), token);

    internal async Task<ClusterRollCheck> CheckAsync(ClusterDefinition cluster, CancellationToken token)
    {
        var (_, candidate, components) = await RequireRollableAsync(cluster, token);
        return new(candidate.Revision, components);
    }

    private async Task<(ClusterActiveRevision Active, ClusterDeploymentRequest Candidate, string[] Components)>
        RequireRollableAsync(ClusterDefinition cluster, CancellationToken token)
    {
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
        foreach (var host in active.Hosts)
        {
            var status = await ClassifyAsync(cluster, host, candidate, preview: true, token);
            components.UnionWith(status.Components);
            refusals.AddRange(status.Refusals.Select(refusal => $"{host.HostId}: {refusal}"));
        }
        if (refusals.Count != 0 || components.Count != 1)
            throw new InvalidOperationException(refusals.Count != 0
                ? "A roll cannot carry this change: " + string.Join("; ", refusals)
                : $"A roll carries one component at a time; this change has {components.Count}: "
                    + string.Join(", ", components) + ". Update with a stop, or stage them one by one.");
        if (components.Contains("gateway"))
            throw new InvalidOperationException(
                "This change is the Gateway's alone: no node restarts for it. Swap the Gateway instead (gateway-swap).");
        return (active, candidate, [.. components]);
    }

    private async Task<HostContract.HostRollCandidateStatus> ClassifyAsync(ClusterDefinition cluster,
        ClusterHostRevision host, ClusterDeploymentRequest candidate, bool preview, CancellationToken token)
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
        return status;
    }
}
