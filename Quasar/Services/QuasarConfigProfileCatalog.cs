using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Magnetar.Protocol.Runtime;
using Quasar.Models;

namespace Quasar.Services;

public sealed class QuasarConfigProfileCatalog : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private readonly object _sync = new();
    private readonly SemaphoreSlim _profileFiles = new(1, 1);
    private readonly ILogger<QuasarConfigProfileCatalog> _logger;
    private readonly QuasarDevFolderCatalog? _devFolders;
    private List<QuasarConfigProfile> _profiles;
    private string _snapshot;
    private ChildFileWatcher? _watcher;

    public QuasarConfigProfileCatalog(ILogger<QuasarConfigProfileCatalog> logger, QuasarDevFolderCatalog? devFolders = null)
    {
        _logger = logger;
        _devFolders = devFolders;
        _profiles = LoadProfiles();
        _snapshot = CreateSnapshot(_profiles);
        StartWatching();
        if (_devFolders is not null)
            _devFolders.Changed += ReloadFromDisk;
    }

    public event Action? Changed;

    public void Dispose()
    {
        _watcher?.Dispose();
        if (_devFolders is not null)
            _devFolders.Changed -= ReloadFromDisk;
    }

    public IReadOnlyList<QuasarConfigProfile> GetProfiles()
    {
        lock (_sync)
        {
            return _profiles
                .Select(Clone)
                .OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(profile => profile.ConfigProfileId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public QuasarConfigProfile? GetProfile(string configProfileId)
    {
        if (string.IsNullOrWhiteSpace(configProfileId))
            return null;

        lock (_sync)
        {
            return _profiles
                .Where(profile => string.Equals(profile.ConfigProfileId, configProfileId, StringComparison.OrdinalIgnoreCase))
                .Select(Clone)
                .FirstOrDefault();
        }
    }

    /// <param name="keepUpdatedAt">Stores the profile's own <see cref="QuasarConfigProfile.UpdatedAtUtc"/>, for an unchanged copy.</param>
    public async Task UpsertAsync(QuasarConfigProfile profile, CancellationToken cancellationToken = default, bool keepUpdatedAt = false)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (string.IsNullOrWhiteSpace(profile.ConfigProfileId))
            profile.ConfigProfileId = GenerateUniqueProfileId(profile.Name);

        QuasarCommandAliases.Validate(profile.CommandAliases);
        var normalized = Normalize(Clone(profile));
        if (!keepUpdatedAt) normalized.UpdatedAtUtc = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            var index = _profiles.FindIndex(existing =>
                string.Equals(existing.ConfigProfileId, normalized.ConfigProfileId, StringComparison.OrdinalIgnoreCase));

            if (index >= 0)
                _profiles[index] = Clone(normalized);
            else
                _profiles.Add(Clone(normalized));

            _snapshot = CreateSnapshot(_profiles);
        }

        await SaveProfileAsync(normalized, cancellationToken);
        Changed?.Invoke();
    }

    /// <summary>
    /// Marks a profile as a cluster profile and initializes its Workshop list. Preserves its <see cref="QuasarConfigProfile.UpdatedAtUtc"/>
    /// timestamp during migration. Returns false when the profile is missing or already marked.
    /// </summary>
    public async Task<bool> MarkClusterProfileAsync(string configProfileId, CancellationToken cancellationToken = default)
    {
        QuasarConfigProfile marked;
        lock (_sync)
        {
            var profile = _profiles.FirstOrDefault(existing =>
                string.Equals(existing.ConfigProfileId, configProfileId, StringComparison.OrdinalIgnoreCase));
            if (profile is null || profile.ClusterProfile)
                return false;
            profile.ClusterProfile = true;
            QuasarClusterProfileRules.EnsureRequiredMod(profile);
            marked = Clone(profile);
            _snapshot = CreateSnapshot(_profiles);
        }

        await SaveProfileAsync(marked, cancellationToken);
        Changed?.Invoke();
        return true;
    }

    public async Task DeleteAsync(string configProfileId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configProfileId))
            return;

        QuasarConfigProfile? removed = null;
        lock (_sync)
        {
            var index = _profiles.FindIndex(existing =>
                string.Equals(existing.ConfigProfileId, configProfileId, StringComparison.OrdinalIgnoreCase));

            if (index >= 0)
            {
                removed = Clone(_profiles[index]);
                _profiles.RemoveAt(index);
                _snapshot = CreateSnapshot(_profiles);
            }
        }

        if (removed is null)
            return;

        await _profileFiles.WaitAsync(cancellationToken);
        try { await ArchiveAndDeleteCurrentProfileAsync(removed.ConfigProfileId, cancellationToken).ConfigureAwait(false); }
        finally { _profileFiles.Release(); }
        Changed?.Invoke();
    }

    private List<QuasarConfigProfile> LoadProfiles()
    {
        try
        {
            var directory = GetProfilesDirectory();
            if (!Directory.Exists(directory))
                return [];

            var profiles = ChildFileWatcher
                .FindFiles(directory, "profile.json")
                .Select(LoadProfile)
                .Where(profile => profile is not null)
                .Select(profile => Normalize(profile!))
                .ToList();

            return profiles;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to load Quasar config profiles.");
            return [];
        }
    }

    private QuasarConfigProfile? LoadProfile(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            var profile = JsonSerializer.Deserialize<QuasarConfigProfile>(json, JsonOptions);
            if (profile is null || !QuasarClusterProfileRules.EnsureRequiredMod(profile)) return profile;
            // Keep hand-edited settings (including fields from newer versions). Serialize the repair
            // with catalog writes and repeat the read so an intervening save or deletion wins.
            return Task.Run(() => RepairRequiredModAsync(path)).GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to load Quasar config profile from {Path}", path);
            return null;
        }
    }

    private async Task<QuasarConfigProfile?> RepairRequiredModAsync(string path)
    {
        await _profileFiles.WaitAsync();
        try
        {
            if (!File.Exists(path)) return null;
            var document = JsonNode.Parse(await File.ReadAllTextAsync(path),
                new JsonNodeOptions { PropertyNameCaseInsensitive = true })!.AsObject();
            var profile = document.Deserialize<QuasarConfigProfile>(JsonOptions)!;
            if (QuasarClusterProfileRules.EnsureRequiredMod(profile))
            {
                var mods = (document["mods"] ??= new JsonArray()).AsArray();
                mods.Add(JsonSerializer.SerializeToNode(profile.Mods[^1], JsonOptions));
                try
                {
                    await AtomicFileWriter.WritePrivateTextAsync(path, document.ToJsonString(JsonOptions));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(error, "Required MagnetarMod is active in the profile but could not be restored to {Path}.", path);
                }
            }
            return profile;
        }
        finally { _profileFiles.Release(); }
    }

    private async Task SaveProfileAsync(QuasarConfigProfile profile, CancellationToken cancellationToken)
    {
        var path = GetProfilePath(profile.ConfigProfileId);
        var historyDirectory = GetProfileHistoryDirectory(profile.ConfigProfileId);
        var json = JsonSerializer.Serialize(profile, JsonOptions);

        await _profileFiles.WaitAsync(cancellationToken);
        try { await AtomicFileWriter.WritePrivateTextAsync(path, json, cancellationToken).ConfigureAwait(false); }
        finally { _profileFiles.Release(); }

        Directory.CreateDirectory(historyDirectory);
        var historyPath = Path.Combine(historyDirectory, $"{profile.UpdatedAtUtc:yyyyMMddHHmmssfff}.json");
        await AtomicFileWriter.WritePrivateTextAsync(historyPath, json, cancellationToken);

        _logger.LogInformation("Saved Quasar config profile to {Path}", path);
    }

    private async Task ArchiveAndDeleteCurrentProfileAsync(string configProfileId, CancellationToken cancellationToken)
    {
        var currentPath = GetProfilePath(configProfileId);
        if (!File.Exists(currentPath))
            return;

        var historyDirectory = GetProfileHistoryDirectory(configProfileId);
        Directory.CreateDirectory(historyDirectory);

        var deletedContents = await File.ReadAllTextAsync(currentPath, cancellationToken);
        var historyPath = Path.Combine(historyDirectory, $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-deleted.json");
        await AtomicFileWriter.WritePrivateTextAsync(historyPath, deletedContents, cancellationToken);

        File.Delete(currentPath);
        _logger.LogInformation("Deleted active Quasar config profile at {Path}", currentPath);
    }

    private QuasarConfigProfile Normalize(QuasarConfigProfile profile) =>
        Normalize(profile, GetLegacyDevFolderIds(_devFolders?.GetDevFolders() ?? []));

    // Profiles saved by older Quasar releases select a dev folder by its folder name.
    // Map those selections to the dev folder's current id, the one Magnetar exports.
    internal static Dictionary<string, string> GetLegacyDevFolderIds(IReadOnlyList<QuasarDevFolderSelection> devFolders)
    {
        var currentIds = devFolders.Select(devFolder => devFolder.PluginId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return devFolders
            .Where(devFolder => !string.IsNullOrWhiteSpace(devFolder.PluginId) && !currentIds.Contains(devFolder.SourceFolderName))
            .DistinctBy(devFolder => devFolder.SourceFolderName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(devFolder => devFolder.SourceFolderName, devFolder => devFolder.PluginId, StringComparer.OrdinalIgnoreCase);
    }

    internal static QuasarConfigProfile Normalize(QuasarConfigProfile profile, IReadOnlyDictionary<string, string> legacyDevFolderIds)
    {
        profile.ConfigProfileId = string.IsNullOrWhiteSpace(profile.ConfigProfileId)
            ? Guid.NewGuid().ToString("N")
            : profile.ConfigProfileId.Trim();
        profile.SourceWorldTemplateId = profile.SourceWorldTemplateId?.Trim() ?? string.Empty;
        profile.Name = profile.Name?.Trim() ?? string.Empty;
        profile.Description = profile.Description?.Trim() ?? string.Empty;
        profile.RootSettings ??= new QuasarWorldRootSettings();
        profile.SessionSettings ??= new QuasarSessionSettings();
        profile.RootSettings.Administrators = (profile.RootSettings.Administrators ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        profile.RootSettings.Reserved = (profile.RootSettings.Reserved ?? [])
            .Where(value => value > 0)
            .Distinct()
            .OrderBy(value => value)
            .ToList();
        profile.RootSettings.Banned = (profile.RootSettings.Banned ?? [])
            .Where(value => value > 0)
            .Distinct()
            .OrderBy(value => value)
            .ToList();
        profile.Plugins = (profile.Plugins ?? [])
            .Where(plugin => !string.IsNullOrWhiteSpace(plugin.PluginId))
            .Select(plugin => new QuasarPluginSelection
            {
                PluginId = legacyDevFolderIds.GetValueOrDefault(plugin.PluginId.Trim(), plugin.PluginId.Trim()),
                DisplayName = string.IsNullOrWhiteSpace(plugin.DisplayName) ? plugin.PluginId.Trim() : plugin.DisplayName.Trim(),
                SelectedVersion = plugin.SelectedVersion?.Trim() ?? string.Empty,
            })
            .Where(plugin => QuasarPluginCatalogService.IsManualSelectionAllowed(plugin.PluginId))
            .DistinctBy(plugin => plugin.PluginId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(plugin => plugin.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        profile.Mods = (profile.Mods ?? [])
            .Where(mod => mod.WorkshopId > 0)
            .Select(mod => new QuasarModSelection
            {
                WorkshopId = mod.WorkshopId,
                DisplayName = string.IsNullOrWhiteSpace(mod.DisplayName) ? mod.WorkshopId.ToString() : mod.DisplayName.Trim(),
                IsDependency = mod.IsDependency,
            })
            .DistinctBy(mod => mod.WorkshopId)
            .ToList();
        QuasarClusterProfileRules.EnsureRequiredMod(profile);
        profile.ExcludedDependencies = QuasarModDependencyExclusions.Normalize(profile);
        QuasarModDependencyExclusions.RemoveExcludedMods(profile);
        profile.OfferedDefaultPlugins = profile.OfferedDefaultPlugins?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (profile.UpdatedAtUtc == default)
            profile.UpdatedAtUtc = DateTimeOffset.UtcNow;
        return profile;
    }

    private static QuasarConfigProfile Clone(QuasarConfigProfile profile)
    {
        return JsonSerializer.Deserialize<QuasarConfigProfile>(
                   JsonSerializer.Serialize(profile, JsonOptions),
                   JsonOptions)
               ?? new QuasarConfigProfile();
    }

    private void StartWatching()
    {
        _watcher = new ChildFileWatcher(GetProfilesDirectory(), "profile.json", ReloadFromDisk);
    }

    private void ReloadFromDisk()
    {
        List<QuasarConfigProfile> reloaded;
        string snapshot;

        try
        {
            reloaded = LoadProfiles();
            snapshot = CreateSnapshot(reloaded);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed reloading Quasar config profiles from disk.");
            return;
        }

        var changed = false;
        lock (_sync)
        {
            if (!string.Equals(_snapshot, snapshot, StringComparison.Ordinal))
            {
                _profiles = reloaded;
                _snapshot = snapshot;
                changed = true;
            }
        }

        if (!changed)
            return;

        _logger.LogInformation("Reloaded Quasar config profiles from disk after external edit.");
        Changed?.Invoke();
    }

    private string CreateSnapshot(IEnumerable<QuasarConfigProfile> profiles)
    {
        var normalized = profiles
            .Select(profile => Normalize(Clone(profile)))
            .OrderBy(profile => profile.ConfigProfileId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return JsonSerializer.Serialize(normalized, JsonOptions);
    }

    private static string GetProfilesDirectory() =>
        Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ConfigProfiles");

    private static string GetProfileDirectory(string configProfileId) =>
        Path.Combine(GetProfilesDirectory(), configProfileId);

    private static string GetProfilePath(string configProfileId) =>
        Path.Combine(GetProfileDirectory(configProfileId), "profile.json");

    private static string GetProfileHistoryDirectory(string configProfileId) =>
        Path.Combine(GetProfileDirectory(configProfileId), "History");

    /// <summary>
    /// Derives a folder/identifier slug from the profile name, appending a "-N" suffix
    /// when needed so it does not collide with an existing profile (in memory or on disk).
    /// </summary>
    private string GenerateUniqueProfileId(string name) =>
        IdentifierSlug.CreateUnique(name, "config", ProfileIdExists);

    private bool ProfileIdExists(string candidate)
    {
        lock (_sync)
        {
            if (_profiles.Any(profile =>
                    string.Equals(profile.ConfigProfileId, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return Directory.Exists(GetProfileDirectory(candidate));
    }
}
