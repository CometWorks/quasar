using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Magnetar.Protocol.Runtime;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;

namespace Quasar.Services.PluginSdk;

/// <summary>
/// Caches the plugin configurations reported by connected agents and routes
/// edits back to them. Mirrors the Discord catalog/service pattern: a hosted
/// service that subscribes to <see cref="AgentRegistry"/> changes, holds state
/// keyed by agent id, and raises <see cref="Changed"/> for Blazor reactivity.
/// </summary>
public sealed class PluginConfigService : IHostedService
{
    private readonly AgentRegistry _registry;
    private readonly ILogger<PluginConfigService> _logger;
    private readonly string _snapshotDirectory;
    private readonly string _editsDirectory;
    private readonly Func<string, IReadOnlyCollection<string>> _selectedPlugins;
    private readonly object _sync = new();
    private readonly Dictionary<string, (string ConnectionId, string RunId, List<PluginConfigData> Plugins)> _byAgent = new(StringComparer.OrdinalIgnoreCase);
    // Read on every poll of the Plugins page; only this service writes the files.
    private readonly Dictionary<string, LastKnownPluginConfigSnapshot?> _stored = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ServerPluginConfigEdits> _edits = new(StringComparer.OrdinalIgnoreCase);
    // Pending edits sent on a connection, so one is not sent again with every snapshot.
    private readonly HashSet<(string ConnectionId, string Revision)> _sent = [];
    private readonly Dictionary<string, (string ConnectionId, TaskCompletionSource<PluginConfigUpdateResult> Result)> _waiting = new(StringComparer.Ordinal);

    public PluginConfigService(AgentRegistry registry, ILogger<PluginConfigService> logger,
        DedicatedServerCatalog? servers = null, QuasarConfigProfileCatalog? profiles = null)
        : this(registry, logger, Path.Combine(MagnetarPaths.GetQuasarDirectory(), "PluginConfigSnapshots"),
            server => servers?.GetServer(server) is { } definition && profiles?.GetProfile(definition.ConfigProfileId) is { } profile
                ? profile.Plugins.Select(plugin => plugin.PluginId).ToArray() : []) { }

    internal PluginConfigService(AgentRegistry registry, ILogger<PluginConfigService> logger, string snapshotDirectory,
        Func<string, IReadOnlyCollection<string>>? selectedPlugins = null)
    {
        _registry = registry;
        _logger = logger;
        _snapshotDirectory = snapshotDirectory;
        _editsDirectory = Path.Combine(snapshotDirectory, "Edits");
        _selectedPlugins = selectedPlugins ?? (_ => []);
    }

    public event Action? Changed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _registry.Changed += HandleRegistryChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _registry.Changed -= HandleRegistryChanged;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Records the configs reported by an agent. Called from the agent
    /// WebSocket handler when a <c>plugin-config-snapshot</c> arrives.
    /// </summary>
    public void IngestSnapshot(PluginConfigSnapshot snapshot, string connectionId)
    {
        if (snapshot is null || !_registry.IsCurrentConnection(snapshot.AgentId, connectionId))
            return;

        // Resolved outside the lock: it reads other catalogs.
        bool standalone = _registry.TryGetUniqueName(connectionId, out var server);
        var selected = standalone && snapshot.Complete == true ? _selectedPlugins(server) : [];
        List<PluginConfigUpdateRequest> updates = [];

        lock (_sync)
        {
            // Recheck after acquiring the cache lock: queued messages from replaced
            // connections must not overwrite a newer snapshot.
            if (!_registry.IsCurrentConnection(snapshot.AgentId, connectionId)) return;
            var plugins = (snapshot.Plugins ?? []).Select(Clone).ToList();
            string run = snapshot.RunId ?? string.Empty;
            _byAgent[snapshot.AgentId] = (connectionId, run, plugins);
            if (standalone)
            {
                var stored = new LastKnownPluginConfigSnapshot(server, snapshot.AgentId, DateTimeOffset.UtcNow,
                    [.. plugins, .. MissingButStored(server, plugins, snapshot.Complete, selected)]);
                _stored[server] = stored;
                try { Write(SnapshotPath(server), stored); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Config values can contain credentials; never include payloads or exception details.
                    _logger.LogWarning("Could not preserve plugin configuration snapshot for conversion.");
                }
                // Before that a plugin may still report settings it has not loaded from its file yet.
                if (run.Length != 0 && snapshot.Complete == true) updates = PreparePending(server, connectionId, run, plugins);
            }
        }

        _logger.LogDebug("Ingested {Count} plugin config(s) from agent {AgentId}.",
            snapshot.Plugins?.Count ?? 0, snapshot.AgentId);

        NotifyChanged();
        foreach (var update in updates) _ = SendPendingAsync(snapshot.AgentId, connectionId, update);
    }

    // Plugins of the stored snapshot to keep although this one lacks them: all of them while plugins are
    // still initializing, later those the profile selects. Their settings may be why they did not load.
    private PluginConfigData[] MissingButStored(string server, List<PluginConfigData> reported, bool? complete, IReadOnlyCollection<string> selected) =>
        complete is null ? [] : (Stored(server)?.Plugins ?? [])
            .Where(old => !reported.Any(plugin => SameId(plugin.PluginId, old.PluginId))
                && (complete == false || selected.Contains(old.PluginId, StringComparer.OrdinalIgnoreCase)))
            .ToArray();

    private static bool SameId(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>All configurable plugins for the given agent (empty if unknown).</summary>
    public IReadOnlyList<PluginConfigData> GetConfigsForAgent(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            return Array.Empty<PluginConfigData>();

        lock (_sync)
        {
            return _byAgent.TryGetValue(agentId, out var item) && _registry.IsCurrentConnection(agentId, item.ConnectionId)
                ? item.Plugins.Select(Clone).ToList()
                : Array.Empty<PluginConfigData>();
        }
    }

    /// <summary>Returns true when the given agent has reported at least one configurable plugin.</summary>
    public bool HasConfigs(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            return false;

        lock (_sync)
        {
            return _byAgent.TryGetValue(agentId, out var item) && _registry.IsCurrentConnection(agentId, item.ConnectionId) && item.Plugins.Count > 0;
        }
    }

    private static readonly TimeSpan UpdateTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Sends a new values document for a plugin back to its agent and waits until the plugin has
    /// taken it. An older agent gives no answer, so for it this returns after sending.</summary>
    public async Task UpdatePluginConfigAsync(
        string agentId,
        string pluginId,
        string valuesJson,
        string connectionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(pluginId))
            return;

        var request = new PluginConfigUpdateRequest
        {
            RequestId = Guid.NewGuid().ToString("N"),
            PluginId = pluginId,
            ValuesJson = valuesJson ?? string.Empty,
        };
        var result = new TaskCompletionSource<PluginConfigUpdateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool answers;
        lock (_sync)
        {
            answers = _byAgent.TryGetValue(agentId, out var agent) && agent.ConnectionId == connectionId && agent.RunId.Length != 0;
            if (answers) _waiting[request.RequestId] = (connectionId, result);
        }

        try
        {
            await SendUpdateAsync(agentId, connectionId, request, cancellationToken);
            if (!answers) return;
            var answer = await result.Task.WaitAsync(UpdateTimeout, cancellationToken);
            if (!answer.Success) throw new InvalidOperationException(answer.Message);
        }
        finally
        {
            lock (_sync) _waiting.Remove(request.RequestId);
        }
    }

    private Task SendUpdateAsync(string agentId, string connectionId, PluginConfigUpdateRequest request, CancellationToken token) =>
        _registry.SendToAgentAsync(agentId, new AgentWireMessage
        {
            Kind = WireMessageKind.PluginConfigUpdate,
            PluginConfigUpdateRequest = request,
        }, token, expectedConnectionId: connectionId);

    /// <summary>Records an agent's answer to a live update or a pending edit.</summary>
    public void IngestUpdateResult(PluginConfigUpdateResult result, string connectionId)
    {
        if (result is null || string.IsNullOrEmpty(result.RequestId)) return;
        bool changed = false;
        lock (_sync)
        {
            if (_waiting.TryGetValue(result.RequestId, out var waiting) && waiting.ConnectionId == connectionId)
                waiting.Result.TrySetResult(result);
            if (_registry.TryGetUniqueName(connectionId, out var server)
                && Edits(server).Pending.FirstOrDefault(p => p.Revision == result.RequestId) is { } pending)
            {
                try
                {
                    if (result.Success) Settle(server, PluginConfigEdits.Settle(pending, DateTimeOffset.UtcNow));
                    else
                    {
                        _logger.LogWarning("Plugin {PluginId} on server {Server} refused the settings saved while it was stopped: {Reason}",
                            pending.PluginId, server, result.Message);
                        Replace(server, pending with { Error = result.Message });
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Still pending; the next connection asks for the result again.
                    _logger.LogWarning("Could not record the result of the plugin settings saved for server {Server}.", server);
                }
                changed = true;
            }
        }
        if (changed) NotifyChanged();
    }

    // ---- Edits of a stopped server -----------------------------------------------------------------

    /// <summary>Plugins of the server's last run that can be edited while it is stopped.</summary>
    internal (DateTimeOffset? CapturedAtUtc, PluginConfigData[] Plugins) GetStored(string server)
    {
        lock (_sync)
        {
            var stored = Stored(server);
            // The profile owns the command aliases and writes them at every start.
            return (stored?.CapturedAtUtc, (stored?.Plugins ?? [])
                .Where(plugin => !plugin.ReadOnly && plugin.ConfigType != QuasarCommandAliases.ConfigType).Select(Clone).ToArray());
        }
    }

    internal ServerPluginConfigEdits GetEdits(string server)
    {
        lock (_sync) return Edits(server);
    }

    /// <summary>The stored configuration with pending options, and the revision a save must name.</summary>
    internal (string Revision, string ConfigJson) GetStoppedConfig(string server, string pluginId)
    {
        lock (_sync)
        {
            var (stored, pending, revision) = Editable(server, pluginId);
            return (revision, PluginConfigEdits.Overlay(stored.ConfigJson, pending));
        }
    }

    /// <summary>Saves the options that differ from the stored configuration for the next start. Call it only
    /// while the server cannot start, see <see cref="DedicatedServerSupervisor.TryWhileInactive"/>.</summary>
    internal void SavePending(string server, string pluginId, string revision, JsonObject values, string user)
    {
        lock (_sync)
        {
            var (stored, _, current) = Editable(server, pluginId);
            if (current != revision)
                throw new InvalidOperationException("These settings changed since you opened them. Reload them and edit again.");
            var envelope = PluginConfigEnvelope.Parse(stored.ConfigJson)
                ?? throw new InvalidOperationException("The stored configuration of this plugin is unreadable.");
            var changes = PluginConfigEdits.Changes(envelope, values);
            var edits = Edits(server);
            WriteEdits(edits with
            {
                Pending = [.. edits.Pending.Where(p => !SameId(p.PluginId, pluginId)), .. changes.Count == 0 ? [] : new[] {
                    new PendingPluginConfig(stored.PluginId, stored.DisplayName, stored.ConfigType, Guid.NewGuid().ToString("N"),
                        DateTimeOffset.UtcNow, user, changes) }],
                Results = [.. edits.Results.Where(r => !SameId(r.PluginId, pluginId))],
            });
        }
        NotifyChanged();
    }

    /// <summary>Drops a plugin's pending options and its last result.</summary>
    internal void Discard(string server, string pluginId)
    {
        lock (_sync)
        {
            var edits = Edits(server);
            if (edits.Pending.Any(p => SameId(p.PluginId, pluginId) && p.Error is null && _sent.Any(sent => sent.Revision == p.Revision)))
                throw new InvalidOperationException("The server is applying these settings right now.");
            WriteEdits(edits with
            {
                Pending = [.. edits.Pending.Where(p => !SameId(p.PluginId, pluginId))],
                Results = [.. edits.Results.Where(r => !SameId(r.PluginId, pluginId))],
            });
        }
        NotifyChanged();
    }

    /// <summary>Drops every pending edit, for a server whose plugin files were replaced.</summary>
    internal void DiscardAll(string server)
    {
        lock (_sync) WriteEdits(new(server, [], []));
        NotifyChanged();
    }

    /// <summary>Removes everything stored for a deleted server, so a new one with its name starts clean.</summary>
    internal void Forget(string server)
    {
        lock (_sync)
        {
            _stored.Remove(server);
            try
            {
                if (File.Exists(SnapshotPath(server))) File.Delete(SnapshotPath(server));
                WriteEdits(new(server, [], []));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not delete the stored plugin configuration of the deleted server {Server}.", server);
            }
        }
        NotifyChanged();
    }

    private (PluginConfigData Stored, PendingPluginConfig? Pending, string Revision) Editable(string server, string pluginId)
    {
        var (captured, plugins) = GetStored(server);
        var stored = plugins.FirstOrDefault(plugin => SameId(plugin.PluginId, pluginId))
            ?? throw new KeyNotFoundException("The server has no stored configuration for this plugin. Start it once first.");
        var pending = Edits(server).Pending.FirstOrDefault(p => SameId(p.PluginId, pluginId));
        return (stored, pending, $"{captured!.Value.UtcTicks}:{pending?.Revision}");
    }

    private List<PluginConfigUpdateRequest> PreparePending(string server, string connectionId, string run, List<PluginConfigData> plugins)
    {
        List<PluginConfigUpdateRequest> updates = [];
        foreach (var pending in Edits(server).Pending)
        {
            if (_sent.Contains((connectionId, pending.Revision))
                || plugins.FirstOrDefault(plugin => SameId(plugin.PluginId, pending.PluginId)) is not { } plugin
                || PluginConfigEnvelope.Parse(plugin.ConfigJson) is not { } live) continue;
            var (send, settled) = PluginConfigEdits.Evaluate(pending, live, run, DateTimeOffset.UtcNow);
            try
            {
                if (settled is not null) { Settle(server, settled); continue; }
                // On disk before it is sent: see PendingPluginConfig.SentToRun.
                if (!ReferenceEquals(send, pending)) Replace(server, send!);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not record the plugin settings saved for server {Server}; they stay pending.", server);
                continue;
            }
            _sent.Add((connectionId, pending.Revision));
            updates.Add(new() { RequestId = pending.Revision, PluginId = plugin.PluginId, ValuesJson = PluginConfigEdits.Merge(send!, live) });
        }
        return updates;
    }

    private async Task SendPendingAsync(string agentId, string connectionId, PluginConfigUpdateRequest update)
    {
        try { await SendUpdateAsync(agentId, connectionId, update, CancellationToken.None); }
        catch (Exception error)
        {
            // The next connection tries again.
            _logger.LogWarning("Could not send the saved settings of plugin {PluginId} to agent {AgentId}: {Reason}",
                update.PluginId, agentId, error.GetType().Name);
        }
    }

    private void Settle(string server, PluginConfigEditResult result)
    {
        var edits = Edits(server);
        WriteEdits(edits with
        {
            Pending = [.. edits.Pending.Where(p => !SameId(p.PluginId, result.PluginId))],
            Results = [.. edits.Results.Where(r => !SameId(r.PluginId, result.PluginId)), result],
        });
        _logger.LogInformation(
            "Settings of plugin {PluginId} saved while server {Server} was stopped: applied {Applied}; replaced a newer value of {Replaced}; kept the server's value of {Kept}; not in the plugin any more {Skipped}.",
            result.PluginId, server, Names(result.Applied), Names(result.Replaced.Keys), Names(result.Kept), Names(result.Skipped));
    }

    private static string Names(IEnumerable<string> options) => string.Join(", ", options) is { Length: > 0 } names ? names : "none";

    private void Replace(string server, PendingPluginConfig pending)
    {
        var edits = Edits(server);
        WriteEdits(edits with { Pending = [.. edits.Pending.Select(p => SameId(p.PluginId, pending.PluginId) ? pending : p)] });
    }

    private ServerPluginConfigEdits Edits(string server)
    {
        if (_edits.TryGetValue(server, out var edits)) return edits;
        return _edits[server] = Read<ServerPluginConfigEdits>(FilePath(_editsDirectory, server)) ?? new(server, [], []);
    }

    private void WriteEdits(ServerPluginConfigEdits edits)
    {
        string path = FilePath(_editsDirectory, edits.ServerUniqueName);
        if (edits.Pending.Length != 0 || edits.Results.Length != 0) Write(path, edits);
        else if (File.Exists(path)) File.Delete(path);
        _edits[edits.ServerUniqueName] = edits;
    }

    private LastKnownPluginConfigSnapshot? Stored(string server)
    {
        if (!_stored.TryGetValue(server, out var stored))
            _stored[server] = stored = Read<LastKnownPluginConfigSnapshot>(SnapshotPath(server));
        return stored;
    }

    // A damaged file must not keep the agent's snapshots or the Plugins page from working.
    private T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) : null; }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not read the stored plugin configuration {Path} ({Reason}).", path, error.GetType().Name);
            return null;
        }
    }

    private void HandleRegistryChanged()
    {
        // Drop cached configs for agents that are no longer connected so the
        // editor does not show stale state from a disconnected server.
        var agents = _registry.GetAgents().Where(agent => agent.IsConnected).ToList();
        var connected = new HashSet<string>(agents.Select(agent => agent.AgentId), StringComparer.OrdinalIgnoreCase);
        var connections = agents.Select(agent => agent.ConnectionId).ToHashSet(StringComparer.Ordinal);

        var removed = false;
        lock (_sync)
        {
            foreach (var agentId in _byAgent.Keys.Where(id => !connected.Contains(id)).ToList())
            {
                _byAgent.Remove(agentId);
                removed = true;
            }
            _sent.RemoveWhere(sent => !connections.Contains(sent.ConnectionId));
            foreach (var waiting in _waiting.Values.Where(waiting => !connections.Contains(waiting.ConnectionId)))
                waiting.Result.TrySetException(new InvalidOperationException("The connection to the server was lost."));
        }

        if (removed)
            NotifyChanged();
    }

    /// <summary>Historical, authenticated standalone snapshot; never evidence of a live connection.</summary>
    public LastKnownPluginConfigSnapshot? GetLastKnownConfigsForServer(string uniqueName)
    {
        if (string.IsNullOrWhiteSpace(uniqueName)) return null;
        lock (_sync)
        {
            var snapshot = ReadSnapshot(SnapshotPath(uniqueName));
            return string.Equals(snapshot?.ServerUniqueName, uniqueName, StringComparison.OrdinalIgnoreCase) ? snapshot : null;
        }
    }

    /// <summary>Historical standalone snapshot for an Agent incarnation, including its capture time.</summary>
    public LastKnownPluginConfigSnapshot? GetLastKnownConfigsForAgent(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return null;
        lock (_sync)
        {
            if (!Directory.Exists(_snapshotDirectory)) return null;
            return Directory.EnumerateFiles(_snapshotDirectory, "*.json")
                .Select(ReadSnapshot).Where(s => s is not null && string.Equals(s.AgentId, agentId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s!.CapturedAtUtc).FirstOrDefault();
        }
    }

    private string SnapshotPath(string server) => FilePath(_snapshotDirectory, server);

    private static string FilePath(string directory, string server) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.ToUpperInvariant()))) + ".json");

    private static LastKnownPluginConfigSnapshot? ReadSnapshot(string path)
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<LastKnownPluginConfigSnapshot>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("Stored plugin configuration snapshot is empty.");
    }

    private static void Write<T>(string destination, T content)
    {
        // Atomic replacement, with private directory and file modes because configuration may contain secrets.
        string directory = Path.GetDirectoryName(destination)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(file, content);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private long _revision;
    public long Revision => Interlocked.Read(ref _revision);
    private void NotifyChanged()
    {
        Interlocked.Increment(ref _revision);
        Changed?.Invoke();
    }

    private static PluginConfigData Clone(PluginConfigData data) => new()
    {
        PluginId = data.PluginId,
        DisplayName = data.DisplayName,
        ConfigType = data.ConfigType,
        ConfigJson = data.ConfigJson,
        ReadOnly = data.ReadOnly,
        AdditionalConfigurations = (data.AdditionalConfigurations ?? []).Select(config => new PluginConfigurationData {
            ConfigType = config.ConfigType, ConfigJson = config.ConfigJson }).ToArray(),
    };
}

/// <summary>A reviewable historical snapshot, not live Agent state.</summary>
public sealed record LastKnownPluginConfigSnapshot(string ServerUniqueName, string AgentId, DateTimeOffset CapturedAtUtc, PluginConfigData[] Plugins);
