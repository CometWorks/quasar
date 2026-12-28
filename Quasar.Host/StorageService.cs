using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

/// <summary>SE-2296: the cluster's shared storage service (cluster-storage) on the Gateway host of a deployment with
/// several Hosts. Quasar sets no goal for it: it runs while the Gateway's goal is On, so it is up before the first
/// node starts and stops with the cluster. Its spec comes from the activation, like a relay's.</summary>
internal static class StorageService
{
    /// <summary>Gives the storage service the Gateway's goal and reconciles it: started, respawned after an exit, or
    /// stopped. Null when the cluster has no storage service on this Host. Callers hold the Host's execution gate.</summary>
    internal static async Task<HostContract.GatewayStatus?> FollowGatewayAsync(
        string clusterId,
        GatewaySpecStore gateways,
        GatewaySpecStore storages,
        GatewayActualizer storage,
        CancellationToken token
    )
    {
        static bool Same(HostContract.GatewaySpec spec, string id) =>
            spec.ClusterId.Equals(id, StringComparison.OrdinalIgnoreCase);
        HostContract.GatewaySpec? spec = storages.GetAll().FirstOrDefault(s => Same(s, clusterId));
        if (spec is null)
            return null;
        HostContract.GatewaySpec? gateway = gateways
            .GetAll()
            .FirstOrDefault(g => Same(g, clusterId));
        HostContract.GatewayGoal goal = gateway?.Goal ?? HostContract.GatewayGoal.Off;
        if (spec.Goal != goal)
        {
            // SE-3036: it starts from the Gateway's bundle, which a confirmed roll may have changed since the activation.
            if (goal == HostContract.GatewayGoal.On)
                spec = spec with
                {
                    BundleManifestPath = gateway!.BundleManifestPath,
                    BundleManifestSha256 = gateway.BundleManifestSha256,
                    ConfigRevision = gateway.ConfigRevision,
                };
            spec = storages.Apply(spec with { Goal = goal, StopFence = null });
        }
        HostContract.GatewayStatus status = await storage.ReconcileAsync(spec, token);
        // An Off goal stops only the process it names. The Host itself decides this stop, so it names the one it found.
        if (
            goal == HostContract.GatewayGoal.Off
            && status
                is {
                    Failure: "gateway_stop_fence_mismatch",
                    ProcessId: int processId,
                    LaunchedAt: { } launchedAt
                }
        )
        {
            spec = storages.Apply(spec with { StopFence = new(processId, launchedAt) });
            status = await storage.ReconcileAsync(spec, token);
        }
        storages.SetStatus(status);
        return status;
    }
}
