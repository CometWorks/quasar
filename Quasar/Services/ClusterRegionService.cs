using System.Collections.Concurrent;
using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Quasar.Models;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Services;

/// <summary>SE-2198: the region relays of a multi-region cluster. A region host runs its relay (gateway-rs) the way the
/// Gateway host runs the Gateway: Quasar sets its goal on that host's Host executor, which supervises the process.
/// The relays start once the Gateway runs and stop once the cluster is Down, before the Gateway. An operator can stop,
/// start or restart one relay on its own; a stopped relay stays stopped until started again or the cluster stops.</summary>
public sealed class ClusterRegionService(
    ClusterHostClient hosts,
    ClusterGatewayClient gateway,
    ILogger<ClusterRegionService>? logger = null,
    string? stateDirectory = null,
    ClusterCatalog? catalog = null,
    ClusterOperationStore? operations = null
)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<
        string,
        (DateTimeOffset Since, DateTimeOffset Seen)
    > _rttOver = new(StringComparer.Ordinal);

    /// <summary>The standing alerts of every cluster by cluster, code and subject, whoever evaluated them last: the
    /// background monitor or an open Regions view.</summary>
    private readonly Dictionary<
        (string Cluster, string Code, string Subject),
        ClusterRegionIncident
    > _raised = [];
    private readonly object _holdSync = new();
    private string HoldDirectory =>
        Path.Combine(stateDirectory ?? MagnetarPaths.GetQuasarDirectory(), "ClusterRelays");

    /// <summary>How long the link RTT p99 must stay above twice the configured RTT before Quasar raises an alert.</summary>
    internal TimeSpan RttAlertAfter { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Observations further apart than this restart the <see cref="RttAlertAfter"/> clock.</summary>
    internal TimeSpan RttObservationGap { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>How long the view waits for a Host's status. A region host behind a cut link does not answer at all, and
    /// the view must still show the Registry's link-loss window while it counts down.</summary>
    internal TimeSpan ViewStatusTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The deployment specification the running cluster was prepared from (the last staged one before that).</summary>
    internal static string? ActiveSpecification(ClusterDefinition cluster) =>
        cluster.ActiveDeployment?.Provenance?.Preparation.SpecificationJson
        ?? cluster.Preparation?.SpecificationJson;

    internal static ClusterRegionPlan? Plan(ClusterDefinition cluster) =>
        ClusterRegions.Read(ActiveSpecification(cluster));

    /// <summary>Whether the relay on <paramref name="hostId"/> has a Steam frontend: the main relay when the specification
    /// has a <c>steamListen</c>, a region relay when it also has a Steam port (ClusterRegions.Apply leaves every relay off
    /// Steam in a cluster without one). SE-2210: only those are expected to log on to Steam.</summary>
    internal static bool SteamEntry(
        ClusterDefinition cluster,
        ClusterRegionPlan plan,
        string hostId,
        bool main
    )
    {
        string? spec = ActiveSpecification(cluster);
        if (spec is null)
            return false;
        var json = System.Text.Json.Nodes.JsonNode.Parse(spec)!.AsObject();
        if (json["steamListen"]?.GetValue<string>() is null)
            return false;
        return main
            || plan.Hosts.FirstOrDefault(h => h.HostId == hostId)?.Relay?.SteamPort is not null;
    }

    internal static ClusterHostRevision[] RelayHosts(ClusterDefinition cluster) =>
        cluster.ActiveDeployment?.Hosts.Where(h => h.Deployment.Relay is not null).ToArray() ?? [];

    private static ClusterDefinition Target(ClusterDefinition cluster, ClusterHostRevision host)
    {
        var target = cluster.Clone();
        target.HostCommandUrl = host.CommandUrl;
        target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
        return target;
    }

    private async Task<(
        HostContract.HostStatus Host,
        HostContract.GatewayStatus? Relay
    )> StatusAsync(ClusterDefinition cluster, ClusterHostRevision host, CancellationToken token)
    {
        var status = (await hosts.GetStatusAsync(Target(cluster, host), token)).Data;
        if (status.HostId != host.HostId)
            throw new InvalidOperationException(
                $"Host endpoint of {host.HostId} identifies {status.HostId}."
            );
        if (status.Relays is null)
            throw new InvalidOperationException(
                $"The Host executor on {host.HostId} cannot run a region relay. Update Quasar.Host there."
            );
        return (
            status,
            status.Relays.FirstOrDefault(r =>
                r.ClusterId.Equals(cluster.UniqueName, StringComparison.OrdinalIgnoreCase)
            )
        );
    }

    /// <summary>Brings every region relay to goal On (except the ones an operator stopped) or Off. One unreachable host
    /// does not hold up the others or the cluster: its problem comes back as a message, and the next pass retries.</summary>
    internal async Task<string[]> EnsureRelaysAsync(
        ClusterDefinition cluster,
        bool on,
        CancellationToken token
    )
    {
        var held = on ? Holds(cluster.UniqueName) : [];
        if (!on)
            ClearHolds(cluster.UniqueName);
        // The relays are on different hosts, each behind the region link: set them in parallel.
        var problems = await Task.WhenAll(
            RelayHosts(cluster)
                .Select(async host =>
                {
                    try
                    {
                        var status = await ApplyAsync(
                            cluster,
                            host,
                            on && !held.Contains(host.HostId),
                            null,
                            token
                        );
                        return
                            status?.Failure is { } failure
                            && status.Observed != HostContract.GatewayObservedState.Running
                            ? $"Region relay on {host.HostId}: {failure}"
                            : null;
                    }
                    catch (Exception error)
                        when (error
                                is ClusterHostException
                                    or InvalidOperationException
                                    or InvalidDataException
                        )
                    {
                        return $"Region relay on {host.HostId}: {error.Message}";
                    }
                })
        );
        return problems.OfType<string>().ToArray();
    }

    /// <summary>Sets one relay's goal. On keeps its start generation, so a running relay is left alone; a new
    /// <paramref name="generation"/> restarts it. Off names the running process in its fence. Null when nothing changed.</summary>
    private async Task<HostContract.GatewayStatus?> ApplyAsync(
        ClusterDefinition cluster,
        ClusterHostRevision host,
        bool on,
        Guid? generation,
        CancellationToken token
    )
    {
        var relay = host.Deployment.Relay!;
        var (_, current) = await StatusAsync(cluster, host, token);
        var desired = relay with
        {
            ClusterId = cluster.UniqueName,
            Goal = on ? HostContract.GatewayGoal.On : HostContract.GatewayGoal.Off,
            StopFence = null,
            StartGeneration = generation ?? current?.StartGeneration ?? relay.StartGeneration,
            Ports = [.. relay.Ports],
        };
        if (on)
        {
            if (
                current
                    is {
                        Goal: HostContract.GatewayGoal.On,
                        Observed: HostContract.GatewayObservedState.Running
                    }
                && ClusterReconciler.MatchesSpec(current, desired)
            )
                return null;
            // A process of an older generation or revision has to go first: the Host refuses to replace a live relay.
            if (
                current is { Observed: HostContract.GatewayObservedState.Running }
                && !ClusterReconciler.MatchesSpec(current, desired)
            )
                await StopAsync(cluster, host, current, token);
            logger?.LogInformation(
                "Cluster {Cluster}: starting the region relay on {Host}.",
                cluster.UniqueName,
                host.HostId
            );
            return (await hosts.ApplyRelayAsync(Target(cluster, host), desired, token)).Data;
        }
        if (
            current is null
            || current.Goal == HostContract.GatewayGoal.Off
                && current.Observed == HostContract.GatewayObservedState.Missing
        )
            return null;
        return await StopAsync(cluster, host, current, token);
    }

    private async Task<HostContract.GatewayStatus> StopAsync(
        ClusterDefinition cluster,
        ClusterHostRevision host,
        HostContract.GatewayStatus current,
        CancellationToken token
    )
    {
        var off = host.Deployment.Relay! with
        {
            ClusterId = cluster.UniqueName,
            Goal = HostContract.GatewayGoal.Off,
            StartGeneration = current.StartGeneration,
            StopFence =
                current.Observed == HostContract.GatewayObservedState.Running
                && current.ProcessId is { } pid
                && current.LaunchedAt is { } launched
                    ? new(pid, launched)
                    : null,
        };
        logger?.LogInformation(
            "Cluster {Cluster}: stopping the region relay on {Host}.",
            cluster.UniqueName,
            host.HostId
        );
        var stopped = (await hosts.ApplyRelayAsync(Target(cluster, host), off, token)).Data;
        if (stopped.Observed != HostContract.GatewayObservedState.Missing)
            throw new InvalidOperationException(
                $"The region relay on {host.HostId} did not stop: {stopped.Failure ?? stopped.Observed.ToString()}."
            );
        return stopped;
    }

    /// <summary>An operator's start, stop or restart of one region relay. Stopping or restarting drops the relay's
    /// players, so it needs the client count the operator confirmed; a different count is refused, to ask again.
    /// SE-2369: it runs under the cluster's lifecycle gate on the catalog's current record, so a Stop or an activation
    /// cannot slip in between its check and its effect. Without a catalog (tests of the relay mechanics) it acts on
    /// <paramref name="cluster"/> as given.</summary>
    public Task<HostContract.GatewayStatus?> RunActionAsync(
        ClusterDefinition cluster,
        ClusterRelayAction action,
        CancellationToken token
    ) =>
        catalog is null
            ? RunActionCoreAsync(cluster, action, token)
            : catalog.WithLifecycleAsync(
                cluster.UniqueName,
                current => RunActionCoreAsync(current, action, token),
                token
            );

    private async Task<HostContract.GatewayStatus?> RunActionCoreAsync(
        ClusterDefinition cluster,
        ClusterRelayAction action,
        CancellationToken token
    )
    {
        var host =
            RelayHosts(cluster).SingleOrDefault(h => h.HostId == action.HostId)
            ?? throw new KeyNotFoundException(
                $"Host {action.HostId} runs no region relay of this cluster."
            );
        string verb = action.Action?.Trim().ToLowerInvariant() ?? "";
        if (verb is not ("start" or "stop" or "restart"))
            throw new ArgumentException("Choose start, stop or restart.");
        if (verb != "stop" && cluster.GoalState != DedicatedServerGoalState.On)
            throw new InvalidOperationException(
                "Start the cluster first: its relays start with it."
            );
        if (
            verb != "stop"
            && (
                cluster.PendingDeploymentHash is not null
                || cluster.PendingRestoreHash is not null
                || operations?.HasPendingShutdown(cluster.UniqueName) == true
            )
        )
            throw new InvalidOperationException(
                "Wait for the cluster's shutdown, activation or restore to finish: its relays start with the cluster."
            );
        if (verb != "start")
        {
            int clients = await RelayClientsAsync(cluster, host.HostId, token);
            if (action.ConfirmedClients != clients)
                throw new ClusterRelayConfirmationException(
                    clients,
                    $"The relay on {host.HostId} has {clients} player(s) connected. "
                        + $"{(verb == "stop" ? "Stopping" : "Restarting")} it disconnects them; confirm again."
                );
        }
        logger?.LogWarning(
            "Cluster {Cluster}: operator {Action} of the region relay on {Host}.",
            cluster.UniqueName,
            verb,
            host.HostId
        );
        switch (verb)
        {
            case "stop":
                SetHold(cluster.UniqueName, host.HostId, true);
                return await ApplyAsync(cluster, host, false, null, token);
            case "start":
                SetHold(cluster.UniqueName, host.HostId, false);
                return await ApplyAsync(cluster, host, true, null, token);
            default:
                SetHold(cluster.UniqueName, host.HostId, false);
                return await ApplyAsync(cluster, host, true, Guid.NewGuid(), token);
        }
    }

    /// <summary>The players connected through the relay on <paramref name="hostId"/>, from the Registry's region report;
    /// 0 when the Registry does not answer (the relay then serves nobody it knows of).</summary>
    private async Task<int> RelayClientsAsync(
        ClusterDefinition cluster,
        string hostId,
        CancellationToken token
    )
    {
        try
        {
            var report = (await gateway.GetRegionsAsync(cluster, token)).Data;
            return report.Regions.FirstOrDefault(r => r.Relay?.Host == hostId)?.Relay?.Clients ?? 0;
        }
        catch (ClusterGatewayException)
        {
            return 0;
        }
    }

    /// <summary>Everything the cluster page shows about the regions. Never throws for one unreachable part.</summary>
    public async Task<ClusterRegionsView> GetViewAsync(
        ClusterDefinition cluster,
        CancellationToken token
    )
    {
        var plan = Plan(cluster);
        string? spec = ActiveSpecification(cluster);
        var specification = spec is null
            ? null
            : System.Text.Json.Nodes.JsonNode.Parse(spec)!.AsObject();
        string? gatewayHost =
            specification?["gatewayHost"]?.GetValue<string>()
            ?? cluster
                .ActiveDeployment?.Hosts.FirstOrDefault(h => h.Deployment.Gateway is not null)
                ?.HostId;
        var reportTask = ReportAsync(cluster, plan, token);
        ClusterRelayView[] relays = [];
        if (plan is not null)
        {
            // One status call per host, in parallel: each crosses the region link to a far host.
            var main = cluster.ActiveDeployment?.Hosts.FirstOrDefault(h => h.HostId == gatewayHost);
            relays = await Task.WhenAll(
                (
                    main is null ? [] : new[] { ProcessViewAsync(cluster, main, plan, true, token) }
                ).Concat(
                    RelayHosts(cluster)
                        .Where(host => host.HostId != gatewayHost)
                        .Select(host => ProcessViewAsync(cluster, host, plan, false, token))
                )
            );
        }
        var (report, error) = await reportTask;
        var alerts = plan is null ? [] : Alerts(cluster, plan, relays, report);
        Track(
            cluster.UniqueName,
            alerts,
            plan is not null && report is null && cluster.GoalState == DedicatedServerGoalState.On
        );
        string[] firewall =
            plan is null || specification is null
                ? []
                : ClusterRegions.FirewallRules(specification, plan);
        return new(
            cluster.UniqueName,
            plan,
            relays,
            report,
            error,
            alerts,
            DateTimeOffset.UtcNow,
            cluster.ActiveDeployment?.Hosts.Select(h => h.HostId).ToArray() ?? [],
            gatewayHost,
            firewall
        );
    }

    /// <summary>The standing region alerts of all clusters, for the notifications.</summary>
    internal ClusterRegionIncident[] Incidents()
    {
        lock (_raised)
            return [.. _raised.Values];
    }

    /// <summary>Evaluates the region alerts of every cluster, with no view open (SE-3300).</summary>
    internal async Task ObserveAsync(
        IReadOnlyCollection<ClusterDefinition> clusters,
        CancellationToken token
    )
    {
        lock (_raised)
            foreach (
                var key in _raised
                    .Keys.Where(k => clusters.All(c => c.UniqueName != k.Cluster))
                    .ToArray()
            )
                _raised.Remove(key);
        await Task.WhenAll(
            clusters.Select(async cluster =>
            {
                try
                {
                    // A stopped cluster has no region alerts, and its Hosts need not be asked.
                    if (
                        cluster.GoalState == DedicatedServerGoalState.On
                        && Plan(cluster) is not null
                    )
                        await GetViewAsync(cluster, token);
                    else
                        Track(cluster.UniqueName, [], false);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    logger?.LogDebug(
                        error,
                        "Could not evaluate the region alerts of cluster {Cluster}",
                        cluster.UniqueName
                    );
                }
            })
        );
    }

    /// <summary>Logs each alert once when it appears. Without an answer from the Registry nothing changes: the alerts of
    /// its report are unknown, not over, and a relay is down until the Gateway runs at every start.</summary>
    private void Track(string cluster, ClusterRegionAlert[] alerts, bool reportMissing)
    {
        if (reportMissing)
            return;
        lock (_raised)
        {
            foreach (var alert in alerts)
            {
                var key = (cluster, alert.Code, alert.Subject);
                bool known = _raised.TryGetValue(key, out var standing);
                _raised[key] = new(cluster, alert, known ? standing!.Since : DateTimeOffset.UtcNow);
                if (!known)
                    logger?.LogWarning(
                        "Cluster {Cluster} region alert {Code}: {Message}",
                        cluster,
                        alert.Code,
                        alert.Message
                    );
            }
            foreach (
                var key in _raised
                    .Keys.Where(k =>
                        k.Cluster == cluster
                        && !alerts.Any(a => a.Code == k.Code && a.Subject == k.Subject)
                    )
                    .ToArray()
            )
                _raised.Remove(key);
        }
    }

    private async Task<(ClusterRegionReport? Report, string? Error)> ReportAsync(
        ClusterDefinition cluster,
        ClusterRegionPlan? plan,
        CancellationToken token
    )
    {
        if (plan is null)
            return (null, "This cluster runs in one region.");
        if (cluster.GoalState != DedicatedServerGoalState.On)
            return (null, "The cluster is stopped.");
        try
        {
            return ((await gateway.GetRegionsAsync(cluster, token)).Data, null);
        }
        catch (ClusterGatewayException failure)
        {
            return (
                null,
                failure.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "This cluster release does not report regions. Update the cluster to see players and latency per region."
                    : failure.Message
            );
        }
    }

    private async Task<ClusterRelayView> ProcessViewAsync(
        ClusterDefinition cluster,
        ClusterHostRevision host,
        ClusterRegionPlan plan,
        bool main,
        CancellationToken token
    )
    {
        string region = plan.Hosts.FirstOrDefault(h => h.HostId == host.HostId)?.Region ?? "";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ViewStatusTimeout);
        try
        {
            var status = (await hosts.GetStatusAsync(Target(cluster, host), deadline.Token)).Data;
            // The main relay is the Gateway's in-process relay, or a relay process of its own beside the Gateway.
            var process = (
                main && host.Deployment.Relay is null ? status.Gateways : status.Relays
            )?.FirstOrDefault(r =>
                r.ClusterId.Equals(cluster.UniqueName, StringComparison.OrdinalIgnoreCase)
            );
            return new(
                host.HostId,
                region,
                main,
                process?.Goal.ToString() ?? "Off",
                process?.Observed.ToString() ?? "Missing",
                process?.ProcessId,
                process?.LaunchedAt,
                process?.Failure,
                SteamEntry(cluster, plan, host.HostId, main)
            );
        }
        catch (Exception error)
            when (error is ClusterHostException or InvalidOperationException
                || error is OperationCanceledException && !token.IsCancellationRequested
            )
        {
            return new(
                host.HostId,
                region,
                main,
                "Unknown",
                "Unknown",
                null,
                null,
                error is OperationCanceledException
                    ? $"The Host did not answer within {ViewStatusTimeout.TotalSeconds:0} s."
                    : error.Message,
                SteamEntry(cluster, plan, host.HostId, main)
            );
        }
    }

    internal ClusterRegionAlert[] Alerts(
        ClusterDefinition cluster,
        ClusterRegionPlan plan,
        IReadOnlyList<ClusterRelayView> relays,
        ClusterRegionReport? report
    )
    {
        var alerts = new List<ClusterRegionAlert>();
        var now = DateTimeOffset.UtcNow;
        bool on = cluster.GoalState == DedicatedServerGoalState.On;
        var held = Holds(cluster.UniqueName);
        foreach (
            var relay in relays.Where(r =>
                !r.Main && on && r.Process != "Running" && !held.Contains(r.HostId)
            )
        )
            alerts.Add(
                new(
                    "error",
                    "relay_down",
                    $"The {ClusterRegions.DisplayName(plan, relay.Region)} relay on {relay.HostId} is {relay.Process}"
                        + (relay.Failure is null ? "" : $" ({relay.Failure.TrimEnd('.')})")
                        + ": players cannot join through it.",
                    relay.HostId
                )
            );
        if (report is null)
            return alerts.ToArray();
        foreach (var link in report.Links)
        {
            string pair = link.HostA + "–" + link.HostB;
            if (link.State == "hold")
                alerts.Add(
                    new(
                        "warning",
                        "link_loss",
                        $"Link {pair} is down. The region host keeps its partitions"
                            + (link.HoldSecondsLeft is { } left ? $" for {left} s more" : "")
                            + "; balancing is paused and crossing players are frozen.",
                        pair
                    )
                );
            else if (link.State == "lost")
                alerts.Add(
                    new(
                        "error",
                        "link_loss_expired",
                        $"Link {pair} stayed down past the hold window: the main host took the region host's partitions over from their last saves.",
                        pair
                    )
                );
            string key = cluster.UniqueName + "|" + pair;
            int floor = plan.Link?.RttMs ?? 0;
            if (floor > 0 && link.RttP99Ms is { } p99 && p99 > 2 * floor)
            {
                // A high value before a gap in the observations says nothing about the time between.
                var since = _rttOver
                    .AddOrUpdate(
                        key,
                        (now, now),
                        (_, over) => (now - over.Seen > RttObservationGap ? now : over.Since, now)
                    )
                    .Since;
                if (now - since >= RttAlertAfter)
                    alerts.Add(
                        new(
                            "warning",
                            "rtt_high",
                            $"Link {pair}: RTT p99 {p99:0} ms has been over twice the configured {floor} ms for {(now - since).TotalMinutes:0} minutes.",
                            pair
                        )
                    );
            }
            else
                _rttOver.TryRemove(key, out _);
        }
        foreach (var region in report.Regions)
        {
            if (region.Relay is not { } relay)
                continue;
            if (
                SteamEntry(cluster, plan, relay.Host, relay.Main)
                && relay.SteamLoggedOn == false
                && relay.Ipc != "lost"
            )
                alerts.Add(
                    new(
                        "warning",
                        "relay_steam",
                        $"The {ClusterRegions.DisplayName(plan, region.Name)} relay on {relay.Host} is not logged on to Steam: the region has no server list entry.",
                        relay.Host
                    )
                );
            if (relay.Ipc == "held")
                alerts.Add(
                    new(
                        "warning",
                        "relay_held",
                        $"The {ClusterRegions.DisplayName(plan, region.Name)} relay on {relay.Host} lost the Registry and holds its players"
                            + (relay.HoldSecondsLeft is { } left ? $" for {left} s more." : "."),
                        relay.Host
                    )
                );
            else if (relay.Ipc == "lost" && !(on && held.Contains(relay.Host)))
                alerts.Add(
                    new(
                        "error",
                        "relay_lost",
                        $"The {ClusterRegions.DisplayName(plan, region.Name)} relay on {relay.Host} is not connected to the Registry.",
                        relay.Host
                    )
                );
        }
        return alerts.ToArray();
    }

    private string HoldPath(string clusterId) => Path.Combine(HoldDirectory, clusterId + ".json");

    internal HashSet<string> Holds(string clusterId)
    {
        lock (_holdSync)
        {
            try
            {
                string path = HoldPath(clusterId);
                return File.Exists(path)
                    ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllBytes(path), Json)
                        ?? []
                    : [];
            }
            catch (Exception error)
                when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                logger?.LogWarning(
                    error,
                    "Could not read the stopped relays of cluster {Cluster}",
                    clusterId
                );
                return [];
            }
        }
    }

    private void SetHold(string clusterId, string hostId, bool stopped)
    {
        lock (_holdSync)
        {
            var holds = Holds(clusterId);
            if (!(stopped ? holds.Add(hostId) : holds.Remove(hostId)))
                return;
            Directory.CreateDirectory(HoldDirectory);
            if (holds.Count == 0)
                File.Delete(HoldPath(clusterId));
            else
                AtomicFileWriter
                    .WriteTextAsync(
                        HoldPath(clusterId),
                        JsonSerializer.Serialize(holds, Json),
                        CancellationToken.None
                    )
                    .GetAwaiter()
                    .GetResult();
        }
    }

    private void ClearHolds(string clusterId)
    {
        lock (_holdSync)
            if (File.Exists(HoldPath(clusterId)))
                File.Delete(HoldPath(clusterId));
    }
}

/// <summary>The relay action needs a new confirmation: <see cref="Clients"/> players are connected now.</summary>
public sealed class ClusterRelayConfirmationException(int clients, string message)
    : InvalidOperationException(message)
{
    public int Clients { get; } = clients;
}

/// <summary>A region alert that stands, since when.</summary>
internal sealed record ClusterRegionIncident(
    string Cluster,
    ClusterRegionAlert Alert,
    DateTimeOffset Since
);

/// <summary>SE-3300: evaluates the region alerts whether or not someone has the Regions view open.</summary>
internal sealed class ClusterRegionMonitor(
    ClusterCatalog catalog,
    ClusterRegionService regions,
    ILogger<ClusterRegionMonitor> logger
) : BackgroundService
{
    internal TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do try
            {
                await regions.ObserveAsync(catalog.GetClusters(), stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Could not evaluate the region alerts.");
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
