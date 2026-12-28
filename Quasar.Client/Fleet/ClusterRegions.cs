namespace Quasar.Services;

/// <summary>SE-2198: where a multi-region cluster runs. Each host belongs to a region; the Gateway host's region is
/// the home region. A host with a <see cref="ClusterRegionHost.Relay"/> runs that region's relay with its own Steam
/// entry; on the Gateway host the relay is the main one and takes its ports from the cluster's player port.
/// Written into the deployment specification as <c>hosts[].region</c>, <c>regions</c>, <c>gateways</c> and
/// <c>regionLink</c> (clustering-plan MultiRegion.md §3), and <c>regionNotice</c> when <see cref="Notice"/> sets anything.</summary>
public sealed record ClusterRegionPlan(
    ClusterRegionHost[] Hosts,
    Dictionary<string, ClusterRegionDefinition> Regions,
    ClusterRegionLink? Link = null,
    ClusterRegionNotice? Notice = null
);

public sealed record ClusterRegionHost(
    string HostId,
    string Region,
    ClusterRegionRelay? Relay = null
);

/// <summary><paramref name="SteamPort"/>: the relay's Steam port (27016); null for a relay without a Steam frontend.
/// <paramref name="PublicAddress"/>: the public IP its Steam entry is reached on, for the SE-2088 check.
/// <paramref name="ServerName"/>: its browser name; "&lt;server name&gt; &lt;REGION&gt;" when empty.</summary>
public sealed record ClusterRegionRelay(
    int? SteamPort = 27016,
    string? PublicAddress = null,
    string? ServerName = null
);

/// <summary><paramref name="Reserve"/>: player slots kept for players who join through this region's relay.</summary>
public sealed record ClusterRegionDefinition(int Reserve = 0, string? DisplayName = null);

/// <summary>The link between the regions: <paramref name="RttMs"/> is the RTT floor the cluster sizes its timeouts on
/// (0 = LAN), <paramref name="Mtu"/> the VPN path MTU (0 = the cluster's default), <paramref name="HoldSeconds"/> how
/// long a region host keeps its partitions after the link drops before the main host takes them over.</summary>
public sealed record ClusterRegionLink(int RttMs = 0, int Mtu = 0, int HoldSeconds = 180);

/// <summary>SE-2213: the cluster's <c>regionNotice</c>, the chat lines a player gets when their area is hosted in another
/// region (away, back) or paused by a region link failure (paused, resumed). A null or empty field is left out of the
/// specification, so the cluster's default applies: enabled, 30 s delay, 600 s repeat, 120 s reconnect grace and its
/// English texts. <paramref name="AwayText"/> may name the region with <c>{region}</c>.</summary>
public sealed record ClusterRegionNotice(
    bool? Enabled = null,
    int? DelaySeconds = null,
    int? RepeatSeconds = null,
    string? AwayText = null,
    string? BackText = null,
    string? PausedText = null,
    string? ResumedText = null,
    int? ReconnectGraceSeconds = null
);

/// <summary>What the cluster page shows about the regions: the configured layout, each relay's process on its Host,
/// and the Registry's live region report (null with <paramref name="RegistryError"/> when it has none).</summary>
public sealed record ClusterRegionsView(
    string ClusterId,
    ClusterRegionPlan? Plan,
    ClusterRelayView[] Relays,
    ClusterRegionReport? Registry,
    string? RegistryError,
    ClusterRegionAlert[] Alerts,
    DateTimeOffset CapturedAt,
    string[]? Hosts = null,
    string? GatewayHost = null,
    string[]? FirewallRules = null
);

/// <summary>A relay's process on its Host: <paramref name="Process"/> is the Host's observed state (Missing, Running,
/// Failed, UnmanagedConflict) or "Unknown" when the Host did not answer. <paramref name="SteamEntry"/>: the relay has a Steam
/// frontend, so it should be logged on to Steam; false for a relay without a Steam port or a cluster without Steam.</summary>
public sealed record ClusterRelayView(
    string HostId,
    string Region,
    bool Main,
    string Goal,
    string Process,
    int? ProcessId,
    DateTimeOffset? LaunchedAt,
    string? Failure,
    bool SteamEntry = true
);

/// <summary><paramref name="Subject"/> is the host or link the alert is about: the message's numbers change while the
/// alert stands, the code and the subject don't.</summary>
public sealed record ClusterRegionAlert(
    string Severity,
    string Code,
    string Message,
    [property: System.Text.Json.Serialization.JsonIgnore] string Subject = ""
);

/// <summary>The Registry's <c>GET /regions</c> answer (MultiRegion.md §13). <paramref name="BalancingPaused"/>: why the
/// balancer is paused, null while it runs. <paramref name="LinkLoss"/>: the Registry's link-loss window per region host
/// (SE-2197); null from a cluster release that does not report it.</summary>
public sealed record ClusterRegionReport(
    string? HomeRegion,
    ClusterRegionStatus[] Regions,
    ClusterRegionLinkStatus[] Links,
    string? BalancingPaused = null,
    ClusterRegionLinkLoss[]? LinkLoss = null
);

/// <summary>A region host's link as the Registry sees it from its nodes' heartbeats. <paramref name="State"/>: up, held
/// (the window is open: the host keeps its partitions for <paramref name="HoldSecondsLeft"/> more) or lost (the window
/// expired and the main host took its partitions over). <paramref name="OpenedAt"/> and <paramref name="ResumedAt"/> are
/// the last window's.</summary>
public sealed record ClusterRegionLinkLoss(
    string Host,
    string State,
    double HoldSeconds,
    int? HoldSecondsLeft,
    DateTimeOffset? OpenedAt,
    DateTimeOffset? ResumedAt
);

/// <summary><paramref name="PlayersOnline"/> counts players by the relay they joined through;
/// <paramref name="CrossRegionPlayers"/> those of them whose partition runs on another region's host.</summary>
public sealed record ClusterRegionStatus(
    string Name,
    int PlayersOnline,
    int CrossRegionPlayers,
    double RegionMovesPerHour,
    int Reserve,
    ClusterRegionRelayStatus? Relay
);

/// <summary><paramref name="Ipc"/>: up, held (the relay lost the Registry and holds its sessions) or lost.</summary>
public sealed record ClusterRegionRelayStatus(
    string Host,
    bool Main,
    string Ipc,
    int? HoldSecondsLeft,
    bool? SteamLoggedOn,
    string? SteamServerId,
    int Clients
);

/// <summary><paramref name="State"/>: up, hold (link-loss window open, <paramref name="HoldSecondsLeft"/> to go) or lost
/// (the window expired and the main host took the partitions over).</summary>
public sealed record ClusterRegionLinkStatus(
    string HostA,
    string HostB,
    double? RttP50Ms,
    double? RttP99Ms,
    string State,
    int? HoldSecondsLeft
);

/// <summary>A relay action from the cluster page: start, stop or restart. <paramref name="ConfirmedClients"/> is the client
/// count the operator saw when confirming a stop or restart; a different count asks again.</summary>
public sealed record ClusterRelayAction(string HostId, string Action, int? ConfirmedClients = null);

/// <summary>The check of a multi-region setup: SE-2088 warnings, and the firewall rules to add by hand (Quasar does not
/// change firewalls).</summary>
public sealed record ClusterRegionCheck(string[] Warnings, string[] FirewallRules);

/// <summary>The outcome of a relay action. Not <paramref name="Done"/>: <paramref name="Clients"/> players are connected,
/// confirm with that count to go ahead.</summary>
public sealed record ClusterRelayActionResult(bool Done, int? Clients, string Message);
