namespace Quasar.Services;

/// <summary>SE-2631: the host machines a running cluster should have, in the shapes of guided setup. Hosts not in
/// <paramref name="Machines"/> are removed, new ones are added with their regular nodes; a host that stays keeps its
/// nodes (change those with the regular nodes setting). <paramref name="Regions"/> is the region layout of the new
/// inventory, required once the cluster has more than one host machine.</summary>
public sealed record ClusterHostsSelection(ClusterSetupPlacement[] Machines, ClusterRegionPlan? Regions);
