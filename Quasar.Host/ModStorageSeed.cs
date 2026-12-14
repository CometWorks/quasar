using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Host;

/// <summary>
/// The World Authority's mod Storage is canonical: only its copy is kept cluster-wide, and read-only mod
/// configuration must be identical on every node (#1281). Before a node of a managed cluster starts, its mod
/// Storage folders are replaced with the World Authority's copy, so a node's own writes never reach its next start.
/// </summary>
/// <remarks>
/// A managed node starts every time from data/premade-world, but its session path is data/Saves/&lt;world&gt;, where
/// mods read and write their world Storage from the first LoadData on, also on a node's first start, before the
/// game created that folder (#1349); the game never copies Storage between them.
/// The World Authority's world tier is therefore its premade copy with its saved copy's files on top, and that
/// becomes both folders of the starting node, the World Authority's own included. The local and global tiers
/// (data/Storage) of a regular node become the World Authority's. A Host without the World Authority keeps
/// the prepared seed.
/// SE-2155: with a warm standby there are two World Authority slots. The canonical copy is the one of the slot that
/// serves, or else last served (<paramref name="authoritySlot"/> of <see cref="Apply"/>); the standby gets all three
/// tiers from it, as it takes over the World Authority's role at a swap.
/// </remarks>
internal static class ModStorageSeed
{
    internal static void Apply(BundleManifest manifest, NodeSpawnSpec spec, string? authoritySlot = null, string? hostCopy = null)
    {
        if (manifest.ProfileContent is null || manifest.RuntimeRoot is not { } runtime) return;
        var authorities = manifest.Nodes.Where(node => node.Role == Admin.NodeRole.WorldAuthority).ToArray();
        var authority = authorities.FirstOrDefault(node => node.SlotKey == authoritySlot) ?? authorities.FirstOrDefault();
        string world = WorldId(spec);
        string target = DataRoot(runtime, spec.SlotKey);
        if (!Directory.Exists(target)) return;
        string? source = authority is null ? null : DataRoot(runtime, authority.SlotKey);
        if (source is null || !Directory.Exists(source))
        {
            // SE-2648: a Host without the World Authority (a region host, whose bundle lists only its own nodes) uses
            // the copy Quasar brought from the World Authority's Host at the last activation: its world tier and its
            // global tier.
            if (hostCopy is null) return;
            Replace(Path.Combine(target, "premade-world", "Storage"), Path.Combine(hostCopy, "world"));
            Replace(Path.Combine(target, "Saves", world, "Storage"), Path.Combine(hostCopy, "world"));
            Replace(Path.Combine(target, "Storage"), Path.Combine(hostCopy, "data"));
            return;
        }

        string canonical = Path.Combine(target, ".quasar-mod-storage");
        if (Directory.Exists(canonical)) Directory.Delete(canonical, true);
        try
        {
            CopyTree(Path.Combine(source, "premade-world", "Storage"), canonical);
            CopyTree(Path.Combine(source, "Saves", world, "Storage"), canonical);
            Replace(Path.Combine(target, "premade-world", "Storage"), canonical);
            Replace(Path.Combine(target, "Saves", world, "Storage"), canonical);
        }
        finally { if (Directory.Exists(canonical)) Directory.Delete(canonical, true); }
        if (spec.SlotKey != authority!.SlotKey)
            Replace(Path.Combine(target, "Storage"), Path.Combine(source, "Storage"));
    }

    /// <summary>
    /// SE-2648: writes the World Authority's canonical mod Storage into <paramref name="destination"/>: <c>world/</c>
    /// (its premade copy with its saved copy's files on top) and <c>data/</c> (the local and global tiers). False when
    /// this Host has no World Authority data root.
    /// </summary>
    internal static bool Export(BundleManifest manifest, string? authoritySlot, string destination)
    {
        if (manifest.RuntimeRoot is not { } runtime) return false;
        var authorities = manifest.Nodes.Where(node => node.Role == Admin.NodeRole.WorldAuthority).ToArray();
        var authority = authorities.FirstOrDefault(node => node.SlotKey == authoritySlot) ?? authorities.FirstOrDefault();
        if (authority is null) return false;
        string source = DataRoot(runtime, authority.SlotKey), world = WorldId(authority);
        if (!Directory.Exists(source)) return false;
        Directory.CreateDirectory(destination);
        CopyTree(Path.Combine(source, "premade-world", "Storage"), Path.Combine(destination, "world"));
        CopyTree(Path.Combine(source, "Saves", world, "Storage"), Path.Combine(destination, "world"));
        CopyTree(Path.Combine(source, "Storage"), Path.Combine(destination, "data"));
        return true;
    }

    /// <summary>SE-2648: where a Host keeps the World Authority's mod Storage that Quasar copied to it, per cluster.</summary>
    internal static string HostCopyRoot(string stateDirectory, string clusterId) => Path.Combine(stateDirectory, "mod-storage",
        ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(clusterId))[..24]);

    /// <summary>SE-2648: the current copy of <see cref="HostCopyRoot"/>, or null when Quasar brought none.</summary>
    internal static string? HostCopy(string stateDirectory, string clusterId)
    {
        string root = HostCopyRoot(stateDirectory, clusterId), current = Path.Combine(root, "current");
        if (!File.Exists(current)) return null;
        string hash = File.ReadAllText(current).Trim();
        string directory = Path.Combine(root, hash);
        return hash.Length == 64 && hash.All(Uri.IsHexDigit) && Directory.Exists(directory) ? directory : null;
    }

    /// <summary>SE-2648: makes <paramref name="hash"/> (unpacked under <see cref="HostCopyRoot"/>) the current copy
    /// and removes the older ones.</summary>
    internal static void SetHostCopy(string stateDirectory, string clusterId, string hash)
    {
        string root = HostCopyRoot(stateDirectory, clusterId), current = Path.Combine(root, "current");
        string temporary = current + ".tmp";
        File.WriteAllText(temporary, hash);
        File.Move(temporary, current, true);
        foreach (string old in Directory.EnumerateDirectories(root)
            .Where(d => Path.GetFileName(d) is var name && name != hash && !name.StartsWith('.')))
            Directory.Delete(old, true);
    }

    private static string WorldId(NodeSpawnSpec spec)
    {
        string world = spec.Environment.TryGetValue("CLUSTER_WORLD_ID", out var id) ? id : "";
        if (world.Length == 0 || world != Path.GetFileName(world))
            throw new InvalidDataException("Node world identity is invalid.");
        return world;
    }

    private static string DataRoot(string runtime, string slotKey) => Path.Combine(runtime, "nodes",
        ExecutionBundle.Hash(System.Text.Encoding.UTF8.GetBytes(slotKey))[..24], "data");

    /// <summary>Makes <paramref name="target"/> a copy of <paramref name="source"/>; no files leave no folder.</summary>
    private static void Replace(string target, string source)
    {
        string staging = target + ".quasar-seeding", previous = target + ".quasar-previous";
        foreach (string existing in new[] { staging, previous, target })
            if (Directory.Exists(existing)) ExecutionBundle.RefuseTree(existing);
        foreach (string leftover in new[] { staging, previous })
            if (Directory.Exists(leftover)) Directory.Delete(leftover, true);
        CopyTree(source, staging);
        if (Directory.Exists(target)) Directory.Move(target, previous);
        if (Directory.Exists(staging)) Directory.Move(staging, target);
        if (Directory.Exists(previous)) Directory.Delete(previous, true);
    }

    /// <summary>Copies every file under <paramref name="source"/>, overwriting; a folder without files is skipped.</summary>
    private static void CopyTree(string source, string destination)
    {
        if (!Directory.Exists(source)) return;
        foreach (string file in ExecutionBundle.RefuseTree(source))
        {
            string copy = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy, true);
            // SE-2648: a Host's copy is shared, read-only content; the node's mods write their Storage.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
