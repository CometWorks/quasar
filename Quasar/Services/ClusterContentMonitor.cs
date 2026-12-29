using System.Globalization;
using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Quasar.Models;
using Quasar.Services.Plugins;
using Quasar.Services.Updates;

namespace Quasar.Services;

// A plugin built from source pins its repository and commit. A prebuilt plugin pins only the SHA-256 of its assembly:
// its Repository and Commit are empty.
public sealed record ClusterPluginPin(string Id, string Name, string Repository, string Commit, string? AssemblySha256 = null);
public sealed record ClusterContentItem(string Kind, string Id, string Name, string? PinnedVersion,
    string? BaselineVersion, string? LatestVersion, DateTimeOffset? ObservedAt, string? Error, string? DetailsUrl,
    string? Note = null)
{
    public bool HasUpdate => (PinnedVersion ?? BaselineVersion) is { } baseline
        && LatestVersion is { } latest && !string.Equals(baseline, latest, StringComparison.OrdinalIgnoreCase);
}
public sealed record ClusterContentSnapshot(string ClusterId, string DeploymentRevision, DateTimeOffset? CheckedAt,
    ClusterPluginPin[]? PluginPins, ClusterContentItem[] Items, string? InventoryError, string? CheckError)
{
    internal ClusterContentUpdateTarget[] Updates() => Items
        .Where(item => item.HasUpdate && item.Error is null && item.ObservedAt is not null)
        .Select(item => new ClusterContentUpdateTarget(item.Kind, item.Id, item.Name, item.LatestVersion!, item.ObservedAt!.Value))
        .ToArray();

    public static ClusterContentSnapshot Empty(ClusterDefinition cluster) => new(cluster.UniqueName,
        cluster.ActiveDeployment?.Revision ?? "", null, null, [], null, null);
}

/// <summary>Observes content changes. Never downloads artifacts, changes pins or activates a deployment.</summary>
public sealed class ClusterContentMonitor : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Func<IReadOnlyList<ClusterDefinition>> _clusters;
    private readonly Func<string, IReadOnlyList<QuasarModSelection>?> _mods;
    private readonly Func<ClusterDefinition, CancellationToken, Task<ClusterPluginPin[]>> _pins;
    private readonly Func<IEnumerable<long>, CancellationToken, Task<IReadOnlyDictionary<long, WorkshopUpdateObservation>>> _workshop;
    private readonly Func<CancellationToken, Task<IReadOnlyList<QuasarPluginCatalogEntry>>> _hub;
    private readonly Func<IReadOnlyList<QuasarDevFolderSelection>> _devFolders;
    private readonly Func<IReadOnlyCollection<string>> _companions;
    private readonly QuasarUpdateOptions _options;
    private readonly ILogger<ClusterContentMonitor> _logger;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, ClusterContentSnapshot> _snapshots = new(StringComparer.Ordinal);
    private DateTimeOffset _nextCheck;
    private readonly string? _loadError;
    public event Action? Changed;

    public ClusterContentMonitor(ClusterCatalog clusters, QuasarConfigProfileCatalog profiles,
        ClusterDependencyService dependencies, QuasarWorkshopModResolver workshop, QuasarPluginCatalogService hub,
        QuasarDevFolderCatalog devFolders, QuasarUiPluginCatalog uiPlugins, QuasarUpdateOptions options,
        ILogger<ClusterContentMonitor> logger)
        : this(clusters.GetClusters, id => profiles.GetProfile(id)?.Mods, dependencies.ReadActivePluginPinsAsync,
            workshop.CheckUpdatesAsync, async token => { await hub.RefreshAsync(token); return hub.GetHubEntries(); },
            Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterContentUpdates.json"), options, logger, devFolders.GetDevFolders,
            () => uiPlugins.Packages.SelectMany(p => p.Manifest.CompanionPluginManifests).Where(c => c.IsOwned).Select(c => c.Id).ToArray()) { }

    internal ClusterContentMonitor(Func<IReadOnlyList<ClusterDefinition>> clusters,
        Func<string, IReadOnlyList<QuasarModSelection>?> mods,
        Func<ClusterDefinition, CancellationToken, Task<ClusterPluginPin[]>> pins,
        Func<IEnumerable<long>, CancellationToken, Task<IReadOnlyDictionary<long, WorkshopUpdateObservation>>> workshop,
        Func<CancellationToken, Task<IReadOnlyList<QuasarPluginCatalogEntry>>> hub,
        string path, QuasarUpdateOptions options, ILogger<ClusterContentMonitor> logger,
        Func<IReadOnlyList<QuasarDevFolderSelection>>? devFolders = null, Func<IReadOnlyCollection<string>>? companions = null)
    {
        (_clusters, _mods, _pins, _workshop, _hub, _path, _options, _logger) =
            (clusters, mods, pins, workshop, hub, path, options, logger);
        _devFolders = devFolders ?? (() => []);
        _companions = companions ?? (() => []);
        if (File.Exists(path))
        {
            try
            {
                // Do not silently reset baselines after damaged persisted state.
                _snapshots = JsonSerializer.Deserialize<Dictionary<string, ClusterContentSnapshot>>(File.ReadAllBytes(path), Json)
                    ?? throw new InvalidDataException("Cluster content observations are empty.");
                if (_snapshots.Any(p => p.Value is null || p.Value.ClusterId != p.Key
                        || p.Value.Items is null || p.Value.Items.Any(i => i is null)))
                    throw new InvalidDataException("Cluster content observations are incomplete.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogError(error, "Cannot load cluster content observations from {Path}.", path);
                _loadError = "Saved content observations are unavailable. Restore ClusterContentUpdates.json and restart Quasar; checks are paused to preserve baselines.";
                _snapshots = new(StringComparer.Ordinal);
            }
        }
    }

    public ClusterContentSnapshot GetSnapshot(ClusterDefinition cluster)
    {
        var result = Volatile.Read(ref _snapshots).TryGetValue(cluster.UniqueName, out var snapshot)
            && snapshot.DeploymentRevision == cluster.ActiveDeployment?.Revision ? snapshot : ClusterContentSnapshot.Empty(cluster);
        return _loadError is null ? result : result with { CheckError = _loadError };
    }

    public bool ScheduledChecksEnabled => _options.Enabled;

    public async Task CheckNowAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            // Coalesce UI/API requests and cap upstream polling, including failed sweeps.
            if (DateTimeOffset.UtcNow < _nextCheck) return;
            try { await CheckCoreAsync(token); }
            finally { _nextCheck = DateTimeOffset.UtcNow.AddMinutes(1); }
        }
        finally { _gate.Release(); }
    }

    internal async Task CheckCoreAsync(CancellationToken token)
    {
        if (_loadError is not null) throw new InvalidOperationException(_loadError);
        var clusters = _clusters().Where(c => c.ActiveDeployment is not null).ToArray();
        if (clusters.Length == 0) return;
        var next = await ObserveAsync(clusters, null, token);
        await AtomicFileWriter.WriteTextAsync(_path, JsonSerializer.Serialize(next, Json), token);
        Volatile.Write(ref _snapshots, next);
        Changed?.Invoke();
    }

    // A prepared profile can have a different inventory, including newly added mods and
    // plugins. Check its own pins without publishing those observations as the live cluster.
    internal async Task<ClusterContentSnapshot> CheckPreparedAsync(ClusterDefinition cluster, ClusterPluginPin[] pins,
        CancellationToken token)
    {
        if (_loadError is not null) throw new InvalidOperationException(_loadError);
        await _gate.WaitAsync(token);
        try { return (await ObserveAsync([cluster], pins, token))[cluster.UniqueName]; }
        finally { _gate.Release(); }
    }

    private async Task<Dictionary<string, ClusterContentSnapshot>> ObserveAsync(ClusterDefinition[] clusters,
        ClusterPluginPin[]? preparedPins, CancellationToken token)
    {
        bool prepared = preparedPins is not null;
        var previous = Volatile.Read(ref _snapshots);
        var next = new Dictionary<string, ClusterContentSnapshot>(StringComparer.Ordinal);
        var mods = clusters.ToDictionary(c => c.UniqueName, c => _mods(prepared ? c.PreparedProfile?.ProfileId ?? c.ConfigProfileId : c.ConfigProfileId));
        IReadOnlyDictionary<long, WorkshopUpdateObservation> observed = new Dictionary<long, WorkshopUpdateObservation>();
        string? workshopError = null, hubError = null;
        var ids = mods.Values.SelectMany(m => m ?? []).Where(m => m.WorkshopId > 0).Select(m => m.WorkshopId).Distinct().ToArray();
        try { if (ids.Length != 0) observed = await _workshop(ids, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { _logger.LogWarning(error, "Cluster Workshop check failed."); workshopError = "Workshop check failed; previous observations retained."; }

        IReadOnlyList<QuasarPluginCatalogEntry> hub = [];
        try { hub = await _hub(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { _logger.LogWarning(error, "Cluster plugin check failed."); hubError = "Plugin hub check failed; previous observations retained."; }
        var now = DateTimeOffset.UtcNow;
        var devFolders = _devFolders();
        var companions = _companions();
        foreach (var cluster in clusters)
        {
            previous.TryGetValue(cluster.UniqueName, out var old);
            string revision = prepared ? cluster.PreparedDeployment!.Revision : cluster.ActiveDeployment!.Revision;
            ClusterPluginPin[]? pins = preparedPins ?? (old?.DeploymentRevision == revision ? old.PluginPins : null);
            string? inventoryError = null;
            if (pins is null)
            {
                try { pins = await _pins(cluster, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    _logger.LogWarning(error, "Cannot verify active plugin inventory for {Cluster}.", cluster.UniqueName);
                    inventoryError = "Active plugin provenance is unavailable. Selected or prepared plugins are not treated as active.";
                }
            }
            var preparation = prepared ? cluster.Preparation : cluster.ActiveDeployment!.Provenance?.Preparation;
            if (preparation is null && cluster.Preparation is { } retained
                && ClusterDependencyService.DeploymentRevision(retained) == revision)
                preparation = retained;
            using var activeSpec = preparation is null ? null : JsonDocument.Parse(preparation.SpecificationJson);
            JsonElement modVersions = default;
            activeSpec?.RootElement.TryGetProperty("modVersions", out modVersions);
            var items = new List<ClusterContentItem>();
            if (mods[cluster.UniqueName] is null)
                items.AddRange((old?.Items ?? []).Where(i => i.Kind == "mod")
                    .Select(i => i with { Error = "Configuration profile unavailable; previous observation retained." }));
            foreach (var mod in (mods[cluster.UniqueName] ?? []).Where(m => m.WorkshopId > 0).DistinctBy(m => m.WorkshopId))
            {
                string id = mod.WorkshopId.ToString(CultureInfo.InvariantCulture);
                var prior = old?.Items.FirstOrDefault(i => i.Kind == "mod" && i.Id == id);
                observed.TryGetValue(mod.WorkshopId, out var observation);
                string? error = workshopError ?? observation?.Error ?? (observation is null ? "No Workshop observation returned." : null);
                string? latest = error is null ? observation?.UpdatedTimestamp?.ToString(CultureInfo.InvariantCulture) : null;
                if (latest is null && error is null) error = "No Workshop update timestamp returned.";
                string? deployed = modVersions.ValueKind == JsonValueKind.Object
                    && modVersions.TryGetProperty(id, out var pin) && pin.ValueKind == JsonValueKind.Number
                    && pin.TryGetInt64(out long timestamp) && timestamp > 0
                    ? timestamp.ToString(CultureInfo.InvariantCulture) : null;
                items.Add(new("mod", id, string.IsNullOrWhiteSpace(mod.DisplayName) ? observation?.Name ?? id : mod.DisplayName,
                    deployed, prior?.BaselineVersion ?? latest, latest ?? prior?.LatestVersion,
                    latest is null ? prior?.ObservedAt : now, error, $"https://steamcommunity.com/sharedfiles/filedetails/changelog/{id}"));
            }
            foreach (var pin in pins ?? [])
            {
                var prior = old?.Items.FirstOrDefault(i => i.Kind == "plugin" && i.Id == pin.Id && i.PinnedVersion == pin.Commit);
                var devFolder = devFolders.LastOrDefault(d => string.Equals(QuasarPluginCatalogService.GetDevFolderPluginId(d), pin.Id, StringComparison.OrdinalIgnoreCase));
                var entry = pin.Id == AgentPluginId
                    ? AgentEntry(AgentLatest(pin.Commit, ClusterSetupService.AgentCommit(), ClusterSetupService.AgentSourceCommits()))
                    : hub.FirstOrDefault(e => e.PluginId == pin.Id);
                bool companion = entry is null && companions.Contains(pin.Id, StringComparer.OrdinalIgnoreCase);
                items.Add(ObservePlugin(pin, entry, prior, pin.Id == AgentPluginId ? null : hubError, now, devFolder?.FolderPath, companion));
            }
            // A candidate/activation racing network requests must not publish observations as its inventory.
            if (!prepared && _clusters().FirstOrDefault(c => c.UniqueName == cluster.UniqueName)?.ActiveDeployment?.Revision != revision)
            {
                if (old is not null) next[cluster.UniqueName] = old;
                continue;
            }
            next[cluster.UniqueName] = new(cluster.UniqueName, revision, now, pins,
                items.ToArray(), inventoryError, mods[cluster.UniqueName] is null
                    ? "Configuration profile is unavailable; configured mods could not be checked." : null);
        }
        return next;
    }

    internal const string AgentPluginId = "quasar-agent";

    /// <summary>The Agent is on no plugin hub: staging pins it to the running Quasar's source commit, so that commit is
    /// its latest version. Releases reuse the frozen plugin builds, so without this a cluster keeps the Agent of the
    /// Quasar that set it up, missing every later Agent feature (the Steam overlay among them).</summary>
    /// <summary>The Agent version to offer: the pinned commit when it carries the same Agent source as this Quasar,
    /// so a release that left the Agent alone offers no Agent update (and no cluster restart); otherwise this
    /// Quasar's commit.</summary>
    internal static string? AgentLatest(string pinned, string? running, IReadOnlySet<string> sameSource) =>
        running is not null && sameSource.Contains(pinned.ToLowerInvariant()) ? pinned : running;

    internal static QuasarPluginCatalogEntry? AgentEntry(string? quasarCommit) => quasarCommit is null ? null
        : new() { PluginId = AgentPluginId, SourceRepo = "CometWorks/quasar", SourceCommit = quasarCommit };

    // A registered dev folder with the plugin's id replaces its hub build at every staging, so a
    // hub commit is no update for this cluster: name the override instead. A prebuilt plugin has
    // no hub entry to observe. Both are choices, not failed checks, so they go into the note and
    // leave the restart result alone (SE-2820).
    // A UI-plugin companion is on no Magnetar Hub: staging pins it to the UI plugin installed in Quasar,
    // so it follows that plugin's Quasar Hub updates and the cluster check has nothing to compare.
    internal static ClusterContentItem ObservePlugin(ClusterPluginPin pin, QuasarPluginCatalogEntry? entry,
        ClusterContentItem? prior, string? error, DateTimeOffset now, string? devFolder = null, bool companion = false)
    {
        if (pin.AssemblySha256 is not null)
            return new("plugin", pin.Id, pin.Name, "sha256:" + pin.AssemblySha256, null, null, now, null, null,
                "Prebuilt plugin: pinned by its assembly hash, so no hub commit is observed. "
                + "Replace its files and stage the profile again to deploy a new build.");
        if (devFolder is not null)
            return new("plugin", pin.Id, pin.Name, pin.Commit, null, null, now, null, null,
                $"Dev override: staging builds this plugin from the dev folder {devFolder}, not from its hub, so hub commits are not observed. "
                + "Remove the dev folder in Configs → Developer and stage again to return to the hub build.");
        if (companion)
            return new("plugin", pin.Id, pin.Name, pin.Commit, null, null, now, null, null,
                "Magnetar companion of a Quasar UI plugin: it is not on a Magnetar plugin hub, so content checks and restarts do not update it. "
                + "Staging builds it from the UI plugin installed in Quasar: update that plugin under UI Plugins, then stage the profile again.");
        if (error is null && entry is { HubError.Length: > 0 })
            error = $"Plugin hub {entry.HubName} could not be checked; previous observation retained.";
        if (error is null && entry is { ConflictingHubs.Count: > 1 })
            error = "More than one plugin hub lists this plugin: " + string.Join(", ", entry.ConflictingHubs) + ".";
        if (error is null && (entry is null || !ClusterPackageService.IsHash(entry.SourceCommit, 40)))
            error = "Plugin manifest is unavailable or has no exact commit.";
        if (error is null && (string.IsNullOrWhiteSpace(pin.Repository)
                || !string.Equals(pin.Repository, entry!.SourceRepo, StringComparison.OrdinalIgnoreCase)))
            error = "Hub source repository differs from the active pin; review its provenance.";
        string? latest = error is null ? entry!.SourceCommit.ToLowerInvariant() : prior?.LatestVersion;
        string? link = null;
        string[] repo = pin.Repository.Split('/');
        if (repo.Length == 2 && repo.All(s => s.Length > 0 && s is not "." and not ".."
                && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            link = latest is not null && latest != pin.Commit
                ? $"https://github.com/{pin.Repository}/compare/{pin.Commit}...{latest}"
                : $"https://github.com/{pin.Repository}/commit/{pin.Commit}";
        return new("plugin", pin.Id, pin.Name, pin.Commit, null, latest,
            error is null ? now : prior?.ObservedAt, error, link);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await CheckNowAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error) { _logger.LogError(error, "Cluster content observations could not be saved."); }
                await Task.Delay(_options.CheckInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
