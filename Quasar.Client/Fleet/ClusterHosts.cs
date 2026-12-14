namespace Quasar.Services;

/// <summary>SE-2631: the host machines a running cluster should have, in the shapes of guided setup. Hosts not in
/// <paramref name="Machines"/> are removed, new ones are added with their regular nodes; a host that stays keeps its
/// nodes (change those with the regular nodes setting). <paramref name="Regions"/> is the region layout of the new
/// inventory, required once the cluster has more than one host machine.</summary>
public sealed record ClusterHostsSelection(ClusterSetupPlacement[] Machines, ClusterRegionPlan? Regions);

/// <summary>SE-2631: the host machines of a cluster and the enrolled ones it could add, for the Regions tab. The main
/// host (<see cref="ClusterHostRow.Main"/>) holds the World Authority, the main Gateway and the registry database and
/// always stays.</summary>
public sealed record ClusterHostsView(ClusterHostRow[] Hosts, ClusterEnrolledHost[] Available, ClusterRegionPlan? Regions);

public sealed record ClusterHostRow(string HostId, string Name, int RegularNodes, bool Main);

public sealed record ClusterEnrolledHost(string Id, string Name, bool Connected);

/// <summary>SE-2631: what a host machine change would do, in the shape of the setup's region check plus the hosts it
/// adds and removes. <paramref name="Hosts"/> is the inventory after it.</summary>
public sealed record ClusterHostsCheck(string[] Added, string[] Removed, string[] Hosts, string[] Warnings, string[] FirewallRules);
