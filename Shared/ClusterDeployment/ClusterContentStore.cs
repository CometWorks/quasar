using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Quasar.Host.Contract.V1;

namespace Quasar.ClusterDeployment;

// Snapshots are manifests and hard-link references, never private copies of payloads.
// Only immutable input trees may use this store. Mutable worlds/runtimes must copy.
internal sealed class ClusterContentStore : IDisposable
{
    // Set once by each service. Offline commands/tests use a store beside their inputs.
    internal static string? RootDirectory { get; set; }
    private readonly string root;
    private readonly FileStream gate;
    private readonly HashSet<string> verified = new(StringComparer.Ordinal);

    private readonly bool prune;

    private ClusterContentStore(string root, FileStream gate, bool prune) => (this.root, this.gate, this.prune) = (root, gate, prune);

    // prune: false for a step of a larger collection, whose last step prunes.
    internal static async Task<ClusterContentStore> OpenAsync(string snapshots, CancellationToken token, bool prune = true)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Cluster content storage requires Linux.");
        snapshots = Path.GetFullPath(snapshots);
        Directory.CreateDirectory(snapshots);
        ClusterWorldFiles.Private(snapshots);
        string storage = RootDirectory ?? snapshots;
        Directory.CreateDirectory(storage);
        // Hard links cannot cross devices. A separate volume owns its own objects.
        if (Device(storage) != Device(snapshots)) storage = snapshots;
        string root = Path.Combine(Path.GetFullPath(storage), ".objects");
        Directory.CreateDirectory(root);
        ClusterWorldFiles.Private(root);
        string lockFile = Path.Combine(root, ".lock");
        if (File.Exists(lockFile)) RefuseLink(lockFile);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new(root, new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), prune); }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33)
            { await Task.Delay(100, token); }
        }
    }

    private static string ObjectKey(DeploymentFile pin)
    {
        if (pin.Bytes < 0 || pin.Sha256.Length != 64 || pin.Sha256 != pin.Sha256.ToLowerInvariant()
            || !pin.Sha256.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid content object pin.");
        return pin.Sha256 + (pin.Executable ? "-x" : "-r");
    }

    internal string ObjectPath(DeploymentFile pin) => Path.Combine(root, ObjectKey(pin));

    // replaceDamaged: an object whose bytes or mode no longer match its key is stored again from source, which the
    // caller has verified against the pin. Its other links keep the damaged file. Without it, a damaged object fails.
    // It checks the object again even when this store verified it before: only its bytes were checked then.
    internal async Task ReferenceAsync(string source, string destination, DeploymentFile pin, CancellationToken token,
        bool replaceDamaged = false)
    {
        string key = ObjectKey(pin);
        string path = Path.Combine(root, key);
        if (!File.Exists(path)) await StoreAsync(source, path, pin, token, replace: false);
        else if (replaceDamaged && !await IsIntactAsync(path, pin, token))
            await StoreAsync(source, path, pin, token, replace: true);
        else if (!verified.Contains(key)) await VerifyAsync(path, pin, token);
        verified.Add(key);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        ClusterWorldFiles.Private(Path.GetDirectoryName(destination)!);
        if (Link(path, destination) != 0) throw new IOException("Cannot create content reference.", new Win32Exception(Marshal.GetLastPInvokeError()));
        ClusterStorageActivity.MarkChanged();
    }

    private async Task StoreAsync(string source, string path, DeploymentFile pin, CancellationToken token, bool replace)
    {
        RefuseLink(source);
        string temporary = Path.Combine(root, ".write-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.Copy(source, temporary);
            await VerifyAsync(temporary, pin, token, source);
            File.SetUnixFileMode(temporary, ObjectMode(pin));
            File.Move(temporary, path, replace);
        }
        finally { File.Delete(temporary); }
    }

    private static UnixFileMode ObjectMode(DeploymentFile pin) => UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead
        | (pin.Executable ? UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : 0);

    // The stored bytes and the read-only mode its key names. A chmod through any of its links changes the mode of all.
    private static async Task<bool> IsIntactAsync(string path, DeploymentFile pin, CancellationToken token)
    {
        RefuseLink(path);
        if (File.GetUnixFileMode(path) != ObjectMode(pin)) return false;
        return await MatchesAsync(path, pin, token);
    }

    // True when path holds the pinned bytes. Links are never followed.
    internal static async Task<bool> MatchesAsync(string path, DeploymentFile pin, CancellationToken token)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length != pin.Bytes) return false;
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token)).ToLowerInvariant() == pin.Sha256;
    }

    // Used for legacy snapshots and newly received files. Publish each replacement
    // atomically; interruption leaves either the old verified file or its reference.
    internal async Task AdoptAsync(string path, DeploymentFile pin, CancellationToken token)
    {
        // Already a reference to its object, like the mods of a prepared deployment. Their seven copies hash once.
        string key = ObjectKey(pin), stored = Path.Combine(root, key);
        if (File.Exists(stored) && FileIdentity(path) == FileIdentity(stored))
        {
            RefuseLink(path);
            if (verified.Add(key)) await VerifyAsync(stored, pin, token);
            return;
        }
        await VerifyAsync(path, pin, token);
        string temporary = path + ".reference-" + Guid.NewGuid().ToString("N");
        try
        {
            await ReferenceAsync(path, temporary, pin, token);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    internal void Prune()
    {
        // The objects sit directly in the root: a walk up the tree per object took most of a storage collection.
        RefuseLink(root);
        foreach (string path in Directory.EnumerateFiles(root))
        {
            string name = Path.GetFileName(path);
            if (name.StartsWith(".write-", StringComparison.Ordinal)) { File.Delete(path); continue; }
            if (name.Length != 66 || name[64] != '-' || name[65] is not ('r' or 'x')
                || !name[..64].All(Uri.IsHexDigit)) continue;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Content storage must not contain symbolic links.");
            if (ReferenceCount(path) == 1) File.Delete(path);
        }
    }

    // #1397: hard-links a read-only file (a store object, or a configuration file that references one) instead of
    // copying it, for payloads a process only reads, such as every node's mods (1.7 GB per process otherwise).
    // False when it cannot: not Linux, a writable or symbolic-link source, another device, the link limit.
    internal static bool TryLinkReadOnly(string source, string destination)
    {
        if (!OperatingSystem.IsLinux() || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0
            || (File.GetUnixFileMode(source) & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            return false;
        return Link(source, destination) == 0;
    }

    internal static uint ReferenceCount(string path)
    {
        if (Statx(-100, path, 0x100, 4, out var data) != 0 || (data.Mask & 4) == 0)
            throw new IOException("Cannot inspect content references.", new Win32Exception(Marshal.GetLastPInvokeError()));
        return data.Links;
    }

    // Linux only: the same value for every hard link of a file, and for no other file while it exists.
    internal static string FileIdentity(string path)
    {
        if (Statx(-100, path, 0x100, 0x100, out var data) != 0 || (data.Mask & 0x100) == 0)
            throw new IOException("Cannot inspect file identity.", new Win32Exception(Marshal.GetLastPInvokeError()));
        return $"{data.DeviceMajor}:{data.DeviceMinor}:{data.Inode}";
    }

    private static (uint Major, uint Minor) Device(string path)
    {
        if (Statx(-100, path, 0x100, 0x7ff, out var data) != 0)
            throw new IOException("Cannot inspect content filesystem.", new Win32Exception(Marshal.GetLastPInvokeError()));
        return (data.DeviceMajor, data.DeviceMinor);
    }

    // source: the file a temporary copy came from. A mismatch there is a file that changed, not damaged storage.
    private static async Task VerifyAsync(string path, DeploymentFile pin, CancellationToken token, string? source = null)
    {
        RefuseLink(path);
        await using var file = File.OpenRead(path);
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token)).ToLowerInvariant();
        if (file.Length == pin.Bytes && hash == pin.Sha256) return;
        string found = $"is {file.Length} bytes with SHA-256 {hash}, its pin is {pin.Bytes} bytes with SHA-256 {pin.Sha256}.";
        throw new InvalidDataException(source is null
            ? $"Content object does not match its verified pin: {path} {found}"
            : $"A file changed while it was copied into content storage, nothing was stored: {source} {found}");
    }

    private static void RefuseLink(string path)
    {
        for (string? parent = Path.GetFullPath(path); parent is not null; parent = Path.GetDirectoryName(parent))
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Content storage must not contain symbolic links.");
    }

    public void Dispose() { try { if (prune) Prune(); } finally { gate.Dispose(); } }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    internal static extern int Link(string source, string destination);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, string path, int flags, uint mask, out StatxData data);
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxData
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }
}
