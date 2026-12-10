using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Quasar.Services;

/// <summary>SE-2198: the region layout of a deployment specification. Reads and writes the fields the cluster takes
/// from it (clustering-plan MultiRegion.md §3): <c>hosts[].region</c>, <c>regions</c>, <c>gateways</c>,
/// <c>regionLink</c> and <c>regionNotice</c>. A specification without them is a single-region cluster, exactly as before.</summary>
internal static partial class ClusterRegions
{
    [GeneratedRegex("^[a-z][a-z0-9-]{0,15}$")]
    private static partial Regex RegionName();

    /// <summary>The layout of <paramref name="specificationJson"/>; null for a single-region cluster.</summary>
    internal static ClusterRegionPlan? Read(string? specificationJson) =>
        string.IsNullOrEmpty(specificationJson)
            ? null
            : Read(JsonNode.Parse(specificationJson)!.AsObject());

    internal static ClusterRegionPlan? Read(JsonObject spec)
    {
        if (spec["regions"] is not JsonObject regions || spec["gateways"] is not JsonArray gateways)
            return null;
        var relays = gateways.OfType<JsonObject>().ToDictionary(g => g["host"]!.GetValue<string>());
        string? mainHost = gateways.FirstOrDefault()?["host"]?.GetValue<string>();
        string serverName = spec["serverName"]?.GetValue<string>() ?? "";
        var link = spec["regionLink"] as JsonObject;
        var definitions = regions.ToDictionary(
            r => r.Key,
            r => new ClusterRegionDefinition(
                r.Value?["reserve"]?.GetValue<int>() ?? 0,
                r.Value?["displayName"]?.GetValue<string>()
            )
        );
        var hosts = spec["hosts"]!
            .AsArray()
            .OfType<JsonObject>()
            .Select(host =>
            {
                string id = host["id"]!.GetValue<string>();
                string region = host["region"]?.GetValue<string>() ?? "";
                ClusterRegionRelay? relay = null;
                if (relays.TryGetValue(id, out var gateway))
                {
                    // Defaults are not stored back as overrides: the main relay's port is the player port, its name the
                    // server name, and a region relay's name the server name plus the region.
                    bool main = id == mainHost;
                    string? name = gateway["serverName"]?.GetValue<string>();
                    string fallback = main
                        ? serverName
                        : serverName + " " + DisplayName(new([], definitions, null), region);
                    relay = new(
                        main ? null : Port(gateway["steam"]),
                        gateway["publicAddress"]?.GetValue<string>(),
                        name == fallback ? null : name
                    );
                }
                return new ClusterRegionHost(id, region, relay);
            })
            .ToArray();
        return new(
            hosts,
            definitions,
            new(
                link?["rttMs"]?.GetValue<int>() ?? 0,
                link?["mtu"]?.GetValue<int>() ?? 0,
                link?["holdSeconds"]?.GetValue<int>() ?? 180
            ),
            ReadNotice(spec["regionNotice"] as JsonObject)
        );
    }

    private static ClusterRegionNotice? ReadNotice(JsonObject? notice) =>
        notice is null
            ? null
            : new(
                notice["enabled"]?.GetValue<bool>(),
                notice["delaySeconds"]?.GetValue<int>(),
                notice["repeatSeconds"]?.GetValue<int>(),
                notice["awayText"]?.GetValue<string>(),
                notice["backText"]?.GetValue<string>(),
                notice["pausedText"]?.GetValue<string>(),
                notice["resumedText"]?.GetValue<string>(),
                notice["reconnectGraceSeconds"]?.GetValue<int>()
            );

    /// <summary>SE-2213: <c>regionNotice</c> as the cluster reads it (ClusterRegistry RegionNoticeOptions), with only the
    /// fields that are set: a missing field, or an empty text, takes the cluster's default. Null when nothing is set.</summary>
    internal static JsonObject? NoticeJson(ClusterRegionNotice? notice)
    {
        if (notice is null)
            return null;
        var json = new JsonObject();
        if (notice.Enabled is { } enabled)
            json["enabled"] = enabled;
        if (notice.DelaySeconds is { } delay)
            json["delaySeconds"] = delay;
        if (notice.RepeatSeconds is { } repeat)
            json["repeatSeconds"] = repeat;
        foreach (
            var (key, text) in new[]
            {
                ("awayText", notice.AwayText),
                ("backText", notice.BackText),
                ("pausedText", notice.PausedText),
                ("resumedText", notice.ResumedText),
            }
        )
            if (!string.IsNullOrWhiteSpace(text))
                json[key] = text.Trim();
        if (notice.ReconnectGraceSeconds is { } grace)
            json["reconnectGraceSeconds"] = grace;
        return json.Count == 0 ? null : json;
    }

    private static int? Port(JsonNode? endpoint) =>
        endpoint?.GetValue<string>() is { } value && IPEndPoint.TryParse(value, out var parsed)
            ? parsed.Port
            : null;

    internal static string HomeRegion(ClusterRegionPlan plan, string gatewayHost) =>
        plan.Hosts.Single(h => h.HostId == gatewayHost).Region;

    internal static string DisplayName(ClusterRegionPlan plan, string region) =>
        plan.Regions.TryGetValue(region, out var definition)
        && !string.IsNullOrWhiteSpace(definition.DisplayName)
            ? definition.DisplayName.Trim()
            : region.ToUpperInvariant();

    /// <summary>Writes <paramref name="plan"/> into <paramref name="spec"/>, or removes the layout with null. The main
    /// relay takes the specification's own frontends (<c>steamListen</c>, <c>directListen</c>); a region relay gets a
    /// Direct Transport frontend on its host's address only where the main one has one (test clusters), and its own
    /// <c>ipcListen</c>: where the Registry on the Gateway host takes that relay's TCP connection, from port P+200 up.</summary>
    internal static void Apply(JsonObject spec, ClusterRegionPlan? plan)
    {
        foreach (var host in spec["hosts"]!.AsArray().OfType<JsonObject>())
            host.Remove("region");
        spec.Remove("regions");
        spec.Remove("gateways");
        spec.Remove("regionLink");
        spec.Remove("regionNotice");
        if (plan is null)
            return;
        Validate(spec, plan);
        string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
        string serverName = spec["serverName"]?.GetValue<string>() ?? "";
        string? steamListen = spec["steamListen"]?.GetValue<string>(),
            directListen = spec["directListen"]?.GetValue<string>();
        foreach (var host in spec["hosts"]!.AsArray().OfType<JsonObject>())
            host["region"] = plan
                .Hosts.Single(h => h.HostId == host["id"]!.GetValue<string>())
                .Region;
        var regions = new JsonObject();
        foreach (var (name, definition) in plan.Regions.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var region = new JsonObject { ["reserve"] = definition.Reserve };
            if (!string.IsNullOrWhiteSpace(definition.DisplayName))
                region["displayName"] = definition.DisplayName.Trim();
            regions[name] = region;
        }
        spec["regions"] = regions;
        var gateways = new JsonArray();
        IPAddress registry = HostAddress(spec, gatewayHost);
        int ipcPort = RelayIpcPort(
            IPEndPoint.Parse(spec["gatewayControl"]!.GetValue<string>()).Port
        );
        foreach (
            var host in plan
                .Hosts.OrderBy(h => h.HostId == gatewayHost ? 0 : 1)
                .ThenBy(h => h.HostId, StringComparer.Ordinal)
        )
        {
            bool main = host.HostId == gatewayHost;
            if (!main && host.Relay is null)
                continue;
            var gateway = new JsonObject { ["host"] = host.HostId, ["region"] = host.Region };
            if (main)
            {
                gateway["steam"] = steamListen;
                if (directListen is not null)
                    gateway["direct"] = directListen;
            }
            else
            {
                // A test cluster without Steam (QUASAR_CLUSTER_TEST_DISABLE_STEAM) keeps every relay off Steam.
                gateway["steam"] =
                    steamListen is not null && host.Relay!.SteamPort is { } port
                        ? "0.0.0.0:" + port
                        : null;
                if (directListen is not null)
                    gateway["direct"] = new IPEndPoint(
                        HostAddress(spec, host.HostId),
                        IPEndPoint.Parse(directListen).Port
                    ).ToString();
                gateway["ipcListen"] = new IPEndPoint(registry, ipcPort++).ToString();
            }
            if (!string.IsNullOrWhiteSpace(host.Relay?.PublicAddress))
                gateway["publicAddress"] = host.Relay.PublicAddress.Trim();
            gateway["serverName"] =
                !string.IsNullOrWhiteSpace(host.Relay?.ServerName) ? host.Relay.ServerName.Trim()
                : main ? serverName
                : serverName + " " + DisplayName(plan, host.Region);
            gateways.Add(gateway);
        }
        spec["gateways"] = gateways;
        var link = plan.Link ?? new();
        spec["regionLink"] = new JsonObject
        {
            ["rttMs"] = link.RttMs,
            ["mtu"] = link.Mtu,
            ["holdSeconds"] = link.HoldSeconds,
        };
        if (NoticeJson(plan.Notice) is { } notice)
            spec["regionNotice"] = notice;
    }

    /// <summary>The §3 rules: every host in one known region, one relay per region and at most one per host, the Gateway
    /// host in the home region with the main relay, no two Steam entries on one address and port (SE-2088), reserves
    /// within the player cap, and relay ports clear of the node ports on their host.</summary>
    internal static void Validate(JsonObject spec, ClusterRegionPlan plan)
    {
        string[] specHosts = spec["hosts"]!
            .AsArray()
            .OfType<JsonObject>()
            .Select(h => h["id"]!.GetValue<string>())
            .ToArray();
        string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
        if (
            plan.Hosts is null
            || plan.Regions is null
            || plan.Hosts.Any(h => h is null)
            || !plan
                .Hosts.Select(h => h.HostId)
                .Order(StringComparer.Ordinal)
                .SequenceEqual(specHosts.Order(StringComparer.Ordinal))
        )
            throw new InvalidDataException(
                "Give every host machine of the cluster exactly one region."
            );
        if (
            plan.Regions.Count is < 1 or > 16
            || plan.Regions.Keys.Any(name => !RegionName().IsMatch(name))
        )
            throw new InvalidDataException(
                "Region names are 1–16 lowercase letters, digits or hyphens, starting with a letter, like eu or us-east."
            );
        if (
            plan.Hosts.FirstOrDefault(h => !plan.Regions.ContainsKey(h.Region ?? "")) is { } unknown
        )
            throw new InvalidDataException(
                $"Host machine {unknown.HostId} is in region '{unknown.Region}', which is not defined."
            );
        if (
            plan.Regions.Keys.FirstOrDefault(name => plan.Hosts.All(h => h.Region != name)) is
            { } empty
        )
            throw new InvalidDataException($"Region '{empty}' has no host machine.");
        string home = HomeRegion(plan, gatewayHost);
        foreach (string region in plan.Regions.Keys)
        {
            int relays = plan.Hosts.Count(h =>
                h.Region == region && (h.HostId == gatewayHost || h.Relay is not null)
            );
            if (relays == 0)
                throw new InvalidDataException(
                    $"Region '{region}' needs a relay on one of its host machines, else its nodes could only serve players of other regions."
                );
            if (relays > 1)
                throw new InvalidDataException(
                    region == home
                        ? $"Region '{region}' is the home region: its relay is the main one on the Gateway host, so no other host there runs one."
                        : $"Region '{region}' has more than one relay. Give each region exactly one."
                );
        }
        if (
            plan.Regions.Values.Any(r => r is null || r.Reserve < 0)
            || plan.Regions.Values.Sum(r => (long)r.Reserve) > MemberLimit(spec)
        )
            throw new InvalidDataException(
                $"The reserved slots of all regions together must fit the player cap of {MemberLimit(spec)}."
            );
        var link = plan.Link ?? new();
        if (
            link.RttMs is < 0 or > 2000
            || link.Mtu != 0 && link.Mtu is < 576 or > 9000
            || link.HoldSeconds is < 10 or > 3600
        )
            throw new InvalidDataException(
                "Region link: RTT 0–2000 ms, MTU 576–9000 (0 for the default), hold window 10–3600 seconds."
            );
        if (
            plan.Notice is { } notice
            && new[] { notice.DelaySeconds, notice.RepeatSeconds, notice.ReconnectGraceSeconds }.Any(
                seconds => seconds is < 0 or > 86400
            )
        )
            throw new InvalidDataException(
                "Region notice: delay, repeat and reconnect grace are 0–86400 seconds."
            );
        var entries = new List<(string Host, int Port, string? Address, string Name)>();
        string serverName = spec["serverName"]?.GetValue<string>() ?? "";
        foreach (var host in plan.Hosts)
        {
            bool main = host.HostId == gatewayHost;
            if (!main && host.Relay is null)
                continue;
            if (
                host.Relay?.PublicAddress is { Length: > 0 } address
                && !IPAddress.TryParse(address.Trim(), out _)
            )
                throw new InvalidDataException(
                    $"The public address of the relay on {host.HostId} must be an IP address."
                );
            int? port = main ? Port(spec["steamListen"]) : host.Relay!.SteamPort;
            if (!main && port is { } p)
            {
                if (p is < 1024 or > 65535)
                    throw new InvalidDataException(
                        $"The Steam port of the relay on {host.HostId} must be 1024–65535."
                    );
                if (NodePorts(spec, host.HostId).Contains(p))
                    throw new InvalidDataException(
                        $"The Steam port {p} of the relay on {host.HostId} is a node port on that host machine."
                    );
            }
            string name =
                !string.IsNullOrWhiteSpace(host.Relay?.ServerName) ? host.Relay.ServerName.Trim()
                : main ? serverName
                : serverName + " " + DisplayName(plan, host.Region);
            if (port is { } steamPort)
                entries.Add(
                    (
                        host.HostId,
                        steamPort,
                        host.Relay?.PublicAddress?.Trim() is { Length: > 0 } a ? a : null,
                        name
                    )
                );
        }
        for (int i = 0; i < entries.Count; i++)
        for (int j = i + 1; j < entries.Count; j++)
            if (entries[i].Port == entries[j].Port && entries[i].Address == entries[j].Address)
                throw new InvalidDataException(
                    entries[i].Address is null
                        ? $"The relays on {entries[i].Host} and {entries[j].Host} both use Steam port {entries[i].Port} and have no public address. Give each its public address, or different ports: two Steam entries on one address and port drop each other from the server browser (SE-2088)."
                        : $"The relays on {entries[i].Host} and {entries[j].Host} both list on {entries[i].Address}:{entries[i].Port}. Two Steam entries on one address and port drop each other from the server browser (SE-2088)."
                );
        if (
            entries
                .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1) is
            { } duplicate
        )
            throw new InvalidDataException(
                $"Two relays list as '{duplicate.Key}'. Give each region's relay its own server name."
            );
    }

    private static int MemberLimit(JsonObject spec) => spec["memberLimit"]?.GetValue<int>() ?? 0;

    private static HashSet<int> NodePorts(JsonObject spec, string host) =>
        spec["nodes"]!
            .AsArray()
            .OfType<JsonObject>()
            .Where(n => n["host"]!.GetValue<string>() == host)
            .SelectMany(n =>
                new[] { n["backend"]!.GetValue<string>(), n["control"]!.GetValue<string>() }
            )
            .Select(e => IPEndPoint.Parse(e).Port)
            .ToHashSet();

    private static IPAddress HostAddress(JsonObject spec, string host) =>
        IPEndPoint
            .Parse(
                spec["nodes"]!
                    .AsArray()
                    .OfType<JsonObject>()
                    .First(n => n["host"]!.GetValue<string>() == host)[
                    "backend"
                ]!.GetValue<string>()
            )
            .Address;

    /// <summary>The ports the cluster opens and who must reach them, for the operator's firewall: Quasar does not change
    /// firewall rules. Public: each relay's Steam port. VPN only: the Registry's relay port and the shared storage service's
    /// port on the Gateway host, and the node ports of every host.</summary>
    internal static string[] FirewallRules(JsonObject spec, ClusterRegionPlan plan)
    {
        string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
        var rules = new List<string>();
        foreach (var gateway in spec["gateways"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            string host = gateway["host"]!.GetValue<string>();
            if (Port(gateway["steam"]) is { } steam)
                rules.Add(
                    $"{host}: allow UDP {steam} from anywhere (Steam entry of region {plan.Hosts.Single(h => h.HostId == host).Region})"
                );
            if (gateway["direct"]?.GetValue<string>() is { } direct)
                rules.Add(
                    $"{host}: allow UDP {IPEndPoint.Parse(direct).Port} from the internal networks only (Direct Transport, test clusters)"
                );
        }
        int[] ipc = (spec["gateways"]?.AsArray().OfType<JsonObject>() ?? [])
            .Select(g => g["ipcListen"]?.GetValue<string>())
            .OfType<string>()
            .Select(e => IPEndPoint.Parse(e).Port)
            .Order()
            .ToArray();
        if (ipc.Length != 0)
            rules.Add(
                $"{gatewayHost}: allow TCP {(ipc.Length == 1 ? ipc[0] : $"{ipc[0]}–{ipc[^1]}")} from the region hosts over the VPN only (relay connections to the Registry)"
            );
        // SE-2296: the shared storage service on the Gateway host, which every other host's nodes connect to. A
        // specification that is not complete yet (the setup check) gets the port Quasar will choose.
        int? storage =
            spec["storageListen"]?.GetValue<string>() is { } listen ? IPEndPoint.Parse(listen).Port
            : plan.Hosts.Length > 1 && spec["sharedStorageRoot"] is null
                ? ClusterConversionService.StoragePort(
                    IPEndPoint.Parse(spec["gatewayControl"]!.GetValue<string>()).Port
                )
            : null;
        if (storage is not null)
            rules.Add(
                $"{gatewayHost}: allow TCP {storage} from the other hosts over the VPN only (shared storage service for plugin data)"
            );
        foreach (var host in plan.Hosts)
        {
            var ports = NodePorts(spec, host.HostId).Order().ToArray();
            if (ports.Length != 0)
                rules.Add(
                    $"{host.HostId}: allow UDP and TCP {ports[0]}–{ports[^1]} from the other hosts over the VPN only (node links and node control)"
                );
        }
        return rules.ToArray();
    }

    /// <summary>The Registry's first RelayIpc TCP port for a Registry admin (control) port: player port P + 200, next to
    /// the Steam port P, the admin port P+16 and Direct Transport P+100 that guided setup derives from P. Each region
    /// relay gets its own port from there, up to P+215 (16 regions).</summary>
    internal static int RelayIpcPort(int controlPort) => controlPort + 184;

    /// <summary>SE-2196: regions whose players find every slot of the player cap reserved for the other regions. Those
    /// reserves stay free while fewer of their players are online, so this region's first player is refused as server
    /// full until they fill. Allowed, so a warning, like the cluster's own check at start.</summary>
    internal static string[] ReserveWarnings(JsonObject spec, ClusterRegionPlan plan)
    {
        int cap = MemberLimit(spec);
        if (plan.Regions is not { Count: > 1 } regions || cap <= 0)
            return [];
        return regions
            .Keys.Order(StringComparer.Ordinal)
            .Select(name =>
                (
                    Name: name,
                    Others: regions.Where(r => r.Key != name).Sum(r => (long)(r.Value?.Reserve ?? 0))
                )
            )
            .Where(r => r.Others >= cap)
            .Select(r =>
                $"The other regions reserve {r.Others} of the {cap} player slots, so players of region '{r.Name}' are refused as server full while those reserves are not filled. Lower the reserves or raise the player cap."
            )
            .ToArray();
    }

    /// <summary>The SE-2088 check: asks every relay's public address and Steam port for server info (A2S_INFO). An answer
    /// means a server already lists there, and a second Steam entry on the same address and port would drop one of them
    /// from the browser. Warnings only: the operator may be replacing that server.</summary>
    internal static async Task<string[]> ProbeSteamAsync(
        ClusterRegionPlan plan,
        JsonObject spec,
        CancellationToken token,
        Func<IPEndPoint, CancellationToken, Task<byte[]?>>? query = null
    )
    {
        query ??= QueryAsync;
        string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
        var warnings = new List<string>();
        foreach (var host in plan.Hosts)
        {
            int? port =
                host.HostId == gatewayHost ? Port(spec["steamListen"]) : host.Relay?.SteamPort;
            if (
                port is null
                || !IPAddress.TryParse(host.Relay?.PublicAddress?.Trim() ?? "", out var address)
            )
                continue;
            var endpoint = new IPEndPoint(address, port.Value);
            byte[]? answer = await query(endpoint, token);
            if (answer is null)
                continue;
            string? name = ServerName(answer);
            warnings.Add(
                $"A server already answers on {endpoint}{(name is null ? "" : $" ('{name}')")}. A second Steam entry on the same address and port drops one of them from the server browser (SE-2088): stop that server or choose another port for the relay on {host.HostId}."
            );
        }
        return warnings.ToArray();
    }

    private static readonly byte[] InfoRequest =
    [
        0xFF,
        0xFF,
        0xFF,
        0xFF,
        0x54,
        .. Encoding.ASCII.GetBytes("Source Engine Query"),
        0,
    ];

    private static async Task<byte[]?> QueryAsync(IPEndPoint endpoint, CancellationToken token)
    {
        using var udp = new UdpClient(endpoint.AddressFamily);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await udp.SendAsync(InfoRequest, endpoint, timeout.Token);
            return (await udp.ReceiveAsync(timeout.Token)).Buffer;
        }
        catch (Exception error)
            when (error is SocketException
                || error is OperationCanceledException && !token.IsCancellationRequested
            )
        {
            return null;
        }
    }

    /// <summary>The server name of an A2S_INFO answer (header 0x49, protocol byte, then the name); null for a challenge
    /// (0x41) or anything else.</summary>
    internal static string? ServerName(byte[] answer)
    {
        if (answer.Length < 7 || answer[4] != 0x49)
            return null;
        int end = Array.IndexOf(answer, (byte)0, 6);
        return end < 0 ? null : Encoding.UTF8.GetString(answer, 6, end - 6);
    }
}
