using System.Net;
using System.Text.Json.Nodes;

namespace Quasar.Services;

/// <summary>
/// SE-2631: changes the host machines of a cluster's deployment specification. Setup fixes the inventory, so before
/// this a region host could only be added by a new setup and a restore. An added host gets regular slots
/// <c>host-node-i</c> on the same ports as the Gateway host's, laid out the way setup lays them out, and its address in
/// <c>internalNetworks</c>; a removed host loses its slots and its address. Hosts that stay keep every slot, port and
/// catalog slot. The change applies through the stopped-fleet update like any other inventory change.
/// </summary>
internal static class ClusterHostInventory
{
    /// <summary>A host machine to add: its enrollment address, its run root on that host, and its regular nodes.</summary>
    internal sealed record AddedHost(string HostId, string Address, string RunRoot, string ExecutorTokenEnvironmentVariable,
        int RegularNodes);

    /// <summary>The hosts to add and remove for <paramref name="selection"/>, checked against the specification: the
    /// Gateway host stays, a host is named once, an added host has 1–32 regular nodes, a remaining host keeps its node
    /// count, and a cluster of more than one host machine has a region layout.</summary>
    internal static (string[] Added, string[] Removed) Plan(JsonObject spec, ClusterHostsSelection selection)
    {
        if (selection.Machines is not { Length: > 0 } machines || machines.Any(m => m is null || string.IsNullOrWhiteSpace(m.HostId)))
            throw new InvalidDataException("Choose the host machines of the cluster.");
        if (machines.Length > 64 || machines.Select(m => m.HostId).Distinct(StringComparer.Ordinal).Count() != machines.Length)
            throw new InvalidDataException("Name each host machine once, 64 at most.");
        string[] current = Hosts(spec);
        string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
        // Viktor's rule: the main host the cluster started with holds the World Authority, the main Gateway and the
        // registry database, and never leaves. Only region hosts (a relay and nodes) come and go.
        if (machines.All(m => m.HostId != gatewayHost))
            throw new InvalidDataException($"The main host {gatewayHost} stays in the cluster: it holds the World Authority, the main Gateway "
                + "and the registry database. Only region hosts can be added or removed.");
        var added = machines.Where(m => !current.Contains(m.HostId)).ToArray();
        string[] removed = current.Where(h => machines.All(m => m.HostId != h)).ToArray();
        if (added.Length == 0 && removed.Length == 0)
            throw new InvalidOperationException("The cluster already has these host machines.");
        if (added.FirstOrDefault(m => m.RegularNodes is < 1 or > 32) is { } crowded)
            throw new InvalidDataException($"Give host {crowded.HostId} 1 to 32 regular nodes.");
        var nodes = spec["nodes"]!.AsArray();
        foreach (var stays in machines.Where(m => current.Contains(m.HostId)))
        {
            int regular = nodes.Count(n => Host(n!) == stays.HostId && n!["role"]!.GetValue<string>() == "regular" && n["spare"]?.GetValue<bool>() != true);
            if (stays.RegularNodes != regular)
                throw new InvalidDataException($"Host {stays.HostId} keeps its {regular} regular node(s) here; change them with the regular nodes setting.");
        }
        if (machines.Length > 1 && selection.Regions is null)
            throw new InvalidDataException("A cluster on more than one host machine needs a region for each of them.");
        return (added.Select(m => m.HostId).ToArray(), removed);
    }

    /// <summary>Writes the new inventory into <paramref name="spec"/>: removes <paramref name="removed"/> with their slots and
    /// addresses, adds <paramref name="added"/> with theirs. The local shared storage root of a one-host cluster does not
    /// reach another host, so it goes once there are more.</summary>
    internal static void Apply(JsonObject spec, IReadOnlyList<AddedHost> added, IReadOnlyCollection<string> removed)
    {
        var hosts = spec["hosts"]!.AsArray();
        var nodes = spec["nodes"]!.AsArray();
        var networks = spec["internalNetworks"]!.AsArray();
        string gatewayHost = spec["gatewayHost"]!.GetValue<string>();
        string? localShared = hosts.Count == 1 && hosts[0]?["runRoot"]?.GetValue<string>() is { } root
            ? root.TrimEnd('/') + "/plugin-shared" : null;
        foreach (string host in removed)
        {
            if (host == gatewayHost) throw new InvalidDataException($"The main host {gatewayHost} cannot be removed.");
            foreach (var address in nodes.Where(n => Host(n!) == host).Select(n => Address(n!)).Distinct().ToArray())
                if (nodes.All(n => Host(n!) == host || Address(n!) != address))
                    foreach (var network in networks.Where(n => n!.GetValue<string>() == Network(address)).ToArray()) networks.Remove(network);
            foreach (var node in nodes.Where(n => Host(n!) == host).ToArray()) nodes.Remove(node);
            hosts.Remove(hosts.Single(h => h!["id"]!.GetValue<string>() == host));
        }
        var first = nodes.FirstOrDefault(n => Host(n!) == gatewayHost && n!["slotKey"]!.GetValue<string>() == gatewayHost + "-node-0")
            ?? throw new InvalidOperationException("This cluster's nodes were not laid out by Quasar's setup, so host machines cannot be added here.");
        var backend = IPEndPoint.Parse(first["backend"]!.GetValue<string>());
        var control = IPEndPoint.Parse(first["control"]!.GetValue<string>());
        int catalogSlot = nodes.Max(n => n!["catalogSlot"]!.GetValue<int>());
        foreach (var host in added)
        {
            if (Hosts(spec).Contains(host.HostId)) throw new InvalidDataException($"The cluster already has host machine {host.HostId}.");
            var address = IPAddress.Parse(host.Address);
            hosts.Add(new JsonObject { ["id"] = host.HostId, ["runRoot"] = host.RunRoot,
                ["executorTokenEnvironmentVariable"] = host.ExecutorTokenEnvironmentVariable });
            if (networks.All(n => n!.GetValue<string>() != Network(address))) networks.Add(Network(address));
            for (int i = 0; i < host.RegularNodes; i++)
                nodes.Add(new JsonObject { ["slotKey"] = $"{host.HostId}-node-{i}", ["nodeId"] = $"{host.HostId}-node-{i}",
                    ["host"] = host.HostId, ["role"] = "regular", ["catalogSlot"] = ++catalogSlot,
                    ["backend"] = new IPEndPoint(address, backend.Port + i).ToString(),
                    ["control"] = new IPEndPoint(address, control.Port + i).ToString() });
        }
        // Spares keep catalog slots after every serving node's, which the cluster's preparation requires.
        int lastServing = nodes.Where(n => n!["role"]!.GetValue<string>() == "regular" && n["spare"]?.GetValue<bool>() != true)
            .Max(n => n!["catalogSlot"]!.GetValue<int>());
        if (nodes.Any(n => n!["spare"]?.GetValue<bool>() == true && n["catalogSlot"]!.GetValue<int>() < lastServing))
            foreach (var spare in nodes.Where(n => n!["spare"]?.GetValue<bool>() == true).ToArray()) spare!["catalogSlot"] = ++catalogSlot;
        if (hosts.Count > 1 && localShared is not null && spec["sharedStorageRoot"]?.GetValue<string>() == localShared)
            spec.Remove("sharedStorageRoot");
    }

    internal static string[] Hosts(JsonObject spec) =>
        spec["hosts"]!.AsArray().Select(h => h!["id"]!.GetValue<string>()).ToArray();

    private static string Host(JsonNode node) => node["host"]!.GetValue<string>();

    private static IPAddress Address(JsonNode node) => IPEndPoint.Parse(node["backend"]!.GetValue<string>()).Address;

    private static string Network(IPAddress address) =>
        address + (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "/32" : "/128");
}
