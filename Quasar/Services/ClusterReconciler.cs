using System.Collections.Concurrent;
using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Services;

public sealed class ClusterReconciler : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private readonly ClusterCatalog _catalog;
    private readonly ClusterGatewayClient _gatewayClient;
    private readonly ClusterHostClient _hostClient;
    private readonly ClusterOperationStore _operations;
    private readonly ILogger<ClusterReconciler> _logger;
    private readonly ClusterRegionService? _regions;
    private readonly ConcurrentDictionary<string, ClusterReconcileStatus> _status =
        new(StringComparer.OrdinalIgnoreCase);

    public ClusterReconciler(ClusterCatalog catalog, ClusterGatewayClient gatewayClient,
        ClusterHostClient hostClient, ClusterOperationStore operations, ILogger<ClusterReconciler> logger,
        ClusterRegionService? regions = null)
    {
        _regions = regions;
        _catalog = catalog;
        _gatewayClient = gatewayClient;
        _hostClient = hostClient;
        _operations = operations;
        _logger = logger;
    }

    public ClusterReconcileStatus GetStatus(string uniqueName) =>
        _status.GetValueOrDefault(uniqueName)
        ?? new(uniqueName, DedicatedServerGoalState.Off, ClusterReconcileState.Pending,
            null, null, DateTimeOffset.UtcNow, null, "Waiting for Quasar's first automatic cluster check.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await ReconcileAllAsync(stoppingToken);
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static readonly TimeSpan ShutdownRetryDelay = TimeSpan.FromSeconds(60);
    internal const int HaltAfterLaunchAttempts = 3;

    internal async Task ReconcileAllAsync(CancellationToken cancellationToken)
    {
        foreach (var cluster in _catalog.GetClusters())
            await ReconcileNowAsync(cluster.UniqueName, cancellationToken);
    }

    // Uses the same lifecycle gate and clean-stop proof as the background loop.
    // Null means a backup, deployment or another reconcile pass currently owns the gate.
    internal async Task<ClusterReconcileStatus?> ReconcileNowAsync(string uniqueName, CancellationToken cancellationToken)
    {
        var cluster = _catalog.GetCluster(uniqueName);
        if (cluster is null)
            return null;
        try
        {
            if (!await _catalog.TryWithLifecycleAsync(cluster.UniqueName,
                current => ReconcileAsync(current, cancellationToken), cancellationToken))
                return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ClusterGatewayException exception)
        {
            Failed(cluster, exception.Code, exception.Message);
        }
        catch (ClusterHostException exception)
        {
            Failed(cluster, exception.Code, exception.Message);
        }
        catch (ClusterOperationConflictException exception)
        {
            Failed(cluster, exception.Code, exception.Message);
        }
        catch (ClusterOperationStoreUnavailableException exception)
        {
            Failed(cluster, "operation_store_unavailable", exception.Message);
        }
        catch (Exception exception)
        {
            Failed(cluster, "reconcile_failed", exception.Message);
            _logger.LogWarning(exception, "Cluster {Cluster} reconciliation failed.", cluster.UniqueName);
        }
        return GetStatus(uniqueName);
    }

    private async Task ReconcileAsync(ClusterDefinition cluster, CancellationToken cancellationToken)
    {
        if (cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
        {
            Set(cluster, ClusterReconcileState.Pending, null, null, "deployment_pending",
                "Deployment activation is incomplete; resume its original request.");
            return;
        }

        if (cluster.Gateway == null)
        {
            Admin.ClusterStatus observed = (await _gatewayClient.GetStatusAsync(cluster, cancellationToken)).Data;
            Set(cluster, ClusterReconcileState.Observing, null, observed.Phase,
                null, "Observing an existing cluster; process lifecycle is not configured.");
            return;
        }

        if (!_operations.IsReady)
            throw new ClusterOperationStoreUnavailableException();

        if (cluster.GoalState == DedicatedServerGoalState.On && _operations.HasPendingShutdown(cluster.UniqueName))
        {
            Set(cluster, ClusterReconcileState.Converging, null, null, "shutdown_pending",
                "Waiting for the previously requested shutdown to finish before applying the On goal.");
            return;
        }

        HostContract.GatewaySpec on = cluster.Gateway with
        {
            ClusterId = cluster.UniqueName,
            Goal = HostContract.GatewayGoal.On,
            StopFence = null,
            Ports = [.. cluster.Gateway.Ports],
        };
        HostContract.HostStatus host = (await _hostClient.GetStatusAsync(cluster, cancellationToken)).Data;
        HostContract.GatewayStatus? current = host.Gateways?.FirstOrDefault(gateway =>
            string.Equals(gateway.ClusterId, cluster.UniqueName, StringComparison.OrdinalIgnoreCase));
        // SE-2420: the Host runs the Gateway on another bundle than the catalog names, after a Gateway swap whose end
        // Quasar did not see (it stopped, the request was cancelled, a Host call failed). Applying the catalog's spec
        // over it gets running_spec_mismatch on every pass, and Off refuses to stop it.
        if (cluster.ActiveDeployment is not null && current is { ProcessId: not null }
            && (current.Observed == HostContract.GatewayObservedState.Running
                    && !MatchesSpec(current, on with { StartGeneration = current.StartGeneration })
                || current is { Observed: HostContract.GatewayObservedState.Failed, Failure: "running_spec_mismatch" })
            && await AdoptLiveGatewayAsync(cluster, on, cancellationToken) is { } adopted)
        {
            Set(cluster, ClusterReconcileState.Converging, HostContract.GatewayObservedState.Running, null,
                "gateway_swap_adopted", adopted);
            return;
        }
        // SE-2420: a swapped bundle that the Registry no longer admits (a Gateway restart on the deployment's own bundle
        // cleared its authorization) refuses every launch of this generation. The active bundle is admitted by all.
        // Goal Off as well while the Host still respawns it: a stop needs its Gateway, and gateway-recover starts this record.
        if (cluster.ActiveDeployment is { } deployment
            && current is { Goal: HostContract.GatewayGoal.On, Observed: HostContract.GatewayObservedState.Failed, Output: { } output }
            && output.Any(line => line.Contains(StartGenerationRefusal, StringComparison.Ordinal))
            && ClusterGatewaySwapService.SpecFor(cluster, on, deployment.Revision) is { } fallback
            // The bundle as well: before SE-3482 a fallback recorded the active revision with the bundle before it.
            && (fallback.ConfigRevision, fallback.BundleManifestSha256) != (on.ConfigRevision, on.BundleManifestSha256))
        {
            await _catalog.RecordGatewaySwapAsync(cluster.UniqueName, fallback,
                cluster.Roll is { Components: ["gateway"] } ? null : cluster.Roll, cancellationToken);
            await _hostClient.ApplyGatewayAsync(cluster, fallback, cancellationToken);
            _logger.LogWarning("Cluster {Cluster}: the Gateway on {Revision} cannot start this generation; back on {Active}",
                cluster.UniqueName, on.ConfigRevision, deployment.Revision);
            Set(cluster, ClusterReconcileState.Converging, HostContract.GatewayObservedState.Failed, null,
                "gateway_swap_fallback", $"The Gateway on {on.ConfigRevision} cannot start this generation any more; "
                + $"it starts on the active deployment {deployment.Revision}.");
            return;
        }
        if (cluster.GoalState == DedicatedServerGoalState.Off
            && (current is null || current.Observed == HostContract.GatewayObservedState.Missing))
        {
            // SE-2368: a Start and a Stop before the Host got the new spec dropped the evidence, but the Host still
            // shows the Gateway exactly as that evidence found it: the same generation, bundle and completed stop.
            if (!cluster.IsProvenStopped() && cluster.KeptStop is { } kept
                && current is { Goal: HostContract.GatewayGoal.Off, Failure: null }
                && current.CompletedStopFence == kept.StopFence && (kept.StopFence is null || host.GatewayStopFencing)
                && MatchesSpec(current, ClusterCatalog.WithKeptStart(on, kept.Gateway)))
            {
                cluster = await _catalog.RebindKeptStopAsync(cluster, kept, cancellationToken);
                on = ClusterCatalog.WithKeptStart(on, kept.Gateway);
                _logger.LogInformation("Cluster {Cluster}: the Host still shows the last clean stop; its evidence is bound again.",
                    cluster.UniqueName);
            }
            // SE-2198: no region relay outlives its Gateway; an activation needs them stopped too.
            await RelaysAsync(cluster, false, cancellationToken);
            if (current is { Goal: HostContract.GatewayGoal.Off, Failure: null, CompletedStopFence: null }
                && MatchesSpec(current, on) && cluster.HasActivationProof())
            {
                Set(cluster, ClusterReconcileState.Converged, current.Observed, Admin.ClusterPhase.Down, null,
                    "Deployment activated; the Gateway has not run since.");
                return;
            }
            bool clean = host.GatewayStopFencing && current is { Goal: HostContract.GatewayGoal.Off, Failure: null }
                && MatchesSpec(current, on) && cluster.HasCleanShutdownProof()
                && current.CompletedStopFence is not null
                && current.CompletedStopFence == cluster.ShutdownProof!.StopFence;
            if (clean) await _operations.CompleteShutdownAsync(cluster, cancellationToken);
            Set(cluster, clean ? ClusterReconcileState.Converged : ClusterReconcileState.ConfigurationRequired,
                current?.Observed ?? HostContract.GatewayObservedState.Missing,
                clean ? Admin.ClusterPhase.Down : null,
                clean ? null : "shutdown_unverified",
                clean ? "Cluster is cleanly down and the Gateway process is stopped."
                    : "Gateway is absent without matching clean-shutdown proof; explicit recovery is required.");
            return;
        }

        // An Off goal must never launch or replace a Gateway merely to stop it.
        if (cluster.GoalState == DedicatedServerGoalState.Off
            && (current!.Observed != HostContract.GatewayObservedState.Running || !MatchesSpec(current, on)))
        {
            if (await HaltRespawnAsync(cluster, on, current, cancellationToken)) return;
            Set(cluster, ClusterReconcileState.ConfigurationRequired, current.Observed, null,
                "gateway_recovery_required", "Gateway identity or process state requires explicit recovery before shutdown.");
            return;
        }
        if (cluster.GoalState == DedicatedServerGoalState.Off
            && (!host.GatewayStopFencing || current!.ProcessId is null || current.LaunchedAt is null))
        {
            Set(cluster, ClusterReconcileState.ConfigurationRequired, current!.Observed, null,
                "gateway_stop_fencing_unavailable", "Host must support fenced Gateway stops and report process identity.");
            return;
        }

        if (cluster.GoalState == DedicatedServerGoalState.On && on.StartGeneration is not null
            && current is { Observed: HostContract.GatewayObservedState.Running }
            && current.StartGeneration != on.StartGeneration
            && MatchesSpec(current, on with { StartGeneration = current.StartGeneration }))
        {
            var prior = (await _gatewayClient.GetStatusAsync(cluster, cancellationToken)).Data;
            if (prior.ClusterId != cluster.UniqueName)
                throw new InvalidOperationException("Gateway identity changed during warm start.");
            if (prior.Phase is Admin.ClusterPhase.Serving or Admin.ClusterPhase.Degraded or Admin.ClusterPhase.Bootstrapping)
            {
                // Off was cancelled before shutdown started. Keep the live generation, without churn.
                await _catalog.RecordStartGenerationAsync(cluster, current.StartGeneration, cancellationToken);
                Set(cluster, ClusterReconcileState.Converging, current.Observed, prior.Phase, null,
                    "Adopted the existing running generation.");
                return;
            }
            if (prior.Phase != Admin.ClusterPhase.Down)
            {
                Set(cluster, ClusterReconcileState.Converging, current.Observed, prior.Phase, "shutdown_pending",
                    "Waiting for clean Down before starting the next generation.");
                return;
            }
            ClusterApi.EnsureGatewayCanStop(prior);
            if (await DirtyShutdownAsync(cluster, prior, cancellationToken) is { } dirty)
            {
                Set(cluster, ClusterReconcileState.ConfigurationRequired, current.Observed, prior.Phase,
                    "shutdown_recovery_required", $"{dirty} Set the goal Off, then in Maintenance → Recovery, "
                    + "recover the stopped cluster after an unclean shutdown.");
                return;
            }
            if (!host.GatewayStopFencing || current.ProcessId is null || current.LaunchedAt is null)
                throw new InvalidOperationException("Warm start requires a fenced Gateway stop.");
            var fence = new HostContract.GatewayStopFence(current.ProcessId.Value, current.LaunchedAt.Value);
            var previousSpec = on with { Goal = HostContract.GatewayGoal.Off,
                StartGeneration = current.StartGeneration, StopFence = fence };
            current = (await _hostClient.ApplyGatewayAsync(cluster, previousSpec, cancellationToken)).Data;
            if (current.Observed != HostContract.GatewayObservedState.Missing || current.CompletedStopFence != fence
                || current.Failure is not null || !MatchesSpec(current, previousSpec))
                throw new InvalidOperationException("Previous Gateway generation has not completed its fenced stop.");
        }

        HostContract.GatewayStatus hostGateway = cluster.GoalState == DedicatedServerGoalState.Off
            ? current! : await EnsureGatewayRunningAsync(cluster, on, current, cancellationToken);
        if (hostGateway.Observed != HostContract.GatewayObservedState.Running)
        {
            Set(cluster, ClusterReconcileState.Converging, hostGateway.Observed, null,
                hostGateway.Failure == null ? null : "gateway_start_failed",
                hostGateway.Failure ?? "Waiting for the Gateway process.", hostGateway.Output);
            return;
        }

        Admin.ClusterStatus gateway;
        try
        {
            gateway = (await _gatewayClient.GetStatusAsync(cluster, cancellationToken)).Data;
        }
        catch (ClusterGatewayException exception) when (exception.Code is "gateway_unavailable" or "gateway_timeout")
        {
            Set(cluster, ClusterReconcileState.Converging, hostGateway.Observed, null,
                "gateway_api_starting", "Gateway process is running; waiting for its admin API.");
            return;
        }
        if (!string.Equals(gateway.ClusterId, cluster.UniqueName, StringComparison.OrdinalIgnoreCase))
            throw new ClusterGatewayException(System.Net.HttpStatusCode.Conflict,
                "cluster_identity_mismatch", "Gateway status belongs to a different cluster.");
        // A Gateway launched in this pass has not reported its own phase yet.
        bool launched = !ReferenceEquals(hostGateway, current);
        if (cluster.GoalState == DedicatedServerGoalState.On && gateway.Phase == Admin.ClusterPhase.Down && !launched)
        {
            // The Host shuts its clusters down cleanly at machine shutdown or logout, and a restarted
            // Gateway stays Down. Start the next generation, as Stop and Start would, but only once the
            // Host has restarted: until then it is still going down and must not launch anything.
            if (gateway.LastCleanShutdown is { } clean && !(clean < gateway.ShutdownStarted) && host.StartedAt > clean
                && await DirtyShutdownAsync(cluster, gateway, cancellationToken) is null)
            {
                await _catalog.RecordNextStartGenerationAsync(cluster, cancellationToken);
                Set(cluster, ClusterReconcileState.Converging, hostGateway.Observed, gateway.Phase, null,
                    "The cluster was stopped cleanly outside Quasar, such as at a machine shutdown; starting it again.");
            }
            else
                Set(cluster, ClusterReconcileState.ConfigurationRequired, hostGateway.Observed, gateway.Phase,
                    "cluster_down", "The cluster is Down although its goal is On. Stop and start it, or recover it in"
                    + " Maintenance → Recovery if its shutdown was not clean.");
            return;
        }
        if (cluster.GoalState == DedicatedServerGoalState.On)
        {
            // SE-2198: the region relays join once the Gateway runs. A relay that does not come up leaves its region's
            // players without a way in, but the cluster itself serves: it is reported, not waited for.
            string relays = await RelaysAsync(cluster, true, cancellationToken);
            // SE-2296: the Gateway host runs the shared storage service of a deployment with several Hosts by itself.
            // Without it the cluster serves, but no plugin reaches its shared data: reported the same way.
            if (StorageProblem(cluster, host) is { Length: > 0 } storage)
            {
                _logger.LogWarning("Cluster {Cluster}: {Problem}", cluster.UniqueName, storage);
                relays += " " + storage;
            }
            Set(cluster, gateway.Phase == Admin.ClusterPhase.Serving
                    ? ClusterReconcileState.Converged : ClusterReconcileState.Converging,
                hostGateway.Observed, gateway.Phase, null,
                (gateway.Phase == Admin.ClusterPhase.Serving
                    ? "Gateway reports Serving."
                    : $"Gateway is {gateway.Phase}; waiting for Registry readiness.") + relays);
            return;
        }

        if (gateway.Phase != Admin.ClusterPhase.Down)
        {
            if (cluster.ShutdownProof is not null)
                await _catalog.RecordShutdownProofAsync(cluster, null, cancellationToken);
            // Once every node has emptied, another shutdown request cannot create a missing
            // final save. Keep the failed attempt for this lifecycle so recovery stays explicit.
            bool noActiveNodes = gateway.Nodes?.All(node => node.State is Admin.NodeState.Empty or Admin.NodeState.Dead) == true;
            // The Gateway drains for GraceSeconds and fails the shutdown 30 s later; it ignores
            // ForceAfterSeconds (kept so a pending request keeps its content hash). A failed drain
            // with live nodes can be tried again under a new key.
            Admin.ShutdownRequest request = new(GraceSeconds: cluster.ShutdownGracePeriodSeconds,
                ForceAfterSeconds: 900);
            string shutdownKey = _operations.AttemptKey(cluster.UniqueName, "cluster.lifecycle.shutdown", cluster.GetLifecycleId(),
                noActiveNodes ? TimeSpan.MaxValue : ShutdownRetryDelay);
            if (_operations.Find(cluster.UniqueName, "cluster.lifecycle.shutdown", shutdownKey) is null)
                _logger.LogInformation("Cluster {Cluster} goal is Off: requesting the Gateway shutdown.", cluster.UniqueName);
            ClusterOperation result = await _operations.ExecuteGatewayAsync(cluster,
                "cluster.lifecycle.shutdown", "POST", "shutdown", request, shutdownKey,
                "reconciler", _gatewayClient, cancellationToken);
            if (result.State == ClusterOperationState.Failed)
            {
                if (noActiveNodes)
                {
                    Set(cluster, ClusterReconcileState.ConfigurationRequired, hostGateway.Observed, gateway.Phase,
                        "shutdown_recovery_required",
                        $"{result.Error?.Message ?? "Cluster shutdown failed."} No active nodes remain; "
                        + "the Gateway cannot create missing final saves. In Maintenance → Recovery, "
                        + "recover the stopped cluster after an unclean shutdown. Clean shutdown was not verified.");
                    return;
                }
                throw new ClusterGatewayException(System.Net.HttpStatusCode.Conflict,
                    result.Error?.Code ?? "shutdown_failed", result.Error?.Message ?? "Cluster shutdown failed.");
            }
            if (result.State == ClusterOperationState.Running)
            {
                Set(cluster, ClusterReconcileState.Converging, hostGateway.Observed, gateway.Phase,
                    null, "Graceful cluster shutdown is still running.");
                return;
            }
            gateway = (await _gatewayClient.GetStatusAsync(cluster, cancellationToken)).Data;
        }

        ClusterApi.EnsureGatewayCanStop(gateway);
        if (!string.Equals(gateway.ClusterId, cluster.UniqueName, StringComparison.OrdinalIgnoreCase))
            throw new ClusterGatewayException(System.Net.HttpStatusCode.Conflict,
                "cluster_identity_mismatch", "Gateway status belongs to a different cluster.");
        if (await DirtyShutdownAsync(cluster, gateway, cancellationToken) is { } unclean)
        {
            if (cluster.ShutdownProof is not null)
                await _catalog.RecordShutdownProofAsync(cluster, null, cancellationToken);
            Set(cluster, ClusterReconcileState.ConfigurationRequired, hostGateway.Observed, gateway.Phase,
                "shutdown_recovery_required", $"{unclean} In Maintenance → Recovery, recover the stopped cluster "
                + "after an unclean shutdown. Clean shutdown was not verified.");
            return;
        }
        // SE-2198: the cluster is Down; its region relays stop before the Gateway does. SE-2369: a relay whose Host did
        // not confirm its stop keeps running there, so the stop is not clean yet: no evidence, no fenced stop.
        if (await RelaysAsync(cluster, false, cancellationToken) is { Length: > 0 } relaysLeft)
        {
            Set(cluster, ClusterReconcileState.Converging, hostGateway.Observed, gateway.Phase, "region_relay_stop_pending",
                "The cluster is Down; waiting for every region relay to stop before the Gateway." + relaysLeft);
            return;
        }
        var stopFence = new HostContract.GatewayStopFence(hostGateway.ProcessId!.Value, hostGateway.LaunchedAt!.Value);
        await _catalog.RecordShutdownProofAsync(cluster,
            new(cluster.GetLifecycleId(), gateway.LastCleanShutdown!.Value, stopFence), cancellationToken);
        HostContract.GatewayStatus stopped = (await _hostClient.ApplyGatewayAsync(cluster,
            on with
            {
                Goal = HostContract.GatewayGoal.Off,
                StopFence = stopFence,
            }, cancellationToken)).Data;
        bool complete = stopped.Observed == HostContract.GatewayObservedState.Missing
            && stopped.Goal == HostContract.GatewayGoal.Off && MatchesSpec(stopped, on)
            && stopped.CompletedStopFence == stopFence && stopped.Failure is null;
        if (!complete) await _catalog.RecordShutdownProofAsync(cluster, null, cancellationToken);
        else await _operations.CompleteShutdownAsync(_catalog.GetCluster(cluster.UniqueName)!, cancellationToken);
        Set(cluster, complete
                ? ClusterReconcileState.Converged : ClusterReconcileState.Converging,
            stopped.Observed, gateway.Phase, stopped.Failure == null ? null : "gateway_stop_failed",
            stopped.Failure ?? (complete
                ? "Cluster is cleanly down and the Gateway process is stopped."
                : "Waiting for a matching fenced Gateway stop confirmation."));
    }

    // A Gateway that does not stay up is respawned forever under the Host's goal On, although the operator
    // turned the cluster off. This Off launches and replaces nothing and claims no clean stop: recovery stays
    // required. One crash does not qualify: that Gateway comes back for the graceful shutdown or, stopped dirty,
    // for an update despite that shutdown. Neither does a Gateway with a node still running. The Host refuses
    // this Off over a live process, so a respawn racing it changes nothing and the next pass sees it Running.
    private async Task<bool> HaltRespawnAsync(ClusterDefinition cluster, HostContract.GatewaySpec on,
        HostContract.GatewayStatus current, CancellationToken cancellationToken)
    {
        if (current is not { Goal: HostContract.GatewayGoal.On, Observed: HostContract.GatewayObservedState.Failed }
            || current.LaunchAttempts is not >= HaltAfterLaunchAttempts
            || !MatchesSpec(current, on) || cluster.ActiveDeployment is null)
            return false;
        HostContract.GatewayStatus halted;
        try
        {
            await _hostClient.RequireNodesStoppedAsync(cluster, cancellationToken);
            await _catalog.ForgetKeptStopAsync(cluster.UniqueName, cancellationToken);
            halted = (await _hostClient.ApplyGatewayAsync(cluster,
                on with { Goal = HostContract.GatewayGoal.Off, StopFence = null }, cancellationToken)).Data;
        }
        catch (Exception exception) when (exception is ClusterHostException or InvalidOperationException)
        {
            return false;
        }
        if (halted is not { Observed: HostContract.GatewayObservedState.Missing, Goal: HostContract.GatewayGoal.Off })
            return false;
        string failure = current.Failure?.Split(';')[0] ?? "unknown";
        _logger.LogWarning("Cluster {Cluster} goal is Off and no node runs: the Host stopped respawning its Gateway after {Attempts} failed launches ({Failure}).",
            cluster.UniqueName, current.LaunchAttempts, failure);
        Set(cluster, ClusterReconcileState.ConfigurationRequired, halted.Observed, null, "shutdown_unverified",
            $"The Gateway did not stay up ({failure}) and no node runs, so the Host stopped respawning it; explicit recovery is required.",
            current.Output);
        return true;
    }

    /// <summary>What a Gateway prints when its start generation began on another deployment revision (exit 3).</summary>
    internal const string StartGenerationRefusal = "A start generation cannot change deployment inputs.";

    /// <summary>SE-2420: the Gateway's own word on the bundle it runs (the revision a swap authorized, else the
    /// deployment's). When that is the active deployment or the roll candidate, the Host takes its spec (the live
    /// process matches it, so nothing starts) and the catalog records it. Null when the Gateway cannot say, a swap is
    /// running, or it names another bundle.</summary>
    private async Task<string?> AdoptLiveGatewayAsync(ClusterDefinition cluster, HostContract.GatewaySpec on,
        CancellationToken cancellationToken)
    {
        Admin.GatewaySwapStatus swap;
        try
        {
            swap = (await _gatewayClient.GetGatewaySwapAsync(cluster, cancellationToken)).Data;
        }
        catch (Exception exception) when (exception is ClusterGatewayException or HttpRequestException)
        {
            return null;
        }
        if (swap.Running
            || ClusterGatewaySwapService.SpecFor(cluster, on, swap.GatewayRevision ?? swap.DeploymentRevision) is not { } live)
            return null;
        bool active = live.ConfigRevision == cluster.ActiveDeployment!.Revision;
        // A swap of the Gateway alone onto the active bundle is its rollback; a roll of the whole package keeps its nodes.
        ClusterRoll? roll = active && cluster.Roll is { Components: ["gateway"] } ? null : cluster.Roll;
        if (!active && roll is null)
            return null;
        var applied = (await _hostClient.ApplyGatewayAsync(cluster, live, cancellationToken)).Data;
        if (applied.Observed != HostContract.GatewayObservedState.Running || !MatchesSpec(applied, live))
            return null;
        if (live.ConfigRevision == on.ConfigRevision && live.BundleManifestSha256 == on.BundleManifestSha256)
            return "The Host's Gateway spec is the catalog's again; the Gateway kept running on it.";
        await _catalog.RecordGatewaySwapAsync(cluster.UniqueName, live, roll, cancellationToken);
        _logger.LogWarning("Cluster {Cluster}: recorded the Gateway on {Revision}; a Gateway swap ended without Quasar",
            cluster.UniqueName, live.ConfigRevision);
        return $"Recorded the Gateway on {live.ConfigRevision}: a Gateway swap ended while Quasar was not following it.";
    }

    private async Task<HostContract.GatewayStatus> EnsureGatewayRunningAsync(ClusterDefinition cluster,
        HostContract.GatewaySpec desired, HostContract.GatewayStatus? current,
        CancellationToken cancellationToken)
    {
        if (current != null && current.Goal == HostContract.GatewayGoal.On && MatchesSpec(current, desired)
            && current.Observed == HostContract.GatewayObservedState.Running)
            return current;
        return (await _hostClient.ApplyGatewayAsync(cluster, desired, cancellationToken)).Data;
    }

    internal static bool MatchesSpec(HostContract.GatewayStatus current, HostContract.GatewaySpec desired) =>
        current.ClusterId.Equals(desired.ClusterId, StringComparison.OrdinalIgnoreCase)
        && current.BundleManifestSha256.Equals(desired.BundleManifestSha256, StringComparison.OrdinalIgnoreCase)
        && current.StartGeneration == desired.StartGeneration
        && current.ConfigRevision == desired.ConfigRevision
        && current.RunRoot == desired.RunRoot
        && current.Ports.SequenceEqual(desired.Ports);

    /// <summary>SE-2296: "" while the cluster has no shared storage service or the Gateway host reports it running,
    /// else what to show. The Host starts it with the Gateway and starts it again after an exit.</summary>
    internal static string StorageProblem(ClusterDefinition cluster, HostContract.HostStatus gatewayHost)
    {
        if (cluster.ActiveDeployment?.Hosts.Any(h => h.Deployment.Storage is not null) != true) return "";
        var status = gatewayHost.Storages?.FirstOrDefault(s => s.ClusterId.Equals(cluster.UniqueName, StringComparison.OrdinalIgnoreCase));
        if (status?.Observed == HostContract.GatewayObservedState.Running) return "";
        return "The shared storage service is not running"
            + (status?.Failure is { } failure ? $" ({failure})" : gatewayHost.Storages is null ? " (the Host executor cannot run it; update Quasar.Host on the Gateway host)" : "")
            + ". Plugins cannot reach their shared data on any host until it is back.";
    }

    /// <summary>Region relays to goal On or Off; "" when there are none or all are fine, else the problems to show.</summary>
    private async Task<string> RelaysAsync(ClusterDefinition cluster, bool on, CancellationToken token)
    {
        if (_regions is null || ClusterRegionService.RelayHosts(cluster).Length == 0) return "";
        string[] problems = await _regions.EnsureRelaysAsync(cluster, on, token);
        foreach (string problem in problems)
            _logger.LogWarning("Cluster {Cluster}: {Problem}", cluster.UniqueName, problem);
        return problems.Length == 0 ? "" : " " + string.Join(" ", problems);
    }

    private async Task<string?> DirtyShutdownAsync(ClusterDefinition cluster, Admin.ClusterStatus status,
        CancellationToken cancellationToken) =>
        DirtyShutdown(status, (await _gatewayClient.GetSnapshotsAsync(cluster, cancellationToken)).Data);

    // The Gateway sets the same clean-shutdown marker after an emergency or forced stop. Only the
    // CleanShutdown snapshot recorded with it, keyed by the marker's ticks, lists what was left dirty.
    // Null means nothing was; a missing snapshot cannot prove that.
    internal static string? DirtyShutdown(Admin.ClusterStatus status, Admin.SnapshotSummary[] snapshots)
    {
        string[]? dirty = DirtyList(status, snapshots);
        if (dirty is null)
            return "The Gateway has no shutdown snapshot for its last shutdown, so it cannot prove nothing was left dirty.";
        if (dirty.Length == 0) return null;
        return UnsavedState(dirty);
    }

    internal static string UnsavedState(string[] dirty) => "The last cluster shutdown left unsaved state: " + string.Join(", ", dirty.Take(12))
        + (dirty.Length > 12 ? $" and {dirty.Length - 12} more." : ".");

    /// <summary>The Dirty list of the last shutdown's CleanShutdown snapshot; null without that snapshot.</summary>
    internal static string[]? DirtyList(Admin.ClusterStatus status, Admin.SnapshotSummary[] snapshots)
    {
        long? ticks = status.LastCleanShutdown?.UtcTicks;
        return snapshots.FirstOrDefault(snapshot => snapshot.Kind == Admin.AdminSnapshotKind.CleanShutdown
            && snapshot.ClusterTime == ticks)?.Dirty;
    }

    private void Failed(ClusterDefinition cluster, string code, string message)
    {
        ClusterReconcileStatus previous = GetStatus(cluster.UniqueName);
        Set(cluster, ClusterReconcileState.Failed, previous.GatewayObserved,
            previous.ClusterPhase, code, message);
    }

    private void Set(ClusterDefinition cluster, ClusterReconcileState state,
        HostContract.GatewayObservedState? observed, Admin.ClusterPhase? phase,
        string? code, string message, string[]? gatewayOutput = null) => _status[cluster.UniqueName] = new(
            cluster.UniqueName, cluster.GoalState, state, observed, phase,
            DateTimeOffset.UtcNow, code, message, gatewayOutput);
}

public enum ClusterReconcileState { Pending, Observing, ConfigurationRequired, Converging, Converged, Failed }

public sealed record ClusterReconcileStatus(
    string ClusterId,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<DedicatedServerGoalState>))]
    DedicatedServerGoalState Goal,
    ClusterReconcileState State,
    HostContract.GatewayObservedState? GatewayObserved,
    Admin.ClusterPhase? ClusterPhase,
    DateTimeOffset UpdatedAt,
    string? ErrorCode,
    string Message,
    // The failed Gateway's last output lines, as captured by the Host.
    string[]? GatewayOutput = null);
