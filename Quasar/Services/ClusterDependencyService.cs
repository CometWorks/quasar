using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Logging;
using Quasar.Models;
using Quasar.ClusterDeployment;

namespace Quasar.Services;

/// <summary>Publishes immutable dependency snapshots referencing shared verified content.</summary>
public sealed class ClusterDependencyService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int MaxFiles = 200_000;
    private const long MaxBytes = 100L * 1024 * 1024 * 1024;
    private readonly Func<Dictionary<string, string>> _sources;
    private readonly string _directory;
    private readonly ClusterPackageService _packages;
    private readonly Players.PlayerAccessCatalog? _playerAccess;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Caller owns the storage collection lease, so no staging/selection can race it.
    internal async Task CollectAsync(IReadOnlySet<string> retained, CancellationToken token)
    {
        if (!Directory.Exists(_directory)) return;
        await _gate.WaitAsync(token);
        try
        {
            using var content = await ClusterContentStore.OpenAsync(_directory, token);
            foreach (string path in Directory.EnumerateDirectories(_directory))
            {
                string hash = Path.GetFileName(path);
                if (!ClusterPackageService.IsHash(hash, 64)) continue;
                RefuseLink(path);
                if (!retained.Contains(hash)) { Directory.Delete(path, true); continue; }
                // Migrate old copies in place without changing snapshot identity or paths.
                byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(path, "manifest.json"), token);
                if (Hash(bytes) != hash) throw new InvalidDataException("Dependency manifest changed during collection.");
                var manifest = JsonSerializer.Deserialize<ClusterDependencyManifest>(bytes, JsonOptions)
                    ?? throw new InvalidDataException("Missing dependency manifest.");
                foreach (var (relative, pin) in manifest.Files)
                {
                    // The rule the scanner pinned it with: a ':' is a valid Linux name, and a Wine-style "C:" folder
                    // in the DS install deferred every collection for weeks under the archive rule (SE-2423).
                    try { ClusterDeploymentFiles.ValidateRelative(relative); }
                    catch (InvalidDataException error)
                    { throw new InvalidDataException($"Dependency snapshot {hash} lists an invalid path: {relative}", error); }
                    string file = Path.Combine(path, "payload", relative);
                    if (ClusterContentStore.ReferenceCount(file) == 1)
                        await content.AdoptAsync(file, new(pin.Sha256, pin.Bytes, pin.Executable), token);
                }
            }
            foreach (string path in Directory.EnumerateDirectories(_directory, ".stage-*"))
            { RefuseLink(path); Directory.Delete(path, true); }
        }
        finally { _gate.Release(); }
    }

    public ClusterDependencyService(ManagedDedicatedServerRuntimeResolver runtime, IConfiguration configuration,
        ClusterPackageService packages, Players.PlayerAccessCatalog? playerAccess = null,
        ILogger<ClusterDependencyService>? logger = null)
        : this(() => ResolveSources(runtime, configuration),
            Path.Combine(MagnetarPaths.GetQuasarManagedRuntimeToolsDirectory(), "ClusterDependencies"), packages, playerAccess, logger) { }

    internal ClusterDependencyService(Func<Dictionary<string, string>> sources, string directory, ClusterPackageService packages,
        Players.PlayerAccessCatalog? playerAccess = null, ILogger? logger = null)
        => (_sources, _directory, _packages, _playerAccess, _logger) = (sources, directory, packages, playerAccess, logger);

    public async Task<ClusterDependencyCandidate> InspectAsync(ClusterDefinition cluster, CancellationToken token)
        => await InspectAsync(cluster, null, token);

    internal async Task<ClusterDependencyCandidate> InspectAsync(ClusterDefinition cluster, Dictionary<string, string>? sources, CancellationToken token)
    {
        using var storage = await ClusterStorageActivity.BeginAsync(token);
        await _gate.WaitAsync(token);
        try
        {
            var selected = await VerifyPackageAsync(cluster, token);
            var manifest = await InspectSourcesAsync(selected, ResolveSourcePaths(sources), token);
            return Candidate(selected.Revision, manifest);
        }
        finally { _gate.Release(); }
    }

    public async Task<ClusterDependencyCandidate> StageAsync(ClusterDefinition cluster,
        ClusterDependencyRequest request, CancellationToken token)
        => await StageAsync(cluster, request, null, token);

    internal async Task<ClusterDependencyCandidate> StageAsync(ClusterDefinition cluster,
        ClusterDependencyRequest request, Dictionary<string, string>? preparedSources, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Cluster dependency provisioning requires Linux.");
        ValidateRequest(request);
        using var storage = await ClusterStorageActivity.BeginAsync(token);
        await _gate.WaitAsync(token);
        string? staging = null;
        try
        {
            using var content = await ClusterContentStore.OpenAsync(_directory, token);
            var selected = await VerifyPackageAsync(cluster, token);
            if (selected.Revision != request.ExpectedPackageRevision)
                throw new ClusterOperationConflictException(409, "package_selection_conflict", "Package selection changed.");
            string destination = Path.Combine(_directory, request.ManifestSha256);
            if (Directory.Exists(destination))
                return await VerifyAsyncCore(selected, request.ManifestSha256, token, content, preparedSources);

            var sources = ResolveSourcePaths(preparedSources);
            var manifest = await InspectSourcesAsync(selected, sources, token);
            var candidate = Candidate(selected.Revision, manifest);
            if (candidate.ManifestSha256 != request.ManifestSha256)
                throw new InvalidDataException("Dependency inputs changed; inspect and approve their new manifest hash.");
            Directory.CreateDirectory(_directory);
            RefuseLink(_directory);
            staging = Path.Combine(_directory, ".stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(staging, "payload"));
            foreach (var (relative, pin) in manifest.Files)
            {
                token.ThrowIfCancellationRequested();
                var source = sources.Single(pair => relative.StartsWith(pair.Key + "/", StringComparison.Ordinal));
                string sourcePath = Path.Combine(source.Value, relative[(source.Key.Length + 1)..]);
                RefuseLink(source.Value);
                // Recheck directories too: do not follow a link substituted since inspection.
                string current = source.Value;
                foreach (string part in relative[(source.Key.Length + 1)..].Split('/'))
                {
                    current = Path.Combine(current, part);
                    RefuseLink(current);
                }
                string target = Path.Combine(staging, "payload", relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await content.ReferenceAsync(sourcePath, target, new(pin.Sha256, pin.Bytes, pin.Executable), token);
            }
            await File.WriteAllBytesAsync(Path.Combine(staging, "manifest.json"), Serialize(manifest), token);
            // A same-filesystem rename publishes all dependencies together; never overwrite a pin.
            Directory.Move(staging, destination);
            staging = null;
            return candidate;
        }
        finally
        {
            try { if (staging is not null) Directory.Delete(staging, true); }
            finally { _gate.Release(); }
        }
    }

    public async Task<ClusterDependencyCandidate> VerifyAsync(ClusterDefinition cluster, string hash, CancellationToken token)
    {
        ValidateHash(hash);
        using var storage = await ClusterStorageActivity.BeginAsync(token);
        await _gate.WaitAsync(token);
        try { return await VerifyAsyncCore(await VerifyPackageAsync(cluster, token), hash, token); }
        finally { _gate.Release(); }
    }

    internal async Task<Dictionary<string, string>> ReusableSourcesAsync(ClusterDefinition cluster, CancellationToken token)
    {
        string hash = cluster.DependencyManifestSha256 ?? throw new InvalidDataException("No previous dependency snapshot is selected.");
        await VerifyAsync(cluster, hash, token);
        return Sources(hash);
    }

    // A scheduled runtime change starts from the deployed plugins, never an operator's
    // unrelated dependency directories. Profile staging then exports for the new runtime.
    internal void UseInstalledRuntime(Dictionary<string, string> sources)
    {
        var installed = _sources();
        foreach (var key in new[] { "DedicatedServer/DedicatedServer64", "DedicatedServer/Content", "Magnetar" })
            sources[key] = installed[key];
    }

    /// <summary>SE-2429: the snapshot the active deployment runs, verified against the package it was frozen for. The
    /// selection may have moved to another release since, so the selected package does not describe it.</summary>
    internal async Task<Dictionary<string, string>> RunningSourcesAsync(ClusterDeploymentProvenance running,
        CancellationToken token)
    {
        string hash = running.DependencyManifestSha256;
        ValidateHash(hash);
        using (await ClusterStorageActivity.BeginAsync(token))
        {
            await _gate.WaitAsync(token);
            try { await VerifyAsyncCore(running.PackageSelection, hash, token); }
            finally { _gate.Release(); }
        }
        return Sources(hash);
    }

    private Dictionary<string, string> Sources(string hash)
    {
        string payload = Path.Combine(_directory, hash, "payload");
        return new()
        {
            ["DedicatedServer/DedicatedServer64"] = Path.Combine(payload, "DedicatedServer/DedicatedServer64"),
            ["DedicatedServer/Content"] = Path.Combine(payload, "DedicatedServer/Content"),
            ["Magnetar"] = Path.Combine(payload, "Magnetar"),
            ["DirectTransport"] = Path.Combine(payload, "DirectTransport"),
            ["CommonPlugins"] = Path.Combine(payload, "CommonPlugins"),
        };
    }

    /// <summary>
    /// The verified inputs of the selected release and dependency freeze. Refuses a release built for another
    /// Space Engineers version than the frozen Dedicated Server unless <paramref name="refuseGameVersionMismatch"/>
    /// is false, which only reads what an active deployment already runs.
    /// </summary>
    public async Task<global::Quasar.Host.Contract.V1.ClusterDeploymentInputs> GetDeploymentInputsAsync(
        ClusterDefinition cluster, CancellationToken token, bool refuseGameVersionMismatch = true)
    {
        string hash = cluster.DependencyManifestSha256 ?? throw new InvalidDataException("Select a dependency snapshot first.");
        ValidateHash(hash);
        using var storage = await ClusterStorageActivity.BeginAsync(token);
        await _gate.WaitAsync(token);
        try
        {
            var selected = await VerifyPackageAsync(cluster, token);
            await VerifyAsyncCore(selected, hash, token);
            var package = await _packages.GetInstalledAsync(new(selected.Version, selected.Sha256), token);
            ClusterDeploymentFiles.ValidateCapabilities(package.PackagePath);
            string dependencies = Path.Combine(_directory, hash);
            // A restore can put back a freeze of an older Dedicated Server under a newer release (SE-1992).
            if (refuseGameVersionMismatch
                && ClusterDeploymentFiles.FrozenGameVersionMismatch(package.PackagePath, dependencies) is { } game)
                throw new InvalidOperationException($"Cluster release {selected.Version} cannot run on the frozen Dedicated Server: {game}");
            if (_playerAccess?.GetSettings().Policies.Any(p => p.Target == "cluster:" + cluster.UniqueName && p.Enabled) == true)
                ClusterDeploymentFiles.RequirePlayerAuthentication(package.PackagePath);
            var packageFiles = await ClusterDeploymentFiles.InspectAsync(package.PackagePath, token);
            if (packageFiles.Count != package.Files.Count || packageFiles.Any(x =>
                    !package.Files.TryGetValue(x.Key, out string? pin) || pin != x.Value.Sha256))
                throw new InvalidDataException("Package changed during deployment preparation.");
            var files = packageFiles.ToDictionary(x => "Package/" + x.Key, x => x.Value);
            foreach (var (path, pin) in await ClusterDeploymentFiles.InspectAsync(dependencies, token))
            {
                if (path != "manifest.json" && !path.StartsWith("payload/", StringComparison.Ordinal))
                    throw new InvalidDataException("Dependency snapshot contains an unexpected entry.");
                files.Add("Dependencies/" + path, pin);
            }
            if (files["Dependencies/manifest.json"].Sha256 != hash)
                throw new InvalidDataException("Dependency manifest changed during deployment preparation.");
            return new(cluster.UniqueName, selected.Revision, selected.Version, selected.Sha256, selected.Commit,
                hash, package.PackagePath, dependencies, files);
        }
        finally { _gate.Release(); }
    }

    // Read once per active revision, then retain the observations independently of
    // candidate selection. A selected snapshot alone is not evidence of deployment.
    internal Task<ClusterPluginPin[]> ReadActivePluginPinsAsync(ClusterDefinition cluster, CancellationToken token)
    {
        if (cluster.ActiveDeployment?.Provenance is { } active)
        {
            cluster = cluster.Clone();
            cluster.Preparation = active.Preparation;
            cluster.PackageSelection = active.PackageSelection;
            cluster.DependencyManifestSha256 = active.DependencyManifestSha256;
        }
        return ReadPluginPinsAsync(cluster, cluster.ActiveDeployment?.Revision, token);
    }

    internal async Task<ClusterPluginPin[]> ReadPluginPinsAsync(ClusterDefinition cluster, string? revision, CancellationToken token)
    {
        using var storage = await ClusterStorageActivity.BeginAsync(token);
        var preparation = cluster.Preparation
            ?? throw new InvalidDataException("Deployment has no retained preparation provenance.");
        if (DeploymentRevision(preparation) != revision)
            throw new InvalidDataException("Retained preparation belongs to another deployment. Plugin pins are unknown.");
        var inputs = await GetDeploymentInputsAsync(cluster, token, refuseGameVersionMismatch: false);
        if (Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, JsonOptions)) != preparation.InputsSha256)
            throw new InvalidDataException("Selected dependencies belong to another deployment. Plugin pins are unknown.");
        var pins = new List<ClusterPluginPin>();
        foreach (var (path, file) in inputs.Files.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            string[] parts = path.Split('/');
            bool common = parts.Length == 5 && parts[0] == "Dependencies" && parts[1] == "payload"
                && parts[2] == "CommonPlugins" && parts[4] == parts[3] + ".xml";
            if (!common && path != "Dependencies/payload/DirectTransport/DirectTransport.xml") continue;
            if (file.Bytes > 1024 * 1024) throw new InvalidDataException("Plugin metadata exceeds the supported size.");
            byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(inputs.DependencyDirectory, path["Dependencies/".Length..]), token);
            if (bytes.LongLength != file.Bytes || Hash(bytes) != file.Sha256)
                throw new InvalidDataException("Pinned plugin metadata changed during inspection.");
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
            var root = XDocument.Load(reader).Root ?? throw new InvalidDataException("Plugin metadata is empty.");
            string id = root.Element("Id")?.Value ?? "";
            string commit = root.Element("Commit")?.Value ?? "";
            string? assembly = inputs.Files.GetValueOrDefault(path[..^".xml".Length] + ".dll")?.Sha256;
            if (string.IsNullOrWhiteSpace(id) || !ClusterPluginBundles.IsPinned(root, () => assembly ?? "")
                || pins.Any(pin => pin.Id == id)) throw new InvalidDataException("Plugin provenance is invalid.");
            pins.Add(new(id, root.Element("FriendlyName")?.Value ?? id, root.Element("RepoId")?.Value ?? "",
                commit.ToLowerInvariant(), root.Element(ClusterPluginBundles.AssemblySha256) is null ? null : assembly));
        }
        return pins.ToArray();
    }

    internal static string DeploymentRevision(ClusterPreparationRequest preparation) => Hash(
        System.Text.Encoding.UTF8.GetBytes(Hash(System.Text.Encoding.UTF8.GetBytes(preparation.SpecificationJson)) + preparation.InputsSha256));

    // content: the store the caller already holds open; its lock is exclusive, so a repair must not open it again.
    // sources: inputs besides the installed runtime that a repair may copy pinned files from.
    private async Task<ClusterDependencyCandidate> VerifyAsyncCore(ClusterPackageSelection selected, string hash,
        CancellationToken token, ClusterContentStore? content = null, Dictionary<string, string>? sources = null)
    {
        string root = Path.Combine(_directory, hash);
        string receipt = Path.Combine(root, "manifest.json");
        RefuseLink(_directory);
        RefuseLink(root);
        RefuseLink(receipt);
        byte[] bytes = await File.ReadAllBytesAsync(receipt, token);
        if (Hash(bytes) != hash) throw new InvalidDataException("Dependency manifest changed.");
        var manifest = JsonSerializer.Deserialize<ClusterDependencyManifest>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Dependency manifest is empty.");
        if (manifest.SchemaVersion != 2 || manifest.PackageVersion != selected.Version
            || manifest.PackageSha256 != selected.Sha256 || manifest.PackageCommit != selected.Commit
            || !ClusterPackageService.IsHash(manifest.DirectTransportCommit, 40) || manifest.Files is null)
            throw new InvalidDataException("Dependency manifest does not match the selected cluster package.");
        string payload = Path.Combine(root, "payload");
        var files = await ScanAsync(new() { [""] = payload }, token);
        if (Differences(manifest.Files, files) is { Count: > 0 } differences)
        {
            await RepairAsync(hash, manifest.Files, files, differences, content, sources, token);
            files = await ScanAsync(new() { [""] = payload }, token);
            if (Differences(manifest.Files, files) is { Count: > 0 } remaining)
                throw new InvalidDataException(ChangedMessage(hash, manifest.Files, files, remaining)
                    + " They are still different after a repair from verified copies.");
        }
        ValidateLayout(files);
        ClusterPluginBundles.Validate(Path.Combine(payload, "CommonPlugins"));
        if (ReadTransportCommit(Path.Combine(payload, "DirectTransport")) != manifest.DirectTransportCommit)
            throw new InvalidDataException("Direct Transport provenance does not match the dependency manifest.");
        return Candidate(selected.Revision, manifest);
    }

    // The manifest paths whose file is missing or differs, and the files the manifest does not list, in path order.
    private static List<string> Differences(Dictionary<string, ClusterDependencyFile> pinned,
        Dictionary<string, ClusterDependencyFile> found) => pinned.Keys.Union(found.Keys)
        .Where(path => !pinned.TryGetValue(path, out var pin) || !found.TryGetValue(path, out var file) || file != pin)
        .Order(StringComparer.Ordinal).ToList();

    private static string ChangedMessage(string hash, Dictionary<string, ClusterDependencyFile> pinned,
        Dictionary<string, ClusterDependencyFile> found, List<string> differences)
    {
        static string Describe(ClusterDependencyFile file) =>
            $"SHA-256 {file.Sha256}, {file.Bytes} bytes{(file.Executable ? ", executable" : "")}";
        var named = differences.Take(10).Select(path => (pinned.GetValueOrDefault(path), found.GetValueOrDefault(path)) switch
        {
            (null, { } file) => $"unexpected {path} ({Describe(file)})",
            ({ } pin, null) => $"missing {path} (pinned {Describe(pin)})",
            ({ } pin, { } file) => $"changed {path} (pinned {Describe(pin)}, found {Describe(file)})",
            _ => path,
        });
        string more = differences.Count > 10 ? $"; and {differences.Count - 10} more" : "";
        return $"Provisioned dependency files changed in snapshot {hash}: {string.Join("; ", named)}{more}.";
    }

    /// <summary>
    /// DIS-0190: a snapshot is shared by every cluster whose runtime hashes the same, and freezing again reuses its
    /// directory, so a damaged snapshot failed every setup, resume and staging for good. Restores each pinned file from a
    /// copy that still has its exact bytes (the snapshot's own file when only its mode changed, the content store,
    /// another snapshot, the installed runtime) and removes files the manifest does not list. Changes nothing, and names
    /// every difference, when a pinned file has no intact copy left.
    /// </summary>
    private async Task RepairAsync(string hash, Dictionary<string, ClusterDependencyFile> pinned,
        Dictionary<string, ClusterDependencyFile> found, List<string> differences, ClusterContentStore? content,
        Dictionary<string, string>? sources, CancellationToken token)
    {
        string payload = Path.Combine(_directory, hash, "payload");
        var roots = new List<KeyValuePair<string, string>>(sources ?? []);
        try { roots.AddRange(_sources()); }
        catch (Exception error) when (error is not OperationCanceledException) { } // No installed runtime to copy from.
        using var opened = content is null ? await ClusterContentStore.OpenAsync(_directory, token) : null;
        var store = content ?? opened!;
        var plan = new List<(string Path, string? Source)>();
        var lost = new List<string>();
        foreach (string path in differences)
        {
            if (!pinned.TryGetValue(path, out var pin)) { plan.Add((path, null)); continue; }
            string? source = await FindIntactCopyAsync(store, hash, payload, path, pin, roots, token);
            if (source is null) lost.Add(path);
            else plan.Add((path, source));
        }
        string message = ChangedMessage(hash, pinned, found, differences);
        if (lost.Count != 0)
            throw new InvalidDataException(message + " No verified copy is left of "
                + string.Join(", ", lost.Take(10)) + (lost.Count > 10 ? $" and {lost.Count - 10} more" : "")
                + ". Quasar never writes into a frozen snapshot: check the disk and anything else that writes under ManagedRuntime, restore those files, then retry.");
        _logger?.LogWarning("{Message} Restoring the pinned files from verified copies.", message);
        foreach (var (path, source) in plan)
        {
            token.ThrowIfCancellationRequested();
            ClusterDeploymentFiles.ValidateRelative(path);
            string target = Path.Combine(payload, path);
            if (source is null) { File.Delete(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            RefuseLink(Path.GetDirectoryName(target)!);
            string temporary = target + ".repair-" + Guid.NewGuid().ToString("N");
            try
            {
                await store.ReferenceAsync(source, temporary, new(pinned[path].Sha256, pinned[path].Bytes, pinned[path].Executable),
                    token, replaceDamaged: true);
                File.Move(temporary, target, true);
            }
            finally { File.Delete(temporary); }
        }
        ClusterStorageActivity.MarkChanged();
    }

    private async Task<string?> FindIntactCopyAsync(ClusterContentStore store, string hash, string payload, string path,
        ClusterDependencyFile pin, List<KeyValuePair<string, string>> roots, CancellationToken token)
    {
        var wanted = new Quasar.Host.Contract.V1.DeploymentFile(pin.Sha256, pin.Bytes, pin.Executable);
        var candidates = new List<string> { Path.Combine(payload, path), store.ObjectPath(wanted) };
        foreach (string other in Directory.EnumerateDirectories(_directory))
            if (Path.GetFileName(other) is { } name && name != hash && ClusterPackageService.IsHash(name, 64))
                candidates.Add(Path.Combine(other, "payload", path));
        foreach (var (prefix, root) in roots)
            if (!string.IsNullOrWhiteSpace(root) && path.StartsWith(prefix + "/", StringComparison.Ordinal))
                candidates.Add(Path.Combine(root, path[(prefix.Length + 1)..]));
        foreach (string candidate in candidates)
        {
            try { if (await ClusterContentStore.MatchesAsync(candidate, wanted, token)) return candidate; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // Unreadable: try the next.
        }
        return null;
    }

    private async Task<ClusterPackageSelection> VerifyPackageAsync(ClusterDefinition cluster, CancellationToken token)
    {
        var selected = cluster.PackageSelection ?? throw new InvalidDataException("Select a cluster package first.");
        var package = await _packages.GetInstalledAsync(new(selected.Version, selected.Sha256), token);
        if (package.Commit != selected.Commit) throw new InvalidDataException("Selected package commit changed.");
        return selected;
    }

    private Dictionary<string, string> ResolveSourcePaths(Dictionary<string, string>? preparedSources = null)
    {
        var paths = preparedSources is null ? _sources() : new Dictionary<string, string>(preparedSources);
        string[] required = ["DedicatedServer/DedicatedServer64", "DedicatedServer/Content", "Magnetar", "DirectTransport", "CommonPlugins"];
        if (paths.Count != required.Length || required.Any(key => !paths.ContainsKey(key)))
            throw new InvalidDataException("DS, Content, Magnetar, Direct Transport and common plugin bundles are required.");
        foreach (string key in required)
        {
            if (string.IsNullOrWhiteSpace(paths[key])) throw new InvalidDataException($"Dependency source {key} is not configured.");
            paths[key] = Path.GetFullPath(paths[key]);
            RefuseLink(paths[key]);
            if (!Directory.Exists(paths[key])) throw new InvalidDataException($"Dependency source {key} is not a directory.");
            string storage = Path.GetFullPath(_directory);
            if (storage == paths[key] || storage.StartsWith(paths[key] + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Dependency storage cannot be inside an input directory.");
        }
        return paths;
    }

    private static Dictionary<string, string> ResolveSources(ManagedDedicatedServerRuntimeResolver runtime, IConfiguration config)
    {
        string ds64 = runtime.ResolveInstalledDedicatedServer64Path();
        return new()
        {
            ["DedicatedServer/DedicatedServer64"] = ds64,
            ["DedicatedServer/Content"] = string.IsNullOrEmpty(ds64) ? "" : Path.Combine(Path.GetDirectoryName(ds64)!, "Content"),
            ["Magnetar"] = runtime.ResolveInstalledMagnetarInstallDirectory(),
            ["DirectTransport"] = config["Quasar:ClusterDependencies:DirectTransportDirectory"] ?? "",
            ["CommonPlugins"] = config["Quasar:ClusterDependencies:CommonPluginsDirectory"] ?? "",
        };
    }

    private static async Task<ClusterDependencyManifest> InspectSourcesAsync(ClusterPackageSelection selected,
        Dictionary<string, string> paths, CancellationToken token)
    {
        var files = await ScanAsync(paths, token);
        ValidateLayout(files);
        string commit = ReadTransportCommit(paths["DirectTransport"]);
        ClusterPluginBundles.Validate(paths["CommonPlugins"]);
        return new(2, selected.Version, selected.Sha256, selected.Commit, commit, files);
    }

    private static void ValidateLayout(Dictionary<string, ClusterDependencyFile> files)
    {
        string[] required = ["DedicatedServer/DedicatedServer64/SpaceEngineersDedicated.exe",
            "DedicatedServer/DedicatedServer64/SpaceEngineers.Game.dll", "DedicatedServer/DedicatedServer64/Sandbox.Game.dll",
            "DedicatedServer/DedicatedServer64/VRage.dll", "Magnetar/MagnetarInterim.bin",
            "Magnetar/Libraries/MagnetarInterim/PluginSdk.dll", "Magnetar/Libraries/MagnetarInterim/libsteam_api.so", "DirectTransport/DirectTransport.dll",
            "DirectTransport/DirectTransport.xml", "DirectTransport/DirectTransport.dll.xml", "DirectTransport/LiteNetLib.dll"];
        if (required.Any(path => !files.TryGetValue(path, out var pin) || pin.Bytes == 0)
            || !files.Keys.Any(path => path.StartsWith("DedicatedServer/Content/", StringComparison.Ordinal)))
            throw new InvalidDataException("Dependencies are incomplete; supply DS with Content, current Linux Magnetar and compiled Direct Transport with metadata and LiteNetLib.");
        if (!files["Magnetar/MagnetarInterim.bin"].Executable)
            throw new InvalidDataException("Magnetar launcher is not executable.");
    }

    private static string ReadTransportCommit(string root)
    {
        string? commit = null;
        foreach (string name in new[] { "DirectTransport.xml", "DirectTransport.dll.xml" })
        {
            string path = Path.Combine(root, name);
            RefuseLink(path);
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024 });
            var data = XDocument.Load(reader).Root;
            string? value = data?.Element("Commit")?.Value;
            if (data?.Element("Id")?.Value != "direct-transport" || !ClusterPackageService.IsHash(value, 40)
                || (commit is not null && value != commit))
                throw new InvalidDataException("Direct Transport metadata must declare direct-transport and the same exact source commit.");
            if (data.Element("Runtimes")?.Value != "CoreCLR" || data.Element("Platforms")?.Value != "Linux")
                throw new InvalidDataException("Compiled Direct Transport metadata must target CoreCLR on Linux.");
            commit = value;
        }
        return commit!;
    }

    // Not part of the release: a DS running from an installed folder writes these. Its app data path is empty, so the JIT
    // profile the runtime rewrites in place at exit lands in the working directory, DedicatedServer64, and its Workshop
    // downloads go to Content. Frozen, they could change under the copy (SE-820). Nodes load mods from the staged payload.
    // Only source roots have a prefix, so a snapshot that already pinned these still verifies.
    private static bool IsRuntimeOutput(string prefix, string relative) => (prefix, relative) is
        ("DedicatedServer/DedicatedServer64", "ProfileOptimization") or ("DedicatedServer/Content", "Workshop");

    private static async Task<Dictionary<string, ClusterDependencyFile>> ScanAsync(Dictionary<string, string> roots,
        CancellationToken token)
    {
        var files = new SortedDictionary<string, ClusterDependencyFile>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var (prefix, root) in roots)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out string? current))
            {
                token.ThrowIfCancellationRequested();
                if (IsRuntimeOutput(prefix, Path.GetRelativePath(root, current))) continue;
                RefuseLink(current);
                if (Directory.Exists(current))
                {
                    foreach (string child in Directory.EnumerateFileSystemEntries(current)) pending.Push(child);
                    continue;
                }
                string relative = Path.GetRelativePath(root, current).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Split('/').Any(part => part is "" or "." or "..") || relative.Contains('\\'))
                    throw new InvalidDataException("Dependency contains an unsupported path.");
                long length = new FileInfo(current).Length;
                if (length > MaxBytes - bytes || files.Count >= MaxFiles)
                    throw new InvalidDataException("Dependency input exceeds supported limits.");
                bytes += length;
                await using var input = File.OpenRead(current);
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token)).ToLowerInvariant();
                if (input.Length != length) throw new InvalidDataException("Dependency input changed during inspection.");
                bool executable = !OperatingSystem.IsWindows()
                    && (File.GetUnixFileMode(current) & UnixFileMode.UserExecute) != 0;
                files.Add(prefix.Length == 0 ? relative : prefix + "/" + relative, new(hash, length, executable));
            }
        }
        return files.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private static void RefuseLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Dependency trees must not contain symbolic links.");
    }

    internal static void ValidateRequest(ClusterDependencyRequest request)
    {
        ValidateHash(request.ManifestSha256);
        if (request.ExpectedPackageRevision is null or <= 0)
            throw new InvalidDataException("A positive expectedPackageRevision is required.");
        if (request.ExpectedDependencySha256 is not null) ValidateHash(request.ExpectedDependencySha256);
    }

    private static void ValidateHash(string? hash)
    {
        if (!ClusterPackageService.IsHash(hash, 64) || hash != hash!.ToLowerInvariant())
            throw new InvalidDataException("A lowercase dependency manifest SHA-256 is required.");
    }

    private static byte[] Serialize(ClusterDependencyManifest manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static ClusterDependencyCandidate Candidate(long revision, ClusterDependencyManifest manifest) =>
        new(revision, Hash(Serialize(manifest)), manifest.PackageVersion, manifest.DirectTransportCommit,
            manifest.Files.Count, manifest.Files.Values.Sum(file => file.Bytes));
}

public sealed record ClusterDependencyCandidate(long PackageSelectionRevision, string ManifestSha256,
    string PackageVersion, string DirectTransportCommit, int FileCount, long Bytes);
public sealed record ClusterDependencyRequest(string ManifestSha256, long? ExpectedPackageRevision, string? ExpectedDependencySha256);
public sealed record ClusterDependencyStatus(long PackageSelectionRevision, string? ManifestSha256,
    bool Verified, string? ErrorCode, ClusterDependencyCandidate? Installation);
public sealed record ClusterDependencyFile(string Sha256, long Bytes, bool Executable);
internal sealed record ClusterDependencyManifest(int SchemaVersion, string PackageVersion, string PackageSha256,
    string PackageCommit, string DirectTransportCommit, Dictionary<string, ClusterDependencyFile> Files);
