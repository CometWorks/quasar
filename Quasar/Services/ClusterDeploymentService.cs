using System.Security.Cryptography;
using System.Text.Json;
using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Services;

public sealed class ClusterDeploymentService(ClusterCatalog catalog, ClusterHostClient hosts, ClusterOperationStore operations,
    QuasarConfigProfileCatalog? profiles = null, ILogger<ClusterDeploymentService>? logger = null, ClusterRegionService? regions = null,
    SteamLoginTokenStore? steamLoginTokens = null)
{
    public Task ForgetAsync(string clusterId, string confirmation, CancellationToken token = default) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (!string.Equals(confirmation, cluster.UniqueName, StringComparison.Ordinal))
                throw new InvalidOperationException("Enter the exact cluster ID to forget its registration.");
            await catalog.DeleteDefinitionAsync(cluster, token, forget: true);
            await ForgetSteamLoginTokenAsync(cluster.UniqueName);
            return true;
        }, token);

    // A cluster created later under the same ID must not log in with the deleted one's token.
    private async Task ForgetSteamLoginTokenAsync(string clusterId)
    {
        if (steamLoginTokens is not null)
            await steamLoginTokens.ClearAsync(SteamLoginTokenOwner.Cluster(clusterId), CancellationToken.None);
    }

    public Task DeleteAsync(string clusterId, CancellationToken token = default) =>
        catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            if (!operations.IsReady) throw new InvalidOperationException("Operation history is unavailable; deletion cannot be verified.");
            if (operations.HasPendingOperations(clusterId))
                throw new InvalidOperationException("Wait for pending cluster operations to finish before deleting its definition.");
            if (cluster.GoalState != DedicatedServerGoalState.Off || cluster.PendingDeploymentHash is not null
                || cluster.PendingRestoreHash is not null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete })
                throw new InvalidOperationException("Stop the cluster and complete any deployment or restore before deleting its definition.");
            var detach = new List<(ClusterDefinition Target, string HostId, string Sha256, bool Supported)>();
            if (cluster.Gateway is not null || cluster.ActiveDeployment is not null)
            {
                if (cluster.ActiveDeployment is not { Hosts.Length: > 0 } active || cluster.Gateway is null)
                    throw new InvalidOperationException("A complete managed deployment is required to verify that every process has stopped.");
                // A cluster that stopped dirty keeps its Gateway running for an update despite that shutdown, and a
                // Gateway that keeps failing keeps its goal On. Deleting gives up on both, as long as no node runs.
                var gateway = (await hosts.GetStatusAsync(cluster, token)).Data.Gateways?.FirstOrDefault(g => g.ClusterId == clusterId);
                if (gateway is not null && (gateway.Goal != HostContract.GatewayGoal.Off || gateway.Observed != HostContract.GatewayObservedState.Missing))
                {
                    logger?.LogWarning("Deleting cluster {Cluster}: stopping its Gateway ({Goal}, {Observed}), which has no clean shutdown.",
                        clusterId, gateway.Goal, gateway.Observed);
                    await StopFencedAsync(cluster, token);
                }
                // SE-2198: region relays stop with the cluster; a leftover one is stopped here, and must be.
                if (regions is not null && await regions.EnsureRelaysAsync(cluster, false, token) is { Length: > 0 } relayProblems)
                    throw new InvalidOperationException(string.Join(" ", relayProblems));
                foreach (var host in active.Hosts)
                {
                    var target = cluster.Clone();
                    target.HostCommandUrl = host.CommandUrl;
                    target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
                    var status = (await hosts.GetStatusAsync(target, token)).Data;
                    if (status.HostId != host.HostId
                        || host.Deployment.Gateway is not null && (!status.GatewayStopFencing
                            || status.Gateways?.Count(g => g.ClusterId == clusterId) != 1)
                        || (status.Gateways ?? []).Concat(status.Relays ?? []).Concat(status.Storages ?? []).Any(g => g.ClusterId == clusterId
                        && (g.Goal != HostContract.GatewayGoal.Off || g.Observed != HostContract.GatewayObservedState.Missing)))
                        throw new InvalidOperationException("Every Host must report the cluster Gateway, region relays and storage service stopped with goal Off before deletion.");
                    // Offline activation preview checks node and Gateway process identities under
                    // the Host execution gate, without changing the deployment or its data.
                    var preview = (await hosts.PreviewDeploymentAsync(target, new(clusterId,
                        host.Deployment.BundleManifestSha256, host.Deployment.Attachment.BundleManifestPath!,
                        host.Deployment.BundleManifestSha256, host.Deployment.Attachment.GatewayUrl,
                        host.Deployment.Attachment.TokenEnvironmentVariable), token)).Data;
                    if (preview.ClusterId != clusterId || preview.Revision != active.Revision
                        || preview.BundleManifestSha256 != host.Deployment.BundleManifestSha256)
                        throw new InvalidOperationException("Host deployment changed while checking deletion.");
                    detach.Add((target, host.HostId, host.Deployment.BundleManifestSha256, status.ClusterDetach));
                }
            }
            // Observation-only entries own no processes; removing them only stops observation.
            await catalog.DeleteDefinitionAsync(cluster, token);
            await ForgetSteamLoginTokenAsync(cluster.UniqueName);
            // Only after the definition is gone: a Host that keeps a deleted cluster just polls it, while a
            // definition whose Host forgot it could not start again. Detaching keeps all runtime data.
            foreach (var (target, hostId, sha256, supported) in detach)
            {
                if (!supported)
                {
                    logger?.LogWarning("Host {Host} cannot detach the deleted cluster; update its Host executor, then run "
                        + "'Quasar.Host cluster detach --url URL --token-env ENV --cluster {Cluster} --sha256 {Sha256}' there", hostId, clusterId, sha256);
                    continue;
                }
                try
                {
                    var result = (await hosts.DetachClusterAsync(target, sha256, CancellationToken.None)).Data;
                    logger?.LogInformation("Host {Host} detached deleted cluster {Cluster}: {Detached}", hostId, clusterId,
                        string.Join(", ", result.Detached));
                }
                catch (Exception exception) when (exception is ClusterHostException or InvalidDataException or JsonException)
                {
                    logger?.LogWarning("Host {Host} did not detach the deleted cluster ({Error}); it keeps polling it until "
                        + "'Quasar.Host cluster detach --url URL --token-env ENV --cluster {Cluster} --sha256 {Sha256}' runs there", hostId,
                        exception.Message, clusterId, sha256);
                }
            }
            return true;
        }, token);

    public Task<ClusterOperation> ActivateAsync(string clusterId, ClusterDeploymentRequest request,
        string idempotencyKey, string actor, CancellationToken token, IProgress<string>? progress = null) =>
        operations.ExecuteAsync(clusterId, "cluster.deployment.activate", idempotencyKey, actor, request,
            async cancellation => new Admin.AdminEnvelope<ClusterActiveRevision>(Admin.AdminProtocol.Version,
                DateTimeOffset.UtcNow, await catalog.WithLifecycleAsync(clusterId,
                    cluster => ActivateCoreAsync(cluster, request, cancellation, progress: progress), cancellation)), token);

    public Task<ClusterOperation> PrepareAsync(string clusterId, ClusterPreparationRequest request, string key,
        string actor, CancellationToken token, IProgress<string>? progress = null) =>
        PrepareAsync(clusterId, request, key, actor, token, progress, scheduled: null);

    // Scheduled maintenance builds on a private copy. Publish it only with the accepted update, so
    // a failed download, host check or interrupted job never leaves a half-selected release.
    internal Task<ClusterOperation> PrepareAsync(string clusterId, ClusterPreparationRequest request, string key,
        string actor, CancellationToken token, IProgress<string>? progress, ClusterDefinition? scheduled) =>
        operations.ExecuteAsync(clusterId, "cluster.deployment.prepare", key, actor,
            request, async cancellation =>
            {
                OperationStageProgress.Report(progress, 1, 3, "Checking the deployment specification…");
                using var storage = await Quasar.ClusterDeployment.ClusterStorageActivity.BeginAsync(cancellation);
                var cluster = scheduled ?? catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId);
                using var spec = JsonDocument.Parse(request.SpecificationJson);
                if (spec.RootElement.GetProperty("clusterId").GetString() != clusterId)
                    throw new InvalidDataException("Specification identifies a different cluster.");
                string[] required = spec.RootElement.GetProperty("hosts").EnumerateArray().Select(h => h.GetProperty("id").GetString()!)
                    .Order(StringComparer.Ordinal).ToArray();
                if (request.Hosts is null || request.Hosts.Length is < 1 or > 64
                    || !required.SequenceEqual(request.Hosts.Select(h => h.HostId).Order(StringComparer.Ordinal))
                    || required.Distinct().Count() != required.Length)
                    throw new InvalidDataException("Preparation requires the exact declared Host inventory.");
                string hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request.SpecificationJson))).ToLowerInvariant();
                // SE-2868: every Host builds its own configuration, minutes each on a large cluster: all at once.
                OperationStageProgress.Report(progress, 2, 3, $"Preparing {required.Length} host(s)…");
                var prepared = await Task.WhenAll(request.Hosts.Select(async host =>
                {
                    var target = cluster.Clone();
                    target.HostCommandUrl = host.CommandUrl;
                    target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
                    var result = (await hosts.PrepareDeploymentAsync(target, new(clusterId, host.InstallationDirectory,
                        request.InputsSha256, request.SpecificationJson, hash, host.WorldDirectory, host.ConfigurationDirectory,
                        host.ModDirectory), cancellation)).Data;
                    progress?.Report($"Host {host.HostId} prepared.");
                    return result;
                }));
                if (prepared.Where((p, i) => p.HostId != request.Hosts[i].HostId).Any()
                    || prepared.Select(p => p.Revision).Distinct().Count() != 1)
                    throw new InvalidDataException("Hosts prepared different deployment identities.");
                string revision = prepared[0].Revision;
                var activations = request.Hosts.Select((host, i) => new ClusterHostActivation(host.HostId, host.CommandUrl,
                    host.TokenEnvironmentVariable, new(clusterId,
                        cluster.ActiveDeployment?.Hosts.SingleOrDefault(h => h.HostId == host.HostId)?.Deployment.BundleManifestSha256,
                        prepared[i].Manifest, prepared[i].Sha256, request.GatewayUrl, host.ExecutorTokenEnvironmentVariable))).ToList();
                var deployment = new ClusterDeploymentRequest(cluster.ActiveDeployment?.Revision, revision, activations.ToArray());
                OperationStageProgress.Report(progress, 3, 3, "Recording the prepared deployment…");
                if (scheduled is null)
                    await catalog.RecordPreparationAsync(cluster, request, deployment, cancellation);
                else
                {
                    if (deployment.Revision != ClusterDependencyService.DeploymentRevision(request))
                        throw new InvalidDataException("Hosts prepared a different revision than the scheduled update.");
                    scheduled.Preparation = request;
                    scheduled.PreparedDeployment = deployment;
                }
                return new Admin.AdminEnvelope<ClusterDeploymentRequest>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow, deployment);
            }, token);

    public Task<ClusterOperation> RecoverClusterAsync(string clusterId, Guid generation, string key, string actor, CancellationToken token, IProgress<string>? progress = null) =>
        operations.ExecuteAsync(clusterId, "cluster.recover", key, actor, new { generation }, async ct =>
            await catalog.WithLifecycleAsync(clusterId, async cluster =>
            {
                if (cluster.Gateway is { Recover: true } replay && replay.StartGeneration == generation)
                    return new Admin.AdminEnvelope<HostContract.GatewaySpec>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow, replay);
                if (generation == Guid.Empty || cluster.GoalState != DedicatedServerGoalState.Off || cluster.ActiveDeployment is null
                    || cluster.Gateway?.StartGeneration is null || cluster.Gateway.StartGeneration == generation
                    || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
                    || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
                    throw new InvalidOperationException("Recovery requires goal Off, a new generation and a complete managed deployment.");
                OperationStageProgress.Report(progress, 1, 2, "Verifying the stopped hosts and fencing the Gateway…");
                await StopFencedAsync(cluster, ct);
                OperationStageProgress.Report(progress, 2, 2, "Recording recovery for the stopped cluster…");
                await operations.FenceGatewayOperationsForRestoreAsync(clusterId, ct, recovery: true);
                var recovered = await catalog.RecordRecoveryAsync(cluster, generation, ct);
                return new Admin.AdminEnvelope<HostContract.GatewaySpec>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow, recovered.Gateway!);
            }, ct), token);

    /// <summary>Stops the recorded Gateway with a fence after every Host proved its nodes stopped. Nothing is
    /// saved: the caller recovers or replaces the cluster's data afterwards.</summary>
    internal async Task StopFencedAsync(ClusterDefinition cluster, CancellationToken ct)
    {
        string clusterId = cluster.UniqueName;
        if (cluster.ActiveDeployment is null || cluster.Gateway is null)
            throw new InvalidOperationException(
                "A fenced stop needs a complete managed deployment."
            );
        ClusterDefinition Target(ClusterHostRevision host)
        {
            var target = cluster.Clone();
            target.HostCommandUrl = host.CommandUrl;
            target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
            return target;
        }
        // First refuse recovery over any live/unknown node before touching the Gateway.
        await hosts.RequireNodesStoppedAsync(cluster, ct);
        var status = (await hosts.GetStatusAsync(cluster, ct)).Data;
        var observed = status.Gateways?.SingleOrDefault(g => g.ClusterId == clusterId);
        if (
            status.HostId
                != cluster
                    .ActiveDeployment.Hosts.Single(h => h.Deployment.Gateway is not null)
                    .HostId
            || !status.GatewayStopFencing
            || observed is null
            || observed.Observed == HostContract.GatewayObservedState.UnmanagedConflict
            || !ClusterReconciler.MatchesSpec(observed, cluster.Gateway)
        )
            throw new InvalidOperationException(
                "A fenced stop needs a Host with fenced stops and a known Gateway process state."
            );
        var off = cluster.Gateway with
        {
            Goal = HostContract.GatewayGoal.Off,
            StopFence =
                observed.ProcessId is { } pid && observed.LaunchedAt is { } launched
                    ? new(pid, launched)
                    : null,
        };
        await catalog.ForgetKeptStopAsync(clusterId, ct);
        var stopped = (await hosts.ApplyGatewayAsync(cluster, off, ct)).Data;
        if (
            stopped.Observed != HostContract.GatewayObservedState.Missing
            || stopped.Failure is not null
            || stopped.CompletedStopFence != off.StopFence
            || !ClusterReconciler.MatchesSpec(stopped, off)
        )
            throw new InvalidOperationException("Gateway stop has not been verified.");
        if (regions is not null && await regions.EnsureRelaysAsync(cluster, false, ct) is { Length: > 0 } relayProblems)
            throw new InvalidOperationException(string.Join(" ", relayProblems));
        // With Gateway stopped, no fresh executor lease can spawn anything. Recheck every
        // Host under its execution gate, including any action already in flight above.
        foreach (var host in cluster.ActiveDeployment.Hosts)
            await hosts.PreviewDeploymentAsync(
                Target(host),
                new(
                    clusterId,
                    host.Deployment.BundleManifestSha256,
                    host.Deployment.Attachment.BundleManifestPath!,
                    host.Deployment.BundleManifestSha256,
                    host.Deployment.Attachment.GatewayUrl,
                    host.Deployment.Attachment.TokenEnvironmentVariable
                ),
                ct
            );
    }

    public Task<ClusterOperation> RecoverGatewayAsync(string clusterId, string idempotencyKey, string actor,
        CancellationToken token, IProgress<string>? progress = null) => operations.ExecuteAsync(clusterId, "cluster.gateway.recover", idempotencyKey, actor,
            new { clusterId }, async cancellation => await catalog.WithLifecycleAsync(clusterId, async cluster =>
            {
                if (cluster.GoalState != DedicatedServerGoalState.Off || cluster.PendingDeploymentHash is not null
                    || cluster.Gateway?.StartGeneration is null || cluster.ActiveDeployment is null)
                    throw new InvalidOperationException("Gateway recovery requires a managed deployment, goal Off and no incomplete activation.");
                if (cluster.IsProvenStopped())
                    throw new InvalidOperationException("This deployment is proven stopped; use a normal start.");
                OperationStageProgress.Report(progress, 1, 2, "Checking Gateway recovery on the host…");
                var status = (await hosts.GetStatusAsync(cluster, cancellation)).Data;
                var observed = status.Gateways?.SingleOrDefault(g => g.ClusterId == clusterId);
                if (!status.GatewayStopFencing || observed?.Observed == HostContract.GatewayObservedState.UnmanagedConflict)
                    throw new InvalidOperationException("Gateway recovery requires a fenced Host without process conflicts.");
                // Explicit operator authorization to restart only the recorded Gateway generation.
                // Registry replays its WAL and retains any drain or shutdown in progress.
                OperationStageProgress.Report(progress, 2, 2, "Recovering the recorded Gateway…");
                await catalog.ForgetKeptStopAsync(clusterId, cancellation);
                var result = await hosts.ApplyGatewayAsync(cluster,
                    cluster.Gateway with { Goal = HostContract.GatewayGoal.On, StopFence = null }, cancellation);
                return new Admin.AdminEnvelope<HostContract.GatewayStatus>(Admin.AdminProtocol.Version,
                    DateTimeOffset.UtcNow, result.Data);
            }, cancellation), token);

    /// <summary>SE-2370: the Host shows the stopped Gateway that the clean-Down evidence names: goal Off, no process, the
    /// spec's generation and bundle, and the evidence's completed stop fence (none for an activation that never ran).</summary>
    internal static bool HostShowsProvenStop(ClusterDefinition cluster, HostContract.GatewayStatus gateway) =>
        gateway is { Goal: HostContract.GatewayGoal.Off, Observed: HostContract.GatewayObservedState.Missing, Failure: null }
        && cluster.Gateway is not null && ClusterReconciler.MatchesSpec(gateway, cluster.Gateway)
        && (gateway.CompletedStopFence is null
            ? cluster.HasActivationProof()
            : cluster.HasCleanShutdownProof() && cluster.ShutdownProof!.StopFence == gateway.CompletedStopFence);

    internal async Task<ClusterActiveRevision> ActivateCoreAsync(ClusterDefinition cluster,
        ClusterDeploymentRequest request, CancellationToken token, bool restore = false, bool dryRun = false, bool preflight = false, bool update = false,
        bool supersede = false, bool dirtyShutdown = false, IProgress<string>? progress = null)
    {
        // dirtyShutdown: an update the operator started despite a recorded dirty shutdown; it fenced the Gateway stop
        // and starts the new deployment as a recovery start, so it needs no clean-Down proof.
        // supersede: a reverting update restores its backup over a half-applied activation of its own.
        // Once a Host activation is partly committed, the same request must remain resumable.
        if (cluster.PendingDeploymentHash is null)
            EnsurePreparedProfileCurrent(cluster.PreparedProfile, request.Revision,
                cluster.PreparedProfile is { } prepared ? profiles?.GetProfile(prepared.ProfileId) : null);
        if (preflight && !dryRun) throw new InvalidOperationException("Online preflight cannot activate a deployment.");
        if (
            !update
            && !restore
            && cluster.ActiveDeployment is not null
            && ClusterUpdatePreparationService.RequiresProfileMigration(
                cluster,
                request.Revision,
                includeUnchanged: true
            )
        )
            throw new InvalidOperationException(
                "Apply a staged profile through the managed update workflow so Quasar stops the cluster and, unless the update skips it, backs it up before migration."
            );
        if (!restore && cluster.QueuedContentUpdates is not null)
            throw new InvalidOperationException("Stage queued mod/plugin changes before activating a deployment, or remove the queue to apply only the prepared deployment.");
        if (!update && cluster.Update is { Phase: not ClusterUpdatePhase.Complete })
            throw new InvalidOperationException("A managed update owns this cluster lifecycle.");
        if (request.Hosts is null || request.Hosts.Length is < 1 or > 64
            || string.IsNullOrWhiteSpace(request.Revision)
            || request.Hosts.Any(h => h is null || h.Activation is null || string.IsNullOrWhiteSpace(h.HostId)
                || !Uri.TryCreate(h.CommandUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
                || string.IsNullOrWhiteSpace(h.TokenEnvironmentVariable) || h.Activation.ClusterId != cluster.UniqueName)
            || request.Hosts.Select(h => h.HostId).Distinct(StringComparer.Ordinal).Count() != request.Hosts.Length
            || request.Hosts.Select(h => h.CommandUrl.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Hosts.Length)
            throw new InvalidDataException("Deployment requires a revision and unique, valid Host endpoints and identities.");
        // Recover a lost operation-journal acknowledgement after the catalog commit.
        if (cluster.ActiveDeployment is { } current && current.Revision == request.Revision
            && current.Hosts.Length == request.Hosts.Length && request.Hosts.All(h => current.Hosts.Any(a =>
                a.HostId == h.HostId && a.CommandUrl == h.CommandUrl
                && a.TokenEnvironmentVariable == h.TokenEnvironmentVariable
                && a.Deployment.BundleManifestSha256 == h.Activation.BundleManifestSha256
                && a.Deployment.Attachment.BundleManifestPath == h.Activation.BundleManifestPath
                && a.Deployment.Attachment.GatewayUrl == h.Activation.GatewayUrl
                && a.Deployment.Attachment.TokenEnvironmentVariable == h.Activation.ExecutorTokenEnvironmentVariable)))
            return current;
        if (!restore && cluster.PendingRestoreHash is not null)
            throw new InvalidOperationException("Complete the interrupted restore before deployment activation.");
        if (!preflight && (cluster.GoalState != DedicatedServerGoalState.Off || !restore && operations.HasPendingShutdown(cluster.UniqueName)))
            throw new InvalidOperationException("Deployment activation requires goal Off and completed shutdown.");
        if (cluster.ActiveDeployment?.Revision != request.ExpectedRevision)
            throw new InvalidOperationException("Active deployment changed; refresh before activation.");
        if (!preflight && !restore && !(update && dirtyShutdown) && cluster.Gateway is not null && !cluster.IsProvenStopped())
            throw new InvalidOperationException("Existing deployments require matching clean-Down or activation proof before activation.");
        var hostIds = request.Hosts.Select(h => h.HostId).Order(StringComparer.Ordinal).ToArray();
        // SE-2631: an update (and the revert of one) may add or remove host machines; the stopped-fleet update stopped
        // every node first, and a removed host is detached once the cluster serves on the new inventory.
        if (!update && cluster.ActiveDeployment is { } previous
            && !previous.Hosts.Select(h => h.HostId).Order(StringComparer.Ordinal).SequenceEqual(hostIds))
            throw new InvalidOperationException("Host inventory changes require explicit migration before deployment activation.");
        string requestHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
        if (!supersede && cluster.PendingDeploymentHash is { } pending && pending != requestHash)
            throw new InvalidOperationException("Resume the interrupted deployment with its original request before activating another revision.");
        // SE-2370: the evidence is written before the fenced stop. A Gateway that died in between passes the Host's
        // process check until its Host respawns it, and that respawn then refuses the activation for good. A first
        // activation pass also needs the Gateway's Host to show the stop the evidence names.
        bool hostStopNeeded = !preflight && !restore && !(update && dirtyShutdown) && cluster.Gateway is not null
            && cluster.PendingDeploymentHash is null;
        var previews = new List<(ClusterHostActivation Host, ClusterDefinition Target, HostContract.HostActiveDeployment Preview)>();
        foreach (var host in request.Hosts)
        {
            var target = cluster.Clone();
            target.HostCommandUrl = host.CommandUrl.TrimEnd('/');
            target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
            var status = (await hosts.GetStatusAsync(target, token)).Data;
            if (status.HostId != host.HostId)
                throw new InvalidDataException("Host endpoint identifies a different host.");
            if (hostStopNeeded && status.Gateways?.FirstOrDefault(g => g.ClusterId == cluster.UniqueName) is { } gateway
                && !HostShowsProvenStop(cluster, gateway))
                throw new InvalidOperationException($"Host {host.HostId} does not show the Gateway stopped as the clean-Down "
                    + "evidence recorded it; wait for the cluster to finish stopping.");
            OperationStageProgress.Report(progress, 1, 3, $"Checking deployment on host {host.HostId} ({previews.Count + 1} of {hostIds.Length})…");
            var preview = (await hosts.PreviewDeploymentAsync(target, host.Activation, token, online: preflight)).Data;
            ValidateResult(preview, host, request, hostIds);
            previews.Add((host, target, preview));
        }
        // SE-2631: a host the update drops is no longer previewed with the others, so check that it runs nothing of the
        // cluster, as a delete does. A node launched there before the stop would otherwise outlive the activation and
        // keep the bundle attached (QuasarCluster model, RegionLeaveStray).
        if (!preflight && cluster.ActiveDeployment is { } activeNow
            && activeNow.Hosts.Where(h => request.Hosts.All(r => r.HostId != h.HostId)).ToArray() is { Length: > 0 } leaving)
            await RequireLeftHostsStoppedAsync(cluster, activeNow, leaving, token);
        if (previews.Count(p => p.Preview.Gateway is not null) != 1)
            throw new InvalidDataException("Deployment must have exactly one Gateway host.");
        if (cluster.ActiveDeployment is { } prior && prior.Hosts.Single(h => h.Deployment.Gateway is not null).HostId
            != previews.Single(p => p.Preview.Gateway is not null).Host.HostId)
            throw new InvalidOperationException("Gateway relocation requires explicit migration before activation.");
        if (dryRun) return new ClusterActiveRevision(request.Revision, previews.Select(p =>
            new ClusterHostRevision(p.Host.HostId, p.Host.CommandUrl, p.Host.TokenEnvironmentVariable, p.Preview)).ToArray(),
            DateTimeOffset.UtcNow, ActivePackageVersion(cluster, request));
        await catalog.RecordPendingDeploymentAsync(cluster, requestHash, token, supersede: supersede);
        var activated = new List<ClusterHostRevision>();
        foreach (var (host, target, _) in previews)
        {
            OperationStageProgress.Report(progress, 2, 3, $"Activating host {host.HostId} ({activated.Count + 1} of {hostIds.Length})…");
            var result = (await hosts.ActivateDeploymentAsync(target, host.Activation, token)).Data;
            ValidateResult(result, host, request, hostIds);
            activated.Add(new(host.HostId, host.CommandUrl, host.TokenEnvironmentVariable, result));
        }
        var provenance = cluster.Preparation is { } preparation
            && ClusterDependencyService.DeploymentRevision(preparation) == request.Revision
            && cluster.PackageSelection is { } selection && cluster.DependencyManifestSha256 is { } dependencies
                ? new ClusterDeploymentProvenance(selection, dependencies, preparation)
                : cluster.PreviousDeployment?.Revision == request.Revision ? cluster.PreviousDeployment.Provenance : null;
        var active = new ClusterActiveRevision(request.Revision, activated.ToArray(), DateTimeOffset.UtcNow,
            ActivePackageVersion(cluster, request)) { Provenance = provenance };
        OperationStageProgress.Report(progress, 3, 3, "Recording the active deployment…");
        await catalog.RecordActiveDeploymentAsync(cluster, active, token);
        if (previews.Count > 1) await CopyModStorageAsync(cluster, previews.Select(p => p.Target).ToArray(), token);
        return active;
    }

    /// <summary>
    /// SE-2648: a node takes the World Authority's mod Storage before it starts (#1281), but only a Host that holds the
    /// World Authority has it. While the cluster is stopped for the activation, its copy goes to every other Host, so
    /// a region host's nodes start with the same world Storage files: the template's, the staged mod configuration
    /// and what the mods wrote on the World Authority. A copy that fails leaves the Host's previous one (none on a new
    /// host, where the nodes start from the world seed) and is logged; the next activation copies again.
    /// </summary>
    private async Task CopyModStorageAsync(ClusterDefinition cluster, ClusterDefinition[] targets, CancellationToken token)
    {
        string work = Path.Combine(Path.GetTempPath(), "quasar-mod-storage-" + Guid.NewGuid().ToString("N") + ".tar");
        try
        {
            string? hash = null;
            ClusterDefinition? source = null;
            foreach (var target in targets)
                if ((hash = await hosts.DownloadModStorageAsync(target, work, token)) is not null) { source = target; break; }
            if (hash is null) return; // No World Authority has run yet: every node starts from the world seed.
            foreach (var target in targets.Where(t => !ReferenceEquals(t, source)))
                await hosts.UploadModStorageAsync(target, work, hash, token);
            logger?.LogInformation("Cluster {Cluster}: copied the World Authority's mod Storage {Hash} to {Hosts} other Host(s).",
                cluster.UniqueName, hash[..12], targets.Length - 1);
        }
        catch (Exception error) when (error is ClusterHostException or HttpRequestException or IOException
            or InvalidDataException or InvalidOperationException && !token.IsCancellationRequested)
        {
            logger?.LogWarning(error, "Cluster {Cluster}: the World Authority's mod Storage did not reach every Host; nodes on a "
                + "Host without it start with its previous copy or the world seed.", cluster.UniqueName);
        }
        finally { File.Delete(work); }
    }

    private async Task RequireLeftHostsStoppedAsync(ClusterDefinition cluster, ClusterActiveRevision current,
        ClusterHostRevision[] leaving, CancellationToken token)
    {
        foreach (var host in leaving)
        {
            var target = cluster.Clone();
            target.HostCommandUrl = host.CommandUrl.TrimEnd('/');
            target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
            var status = (await hosts.GetStatusAsync(target, token)).Data;
            if (status.HostId != host.HostId
                || (status.Gateways ?? []).Concat(status.Relays ?? []).Concat(status.Storages ?? []).Any(g => g.ClusterId == cluster.UniqueName
                    && (g.Goal != HostContract.GatewayGoal.Off || g.Observed != HostContract.GatewayObservedState.Missing)))
                throw new InvalidOperationException($"Host {host.HostId} leaves the cluster but still runs its relay or Gateway; wait for it to stop.");
            // The offline preview of its own bundle checks that no node of the cluster runs there, under the Host's gate.
            var preview = (await hosts.PreviewDeploymentAsync(target, new(cluster.UniqueName, host.Deployment.BundleManifestSha256,
                host.Deployment.Attachment.BundleManifestPath!, host.Deployment.BundleManifestSha256, host.Deployment.Attachment.GatewayUrl,
                host.Deployment.Attachment.TokenEnvironmentVariable), token)).Data;
            if (preview.ClusterId != cluster.UniqueName || preview.BundleManifestSha256 != host.Deployment.BundleManifestSha256)
                throw new InvalidOperationException($"Host {host.HostId} changed its deployment while it was leaving the cluster.");
        }
    }

    /// <summary>SE-2631: detaches the cluster from host machines an inventory change left, once it settled. A Host that
    /// misses it keeps the stopped bundle attached until the operator detaches it by hand, which the warning names.</summary>
    internal async Task DetachLeftHostsAsync(ClusterDefinition cluster,
        IEnumerable<(string HostId, string CommandUrl, string TokenEnvironmentVariable, string BundleManifestSha256)> left,
        CancellationToken token)
    {
        foreach (var host in left)
        {
            var target = cluster.Clone();
            target.HostCommandUrl = host.CommandUrl.TrimEnd('/');
            target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
            try
            {
                var result = (await hosts.DetachClusterAsync(target, host.BundleManifestSha256, token)).Data;
                logger?.LogInformation("Host {Host} left cluster {Cluster}: detached {Detached}", host.HostId, cluster.UniqueName,
                    string.Join(", ", result.Detached));
            }
            catch (Exception exception) when (exception is ClusterHostException or InvalidDataException or JsonException or HttpRequestException)
            {
                logger?.LogWarning("Host {Host} left cluster {Cluster} but did not detach it ({Error}); run 'Quasar.Host cluster detach "
                    + "--url URL --token-env ENV --cluster {Cluster} --sha256 {Sha256}' there", host.HostId, cluster.UniqueName,
                    exception.Message, cluster.UniqueName, host.BundleManifestSha256);
            }
        }
    }

    /// <summary>The hosts of <paramref name="previous"/> that <paramref name="next"/> no longer has.</summary>
    internal static IEnumerable<(string, string, string, string)> LeftHosts(ClusterActiveRevision previous, ClusterDeploymentRequest next) =>
        previous.Hosts.Where(h => next.Hosts.All(n => n.HostId != h.HostId))
            .Select(h => (h.HostId, h.CommandUrl, h.TokenEnvironmentVariable, h.Deployment.BundleManifestSha256));

    internal static void EnsurePreparedProfileCurrent(ClusterPreparedProfile? prepared, string revision,
        QuasarConfigProfile? selected)
    {
        if (prepared is not null && prepared.DeploymentRevision == revision
            && (prepared.ProfileSha256 is null || selected is null
                || !ClusterUpdatePreparationService.MatchesPreparedProfile(selected, prepared.ProfileSha256)))
            throw new InvalidOperationException("The selected profile changed or is unavailable. Stage it again before activation.");
    }

    private static string? ActivePackageVersion(ClusterDefinition cluster, ClusterDeploymentRequest request)
    {
        if (cluster.Update?.Rollback == true && cluster.PreviousDeployment?.Revision == request.Revision)
            return cluster.PreviousDeployment.PackageVersion;
        if (cluster.ActiveDeployment is null || cluster.PreparedForSelectedRelease
            && cluster.PreparedDeployment?.Revision == request.Revision)
            return cluster.PackageSelection?.Version;
        return null;
    }

    private static void ValidateResult(HostContract.HostActiveDeployment result, ClusterHostActivation host,
        ClusterDeploymentRequest request, string[] hostIds)
    {
        if (result.ClusterId != host.Activation.ClusterId || result.Revision != request.Revision
            || result.BundleManifestSha256 != host.Activation.BundleManifestSha256
            || result.Attachment.BundleManifestPath != host.Activation.BundleManifestPath
            || result.Attachment.GatewayUrl != host.Activation.GatewayUrl.TrimEnd('/')
            || result.RequiredHosts is null || !result.RequiredHosts.Order(StringComparer.Ordinal).SequenceEqual(hostIds))
            throw new InvalidDataException("Host deployment identity or required cluster hosts do not match activation.");
    }
}

public sealed record ClusterDeploymentRequest(string? ExpectedRevision, string Revision, ClusterHostActivation[] Hosts);
public sealed record ClusterHostActivation(string HostId, string CommandUrl, string TokenEnvironmentVariable,
    HostContract.HostDeploymentActivation Activation);

public sealed record ClusterPreparationRequest(string InputsSha256, string SpecificationJson, string GatewayUrl, ClusterPreparationHost[] Hosts)
{
    // A definition names the same megabyte specification in up to four revisions, and every backup's
    // definition names it again. Deserialized copies share one string (SE-2229).
    public string SpecificationJson { get; init; } = Share(SpecificationJson);

    private static readonly Dictionary<int, WeakReference<string>> Specifications = [];

    private static string Share(string value)
    {
        if (value is null || value.Length < 4096) return value!;
        int key = value.GetHashCode();
        lock (Specifications)
        {
            if (Specifications.TryGetValue(key, out var known) && known.TryGetTarget(out var shared) && shared == value) return shared;
            if (Specifications.Count >= 64)
                foreach (int dead in Specifications.Where(e => !e.Value.TryGetTarget(out _)).Select(e => e.Key).ToArray())
                    Specifications.Remove(dead);
            // ponytail: a hash collision or more than 64 live specifications only costs the sharing.
            if (Specifications.Count < 64 || Specifications.ContainsKey(key)) Specifications[key] = new(value);
            return value;
        }
    }
}
public sealed record ClusterPreparationHost(string HostId, string CommandUrl, string TokenEnvironmentVariable,
    string ExecutorTokenEnvironmentVariable, string InstallationDirectory, string WorldDirectory, string ConfigurationDirectory,
    string? ModDirectory = null);
