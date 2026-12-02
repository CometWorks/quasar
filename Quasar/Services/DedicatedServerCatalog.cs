using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Magnetar.Protocol.Runtime;
using Quasar.Models;
using Quasar.Services.Backup;

namespace Quasar.Services;

public sealed class DedicatedServerCatalog : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private static readonly Regex UniqueNameRegex = new("^[a-zA-Z0-9_-]+$", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ILogger<DedicatedServerCatalog> _logger;
    private readonly ServerRestoreCoordinator? _maintenance;
    private readonly Players.PlayerAccessCatalog? _playerAccess;
    private List<DedicatedServerDefinition> _servers;
    private string _snapshot;
    private ChildFileWatcher? _watcher;

    public DedicatedServerCatalog(ILogger<DedicatedServerCatalog> logger, ServerRestoreCoordinator? maintenance = null,
        Players.PlayerAccessCatalog? playerAccess = null)
    {
        _logger = logger;
        _maintenance = maintenance;
        _playerAccess = playerAccess;
        _servers = LoadServers();
        _snapshot = CreateSnapshot(_servers);
        StartWatching();
    }

    public event Action? Changed;

    public void Dispose()
    {
        _watcher?.Dispose();
    }

    public IReadOnlyList<DedicatedServerDefinition> GetServers()
    {
        lock (_sync)
        {
            return _servers
                .Select(server => server.Clone())
                .OrderBy(server => server.UniqueName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public DedicatedServerDefinition? GetServer(string uniqueName)
    {
        if (string.IsNullOrWhiteSpace(uniqueName))
            return null;

        lock (_sync)
        {
            return _servers
                .Where(server => string.Equals(server.UniqueName, uniqueName, StringComparison.OrdinalIgnoreCase))
                .Select(server => server.Clone())
                .FirstOrDefault();
        }
    }

    public async Task UpsertAsync(DedicatedServerDefinition definition, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try { await UpsertCoreAsync(definition, cancellationToken); }
        finally { _writeGate.Release(); }
    }

    // Keep a dashboard edit bound to the definition the operator actually reviewed.
    internal async Task SaveEditorAsync(DedicatedServerDefinition draft, string source, DateTimeOffset? expectedRevision,
        bool clone, Action<DedicatedServerDefinition?> validateAndPrepare, Action rollback, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var original = string.IsNullOrWhiteSpace(source) ? null : GetServer(source);
            if (source.Length > 0 && (original is null || original.UpdatedAtUtc != expectedRevision))
                throw new InvalidOperationException("The source server changed. Reopen its editor and try again.");
            if (original is not null)
            {
                var persisted = LoadServerDefinition(MagnetarPaths.GetQuasarServerDefinitionPath(source));
                if (persisted is null || JsonSerializer.Serialize(Normalize(persisted), JsonOptions) != JsonSerializer.Serialize(original, JsonOptions))
                    throw new InvalidOperationException("The source server changed on disk. Reopen its editor and try again.");
            }
            bool creating = original is null || clone;
            if (creating && (GetServer(draft.UniqueName) is not null || File.Exists(MagnetarPaths.GetQuasarServerDefinitionPath(draft.UniqueName))))
                throw new InvalidOperationException("That server identifier is already in use.");
            ThrowIfPortInUse(draft.ServerPort, creating ? null : source);
            if (!creating && original!.UniqueName.Equals(draft.UniqueName, StringComparison.OrdinalIgnoreCase))
                draft.UniqueName = original.UniqueName;
            draft.OriginalUniqueName = creating ? "" : original!.UniqueName;
            draft.GoalState = creating ? DedicatedServerGoalState.Off : original!.GoalState;
            try
            {
                validateAndPrepare(original);
                await UpsertCoreAsync(draft, token);
            }
            catch { rollback(); throw; }
        }
        finally { _writeGate.Release(); }
    }

    private async Task UpsertCoreAsync(DedicatedServerDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);

        RefuseImportMutation(definition.UniqueName);
        RefuseImportMutation(definition.OriginalUniqueName);
        var normalized = Normalize(definition.Clone());
        if (string.IsNullOrWhiteSpace(normalized.WorldSaveName))
            throw new InvalidOperationException("World save required.");
        if (normalized.ServerPort is < 1 or > 65535)
            throw new InvalidOperationException("Port must be between 1 and 65535.");

        // A new server has no OriginalUniqueName yet (every saved server carries one). For a
        // new server previousUniqueName stays equal to its own name so PrepareStorageForSave
        // remains a no-op rather than trying to move a "previous" directory that never existed.
        var isNew = string.IsNullOrWhiteSpace(definition.OriginalUniqueName);
        var previousUniqueName = isNew
            ? normalized.UniqueName
            : normalized.OriginalUniqueName;

        lock (_sync)
        {
            // For a new server, excluding the "previous" name (which equals its own) would hide
            // a real collision, so check existence directly. For an edit/rename, exclude the
            // server's own previous name.
            var collides = isNew
                ? _servers.Any(server =>
                    string.Equals(server.UniqueName, normalized.UniqueName, StringComparison.OrdinalIgnoreCase))
                : _servers.Any(server =>
                    string.Equals(server.UniqueName, normalized.UniqueName, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(server.UniqueName, previousUniqueName, StringComparison.OrdinalIgnoreCase));

            if (collides)
            {
                // A brand-new server auto-bumps to a free slug; an explicit rename onto an
                // existing server's name stays an error so we never clobber another server.
                if (isNew)
                {
                    normalized.UniqueName = GenerateUniqueServerName(normalized.UniqueName);
                    normalized.OriginalUniqueName = normalized.UniqueName;
                    previousUniqueName = normalized.UniqueName;
                }
                else
                {
                    throw new InvalidOperationException($"A server named '{normalized.UniqueName}' already exists.");
                }
            }
        }

        _playerAccess?.EnsureServerIdentityChangeAllowed(previousUniqueName, normalized.UniqueName);
        bool moved = PrepareStorageForSave(normalized, previousUniqueName);
        try { await SaveServerAsync(normalized, cancellationToken); }
        catch when (moved)
        {
            Directory.Move(MagnetarPaths.GetQuasarServerDirectory(normalized.UniqueName), MagnetarPaths.GetQuasarServerDirectory(previousUniqueName));
            throw;
        }
        ReloadFromDisk();
    }

    private void RefuseImportMutation(string uniqueName)
    {
        if (_maintenance?.IsWorldImportInProgress(uniqueName) == true)
            throw new InvalidOperationException("A world import is in progress. Wait before editing or starting this server.");
    }

    internal async Task<DedicatedServerDefinition> ActivateImportedWorldAsync(
        DedicatedServerDefinition expected, string saveName, string profileId, Action publishWorld, CancellationToken token)
    {
        WorldSaveFiles.ValidateSaveName(saveName);
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetServer(expected.UniqueName)
                ?? throw new InvalidOperationException("The target server no longer exists.");
            string path = MagnetarPaths.GetQuasarServerDefinitionPath(expected.UniqueName);
            var disk = Normalize(JsonSerializer.Deserialize<DedicatedServerDefinition>(await File.ReadAllTextAsync(path, token), JsonOptions)
                ?? throw new InvalidOperationException("The target server definition is invalid."));
            string expectedJson = JsonSerializer.Serialize(expected, JsonOptions);
            if (JsonSerializer.Serialize(current, JsonOptions) != expectedJson || JsonSerializer.Serialize(disk, JsonOptions) != expectedJson
                || current.GoalState != DedicatedServerGoalState.Off)
                throw new InvalidOperationException("The server changed during import. Reopen Import world and try again.");
            if (_maintenance?.IsWorldImportInProgress(expected.UniqueName) != true)
                throw new InvalidOperationException("World import does not hold the server maintenance slot.");
            // Claim the destination while holding the same write gate for every server.
            // This also serializes imports to custom saves paths shared by several servers.
            token.ThrowIfCancellationRequested();
            publishWorld();
            current.WorldSaveName = saveName;
            current.WorldTemplateId = string.Empty;
            current.ConfigProfileId = profileId;
            current.AutoStart = false;
            current.UpdatedAtUtc = DateTimeOffset.UtcNow;
            string json = JsonSerializer.Serialize(current, JsonOptions);
            // History precedes publication so a later history failure cannot roll back a selected world.
            string history = Path.Combine(MagnetarPaths.GetQuasarServerHistoryDirectory(current.UniqueName),
                $"{current.UpdatedAtUtc:yyyyMMddHHmmssfff}.json");
            await AtomicFileWriter.WriteTextAsync(history, json, token);
            await AtomicFileWriter.WriteTextAsync(path, json, token);
            lock (_sync)
            {
                int index = _servers.FindIndex(server => string.Equals(server.UniqueName, current.UniqueName, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) _servers[index] = current.Clone();
                _snapshot = CreateSnapshot(_servers);
            }
            // Publication succeeded. A UI event failure must never delete the selected save.
            try { Changed?.Invoke(); }
            catch (Exception exception) { _logger.LogWarning(exception, "World import notification failed for {Server}", current.UniqueName); }
            return current.Clone();
        }
        finally { _writeGate.Release(); }
    }

    public async Task SetGoalStateAsync(
        string uniqueName,
        DedicatedServerGoalState goalState,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var definition = GetServer(uniqueName)
                ?? throw new InvalidOperationException($"Unknown Quasar server '{uniqueName}'.");
            definition.GoalState = goalState;
            definition.AutoStart = goalState == DedicatedServerGoalState.On;
            await UpsertCoreAsync(definition, cancellationToken);
        }
        finally { _writeGate.Release(); }
    }

    public Task DeleteAsync(string uniqueName, CancellationToken cancellationToken = default) =>
        DeleteAsync(uniqueName, null, null, cancellationToken);

    internal async Task DeleteAsync(string uniqueName, DateTimeOffset? expectedRevision,
        Func<DedicatedServerDefinition,bool>? canDelete, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(uniqueName)) return;
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            RefuseImportMutation(uniqueName);
            var current = GetServer(uniqueName);
            if (expectedRevision is not null && (current?.UpdatedAtUtc != expectedRevision || !canDelete!(current!)))
                throw new InvalidOperationException("The server changed or is running. Refresh and confirm deletion again.");
            if (current is null) return;
            await ArchiveAndDeleteCurrentDefinitionAsync(uniqueName, cancellationToken);
            ReloadFromDisk();
        }
        finally { _writeGate.Release(); }
    }

    /// <summary>
    /// Prepares a new, stopped server in exclusively owned storage and publishes its
    /// definition only after preparation succeeds. Unlike Upsert, the chosen name is exact.
    /// The callback must not call catalog mutation methods while the write gate is held.
    /// </summary>
    internal async Task<DedicatedServerDefinition> CreateExactAsync(
        DedicatedServerDefinition definition,
        Func<DedicatedServerDefinition, CancellationToken, Task> prepare,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(prepare);
        var normalized = Normalize(definition.Clone());
        normalized.GoalState = DedicatedServerGoalState.Off;
        normalized.AutoStart = false;
        normalized.OriginalUniqueName = normalized.UniqueName;
        if (string.IsNullOrWhiteSpace(normalized.WorldSaveName))
            throw new InvalidOperationException("World save required.");
        var paths = DedicatedServerPathResolver.Resolve(normalized);
        foreach (var path in new[] { paths.DedicatedServerAppDataPath, paths.MagnetarAppDataPath, paths.WorldSavePath, paths.ConfigFilePath })
            if (!DedicatedServerPathResolver.IsPathWithinRoot(path, paths.ServerRoot)
                || DedicatedServerPathResolver.PathsEqual(path, paths.ServerRoot))
                throw new InvalidOperationException("New server data must be inside its own server directory.");

        await _writeGate.WaitAsync(cancellationToken);
        string? reservation = null;
        bool ownsDirectory = false;
        bool published = false;
        try
        {
            if (ServerNameExists(normalized.UniqueName) || File.Exists(paths.ServerRoot))
                throw new InvalidOperationException($"A server or directory named '{normalized.UniqueName}' already exists.");
            ThrowIfPortInUse(normalized.ServerPort);
            Directory.CreateDirectory(Path.GetDirectoryName(paths.ServerRoot)!);
            reservation = Path.Combine(Path.GetDirectoryName(paths.ServerRoot)!, ".create-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(reservation);
            // Move claims the exact destination without accepting an existing directory.
            Directory.Move(reservation, paths.ServerRoot);
            ownsDirectory = true;
            await prepare(normalized.Clone(), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            normalized.UpdatedAtUtc = DateTimeOffset.UtcNow;
            string json = JsonSerializer.Serialize(normalized, JsonOptions);
            string history = Path.Combine(MagnetarPaths.GetQuasarServerHistoryDirectory(normalized.UniqueName),
                $"{normalized.UpdatedAtUtc:yyyyMMddHHmmssfff}.json");
            await AtomicFileWriter.WriteTextAsync(history, json, cancellationToken);
            await AtomicFileWriter.WriteTextAsync(MagnetarPaths.GetQuasarServerDefinitionPath(normalized.UniqueName), json, cancellationToken);
            published = true;
            ReloadFromDisk();
            return normalized.Clone();
        }
        finally
        {
            try
            {
                if (!published && ownsDirectory && Directory.Exists(paths.ServerRoot)) Directory.Delete(paths.ServerRoot, true);
                if (reservation is not null && Directory.Exists(reservation)) Directory.Delete(reservation, true);
            }
            finally { _writeGate.Release(); }
        }
    }

    private List<DedicatedServerDefinition> LoadServers()
    {
        try
        {
            var serversDirectory = MagnetarPaths.GetQuasarServersDirectory();
            if (Directory.Exists(serversDirectory))
            {
                var serverPaths = ChildFileWatcher.FindFiles(serversDirectory, "server.json");

                if (serverPaths.Count > 0)
                {
                    return serverPaths
                        .Select(LoadServerDefinition)
                        .Where(server => server is not null)
                        .Select(server => Normalize(server!))
                        .ToList();
                }
            }

            return new List<DedicatedServerDefinition>();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to load Quasar server catalog.");
            return new List<DedicatedServerDefinition>();
        }
    }

    private DedicatedServerDefinition? LoadServerDefinition(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            var definition = JsonSerializer.Deserialize<DedicatedServerDefinition>(json, JsonOptions);
            if (definition is null)
                return null;

            return definition;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to load Quasar server definition from {Path}", path);
            return null;
        }
    }

    private async Task SaveServerAsync(DedicatedServerDefinition definition, CancellationToken cancellationToken)
    {
        definition.UpdatedAtUtc = DateTimeOffset.UtcNow;
        definition.OriginalUniqueName = definition.UniqueName;

        var path = MagnetarPaths.GetQuasarServerDefinitionPath(definition.UniqueName);
        var historyDirectory = MagnetarPaths.GetQuasarServerHistoryDirectory(definition.UniqueName);
        var json = JsonSerializer.Serialize(definition, JsonOptions);

        Directory.CreateDirectory(historyDirectory);
        var historyPath = Path.Combine(historyDirectory, $"{definition.UpdatedAtUtc:yyyyMMddHHmmssfff}.json");
        await AtomicFileWriter.WriteTextAsync(historyPath, json, cancellationToken);
        await AtomicFileWriter.WriteTextAsync(path, json, cancellationToken);

        _logger.LogInformation("Saved Quasar server definition to {Path}", path);
    }

    private async Task ArchiveAndDeleteCurrentDefinitionAsync(string uniqueName, CancellationToken cancellationToken)
    {
        var currentPath = MagnetarPaths.GetQuasarServerDefinitionPath(uniqueName);
        if (!File.Exists(currentPath))
            return;

        var historyDirectory = MagnetarPaths.GetQuasarServerHistoryDirectory(uniqueName);
        Directory.CreateDirectory(historyDirectory);

        var deletedContents = await File.ReadAllTextAsync(currentPath, cancellationToken);
        var historyPath = Path.Combine(historyDirectory, $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-deleted.json");
        await AtomicFileWriter.WriteTextAsync(historyPath, deletedContents, cancellationToken);

        File.Delete(currentPath);
        _logger.LogInformation("Deleted active Quasar server definition at {Path}", currentPath);
    }

    internal static DedicatedServerDefinition Normalize(DedicatedServerDefinition server)
    {
        server.UniqueName = server.UniqueName?.Trim() ?? string.Empty;
        ValidateUniqueName(server.UniqueName);
        server.DisplayName = NormalizeDisplayName(server.DisplayName, server.UniqueName);
        server.InGameServerName = NormalizeOptionalName(server.InGameServerName);
        server.InGameWorldName = NormalizeOptionalName(server.InGameWorldName);
        server.OriginalUniqueName = string.IsNullOrWhiteSpace(server.OriginalUniqueName)
            ? server.UniqueName
            : server.OriginalUniqueName.Trim();
        server.ExecutablePath = server.ExecutablePath?.Trim() ?? string.Empty;
        server.WorkingDirectory = server.WorkingDirectory?.Trim() ?? string.Empty;
        server.DedicatedServerAppDataPath = server.DedicatedServerAppDataPath?.Trim() ?? string.Empty;
        server.MagnetarAppDataPath = server.MagnetarAppDataPath?.Trim() ?? string.Empty;
        server.WorldPath = server.WorldPath?.Trim() ?? string.Empty;
        server.WorldSaveName = NormalizeWorldSaveName(server.WorldSaveName);
        server.ConfigFilePath = server.ConfigFilePath?.Trim() ?? string.Empty;
        server.ConfigProfileId = server.ConfigProfileId?.Trim() ?? string.Empty;
        server.WorldTemplateId = server.WorldTemplateId?.Trim() ?? string.Empty;
        server.LaunchArguments = server.LaunchArguments?.Trim() ?? string.Empty;
        server.AgentProfilerMode = NormalizeProfilerMode(server.AgentProfilerMode);
        server.DsLogFilesToKeep = server.DsLogFilesToKeep < DedicatedServerDefinition.MinimumDsLogFilesToKeep
            ? DedicatedServerDefinition.DefaultDsLogFilesToKeep
            : Math.Min(server.DsLogFilesToKeep, DedicatedServerDefinition.MaximumDsLogFilesToKeep);
        if (server.LogMaxAgeDays < 0)
            server.LogMaxAgeDays = DedicatedServerDefinition.DefaultLogMaxAgeDays;
        if (server.LogMaxSizeMB < 0)
            server.LogMaxSizeMB = DedicatedServerDefinition.DefaultLogMaxSizeMB;
        server.AutoStart = server.GoalState == DedicatedServerGoalState.On || server.AutoStart;
        server.GoalState = server.AutoStart ? DedicatedServerGoalState.On : DedicatedServerGoalState.Off;
        var legacyStartupPolicy = server.AgentStartupHardLimitSeconds < 1;
        if (legacyStartupPolicy &&
            server.AgentStartupGraceSeconds == DedicatedServerDefinition.LegacyAgentStartupGraceSeconds)
        {
            server.AgentStartupGraceSeconds = DedicatedServerDefinition.DefaultAgentStartupGraceSeconds;
        }
        if (server.AgentStartupGraceSeconds < 0)
            server.AgentStartupGraceSeconds = 0;
        if (legacyStartupPolicy)
            server.AgentStartupHardLimitSeconds = DedicatedServerDefinition.DefaultAgentStartupHardLimitSeconds;
        server.AgentStartupHardLimitSeconds = Math.Max(
            server.AgentStartupGraceSeconds,
            server.AgentStartupHardLimitSeconds);
        if (server.AgentAttachRetryAttempts < 1)
            server.AgentAttachRetryAttempts = DedicatedServerDefinition.DefaultAgentAttachRetryAttempts;
        if (server.AgentAttachRetryDelaySeconds < 0)
            server.AgentAttachRetryDelaySeconds = DedicatedServerDefinition.DefaultAgentAttachRetryDelaySeconds;
        if (server.AgentHeartbeatTimeoutSeconds < 1)
            server.AgentHeartbeatTimeoutSeconds = 1;
        if (server.SimulationProgressWindowSeconds < 1)
            server.SimulationProgressWindowSeconds = 1;
        if (server.MinimumSimulationProgressScore < 0f)
            server.MinimumSimulationProgressScore = 0f;
        else if (server.MinimumSimulationProgressScore > 1f)
            server.MinimumSimulationProgressScore = 1f;
        if (server.WarnAfterUptimeHours < 0)
            server.WarnAfterUptimeHours = 0;
        if (server.RecycleAfterUptimeHours < 0)
            server.RecycleAfterUptimeHours = 0;
        if (server.RestartDelaySeconds < 0)
            server.RestartDelaySeconds = 0;
        if (server.MaxRestartAttempts < 1)
            server.MaxRestartAttempts = DedicatedServerDefinition.DefaultMaxRestartAttempts;
        server.DailyRestartTimeLocal = server.DailyRestartTimeLocal?.Trim() ?? string.Empty;
        server.MaximumUptime = server.MaximumUptime?.Trim() ?? string.Empty;
        if (!Enum.IsDefined(server.StartupProcessPriority))
            server.StartupProcessPriority = DedicatedServerProcessPriority.BelowNormal;
        if (!Enum.IsDefined(server.ReadyProcessPriority))
            server.ReadyProcessPriority = DedicatedServerProcessPriority.Normal;
        // Re-store the canonical form of a valid affinity; drop anything invalid (or with
        // fewer than the required cores) back to "no affinity" so a bad persisted value can
        // never wedge process startup.
        server.CpuAffinity = CpuAffinitySpec.TryParse(server.CpuAffinity, Environment.ProcessorCount, out var affinityCores, out _)
            ? CpuAffinitySpec.Format(affinityCores)
            : string.Empty;
        if (server.UpdatedAtUtc == default)
            server.UpdatedAtUtc = DateTimeOffset.UtcNow;
        DedicatedServerPathResolver.CanonicalizeForStorage(server);
        return server;
    }


    public static string NormalizeProfilerMode(string? value)
    {
        return (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "off" or "disabled" or "none" => "Off",
            "safe" or "safecontinuous" or "method" or "methodcontinuous" => "SafeContinuous",
            "deep" or "deepcontinuous" or "callsite" or "callsitecontinuous" => "DeepContinuous",
            _ => "SafeContinuous",
        };
    }

    private static string NormalizeDisplayName(string? displayName, string uniqueName)
    {
        var normalized = WhitespaceRegex.Replace(displayName?.Trim() ?? string.Empty, " ");
        return string.IsNullOrWhiteSpace(normalized) ? uniqueName : normalized;
    }

    private static string NormalizeOptionalName(string? value) =>
        WhitespaceRegex.Replace(value?.Trim() ?? string.Empty, " ");

    private static string NormalizeWorldSaveName(string? value)
    {
        var normalized = WhitespaceRegex.Replace(value?.Trim() ?? string.Empty, " ");
        if (string.IsNullOrWhiteSpace(normalized))
            return string.Empty;

        return IsValidWorldSaveName(normalized) ? normalized : string.Empty;
    }

    private static bool IsValidWorldSaveName(string value)
    {
        if (Path.IsPathRooted(value) ||
            value.Contains(Path.DirectorySeparatorChar) ||
            value.Contains(Path.AltDirectorySeparatorChar))
        {
            return false;
        }

        return value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    /// <summary>
    /// Derives a unique-name slug from the supplied text, appending a "-N" suffix when
    /// needed so it does not collide with an existing server (in memory or on disk).
    /// </summary>
    public string GenerateUniqueServerName(string name) =>
        IdentifierSlug.CreateUnique(name, "server", ServerNameExists);

    private void ThrowIfPortInUse(int port, string? exceptServer = null)
    {
        lock (_sync)
        {
            if (_servers.Any(s => s.ServerPort == port && !s.UniqueName.Equals(exceptServer, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("That server port is already in use.");
        }
    }

    private bool ServerNameExists(string candidate)
    {
        lock (_sync)
        {
            if (_servers.Any(server =>
                    string.Equals(server.UniqueName, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return Directory.Exists(MagnetarPaths.GetQuasarServerDirectory(candidate));
    }

    private static void ValidateUniqueName(string uniqueName)
    {
        if (string.IsNullOrWhiteSpace(uniqueName))
            throw new InvalidOperationException("Unique name required.");

        var trimmed = uniqueName.Trim();
        if (!UniqueNameRegex.IsMatch(trimmed))
            throw new InvalidOperationException("Unique name must match ^[a-zA-Z0-9_-]+$.");
    }

    private static bool PrepareStorageForSave(DedicatedServerDefinition definition, string previousUniqueName)
    {
        if (string.Equals(previousUniqueName, definition.UniqueName, StringComparison.OrdinalIgnoreCase))
            return false;

        var previousRoot = MagnetarPaths.GetQuasarServerDirectory(previousUniqueName);
        var currentRoot = MagnetarPaths.GetQuasarServerDirectory(definition.UniqueName);

        definition.DedicatedServerAppDataPath = RewriteManagedPath(definition.DedicatedServerAppDataPath, previousRoot, currentRoot);
        definition.MagnetarAppDataPath = RewriteManagedPath(definition.MagnetarAppDataPath, previousRoot, currentRoot);
        definition.WorldPath = RewriteManagedPath(definition.WorldPath, previousRoot, currentRoot);
        definition.ConfigFilePath = RewriteManagedPath(definition.ConfigFilePath, previousRoot, currentRoot);
        DedicatedServerPathResolver.CanonicalizeForStorage(definition);

        if (!Directory.Exists(previousRoot))
            return false;

        if (Directory.Exists(currentRoot))
            throw new InvalidOperationException($"Cannot rename server to '{definition.UniqueName}' because the target directory already exists.");

        Directory.CreateDirectory(Path.GetDirectoryName(currentRoot)!);
        Directory.Move(previousRoot, currentRoot);
        return true;
    }

    private static string RewriteManagedPath(string path, string previousRoot, string currentRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        var fullPath = DedicatedServerPathResolver.ResolvePath(path, previousRoot);
        var fullPreviousRoot = Path.GetFullPath(previousRoot);
        if (!DedicatedServerPathResolver.IsPathWithinRoot(fullPath, fullPreviousRoot))
            return path;

        var relative = Path.GetRelativePath(fullPreviousRoot, fullPath);
        return DedicatedServerPathResolver.ToStoredPath(Path.Combine(currentRoot, relative), null);
    }

    private void StartWatching()
    {
        _watcher = new ChildFileWatcher(MagnetarPaths.GetQuasarServersDirectory(), "server.json", ReloadFromDisk);
    }

    private void ReloadFromDisk()
    {
        List<DedicatedServerDefinition> reloaded;
        string snapshot;

        try
        {
            reloaded = LoadServers();
            snapshot = CreateSnapshot(reloaded);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed reloading Quasar server catalog from disk.");
            return;
        }

        var changed = false;
        lock (_sync)
        {
            if (!string.Equals(_snapshot, snapshot, StringComparison.Ordinal))
            {
                _servers = reloaded;
                _snapshot = snapshot;
                changed = true;
            }
        }

        if (!changed)
            return;

        _logger.LogInformation("Reloaded Quasar server catalog from disk after external edit.");
        // The definition is durable. An observer failure must not roll back a published world.
        try { Changed?.Invoke(); }
        catch (Exception error) { _logger.LogWarning(error, "Server catalog change notification failed."); }
    }

    private static string CreateSnapshot(IEnumerable<DedicatedServerDefinition> servers)
    {
        var normalized = servers
            .Select(server => Normalize(server.Clone()))
            .OrderBy(server => server.UniqueName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return JsonSerializer.Serialize(normalized, JsonOptions);
    }

}
