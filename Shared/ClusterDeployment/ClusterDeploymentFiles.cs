using System.Security.Cryptography;
using System.Text.Json;
using Quasar.Host.Contract.V1;

namespace Quasar.ClusterDeployment;

internal static partial class ClusterDeploymentFiles
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static async Task<Dictionary<string, DeploymentFile>> InspectAsync(string root, CancellationToken token)
    {
        var files = new SortedDictionary<string, DeploymentFile>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(root));
        long bytes = 0;
        // Hard links of one file hash once: a deployment's mods have one path per seed folder.
        var hashed = new Dictionary<string, string>(StringComparer.Ordinal);
        while (pending.TryPop(out string? path))
        {
            token.ThrowIfCancellationRequested();
            RefuseLinks(path);
            if (Directory.Exists(path))
            {
                foreach (string child in Directory.EnumerateFileSystemEntries(path)) pending.Push(child);
                continue;
            }
            string relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            ValidateRelative(relative);
            long size = new FileInfo(path).Length;
            if (size > 100L * 1024 * 1024 * 1024 - bytes || files.Count >= 200_000)
                throw new InvalidDataException("Deployment exceeds supported limits.");
            bytes += size;
            string? identity = OperatingSystem.IsLinux() ? ClusterContentStore.FileIdentity(path) : null;
            if (identity is null || !hashed.TryGetValue(identity, out string? hash))
            {
                await using var stream = File.OpenRead(path);
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
                if (stream.Length != size) throw new InvalidDataException("Deployment input changed.");
                if (identity is not null) hashed[identity] = hash;
            }
            files.Add(relative, new(hash, size, !OperatingSystem.IsWindows()
                && (File.GetUnixFileMode(path) & UnixFileMode.UserExecute) != 0));
        }
        return new(files, StringComparer.Ordinal);
    }

    private static ClusterDeploymentInputs ReadInputs(byte[] bytes, string expectedHash)
    {
        if (Hash(bytes) != expectedHash) throw new InvalidDataException("Deployment inputs failed SHA-256 verification.");
        var inputs = JsonSerializer.Deserialize<ClusterDeploymentInputs>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Deployment inputs are empty.");
        if (inputs.PackageSelectionRevision <= 0 || string.IsNullOrWhiteSpace(inputs.ClusterId)
            || inputs.Files is null || inputs.Files.Count == 0 || inputs.Files.Count > 200_000
            || !Path.IsPathFullyQualified(inputs.PackageDirectory) || !Path.IsPathFullyQualified(inputs.DependencyDirectory))
            throw new InvalidDataException("Deployment inputs are invalid.");
        if (Path.GetFullPath(inputs.PackageDirectory) != inputs.PackageDirectory
            || Path.GetFullPath(inputs.DependencyDirectory) != inputs.DependencyDirectory)
            throw new InvalidDataException("Deployment input directories must be canonical absolute paths.");
        foreach (var (path, pin) in inputs.Files)
        {
            ValidateRelative(path);
            if ((!path.StartsWith("Package/", StringComparison.Ordinal) && !path.StartsWith("Dependencies/", StringComparison.Ordinal))
                || pin is null || pin.Bytes < 0 || pin.Sha256?.Length != 64 || !pin.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Deployment file pin is invalid.");
        }
        if (inputs.Files.Values.Sum(p => (decimal)p.Bytes) > 100m * 1024 * 1024 * 1024)
            throw new InvalidDataException("Deployment exceeds supported limits.");
        return inputs;
    }

    internal static async Task<PreparedClusterDeployment> PrepareAsync(byte[] bytes, string expectedHash,
        string directory, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Cluster deployment requires Linux.");
        var inputs = ReadInputs(bytes, expectedHash);
        directory = Path.GetFullPath(directory);
        string destination = Path.Combine(directory, expectedHash);
        var environment = EnvironmentFor(destination);
        byte[] environmentBytes = JsonSerializer.SerializeToUtf8Bytes(environment, JsonOptions);
        if (Directory.Exists(destination))
        {
            RefuseLinks(destination);
            foreach (var (dump, moved) in MoveCoreDumps(destination, inputs, Path.Combine(Path.GetDirectoryName(directory)!, "core-dumps")))
                Console.Error.WriteLine($"Moved the core dump {dump} out of the installation to {moved}");
            string[] expectedEntries = ["Package", "Dependencies", "inputs.json", "launch-environment.json"];
            if (!Directory.EnumerateFileSystemEntries(destination).Select(Path.GetFileName).ToHashSet()
                    .SetEquals(expectedEntries))
                throw new InvalidDataException("Prepared deployment contains unexpected entries.");
            if (Hash(await File.ReadAllBytesAsync(Resolve(destination, "inputs.json"), token)) != expectedHash
                || !(await File.ReadAllBytesAsync(Resolve(destination, "launch-environment.json"), token)).SequenceEqual(environmentBytes))
                throw new InvalidDataException("Prepared deployment metadata changed.");
            await VerifyAsync(inputs, Path.Combine(destination, "Package"), Path.Combine(destination, "Dependencies"), token);
            return new(destination, expectedHash, Path.Combine(destination, "launch-environment.json"));
        }
        if (directory == inputs.PackageDirectory || directory.StartsWith(inputs.PackageDirectory + "/", StringComparison.Ordinal)
            || directory == inputs.DependencyDirectory || directory.StartsWith(inputs.DependencyDirectory + "/", StringComparison.Ordinal))
            throw new InvalidDataException("Deployment output cannot be inside an input tree.");
        await VerifyAsync(inputs, inputs.PackageDirectory, inputs.DependencyDirectory, token);
        Directory.CreateDirectory(directory);
        RefuseLinks(directory);
        using var content = await ClusterContentStore.OpenAsync(directory, token);
        string staging = Path.Combine(directory, ".stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var (path, pin) in inputs.Files)
            {
                token.ThrowIfCancellationRequested();
                bool package = path.StartsWith("Package/", StringComparison.Ordinal);
                string source = Resolve(package ? inputs.PackageDirectory : inputs.DependencyDirectory,
                    path[(package ? "Package/".Length : "Dependencies/".Length)..]);
                string target = Path.Combine(staging, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await content.ReferenceAsync(source, target, pin, token);
            }
            await File.WriteAllBytesAsync(Path.Combine(staging, "inputs.json"), bytes, token);
            await File.WriteAllBytesAsync(Path.Combine(staging, "launch-environment.json"), environmentBytes, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination); // Atomic and no overwrite, including concurrent preparation.
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        return new(destination, expectedHash, Path.Combine(destination, "launch-environment.json"));
    }

    private static async Task VerifyAsync(ClusterDeploymentInputs inputs, string package, string dependencies, CancellationToken token)
    {
        var actual = (await InspectAsync(package, token)).ToDictionary(x => "Package/" + x.Key, x => x.Value);
        foreach (var (path, pin) in await InspectAsync(dependencies, token)) actual.Add("Dependencies/" + path, pin);
        VerifyFiles(inputs.Files, actual, $"package {package}; dependencies {dependencies}");
        if (!actual.TryGetValue("Dependencies/manifest.json", out var manifestPin) || manifestPin.Sha256 != inputs.DependencyManifestSha256)
            throw new InvalidDataException("Dependency manifest pin does not match deployment inputs.");
        if (actual.Keys.Any(path => path.StartsWith("Dependencies/", StringComparison.Ordinal)
                && path != "Dependencies/manifest.json" && !path.StartsWith("Dependencies/payload/", StringComparison.Ordinal)))
            throw new InvalidDataException("Dependency snapshot contains an unexpected entry.");
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(dependencies, "manifest.json"), token));
        var data = manifest.RootElement;
        if (data.GetProperty("schemaVersion").GetInt32() != 2
            || data.GetProperty("packageVersion").GetString() != inputs.PackageVersion
            || data.GetProperty("packageSha256").GetString() != inputs.PackageSha256
            || data.GetProperty("packageCommit").GetString() != inputs.PackageCommit)
            throw new InvalidDataException("Package and dependencies are incompatible.");
        var payloadPins = data.GetProperty("files").Deserialize<Dictionary<string, DeploymentFile>>(JsonOptions)
            ?? throw new InvalidDataException("Dependency payload pins are missing.");
        var payload = actual.Where(x => x.Key.StartsWith("Dependencies/payload/", StringComparison.Ordinal))
            .ToDictionary(x => x.Key["Dependencies/payload/".Length..], x => x.Value);
        if (payload.Count != payloadPins.Count || payload.Any(x => !payloadPins.TryGetValue(x.Key, out var pin) || pin != x.Value))
            throw new InvalidDataException("Dependency payload does not match its pinned manifest.");
        foreach (string required in new[] { "DedicatedServer/DedicatedServer64/SpaceEngineersDedicated.exe",
                     "Magnetar/MagnetarInterim.bin", "Magnetar/Libraries/MagnetarInterim/PluginSdk.dll",
                     "Magnetar/Libraries/MagnetarInterim/libsteam_api.so",
                     "DirectTransport/DirectTransport.dll", "DirectTransport/DirectTransport.xml", "DirectTransport/LiteNetLib.dll" })
            if (!payload.TryGetValue(required, out var file) || file.Bytes == 0)
                throw new InvalidDataException($"Dependency snapshot is missing {required}.");
        if (!payload["Magnetar/MagnetarInterim.bin"].Executable)
            throw new InvalidDataException("Magnetar launcher is not executable.");
        using var release = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(package, "manifest.json"), token));
        if (release.RootElement.GetProperty("version").GetString() != inputs.PackageVersion
            || release.RootElement.GetProperty("commit").GetString() != inputs.PackageCommit)
            throw new InvalidDataException("Package identity does not match deployment inputs.");
        ClusterPluginBundles.Validate(Path.Combine(dependencies, "payload/CommonPlugins"));
        ValidateCapabilities(package);
        if (PluginSdkMismatch(package, Path.Combine(dependencies, "payload/Magnetar/Libraries/MagnetarInterim/PluginSdk.dll")) is { } mismatch)
            throw new InvalidDataException("The frozen Magnetar cannot run this cluster release: " + mismatch);
        if (FrozenGameVersionMismatch(package, dependencies) is { } game)
            throw new InvalidDataException("The frozen Dedicated Server cannot run this cluster release: " + game);
    }

    // SE-2871: a node runs in the installation's DedicatedServer64 (Magnetar makes it the working folder), and a
    // crashing node that the kernel dumps writes core or core.<pid> there. Nothing else writes into an installation,
    // so an unpinned file of that name is such a dump: it moves to the folder for core dumps, instead of failing
    // the verification of the installation, and of every restore and update that reuses it.
    internal static List<(string Dump, string Moved)> MoveCoreDumps(string installation, ClusterDeploymentInputs inputs, string dumps)
    {
        var moved = new List<(string, string)>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string path in Directory.EnumerateFiles(installation, "core*", options))
        {
            string name = Path.GetFileName(path);
            if (name != "core" && !(name.StartsWith("core.", StringComparison.Ordinal) && name.Length > 5 && name[5..].All(char.IsAsciiDigit)))
                continue;
            if (inputs.Files.ContainsKey(Path.GetRelativePath(installation, path).Replace(Path.DirectorySeparatorChar, '/')))
                continue;
            Directory.CreateDirectory(dumps);
            string target = Path.Combine(dumps, $"{Path.GetFileName(installation)[..12]}-{name}");
            if (File.Exists(target)) target += "-" + Guid.NewGuid().ToString("N")[..8];
            File.Move(path, target);
            moved.Add((path, target));
        }
        return moved;
    }

    // Keep diagnostics bounded even for an entirely different tree, while counting every mismatch.
    internal static void VerifyFiles(Dictionary<string, DeploymentFile> expected,
        Dictionary<string, DeploymentFile> actual, string location)
    {
        const int limit = 10;
        int missing = 0, unexpected = 0, changed = 0;
        var details = new List<string>();
        foreach (string path in expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal))
        {
            expected.TryGetValue(path, out var approved);
            actual.TryGetValue(path, out var found);
            if (approved == found) continue;
            string kind = approved is null ? "Unexpected" : found is null ? "Missing" : "Changed";
            if (approved is null) unexpected++;
            else if (found is null) missing++;
            else changed++;
            if (details.Count < limit)
                details.Add($"{kind}: {path}\n  Expected: {Describe(approved)}\n  Actual: {Describe(found)}");
        }
        int total = missing + unexpected + changed;
        if (total == 0) return;
        if (total > limit) details.Add($"{total - limit} more mismatches omitted.");
        throw new InvalidDataException($"Deployment files do not match approved inputs: {missing} missing, {unexpected} unexpected, {changed} changed.\n"
            + $"Location: {location}\n" + string.Join("\n", details));

        static string Describe(DeploymentFile? pin) => pin is null ? "absent"
            : $"SHA-256 {pin.Sha256}, {pin.Bytes} bytes, executable={pin.Executable}";
    }

    /// <summary>
    /// Null when the cluster release in <paramref name="package"/> can run on the PluginSdk.dll at
    /// <paramref name="sdkPath"/>, otherwise the reason. Compares contract versions when both sides
    /// declare one (same major, Magnetar's minor at least the release's), else the exact SHA-256 pin
    /// of the SDK the release was built against. Releases without plugin services pin nothing.
    /// </summary>
    internal static string? PluginSdkMismatch(string package, string sdkPath)
    {
        var (required, pinnedHash) = GetPluginSdkPin(package);
        if (required is null && pinnedHash is null) return null;
        var actual = PluginSdkContract.Read(sdkPath);
        if (required is { } r && actual is { } a)
        {
            if (r.IsSatisfiedBy(a)) return null;
            return $"it needs PluginSdk contract {r}, but Magnetar has {a}. " + (r.Major < a.Major
                ? $"A cluster release built for contract {a.Major}.x (or an older Magnetar) is needed."
                : "A newer Magnetar is needed.");
        }
        string contracts = $"(PluginSdk contract: release {required?.ToString() ?? "none"}, Magnetar {actual?.ToString() ?? "none"})";
        if (pinnedHash is null)
            return $"it needs PluginSdk contract {required}, but this Magnetar declares no contract. A newer Magnetar is needed.";
        string actualHash = Hash(File.ReadAllBytes(sdkPath));
        return pinnedHash == actualHash ? null
            : $"it was built against PluginSdk {pinnedHash}, but Magnetar has {actualHash} {contracts}. "
                + "A cluster release built against this Magnetar is needed.";
    }

    /// <summary>
    /// Why a cluster release can't run on a Dedicated Server of <paramref name="dedicatedServerVersion"/>
    /// ("1.211.017", optionally followed by " b&lt;build&gt;"), or null when it can or either version is unknown.
    /// A release names the game version its plugins were built against in <c>spaceEngineersVersion</c>.
    /// </summary>
    internal static string? GameVersionMismatch(string package, string dedicatedServerVersion)
        => GameVersionMismatch(package, dedicatedServerVersion,
            "Update the Dedicated Server in Updates, or select a cluster release built for it.");

    /// <summary>
    /// <see cref="GameVersionMismatch(string, string)"/> against the DedicatedServer64 frozen in the dependency
    /// snapshot at <paramref name="dependencies"/> (its <c>payload</c> parent), the server every node runs.
    /// A restore can put back a freeze of an older server under a newer release (SE-1992).
    /// </summary>
    internal static string? FrozenGameVersionMismatch(string package, string dependencies)
        => GameVersionMismatch(package,
            SpaceEngineersGameVersion.Read(Path.Combine(dependencies, "payload/DedicatedServer/DedicatedServer64")),
            "Update the Dedicated Server in Updates and freeze the selected dependencies again, or select a cluster release built for it.");

    private static string? GameVersionMismatch(string package, string dedicatedServerVersion, string advice)
    {
        using var capability = JsonDocument.Parse(File.ReadAllBytes(Resolve(package, "cli/deployment-capabilities.json")));
        if (!capability.RootElement.TryGetProperty("spaceEngineersVersion", out var declared)
            || declared.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(declared.GetString()))
            return null;
        string required = declared.GetString()!.Trim();
        string actual = dedicatedServerVersion.Split(' ', 2)[0].Trim();
        if (actual.Length == 0 || actual == required) return null;
        return $"it is built for Space Engineers {required}, but the Dedicated Server is {actual}. " + advice;
    }

    /// <summary>
    /// The PluginSdk pin of a cluster release: its <c>pluginSdkContract</c> and the SHA-256 of the
    /// exact PluginSdk.dll it was built against. A release with plugin services declares at least one.
    /// </summary>
    internal static (PluginSdkContract? Contract, string? Sha256) GetPluginSdkPin(string package)
    {
        using var capability = JsonDocument.Parse(File.ReadAllBytes(Resolve(package, "cli/deployment-capabilities.json")));
        var root = capability.RootElement;
        if (!root.TryGetProperty("pluginServices", out var services) || services.GetInt32() != 1)
            return (null, null);
        PluginSdkContract? contract = null;
        if (root.TryGetProperty("pluginSdkContract", out var declared))
            contract = PluginSdkContract.Parse(declared.ValueKind == JsonValueKind.String ? declared.GetString() : null);
        if (!root.TryGetProperty("pluginSdkSha256", out var pin))
            return contract is null ? throw new InvalidDataException("Cluster release has no PluginSdk pin.") : (contract, null);
        string? hash = pin.ValueKind == JsonValueKind.String ? pin.GetString() : null;
        if (hash is null || hash.Length != 64 || hash != hash.ToLowerInvariant() || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Cluster release has an invalid PluginSdk SHA-256 pin.");
        return (contract, hash);
    }

    internal static void ValidateCapabilities(string package)
    {
        string path = Resolve(package, "cli/deployment-capabilities.json");
        using var capabilities = JsonDocument.Parse(File.ReadAllBytes(path));
        if (capabilities.RootElement.GetProperty("schemaVersion").GetInt32() != 1
            || !capabilities.RootElement.GetProperty("frozenPluginBundles").GetBoolean())
            throw new InvalidDataException("Cluster package does not support frozen plugin bundles.");
    }

    internal static void RequireProfileUpdates(string package)
    {
        ValidateCapabilities(package);
        using var capabilities = JsonDocument.Parse(File.ReadAllBytes(Resolve(package, "cli/deployment-capabilities.json")));
        if (!capabilities.RootElement.TryGetProperty("managedProfileMigration", out var version) || version.GetInt32() < 1)
            throw new InvalidDataException("Select a cluster release with managed profile migration support to stage profile settings, mods and plugins.");
    }

    internal static void RequirePlayerAuthentication(string package)
    {
        ValidateCapabilities(package);
        using var capabilities = JsonDocument.Parse(File.ReadAllBytes(Resolve(package, "cli/deployment-capabilities.json")));
        if (!capabilities.RootElement.TryGetProperty("playerAuthentication", out var version) || version.GetInt32() < 1)
            throw new InvalidDataException("This cluster release cannot enforce player authentication. Disable access, confirm promotion revocation and save the world before downgrading, or select a compatible release.");
    }

    /// <summary>A release older than <c>managedHotSpares</c> ignores the spare flag, so its spares would serve.</summary>
    internal static void RequireHotSpares(string package)
    {
        ValidateCapabilities(package);
        using var capabilities = JsonDocument.Parse(File.ReadAllBytes(Resolve(package, "cli/deployment-capabilities.json")));
        if (!capabilities.RootElement.TryGetProperty("managedHotSpares", out var version) || version.GetInt32() < 1)
            throw new InvalidDataException("This cluster release does not support hot spares. Set Hot spares to 0, or resume once a cluster release with hot spare support is published.");
    }

    /// <summary>SE-2198: a release older than <c>regions</c> ignores the region layout and would run one Gateway only.</summary>
    internal static void RequireRegions(string package)
    {
        ValidateCapabilities(package);
        using var capabilities = JsonDocument.Parse(File.ReadAllBytes(Resolve(package, "cli/deployment-capabilities.json")));
        if (!capabilities.RootElement.TryGetProperty("regions", out var version) || version.GetInt32() < 1)
            throw new InvalidDataException("This cluster release cannot run region relays. Select a cluster release with multi-region support, or set the cluster up in one region.");
    }

    /// <summary>SE-2155: a release older than <c>managedStandbyWorldAuthority</c> refuses a second World Authority slot.</summary>
    internal static void RequireStandbyWorldAuthority(string package)
    {
        ValidateCapabilities(package);
        using var capabilities = JsonDocument.Parse(File.ReadAllBytes(Resolve(package, "cli/deployment-capabilities.json")));
        if (!capabilities.RootElement.TryGetProperty("managedStandbyWorldAuthority", out var version) || version.GetInt32() < 1)
            throw new InvalidDataException("This cluster release does not support a standby World Authority. Select a cluster release with standby World Authority support.");
    }

    /// <summary>A release older than <c>managedRecoveryUpdate</c> refuses a recovery start with a new revision or slots.</summary>
    internal static void RequireRecoveryUpdate(string package)
    {
        ValidateCapabilities(package);
        using var capabilities = JsonDocument.Parse(File.ReadAllBytes(Resolve(package, "cli/deployment-capabilities.json")));
        if (!capabilities.RootElement.TryGetProperty("managedRecoveryUpdate", out var version) || version.GetInt32() < 1)
            throw new InvalidDataException("This cluster release cannot start an update after a dirty shutdown. Recover the stopped cluster, or select a cluster release that supports it.");
    }

    private static Dictionary<string, string> EnvironmentFor(string root) => new()
    {
        ["SPACE_ENGINEERS_BIN64"] = Path.Combine(root, "Dependencies/payload/DedicatedServer/DedicatedServer64"),
        ["MAGNETAR_HOME"] = Path.Combine(root, "Dependencies/payload/Magnetar"),
        ["DIRECT_TRANSPORT_BINARIES"] = Path.Combine(root, "Dependencies/payload/DirectTransport"),
        ["CLUSTER_COMMON_PLUGINS"] = Path.Combine(root, "Dependencies/payload/CommonPlugins"),
        ["CLUSTER_PLUGIN_BINARIES"] = Path.Combine(root, "Package/plugins"),
        ["MAGNETAR_GATEWAY_DLL"] = Path.Combine(root, "Package/registry/ClusterRegistry.dll"),
        ["MAGNETAR_WORLD_TOOL"] = Path.Combine(root, "Package/tools/MagnetarWorld/MagnetarWorld.dll"),
        ["CLUSTER_PLUGIN_SOURCE"] = "", ["DIRECT_TRANSPORT_SOURCE"] = "",
        ["CLUSTER_EXTRA_PLUGINS"] = "", ["CLUSTER_HUB_PLUGINS"] = "",
    };

    internal static void ValidateRelative(string path)
    {
        if (Path.IsPathRooted(path) || path.Contains('\\') || path.Split('/').Any(x => x is "" or "." or ".."))
            throw new InvalidDataException("Deployment paths must be relative and stay inside their root.");
    }
    private static string Resolve(string root, string relative)
    {
        ValidateRelative(relative);
        string path = Path.Combine(root, relative);
        RefuseLinks(path);
        return path;
    }
    private static void RefuseLinks(string file, HashSet<string> checkedDirectories)
    {
        file = Path.GetFullPath(file);
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Deployment paths must not contain symbolic links.");
        for (string? current = Path.GetDirectoryName(file); current is not null && checkedDirectories.Add(current); current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Deployment paths must not contain symbolic links.");
    }
    private static void RefuseLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Deployment paths must not contain symbolic links.");
    }
}
