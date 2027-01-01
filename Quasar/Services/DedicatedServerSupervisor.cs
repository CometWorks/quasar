using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Magnetar.Protocol.Runtime;
using Magnetar.Protocol.Transport;
using Quasar.Models;
using Quasar.Diagnostics;
using Quasar.Host.Contract.V1;
using Quasar.Services.Backup;
using Quasar.Services.PluginSdk;

namespace Quasar.Services;

public sealed class DedicatedServerSupervisor : IHostedService, IDisposable
{
    private static readonly JsonSerializerOptions PersistedStateJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private static readonly TimeSpan RestartCounterResetWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(2);
    // How long a stop or restart waits for the process before returning to its caller.
    // Quasar never kills a server for taking longer; only an admin's Kill does that.
    private static readonly TimeSpan StopWaitBeforeReturn = TimeSpan.FromSeconds(30);
    // A server still running this long after its stop request gets an admin notice.
    internal static readonly TimeSpan StopAttentionDelay = TimeSpan.FromMinutes(3);
    // At most this many health-policy restarts per window; then they pause for an admin.
    internal const int HealthRestartLimit = 3;
    internal static readonly TimeSpan HealthRestartWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ProcessTeardownTimeout = TimeSpan.FromSeconds(30);
    private const string ReniceHelperPath = "/usr/local/bin/quasar-renice";
    private const string RestoreInProgressMessage = "Start deferred: a backup restore is in progress for this server.";
    private const string OrphanWatchMessage =
        "Waiting for the agent of a server process launched just before Quasar stopped.";
    private const string WorldImportInProgressMessage = "Start deferred: a world import is in progress for this server.";
    private const int MaxModDownloadFailures = 20;
    private const int ErrorLogTailBytes = 256 * 1024;
    private static readonly Regex PrefixedLogLinePattern = new(
        @"^(?<timestamp>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(?:\.\d{1,7})?)\s*[:\-]\s*(?<message>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly object _sync = new();
    private readonly DedicatedServerCatalog _catalog;
    private readonly AgentRegistry _registry;
    private readonly DedicatedServerRuntimePreparer _runtimePreparer;
    private readonly ManagedDedicatedServerRuntimeResolver _runtimeResolver;
    private readonly ManagedRuntimeWarmupService _runtimeWarmup;
    private readonly WebServiceOptions _options;
    private readonly DiagnosticCollector? _diagnostics;
    private readonly AgentSocketAuthenticator? _agentTokens;
    private readonly Players.PlayerAccessCatalog? _playerAccess;
    private readonly ILogger<DedicatedServerSupervisor> _logger;
    private readonly ServerRestoreCoordinator _restoreCoordinator;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, ManagedServerState> _states = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _persistDebounce;
    // Persists run in order, each with a fresh snapshot, so an older one never lands last.
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private bool _isStopping;
    private bool _preserveManagedServersOnShutdown;
    // ApplicationStopping fires before any hosted service stops, and the agent
    // sockets close on it. StopAsync runs later, so until then a disconnected
    // agent must not look like a failed server.
    private readonly CancellationToken _hostStopping;

    public DedicatedServerSupervisor(
        DedicatedServerCatalog catalog,
        AgentRegistry registry,
        DedicatedServerRuntimePreparer runtimePreparer,
        ManagedDedicatedServerRuntimeResolver runtimeResolver,
        ManagedRuntimeWarmupService runtimeWarmup,
        WebServiceOptions options,
        ServerRestoreCoordinator restoreCoordinator,
        ILogger<DedicatedServerSupervisor> logger,
        DiagnosticCollector? diagnostics = null,
        AgentSocketAuthenticator? agentTokens = null,
        Players.PlayerAccessCatalog? playerAccess = null,
        IHostApplicationLifetime? lifetime = null)
    {
        _catalog = catalog;
        _hostStopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        _playerAccess = playerAccess;
        _registry = registry;
        _runtimePreparer = runtimePreparer;
        _runtimeResolver = runtimeResolver;
        _runtimeWarmup = runtimeWarmup;
        _options = options;
        _restoreCoordinator = restoreCoordinator;
        _logger = logger;
        _diagnostics = diagnostics;
        _agentTokens = agentTokens;
        runtimeResolver?.UseInstallUsers(GetServersUsingInstall);

        // When set (the default), Quasar leaves managed servers running on its own
        // shutdown instead of stopping them — they are detached (Magnetar -daemon /
        // setsid) and reconnect when Quasar comes back. Without this wiring the field
        // stayed false, so StopAsync stopped every server on a normal Ctrl-C.
        _preserveManagedServersOnShutdown = options.PreserveManagedServersOnShutdown;
    }

    public event Action? Changed;

    /// <summary>
    /// True when health monitoring is disabled instance-wide (development mode or
    /// configuration). The Dashboard surfaces this once at the top rather than on
    /// every server card.
    /// </summary>
    internal bool PreserveServersOnShutdown => _preserveManagedServersOnShutdown || Quasar.Updates.QuasarServiceInstallation.Current is not null &&
        File.Exists(Path.Combine(MagnetarPaths.GetQuasarUpdatesDirectory(), "application-maintenance"));

    public bool HealthMonitoringDisabled => _options.DisableServerHealthMonitoring;

    // The token reports cancellation before its callbacks close the agent sockets,
    // so a reconcile that saw an agent drop for shutdown always sees this as true.
    private bool IsShuttingDown => _isStopping || _hostStopping.IsCancellationRequested;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        SyncDefinitions();
        RestorePersistedRuntimeState();
        _catalog.Changed += HandleCatalogChanged;
        _runtimeWarmup.Changed += HandleRuntimeWarmupChanged;
        _ = Task.Run(() => ReconcileLoopAsync(_shutdown.Token), _shutdown.Token);
        SchedulePersistState();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _isStopping = true;
        _shutdown.Cancel();
        _catalog.Changed -= HandleCatalogChanged;
        _runtimeWarmup.Changed -= HandleRuntimeWarmupChanged;

        if (PreserveServersOnShutdown)
        {
            await PersistStateSnapshotAsync(CancellationToken.None);
            return;
        }

        var runningUniqueNames = GetSnapshots()
            .Where(snapshot => snapshot.State is DedicatedServerProcessState.Starting
                or DedicatedServerProcessState.Running
                or DedicatedServerProcessState.Restarting
                or DedicatedServerProcessState.Stopping)
            .Select(snapshot => snapshot.UniqueName)
            .ToList();

        foreach (var uniqueName in runningUniqueNames)
        {
            try
            {
                await StopServerAsync(uniqueName, returnAfter: null, CancellationToken.None);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed stopping server {UniqueName} during Quasar shutdown.", uniqueName);
            }
        }

        await PersistStateSnapshotAsync(CancellationToken.None);
    }

    public IReadOnlyList<DedicatedServerRuntimeSnapshot> GetSnapshots()
    {
        List<DedicatedServerRuntimeSnapshot> snapshots;
        var agents = BuildAgentLookup();
        var now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            snapshots = _states.Values
                .Select(state => CloneSnapshot(
                    state,
                    agents.TryGetValue(state.UniqueName, out var agent) ? agent : null,
                    now,
                    _options.DisableServerHealthMonitoring))
                .OrderBy(snapshot => snapshot.UniqueName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(snapshot => snapshot.UniqueName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return snapshots;
    }

    public Task SetGoalStateAsync(
        string uniqueName,
        DedicatedServerGoalState goalState,
        CancellationToken cancellationToken = default) =>
        SetGoalStateAsync(uniqueName, goalState, reconcile: true, cancellationToken);

    /// <summary>
    /// Persists the desired <paramref name="goalState"/> for a server. When
    /// <paramref name="reconcile"/> is <c>true</c> the supervisor immediately
    /// reconciles to enforce it. Callers that drive their own graceful stop
    /// (e.g. shutting down every server at once) can pass <c>false</c> to record
    /// the new intent without kicking off a competing reconcile-driven stop.
    /// </summary>
    public async Task SetGoalStateAsync(
        string uniqueName,
        DedicatedServerGoalState goalState,
        bool reconcile,
        CancellationToken cancellationToken = default)
    {
        await _catalog.SetGoalStateAsync(uniqueName, goalState, cancellationToken);
        if (reconcile)
            await ReconcileAsync(cancellationToken);
    }

    /// <summary>
    /// True when the server's process is running or transitioning (a start in
    /// flight, a process launched before Quasar stopped that may still run, starting,
    /// running, restarting or stopping). Used to refuse a restore that would
    /// rewrite the files of a live server.
    /// </summary>
    public bool IsServerProcessActive(string uniqueName)
    {
        if (string.IsNullOrWhiteSpace(uniqueName))
            return false;

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return false;

            return IsProcessActive(state.Process)
                || state.StartInProgress
                || state.OrphanWatchUntilAwake is not null
                || state.State is DedicatedServerProcessState.Starting
                    or DedicatedServerProcessState.Running
                    or DedicatedServerProcessState.Restarting
                    or DedicatedServerProcessState.Stopping;
        }
    }

    /// <summary>Runs a short <paramref name="action"/> only if the server is not active, and keeps a start
    /// from being claimed until it is done. Returns false without running it otherwise.</summary>
    internal bool TryWhileInactive(string uniqueName, Action action)
    {
        lock (_sync)
        {
            if (IsServerProcessActive(uniqueName)) return false;
            action();
            return true;
        }
    }

    /// <summary>
    /// Servers other than <paramref name="exceptUniqueName"/> with a live process or a claimed start:
    /// what may run from the shared Dedicated Server install. Over-counts servers that use another
    /// install; that only postpones an update.
    /// </summary>
    internal IReadOnlyList<string> GetServersUsingInstall(string? exceptUniqueName)
    {
        lock (_sync)
        {
            return _states.Values
                .Where(state => !string.Equals(state.UniqueName, exceptUniqueName, StringComparison.OrdinalIgnoreCase))
                .Where(state => state.StartInProgress || IsProcessActive(state.Process))
                .Select(state => string.IsNullOrWhiteSpace(state.Definition.DisplayName) ? state.UniqueName : state.Definition.DisplayName)
                .ToList();
        }
    }

    public async Task StartServerAsync(string uniqueName, CancellationToken cancellationToken = default)
    {
        ManagedServerState? state;
        CancellationTokenSource? startCancellation = null;
        var restoreDeferred = false;
        var notifyDeferred = false;

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out state))
                throw new InvalidOperationException($"Unknown Quasar server '{uniqueName}'.");

            if (state.State == DedicatedServerProcessState.Stopping)
                return;

            if (IsProcessActive(state.Process))
                return;

            // A start is already running for this server (its process handle is
            // assigned only late in StartProcessAsync). Without this guard two
            // overlapping reconciles — the periodic loop and a catalog-change
            // reconcile kicked off via Task.Run — both pass the IsProcessActive
            // check and launch duplicate processes that then collide on the port.
            if (state.StartInProgress)
                return;

            // Reconcile first adopts a process launched before Quasar stopped, or gives up on it.
            if (state.OrphanWatchUntilAwake is not null)
                return;

            // A restore rewrites files and a world backup may stop the server;
            // launching now would race the file operation. Claiming the
            // start (StartInProgress / State below) happens in the SAME locked block
            // as this check, while a restore claims its slot before re-checking that
            // the server is inactive — so a concurrent restore and start can never
            // both proceed. The reconcile loop starts the server once the restore
            // finishes, if the goal state is still on.
            if (_restoreCoordinator.IsFileOperationInProgress(uniqueName))
            {
                restoreDeferred = true;
                string message = _restoreCoordinator.IsWorldImportInProgress(uniqueName)
                    ? WorldImportInProgressMessage
                    : _restoreCoordinator.IsBackupInProgress(uniqueName)
                        ? "Start deferred: a world backup is in progress for this server."
                        : RestoreInProgressMessage;
                if (state.LastMessage != message)
                {
                    state.LastMessage = message;
                    notifyDeferred = true;
                }

                // The relaunch of a restart calls this once and never again, and reconcile
                // starts only a Stopped server. Hand the start over to reconcile (SE-2355).
                if (state.State == DedicatedServerProcessState.Restarting)
                {
                    state.State = DedicatedServerProcessState.Stopped;
                    state.IsRestartPending = false;
                    notifyDeferred = true;
                }
            }
            else
            {
                state.StartCancellation?.Cancel();
                state.StartCancellation?.Dispose();
                startCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
                state.StartCancellation = startCancellation;
                state.StartInProgress = true;
                state.StopRequested = false;
                state.State = state.IsRestartPending
                    ? DedicatedServerProcessState.Restarting
                    : DedicatedServerProcessState.Starting;
                state.LastMessage = state.IsRestartPending && state.LastRestart is not null
                    ? BuildRestartMessage(state.LastRestart)
                    : "Starting process.";
                state.LatestErrorLogLine = string.Empty;
                state.LatestErrorLogKind = string.Empty;
                if (!state.IsRestartPending)
                {
                    state.RestartAttempts = 0;
                    state.AgentAttachRetryAttempts = 0;
                }
            }
        }

        if (restoreDeferred)
        {
            if (notifyDeferred)
                NotifyChanged();
            return;
        }

        NotifyChanged();
        try
        {
            await StartProcessAsync(state, startCancellation?.Token ?? cancellationToken);
        }
        catch (OperationCanceledException) when (startCancellation?.IsCancellationRequested == true)
        {
            SetStopped(uniqueName, "Start cancelled.");
        }
        finally
        {
            lock (_sync)
            {
                state.StartInProgress = false;
                state.LaunchingSinceUtc = null;
                if (ReferenceEquals(state.StartCancellation, startCancellation))
                    state.StartCancellation = null;
            }

            startCancellation?.Dispose();
        }
    }

    /// <summary>Waits for the agent's completed world-save result; failures must not be treated as a saved world.</summary>
    public async Task SaveWorldAsync(string uniqueName, CancellationToken cancellationToken = default)
    {
        var agent = _registry.GetAgents().FirstOrDefault(current =>
            current.IsConnected && !current.IsCluster &&
            string.Equals(current.UniqueNameKey, uniqueName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"No connected agent is available to save '{uniqueName}'.");

        // Magnetar allows five minutes for the disk write, plus time to deliver the result.
        var result = await _registry.SendCommandAndWaitAsync(new ServerCommandEnvelope
        {
            AgentId = agent.AgentId,
            UniqueName = uniqueName,
            ServerId = agent.ServerKey,
            CommandType = ServerCommandType.SaveWorld,
        }, TimeSpan.FromMinutes(5.5), cancellationToken);
        if (!result.Success)
            throw new InvalidOperationException($"World save failed: {result.Message}");
    }

    public Task StopServerAsync(string uniqueName, CancellationToken cancellationToken = default) =>
        StopServerAsync(uniqueName, StopWaitBeforeReturn, cancellationToken);

    /// <summary>
    /// Asks the server to save and stop, and waits up to <paramref name="returnAfter"/> for it to
    /// exit (null waits until it does). A server that takes longer keeps stopping in the
    /// background; it is never killed.
    /// </summary>
    public Task StopServerAsync(string uniqueName, TimeSpan? returnAfter, CancellationToken cancellationToken = default) =>
        StopServerAsync(uniqueName, returnAfter, string.Empty, cancellationToken);

    private async Task StopServerAsync(
        string uniqueName,
        TimeSpan? returnAfter,
        string agentLifecycleMessage,
        CancellationToken cancellationToken)
    {
        ManagedServerState? state;
        Process? process;

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out state))
                return;

            process = state.Process;
            if (state.State == DedicatedServerProcessState.Stopping)
                return;

            state.StopRequested = true;
            MarkExpectedDiagnosticExit(state);
            state.IsRestartPending = false;
            state.StartCancellation?.Cancel();

            if (!IsProcessActive(process))
            {
                if (state.StartInProgress)
                {
                    state.State = DedicatedServerProcessState.Stopping;
                    state.LastMessage = "Cancelling start.";
                    NotifyChanged();
                    return;
                }

                state.State = DedicatedServerProcessState.Stopped;
                state.LastMessage = "Already stopped.";
                NotifyChanged();
                return;
            }

            state.State = DedicatedServerProcessState.Stopping;
            state.LastMessage = "Stopping process.";
        }

        NotifyChanged();

        if (process is null)
            return;

        // The watch outlives this call: it keeps redelivering the save and stop to a
        // reconnecting agent until the process exits, however long that takes.
        var watch = Task.Run(() => WatchStopAsync(uniqueName, process, agentLifecycleMessage), CancellationToken.None);
        if (returnAfter is null)
        {
            await watch.WaitAsync(cancellationToken);
            return;
        }

        try
        {
            await watch.WaitAsync(returnAfter.Value, cancellationToken);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Server {UniqueName} is still stopping after {Seconds}s. Quasar keeps waiting and does not kill it.",
                uniqueName,
                (int)returnAfter.Value.TotalSeconds);
        }
    }

    /// <summary>
    /// Waits for a stopping server to exit. Each time a Quasar.Agent connection is available
    /// that hasn't had the request yet, it asks the agent to save and stop, so an agent that
    /// was offline when the stop began still saves the world once it reconnects. The process
    /// is never killed here; after <see cref="StopAttentionDelay"/> admins get a notice.
    /// </summary>
    private async Task WatchStopAsync(string uniqueName, Process process, string agentLifecycleMessage)
    {
        var startedAt = AwakeClock.Now;
        string? deliveredConnectionId = null;
        var reportedMissingAgent = false;
        var raisedAttention = false;
        var reportedForeignAgent = false;
        int processId;
        try
        {
            processId = process.Id;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        while (IsProcessActive(process))
        {
            lock (_sync)
            {
                if (!_states.TryGetValue(uniqueName, out var current) || !ReferenceEquals(current.Process, process))
                    break;
            }

            var agent = FindConnectedAgent(uniqueName);
            // The connection may belong to another process of this server, such as one launched
            // before Quasar stopped without a saved pid. Its hello names the process (SE-2359).
            if (agent?.Hello is { ProcessId: > 0 } hello && hello.ProcessId != processId)
            {
                if (!reportedForeignAgent)
                {
                    reportedForeignAgent = true;
                    _logger.LogWarning(
                        "Server {UniqueName}: the connected Quasar.Agent runs in process {AgentPid}, not in {Pid} which is being stopped; not sending it the stop.",
                        uniqueName,
                        hello.ProcessId,
                        processId);
                }
                agent = null;
            }
            if (agent is not null && !string.Equals(agent.ConnectionId, deliveredConnectionId, StringComparison.Ordinal))
            {
                deliveredConnectionId = agent.ConnectionId;
                if (reportedMissingAgent)
                    _logger.LogInformation("Quasar.Agent for server {UniqueName} reconnected; sending the save and stop request.", uniqueName);
                await RequestGracefulStopAsync(uniqueName, agent, agentLifecycleMessage, CancellationToken.None);
                SetLastMessageIfStopping(uniqueName, process, "Stopping process.");
            }
            else if (agent is null && deliveredConnectionId is null && !reportedMissingAgent)
            {
                reportedMissingAgent = true;
                _logger.LogWarning(
                    "Quasar.Agent for server {UniqueName} is not connected, so it can't save and stop yet. Quasar waits for it to reconnect and does not kill the server.",
                    uniqueName);
                SetLastMessageIfStopping(uniqueName, process, "Waiting for Quasar.Agent to reconnect to save and stop.");
            }

            if (!raisedAttention && AwakeClock.Now - startedAt >= StopAttentionDelay)
            {
                raisedAttention = true;
                var reason = deliveredConnectionId is null
                    ? "Quasar.Agent never reconnected, so the save and stop request could not be delivered."
                    : "The save and stop request was delivered, but the process is still running.";
                RaiseAttention(uniqueName, process,
                    $"Still running {(int)StopAttentionDelay.TotalMinutes} minutes after Quasar asked it to stop. {reason} Quasar won't kill it. Use Kill if it is stuck; unsaved changes are lost.");
            }

            try
            {
                using var poll = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await WaitForExitAsync(process, poll.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (InvalidOperationException)
            {
                // Disposed by the exit handler: it's gone.
                break;
            }
        }

        if (!IsProcessActive(process))
            await HandleProcessExitedAsync(uniqueName, process);
    }

    private void SetLastMessageIfStopping(string uniqueName, Process process, string message)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state) || !ReferenceEquals(state.Process, process) ||
                state.State != DedicatedServerProcessState.Stopping ||
                string.Equals(state.LastMessage, message, StringComparison.Ordinal))
                return;
            state.LastMessage = message;
        }

        NotifyChanged();
    }

    private void RaiseAttention(string uniqueName, Process process, string message)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state) || !ReferenceEquals(state.Process, process))
                return;
            SetAttention(state, message, DateTimeOffset.UtcNow);
        }

        _logger.LogWarning("Server {UniqueName} needs an admin: {Message}", uniqueName, message);
        NotifyChanged();
    }

    private static void SetAttention(ManagedServerState state, string message, DateTimeOffset now)
    {
        state.AttentionMessage = message;
        state.AttentionAtUtc = now;
        state.LastMessage = message;
    }

    /// <summary>
    /// The admin's Kill: force-ends a server that is starting, restarting or stuck stopping,
    /// and sets its goal Off. The only way Quasar kills a running world; unsaved changes are lost.
    /// </summary>
    public async Task KillServerAsync(string uniqueName, CancellationToken cancellationToken = default)
    {
        ManagedServerState? state;
        Process? process;
        var waitForStartCancellation = false;
        DedicatedServerRestartInfo? cancelledRestart = null;

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out state))
                return;

            if (state.State is not (DedicatedServerProcessState.Starting
                or DedicatedServerProcessState.Restarting
                or DedicatedServerProcessState.Stopping))
                return;

            process = state.Process;
            waitForStartCancellation = state.StartInProgress && !IsProcessActive(process);
            state.StopRequested = true;
            MarkExpectedDiagnosticExit(state);
            state.IsRestartPending = false;
            state.StartCancellation?.Cancel();
            state.State = DedicatedServerProcessState.Stopping;
            state.LastMessage = IsProcessActive(process)
                ? "Killing process at an admin's request."
                : "Cancelling start.";
            if (CompletePendingRestart(state, DedicatedServerRestartOutcome.Failed, DateTimeOffset.UtcNow))
                cancelledRestart = Clone(state.LastRestart!);
        }

        if (cancelledRestart is not null)
        {
            _logger.LogWarning(
                "Server {UniqueName} {RestartCause} restart was cancelled by an operator: {Reason}",
                uniqueName,
                cancelledRestart.Cause,
                cancelledRestart.Reason);
        }
        NotifyChanged();
        await _catalog.SetGoalStateAsync(uniqueName, DedicatedServerGoalState.Off, cancellationToken);

        if (IsProcessActive(process))
        {
            try
            {
                process!.Kill(entireProcessTree: true);
                await WaitForExitAsync(process, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                // The process exited between the active check and kill/wait.
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed killing server {UniqueName}.", uniqueName);
                throw;
            }

            if (!IsProcessActive(process))
                await HandleProcessExitedAsync(uniqueName, process!);
            return;
        }

        if (!waitForStartCancellation)
            SetStopped(uniqueName, "Start cancelled.");
    }

    public async Task BeginAdminRestartAsync(string uniqueName, CancellationToken cancellationToken = default)
    {
        var definition = _catalog.GetServer(uniqueName);
        if (definition is null)
            throw new InvalidOperationException($"Unknown Quasar server '{uniqueName}'.");

        if (definition.GoalState != DedicatedServerGoalState.On || !definition.AutoStart)
            await _catalog.SetGoalStateAsync(uniqueName, DedicatedServerGoalState.On, cancellationToken);

        var changed = false;
        var startNow = false;
        DedicatedServerRestartInfo? restart = null;
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            startNow = !IsProcessActive(state.Process) && !state.StartInProgress;
            state.Definition.GoalState = DedicatedServerGoalState.On;
            state.Definition.AutoStart = true;
            state.StopRequested = false;
            state.IsRestartPending = true;
            MarkExpectedDiagnosticExit(state);
            state.State = DedicatedServerProcessState.Restarting;
            restart = SetRestartRequested(
                state,
                DedicatedServerRestartCause.InGame,
                "Restart requested from in-game command.",
                DateTimeOffset.UtcNow);
            state.LastMessage = BuildRestartMessage(restart);
            changed = true;
        }

        if (changed)
        {
            LogRestartRequested(uniqueName, restart!);
            NotifyChanged();
        }

        if (startNow)
            await StartServerAsync(uniqueName, cancellationToken);
    }

    public Task RestartServerAsync(string uniqueName, CancellationToken cancellationToken = default) =>
        RestartServerAsync(
            uniqueName,
            DedicatedServerRestartCause.Manual,
            "Manual restart requested.",
            cancellationToken);

    private async Task RestartServerAsync(
        string uniqueName,
        DedicatedServerRestartCause cause,
        string reason,
        CancellationToken cancellationToken)
    {
        var definition = _catalog.GetServer(uniqueName);
        if (definition is null)
            throw new InvalidOperationException($"Unknown Quasar server '{uniqueName}'.");

        var manual = cause == DedicatedServerRestartCause.Manual;
        lock (_sync)
        {
            if (_states.TryGetValue(uniqueName, out var state) &&
                (state.State is DedicatedServerProcessState.Starting
                    or DedicatedServerProcessState.Stopping
                    or DedicatedServerProcessState.Restarting ||
                // Reconcile queues an automatic restart and runs it after the pass's other
                // actions. An admin may have set the goal Off meanwhile (SE-2356).
                !manual && state.Definition.GoalState != DedicatedServerGoalState.On))
            {
                return;
            }
        }

        RecordRestartRequested(uniqueName, cause, reason);

        var agentDeployment = _runtimePreparer.GetAgentDeploymentComparison(definition);
        if (agentDeployment.HasMismatch)
        {
            _logger.LogInformation(
                "Restarting server {UniqueName} with a full stop/start because deployed Quasar.Agent hash differs from the bundled deployable DLL. BundledHash={BundledHash}; DeployedHash={DeployedHash}.",
                uniqueName,
                agentDeployment.BundledSha256,
                string.IsNullOrWhiteSpace(agentDeployment.DeployedSha256) ? "missing" : agentDeployment.DeployedSha256);
        }
        // Only the admin's restart turns the goal On. Writing the whole definition back would
        // also undo edits saved since it was read (SE-2356).
        if (manual)
            await _catalog.SetGoalStateAsync(uniqueName, DedicatedServerGoalState.On, cancellationToken);

        var agentLifecycleMessage = cause == DedicatedServerRestartCause.HealthPolicy
            ? $"Quasar health policy requested a restart: {reason}"
            : string.Empty;
        await StopServerAsync(uniqueName, StopWaitBeforeReturn, agentLifecycleMessage, cancellationToken);

        var startNow = false;
        lock (_sync)
        {
            // A goal set Off during the stop wins, as in the exit handler's relaunch.
            if (_states.TryGetValue(uniqueName, out var state) &&
                state.LastRestart?.Outcome == DedicatedServerRestartOutcome.Pending &&
                state.Definition.GoalState == DedicatedServerGoalState.On)
            {
                state.StopRequested = false;
                state.IsRestartPending = true;
                MarkExpectedDiagnosticExit(state);
                state.State = DedicatedServerProcessState.Restarting;
                // The exit handler hasn't taken the old process yet. It relaunches the
                // server when that process exits, so starting here would run two copies.
                startNow = state.Process is null;
                state.LastMessage = startNow
                    ? BuildRestartMessage(state.LastRestart)
                    : BuildRestartMessage(state.LastRestart) + " Waiting for the server to save and exit.";
            }
        }

        NotifyChanged();
        if (startNow)
            await StartServerAsync(uniqueName, cancellationToken);
    }

    public async Task<bool> ClearErrorStatusAsync(string uniqueName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(uniqueName))
            return false;

        var definition = _catalog.GetServer(uniqueName);
        if (definition is null)
            throw new InvalidOperationException($"Unknown Quasar server '{uniqueName}'.");

        if (definition.GoalState != DedicatedServerGoalState.Off)
            await _catalog.SetGoalStateAsync(uniqueName, DedicatedServerGoalState.Off, cancellationToken);

        var changed = false;
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return false;

            if (IsProcessActive(state.Process))
                return false;

            if (state.State is not (DedicatedServerProcessState.Crashed or DedicatedServerProcessState.Faulted) &&
                state.HealthState != DedicatedServerHealthState.Unhealthy)
            {
                return false;
            }

            state.Definition.GoalState = DedicatedServerGoalState.Off;
            state.Process = null;
            state.ProcessId = null;
            state.State = DedicatedServerProcessState.Stopped;
            state.StopRequested = false;
            state.IsRestartPending = false;
            state.StartCancellation?.Cancel();
            state.RestartAttempts = 0;
            state.AgentAttachRetryAttempts = 0;
            state.LastExitCode = null;
            state.StoppedAtUtc = DateTimeOffset.UtcNow;
            state.LastMessage = "Error status cleared.";
            state.LatestErrorLogLine = string.Empty;
            state.LatestErrorLogKind = string.Empty;
            state.ModDownloadFailures.Clear();
            ResetHealthTracking(state);
            changed = true;
        }

        if (changed)
            NotifyChanged();

        return changed;
    }

    public void Dispose()
    {
        // Take ownership under the same lock used by SchedulePersistState so we cannot
        // race with a concurrent cancel/dispose/recreate of _persistDebounce.
        CancellationTokenSource? debounce;
        lock (_sync)
        {
            debounce = _persistDebounce;
            _persistDebounce = null;
        }
        debounce?.Cancel();
        debounce?.Dispose();
        _shutdown.Dispose();
    }

    public Task BeginLauncherDrainAsync()
    {
        _preserveManagedServersOnShutdown = true;
        // Power actions run on the Blazor dispatcher. Blocking here prevents the
        // asynchronous file-save continuation from returning to that dispatcher.
        return PersistStateSnapshotAsync(CancellationToken.None);
    }

    private async Task ReconcileLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Quasar reconciliation loop iteration failed.");
            }

            try
            {
                await Task.Delay(ReconcileInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        List<ReconcileRequest> actions = new();
        List<(string UniqueName, DedicatedServerProcessPriority Priority, string Phase)> priorityActions = new();
        List<(string UniqueName, string Affinity, string Phase)> affinityActions = new();
        List<(string UniqueName, DedicatedServerDefinition Definition)> agentDeploymentChecks = new();
        List<(string UniqueName, DedicatedServerRestartInfo Restart)> recoveredRestarts = new();
        List<(string UniqueName, string Message)> pausedHealthRestarts = new();
        var agents = BuildAgentLookup();
        var now = DateTimeOffset.UtcNow;
        // Timeouts use this one: a host that wakes from sleep must not find every server silent.
        var awakeNow = AwakeClock.Now;
        RefreshStartupLogActivity(agents, now);
        var healthChanged = false;

        lock (_sync)
        {
            foreach (var state in _states.Values)
            {
                var processActive = IsProcessActive(state.Process);
                var goalState = state.Definition.GoalState;
                var agent = agents.TryGetValue(state.UniqueName, out var currentAgent) ? currentAgent : null;

                // The backup owns its save/stop sequence. A reconcile-driven stop
                // could otherwise compete with it or force-kill its graceful stop.
                if (_restoreCoordinator.IsBackupInProgress(state.UniqueName))
                    continue;

                // A process launched just before Quasar stopped, without a saved pid: its agent's
                // hello names it. Adopt it, or give up waiting once the window has passed (SE-2359).
                if (state.OrphanWatchUntilAwake is { } orphanWatchUntil && !processActive && !state.StartInProgress)
                {
                    if (agent?.Hello?.ProcessId is int orphanPid and > 0 && TryAdoptProcess(orphanPid, out var orphan))
                    {
                        state.StartedAtUtc = state.LaunchingSinceUtc ?? now;
                        AdoptProcess(state, orphan, DedicatedServerProcessState.Starting);
                        processActive = true;
                        healthChanged = true;
                    }
                    else if (awakeNow >= orphanWatchUntil)
                    {
                        state.OrphanWatchUntilAwake = null;
                        state.LaunchingSinceUtc = null;
                        healthChanged = true;
                    }
                }

                if (!processActive &&
                    !state.StartInProgress &&
                    state.State == DedicatedServerProcessState.Stopping)
                {
                    state.State = DedicatedServerProcessState.Stopped;
                    state.StopRequested = false;
                    state.IsRestartPending = false;
                    state.LastMessage = "Stopped.";
                    ResetHealthTracking(state);
                    healthChanged = true;
                }

                // A relaunch in launch preparation is cancelled by the stop below instead;
                // marking it Stopped here would let a restore or import pass its checks (SE-2361).
                if (!processActive &&
                    !state.StartInProgress &&
                    goalState == DedicatedServerGoalState.Off &&
                    state.State == DedicatedServerProcessState.Restarting)
                {
                    state.State = DedicatedServerProcessState.Stopped;
                    state.StopRequested = false;
                    state.IsRestartPending = false;
                    state.LastMessage = "Restart cancelled.";
                    ResetHealthTracking(state);
                    healthChanged = true;
                }

                if (agent?.Snapshot is not null)
                    state.LastAgentTelemetryAwake = agent.LastSnapshotReceivedAwake;
                else if (processActive && state.State == DedicatedServerProcessState.Running)
                    state.LastAgentTelemetryAwake ??= awakeNow;

                // An admin stopping the server is the acknowledgement that resumes paused restarts.
                if (!processActive && goalState == DedicatedServerGoalState.Off)
                    ResumeHealthRestarts(state);

                var health = EvaluateHealth(
                    state,
                    agent,
                    now,
                    awakeNow,
                    _options.DisableServerHealthMonitoring);
                if (state.HealthRestartsPaused && health.State == DedicatedServerHealthState.Unhealthy)
                    health = health with { Summary = health.Summary + " " + HealthRestartsPausedText };

                if (state.HealthState != health.State ||
                    !string.Equals(state.HealthSummary, health.Summary, StringComparison.Ordinal))
                {
                    state.HealthState = health.State;
                    state.HealthSummary = health.Summary;
                    healthChanged = true;
                }

                state.SimulationProgressScore = health.SimulationProgressScore;
                state.SimulationProgressWindowSeconds = health.SimulationProgressWindowSeconds;
                state.SimulationFramesAdvanced = health.SimulationFramesAdvanced;

                if (processActive &&
                    state.State is DedicatedServerProcessState.Starting or DedicatedServerProcessState.Restarting &&
                    agent?.IsConnected == true &&
                    agent.Snapshot?.IsRunning == true &&
                    !IsAwaitingRestartExit(state.StartedAtUtc, state.LastRestart))
                {
                    state.State = DedicatedServerProcessState.Running;
                    state.LastMessage = "Server online.";
                    state.LatestErrorLogLine = string.Empty;
                    state.LatestErrorLogKind = string.Empty;
                    state.AgentAttachRetryAttempts = 0;
                    state.AgentWatchSinceUtc = null;
                    state.LastStartupLogActivityUtc = null;
                    state.LastStartupLogActivityKind = string.Empty;
                    healthChanged = true;
                }

                if (processActive &&
                    state.State == DedicatedServerProcessState.Running &&
                    agent?.IsConnected == true &&
                    agent.Snapshot?.IsRunning == true &&
                    CompletePendingRestart(state, DedicatedServerRestartOutcome.Recovered, now))
                {
                    recoveredRestarts.Add((state.UniqueName, Clone(state.LastRestart!)));
                    healthChanged = true;
                }

                if (processActive &&
                    state.State == DedicatedServerProcessState.Running &&
                    agent?.IsConnected == true)
                {
                    agentDeploymentChecks.Add((state.UniqueName, state.Definition.Clone()));
                }

                if (processActive &&
                    state.State == DedicatedServerProcessState.Running &&
                    health.State is DedicatedServerHealthState.Healthy or DedicatedServerHealthState.Warning &&
                    agent?.IsConnected == true &&
                    agent.Snapshot is not null)
                {
                    if (state.LastAppliedProcessPriority != state.Definition.ReadyProcessPriority &&
                        state.LastFailedProcessPriority != state.Definition.ReadyProcessPriority)
                        priorityActions.Add((state.UniqueName, state.Definition.ReadyProcessPriority, "ready"));

                    // Re-pin threads spawned during world load and pick up live config edits
                    // (a saved change kicks a reconcile via HandleCatalogChanged), all without
                    // restarting the process.
                    if (state.LastAppliedCpuAffinity != state.Definition.CpuAffinity &&
                        state.LastFailedCpuAffinity != state.Definition.CpuAffinity)
                        affinityActions.Add((state.UniqueName, state.Definition.CpuAffinity, "ready"));
                }

                if (agent?.IsConnected == true && agent.Snapshot?.IsRunning == true)
                    state.AwaitingAdoptedAgent = false;

                if (goalState == DedicatedServerGoalState.On)
                {
                    if (IsShuttingDown)
                    {
                        // Quasar is going down: no starts or automatic restarts. The agents
                        // have just been disconnected, which would read as unhealthy servers.
                    }
                    else if (!processActive &&
                             state.State == DedicatedServerProcessState.Stopped &&
                             state.OrphanWatchUntilAwake is null)
                    {
                        actions.Add(new(state.UniqueName, ReconcileAction.Start, "goal state is on"));
                    }
                    else if (processActive &&
                             health.State == DedicatedServerHealthState.Unhealthy &&
                             state.Definition.AutoRestartOnUnhealthy &&
                             !state.AwaitingAdoptedAgent &&
                             state.State == DedicatedServerProcessState.Starting)
                    {
                        actions.Add(new(state.UniqueName, ReconcileAction.RetryAttach, health.Summary));
                    }
                    else if (processActive &&
                             health.State == DedicatedServerHealthState.Unhealthy &&
                             state.Definition.AutoRestartOnUnhealthy &&
                             !state.AwaitingAdoptedAgent &&
                             state.State == DedicatedServerProcessState.Running &&
                             !state.HealthRestartsPaused &&
                             CanScheduleHealthRestart(state, now))
                    {
                        if (TryReserveHealthRestart(state, now))
                        {
                            state.LastHealthRecoveryActionUtc = now;
                            actions.Add(new(
                                state.UniqueName,
                                ReconcileAction.Restart,
                                health.Summary,
                                DedicatedServerRestartCause.HealthPolicy));
                        }
                        else
                        {
                            var message = $"Quasar restarted this server {HealthRestartLimit} times in {(int)HealthRestartWindow.TotalMinutes} minutes for failing health checks and has paused automatic health restarts. Last problem: {health.Summary} Check the server, then restart or stop it yourself to resume them.";
                            SetAttention(state, message, now);
                            pausedHealthRestarts.Add((state.UniqueName, message));
                            healthChanged = true;
                        }
                    }
                    else if (processActive &&
                             state.State == DedicatedServerProcessState.Running &&
                             ShouldMaximumUptimeRestartFire(state, now))
                    {
                        if (CanRunPlannedRestart(state))
                        {
                            actions.Add(new(
                                state.UniqueName,
                                ReconcileAction.Restart,
                                $"Maximum uptime {state.Definition.MaximumUptime} reached.",
                                DedicatedServerRestartCause.MaximumUptime));
                        }
                        else
                        {
                            state.LastMessage = "Maximum uptime restart delayed; another server is stopping or restarting.";
                            healthChanged = true;
                        }
                    }
                    else if (processActive &&
                             state.State == DedicatedServerProcessState.Running &&
                             ShouldScheduledRestartFire(state, now, consume: CanRunPlannedRestart(state)))
                    {
                        if (state.LastScheduledRestartUtc == now)
                        {
                            actions.Add(new(
                                state.UniqueName,
                                ReconcileAction.Restart,
                                $"Scheduled restart at {state.Definition.DailyRestartTimeLocal}.",
                                DedicatedServerRestartCause.Scheduled));
                        }
                        else
                        {
                            state.LastMessage = "Scheduled restart delayed; another server is stopping or restarting.";
                            healthChanged = true;
                        }
                    }
                }
                else
                {
                    // A start still preparing its launch is cancelled rather than stopped later.
                    if ((processActive || state.StartInProgress) && state.State != DedicatedServerProcessState.Stopping)
                        actions.Add(new(state.UniqueName, ReconcileAction.Stop, "goal state is off"));
                }
            }
        }

        if (healthChanged)
            NotifyChanged();

        foreach (var (uniqueName, message) in pausedHealthRestarts)
            _logger.LogWarning("Server {UniqueName} needs an admin: {Message}", uniqueName, message);

        foreach (var (uniqueName, restart) in recoveredRestarts)
        {
            _logger.LogInformation(
                "Server {UniqueName} recovered after {RestartCause} restart requested at {RequestedAtUtc}: {Reason}",
                uniqueName,
                restart.Cause,
                restart.RequestedAtUtc,
                restart.Reason);
        }

        foreach (var (uniqueName, priority, phase) in priorityActions)
            TryApplyProcessPriority(uniqueName, priority, phase);

        foreach (var (uniqueName, affinity, phase) in affinityActions)
            TryApplyCpuAffinity(uniqueName, affinity, phase);

        foreach (var (uniqueName, definition) in agentDeploymentChecks)
            WarnIfAgentDeploymentMismatch(uniqueName, definition);

        foreach (var request in actions)
        {
            if (cancellationToken.IsCancellationRequested || IsShuttingDown)
                break;

            switch (request.Action)
            {
                case ReconcileAction.Start:
                    await StartServerAsync(request.UniqueName, cancellationToken);
                    break;

                case ReconcileAction.Stop:
                    await StopServerAsync(request.UniqueName, cancellationToken);
                    break;

                case ReconcileAction.Restart:
                    await RestartServerAsync(
                        request.UniqueName,
                        request.RestartCause,
                        request.Reason,
                        cancellationToken);
                    break;

                case ReconcileAction.RetryAttach:
                    await RetryAgentAttachAsync(request.UniqueName, request.Reason, cancellationToken);
                    break;
            }
        }
    }

    private async Task RetryAgentAttachAsync(string uniqueName, string reason, CancellationToken cancellationToken)
    {
        ManagedServerState? state;
        DedicatedServerDefinition definition;
        Process? process;
        int attempt;
        int maxAttempts;
        int retryDelaySeconds;
        var faulted = false;
        DedicatedServerRestartInfo? restart = null;

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out state))
                return;

            process = state.Process;
            if (state.State != DedicatedServerProcessState.Starting || !IsProcessActive(process))
                return;

            definition = state.Definition.Clone();
            maxAttempts = EffectiveAgentAttachRetryAttempts(definition);
            retryDelaySeconds = Math.Max(0, definition.AgentAttachRetryDelaySeconds);
            attempt = state.AgentAttachRetryAttempts + 1;
            state.AgentAttachRetryAttempts = Math.Min(attempt, maxAttempts);
            state.StopRequested = true;
            MarkExpectedDiagnosticExit(state);
            state.IsRestartPending = false;
            state.State = DedicatedServerProcessState.Stopping;

            if (attempt > maxAttempts)
            {
                faulted = true;
                state.LastMessage = $"Quasar.Agent did not attach after {maxAttempts} attempt(s). Faulting.";
            }
            else
            {
                state.LastMessage = $"Quasar.Agent attach timed out ({attempt}/{maxAttempts}). Retrying in {retryDelaySeconds}s.";
                restart = SetRestartRequested(
                    state,
                    DedicatedServerRestartCause.AgentAttachRecovery,
                    $"{reason} Attach attempt {attempt}/{maxAttempts} timed out.",
                    DateTimeOffset.UtcNow);
            }
        }

        if (restart is not null)
            LogRestartRequested(uniqueName, restart);

        NotifyChanged();

        if (IsProcessActive(process))
        {
            try
            {
                _logger.LogWarning(
                    "Quasar.Agent attach timed out for server {UniqueName}. Killing starting process. Attempt {Attempt}/{MaxAttempts}. Reason: {Reason}",
                    uniqueName,
                    Math.Min(attempt, maxAttempts),
                    maxAttempts,
                    reason);
                process!.Kill(entireProcessTree: true);
                await WaitForExitAsync(process, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                // Process exited between active check and kill/wait.
            }
        }

        if (!IsProcessActive(process))
            await HandleProcessExitedAsync(uniqueName, process!);

        if (faulted)
        {
            lock (_sync)
            {
                if (_states.TryGetValue(uniqueName, out state))
                {
                    state.Process = null;
                    state.ProcessId = null;
                    state.State = DedicatedServerProcessState.Faulted;
                    state.StopRequested = false;
                    state.IsRestartPending = false;
                    state.StartedAtUtc = null;
                    state.StoppedAtUtc = DateTimeOffset.UtcNow;
                    state.LastMessage = $"Quasar.Agent did not attach after {maxAttempts} attempt(s). {reason}";
                    CompletePendingRestart(state, DedicatedServerRestartOutcome.Failed, state.StoppedAtUtc.Value);
                    ResetHealthTracking(state);
                }
            }

            _logger.LogWarning(
                "Server {UniqueName} agent-attach recovery failed after {MaxAttempts} attempts: {Reason}",
                uniqueName,
                maxAttempts,
                reason);
            NotifyChanged();
            return;
        }

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out state) ||
                state.Definition.GoalState != DedicatedServerGoalState.On ||
                state.StopRequested && state.State != DedicatedServerProcessState.Stopped)
            {
                return;
            }

            state.State = DedicatedServerProcessState.Restarting;
            state.IsRestartPending = true;
            state.StopRequested = false;
            state.LastMessage = $"Retrying Quasar.Agent attach in {retryDelaySeconds}s.";
        }

        NotifyChanged();

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(retryDelaySeconds), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out state) ||
                state.Definition.GoalState != DedicatedServerGoalState.On ||
                state.StopRequested ||
                state.State != DedicatedServerProcessState.Restarting)
            {
                return;
            }
        }

        await StartServerAsync(uniqueName, cancellationToken);
    }

    private async Task StartProcessAsync(ManagedServerState state, CancellationToken cancellationToken)
    {
        var definition = state.Definition;
        if (string.IsNullOrWhiteSpace(definition.WorldSaveName))
        {
            SetFaulted(state.UniqueName, "World save required.");
            return;
        }

        if (ServerRestoreMarker.GetInterruptedRestoreMessage(state.UniqueName) is { } interruptedRestore)
        {
            SetFaulted(state.UniqueName, interruptedRestore);
            return;
        }

        if (!_runtimeWarmup.IsReady)
        {
            SetStopped(state.UniqueName, _runtimeWarmup.BlockLaunchMessage);
            return;
        }

        ResolvedDedicatedServerRuntime runtime;
        SetRuntimeMessage(state.UniqueName, "Resolving managed runtime.");
        try
        {
            runtime = await _runtimeResolver.ResolveAsync(definition, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            SetFaulted(state.UniqueName, exception.Message);
            _logger.LogWarning(exception, "Failed resolving managed runtime for server {UniqueName}.", state.UniqueName);
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();

        var executablePath = runtime.ExecutablePath;
        var workingDirectory = runtime.WorkingDirectory;
        if (!File.Exists(executablePath))
        {
            SetFaulted(state.UniqueName, $"Executable not found: {executablePath}");
            return;
        }

        if (!Directory.Exists(workingDirectory))
        {
            SetFaulted(state.UniqueName, $"Working directory not found: {workingDirectory}");
            return;
        }

        // LEGACY-MAGNETAR-COMPAT: choose the launch-argument dialect from the resolved
        // launcher so a pre-2.3.3.0 Magnetar still gets flags it understands. Remove in the
        // first 2027 Quasar release and always prepare with MagnetarLaunchArgumentStyle.Current.
        var launchArgumentStyle = MagnetarLegacyLaunchCompatibility.Detect(executablePath);
        if (launchArgumentStyle == MagnetarLaunchArgumentStyle.Legacy)
        {
            _logger.LogInformation(
                "Server {UniqueName} runs a Magnetar build older than {FirstCurrentVersion} ({ExecutablePath}); using legacy consent and GitHub token launch arguments.",
                state.UniqueName,
                MagnetarLegacyLaunchCompatibility.FirstCurrentVersion,
                executablePath);
        }

        PreparedDedicatedServerLaunch launch;
        SetRuntimeMessage(state.UniqueName, "Preparing dedicated server runtime.");
        try
        {
            launch = await _runtimePreparer.PrepareAsync(definition, runtime.DedicatedServer64Path, launchArgumentStyle, cancellationToken, magnetarExecutablePath: executablePath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            SetFaulted(state.UniqueName, exception.Message);
            _logger.LogWarning(exception, "Failed preparing runtime files for server {UniqueName}.", state.UniqueName);
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();

        var compatibilityIssue = WorldStartupCompatibilityGuard.Check(launch.WorldPath);
        if (compatibilityIssue is not null)
        {
            SetFaulted(state.UniqueName, compatibilityIssue.Message);
            _logger.LogWarning(
                "Blocked server {UniqueName} startup because the world is incompatible with disabled oxygen. References: {References}",
                state.UniqueName,
                string.Join(", ", compatibilityIssue.References.Select(reference =>
                    reference.LineNumber is > 0
                        ? $"{reference.Token} at {reference.RelativePath}:{reference.LineNumber.Value}"
                        : $"{reference.Token} at {reference.RelativePath}")));
            return;
        }

        PruneDedicatedServerLogFiles(state.UniqueName, launch.DedicatedServerAppDataPath, definition.DsLogFilesToKeep);
        cancellationToken.ThrowIfCancellationRequested();

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = launch.Arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
            EnableRaisingEvents = true,
        };

        process.StartInfo.Environment.Remove("QUASAR_LAUNCHER_TOKEN");
        process.StartInfo.Environment["QUASAR_UNIQUE_NAME"] = definition.UniqueName;
        process.StartInfo.Environment.Remove("QUASAR_PLAYER_WHITELIST");
        process.StartInfo.Environment.Remove("QUASAR_PLAYER_ACCESS_REVISION");
        var accessSettings = _playerAccess?.GetSettings();
        var accessPolicy = accessSettings?.Policies.FirstOrDefault(p => p.Target == "server:" + definition.UniqueName);
        if (accessPolicy is not null)
        {
            process.StartInfo.Environment["QUASAR_PLAYER_WHITELIST"] = accessPolicy.Enabled ? "true" : "false";
            process.StartInfo.Environment["QUASAR_PLAYER_ACCESS_REVISION"] = accessSettings!.Revision.ToString(CultureInfo.InvariantCulture);
        }
        process.StartInfo.Environment["QUASAR_BASE_URL"] = _options.BaseUrl;
        if (_agentTokens is not null)
            process.StartInfo.Environment[AgentSocketToken.EnvironmentVariable] = _agentTokens.ForServer(definition.UniqueName);
        process.StartInfo.Environment["MAGNETAR_HOST_ID"] = _options.HostId;
        process.StartInfo.Environment["QUASAR_DS_APPDATA_PATH"] = launch.DedicatedServerAppDataPath;
        process.StartInfo.Environment["QUASAR_MAGNETAR_APPDATA_PATH"] = launch.MagnetarAppDataPath;
        process.StartInfo.Environment["QUASAR_DS64_PATH"] = launch.DedicatedServer64Path;
        process.StartInfo.Environment["QUASAR_WORLD_PATH"] = launch.WorldPath;
        process.StartInfo.Environment["QUASAR_DS_CONFIG_PATH"] = launch.RuntimeConfigPath;
        process.StartInfo.Environment["QUASAR_LAST_SESSION_PATH"] = launch.LastSessionPath;
        ConfigureNativeLibrarySearchPath(process.StartInfo, runtime.NativeLibrarySearchPaths);

        // Pulsar (inside Magnetar) authenticates its plugin-hub fetches with the token from
        // PULSAR_GITHUB_TOKEN. The environment is only readable by the process owner, unlike
        // /proc/<pid>/cmdline, so the token must never be added to the launch arguments.
        if (!string.IsNullOrWhiteSpace(launch.GitHubToken))
            process.StartInfo.Environment[PulsarGitHubTokenVariableName] = launch.GitHubToken;
        ApplySteamLoginToken(process.StartInfo, launch.SteamLoginToken);

        // How the agent should behave when it loses contact with Quasar: keep the
        // server running and reconnect, and only save+stop after the configured
        // offline window (zero/negative = stop promptly once Quasar is gone).
        process.StartInfo.Environment["QUASAR_AGENT_OFFLINE_SHUTDOWN_SECONDS"] =
            _options.AgentOfflineShutdownSeconds.ToString(CultureInfo.InvariantCulture);
        process.StartInfo.Environment["QUASAR_AGENT_RECONNECT_INTERVAL_SECONDS"] =
            _options.AgentReconnectIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        process.StartInfo.Environment["QUASAR_AGENT_RECONNECT_JITTER_SECONDS"] =
            _options.AgentReconnectJitterSeconds.ToString(CultureInfo.InvariantCulture);
        process.StartInfo.Environment["QUASAR_AGENT_PROFILER_MODE"] =
            DedicatedServerCatalog.NormalizeProfilerMode(string.IsNullOrWhiteSpace(definition.AgentProfilerMode)
                ? _options.AgentProfilerMode
                : definition.AgentProfilerMode);

        // Activate the PluginSdk QuasarLogSink inside the dedicated server: any
        // non-empty QUASAR_AGENT value makes plugins emit structured JSON log
        // lines through the agent relay (LogEnvironment.IsManagedByQuasar).
        process.StartInfo.Environment["QUASAR_AGENT"] = definition.UniqueName;

        string? diagnosticDirectory = _diagnostics?.Configure(process.StartInfo, new()
        {
            ["serverId"] = definition.UniqueName, ["role"] = "dedicated-server",
            ["launchAttempt"] = Guid.NewGuid().ToString("N"),
        });
        process.Exited += async (_, _) => await HandleProcessExitedAsync(state.UniqueName, process);
        LogManagedServerLaunchEnvironment(definition, process.StartInfo);

        // If Quasar dies before the pid is saved, the next worker can't adopt the server by pid.
        // The launch goes on disk first, so that worker waits for the server's agent instead of
        // starting a second copy (SE-2359).
        lock (_sync)
            state.LaunchingSinceUtc = DateTimeOffset.UtcNow;
        try
        {
            await PersistStateSnapshotAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not save the launch of server {UniqueName}.", state.UniqueName);
        }

        var processStartedAtUtc = DateTimeOffset.UtcNow;
        var processStartedAwake = AwakeClock.Now;
        try
        {
            if (!process.Start())
            {
                SetFaulted(state.UniqueName, "Process start returned false.");
                process.Dispose();
                return;
            }
            _diagnostics?.Started(diagnosticDirectory, process);
        }
        catch (Exception exception)
        {
            SetFaulted(state.UniqueName, exception.Message);
            process.Dispose();
            return;
        }

        var discardStartedProcess = false;
        lock (_sync)
        {
            if (!_states.TryGetValue(state.UniqueName, out var current))
            {
                discardStartedProcess = true;
            }
            else if (current.StopRequested || cancellationToken.IsCancellationRequested)
            {
                current.State = DedicatedServerProcessState.Stopping;
                current.LastMessage = "Killing cancelled start.";
                current.IsRestartPending = false;
                discardStartedProcess = true;
            }
            else
            {
                var restartPending = current.LastRestart?.Outcome == DedicatedServerRestartOutcome.Pending;
                current.Process = process;
                current.LaunchingSinceUtc = null;
                current.DiagnosticDirectory = diagnosticDirectory;
                current.State = DedicatedServerProcessState.Starting;
                current.ProcessId = process.Id;
                current.StartedAtUtc = processStartedAtUtc;
                current.AgentWatchSinceUtc = current.StartedAtUtc;
                current.AgentWatchSinceAwake = processStartedAwake;
                current.AwaitingAdoptedAgent = false;
                current.LastStartupLogActivityUtc = null;
                current.LastStartupLogActivityKind = string.Empty;
                current.StoppedAtUtc = null;
                current.LastExitCode = null;
                current.AttentionMessage = string.Empty;
                current.AttentionAtUtc = null;
                current.LastMessage = restartPending
                    ? BuildRestartMessage(current.LastRestart!)
                    : "Process started; waiting for server online signal.";
                current.StandardOutputLogPath = string.Empty;
                current.StandardErrorLogPath = string.Empty;
                // IsRestartPending means the current process is expected to exit
                // for an in-game restart command. Once its replacement launches,
                // normal startup/attach and crash-retry policy must apply again.
                current.IsRestartPending = false;
                current.StopRequested = false;
                current.ModDownloadFailures.Clear();
                current.LastAppliedProcessPriority = null;
                current.LastFailedProcessPriority = null;
                current.ProcessPriorityWarning = string.Empty;
                current.LastAppliedCpuAffinity = null;
                current.LastFailedCpuAffinity = null;
                ResetHealthTracking(current);
            }
        }

        if (discardStartedProcess)
        {
            if (diagnosticDirectory is not null) DiagnosticCollector.ExpectExit(diagnosticDirectory);
            try
            {
                process.Kill(entireProcessTree: true);
                await WaitForExitAsync(process, CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
            }

            process.Dispose();
            SetStopped(state.UniqueName, "Start cancelled.");
            return;
        }

        _logger.LogInformation("Started server {UniqueName} with pid {Pid}.", state.UniqueName, process.Id);
        TryApplyProcessPriority(state.UniqueName, process, definition.StartupProcessPriority, "startup");
        TryApplyCpuAffinity(state.UniqueName, definition.CpuAffinity, "startup");
        NotifyChanged();

        _ = PumpStandardOutputAsync(process.StandardOutput, state.UniqueName, _shutdown.Token, diagnosticDirectory);
        _ = DrainStandardErrorAsync(process.StandardError, _shutdown.Token, diagnosticDirectory);

        // Save the new process ID now rather than after the persist debounce. If Quasar
        // dies before it is on disk, the next worker can't adopt the running server and
        // starts a second copy of it.
        try
        {
            await PersistStateSnapshotAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not save the process ID of server {UniqueName}.", state.UniqueName);
        }
    }

    private static void ConfigureNativeLibrarySearchPath(
        ProcessStartInfo startInfo,
        IReadOnlyList<string> nativeLibrarySearchPaths)
    {
        if (!OperatingSystem.IsLinux() || nativeLibrarySearchPaths.Count == 0)
            return;

        const string variableName = "LD_LIBRARY_PATH";
        var paths = nativeLibrarySearchPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();
        if (paths.Count == 0)
            return;

        if (startInfo.Environment.TryGetValue(variableName, out var existingValue) &&
            !string.IsNullOrWhiteSpace(existingValue))
        {
            paths.AddRange(existingValue.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        startInfo.Environment[variableName] = string.Join(
            Path.PathSeparator,
            paths.Distinct(StringComparer.Ordinal));
    }

    private const string PulsarGitHubTokenVariableName = "PULSAR_GITHUB_TOKEN";
    private const string RedactedValue = "<redacted>";

    // Environment variables whose values are secrets and must be masked whenever the
    // launch environment is written to a log.
    private static readonly HashSet<string> SecretEnvironmentVariableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        PulsarGitHubTokenVariableName,
        MagnetarSteamLoginToken.EnvironmentVariable,
        AgentSocketToken.EnvironmentVariable,
        "QUASAR_LAUNCHER_TOKEN",
    };

    // The server's Steam game server login token, set only when one is configured. Like the GitHub token it goes
    // through the environment, never the arguments; a value inherited from Quasar's own environment is dropped, so
    // only the server it belongs to logs in with it.
    internal static void ApplySteamLoginToken(ProcessStartInfo startInfo, string? token)
    {
        startInfo.Environment.Remove(MagnetarSteamLoginToken.EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(token))
            startInfo.Environment[MagnetarSteamLoginToken.EnvironmentVariable] = token;
    }

    private void LogManagedServerLaunchEnvironment(DedicatedServerDefinition definition, ProcessStartInfo startInfo)
    {
        if (!definition.LogLaunchEnvironment)
            return;

        _logger.LogWarning(
            "Managed server launch environment logging is enabled. These logs may contain secrets.{NewLine}{LaunchEnvironment}",
            Environment.NewLine,
            DescribeLaunchEnvironment(definition.UniqueName, startInfo));
    }

    internal static string DescribeLaunchEnvironment(string uniqueName, ProcessStartInfo startInfo)
    {
        var environment = string.Join(
            Environment.NewLine,
            startInfo.Environment
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}={RedactEnvironmentValue(pair.Key, pair.Value)}"));

        return string.Join(
            Environment.NewLine,
            $"Server={uniqueName}",
            $"FileName={startInfo.FileName}",
            $"Arguments={RedactLaunchArguments(startInfo.Arguments)}",
            $"WorkingDirectory={startInfo.WorkingDirectory}",
            "Environment:",
            environment);
    }

    private static string? RedactEnvironmentValue(string name, string? value) =>
        (SecretEnvironmentVariableNames.Contains(name) || name.StartsWith("QSR_MANAGED_", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrEmpty(value) ? RedactedValue : value;

    /// <summary>Masks a launch token in log text, which can hold a server's command line.</summary>
    internal static string RedactLogText(string text) =>
        text.Contains("token", StringComparison.OrdinalIgnoreCase) ? RedactLaunchArguments(text) : text;

    // Quasar strips -github-token from user-supplied arguments, but the LEGACY-MAGNETAR-COMPAT
    // path still emits it for pre-2.3.3.0 builds, so it must stay redacted in this log. Keep
    // the redaction even after the compat code is removed, as a safety net.
    // -loginToken is stripped from user arguments as well (DedicatedServerRuntimePreparer), and redacted here as a
    // safety net.
    private static string RedactLaunchArguments(string arguments) =>
        DedicatedServerRuntimePreparer.SteamLoginTokenOptionPattern.Replace(
            Regex.Replace(
                arguments,
                @"(?<!\S)(-github-token)(?!\S)(?:\s+(?:""(?:""""|\\.|[^""])*""|\S+))?",
                $"$1 {RedactedValue}",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            "-loginToken " + RedactedValue);

    private void SetRuntimeMessage(string uniqueName, string message)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            state.LastMessage = message;
        }

        NotifyChanged();
    }

    private void TryApplyProcessPriority(string uniqueName, DedicatedServerProcessPriority priority, string phase)
    {
        Process? process;
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            if (state.LastAppliedProcessPriority == priority)
                return;

            if (state.LastFailedProcessPriority == priority)
                return;

            process = state.Process;
            if (!IsProcessActive(process))
                return;
        }

        if (!TryApplyProcessPriority(uniqueName, process!, priority, phase))
        {
            lock (_sync)
            {
                if (_states.TryGetValue(uniqueName, out var state))
                    state.LastFailedProcessPriority = priority;
            }
            return;
        }

        lock (_sync)
        {
            if (_states.TryGetValue(uniqueName, out var state))
            {
                state.LastAppliedProcessPriority = priority;
                state.LastFailedProcessPriority = null;
            }
        }

        SetProcessPriorityWarning(uniqueName, string.Empty);
    }

    private bool TryApplyProcessPriority(string uniqueName, Process process, DedicatedServerProcessPriority priority, string phase)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                process.PriorityClass = ToWindowsPriority(priority);
                _logger.LogInformation("Applied {Phase} priority {Priority} to server {UniqueName}.", phase, priority, uniqueName);
                return true;
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return TryApplyUnixNice(uniqueName, process.Id, priority, phase);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed applying {Phase} priority {Priority} to server {UniqueName}.", phase, priority, uniqueName);
        }

        return false;
    }

    private static ProcessPriorityClass ToWindowsPriority(DedicatedServerProcessPriority priority) => priority switch
    {
        DedicatedServerProcessPriority.Low => ProcessPriorityClass.Idle,
        DedicatedServerProcessPriority.BelowNormal => ProcessPriorityClass.BelowNormal,
        DedicatedServerProcessPriority.AboveNormal => ProcessPriorityClass.AboveNormal,
        DedicatedServerProcessPriority.High => ProcessPriorityClass.High,
        _ => ProcessPriorityClass.Normal,
    };

    private bool TryApplyUnixNice(string uniqueName, int processId, DedicatedServerProcessPriority priority, string phase)
    {
        var nice = priority switch
        {
            DedicatedServerProcessPriority.Low => 10,
            DedicatedServerProcessPriority.BelowNormal => 5,
            DedicatedServerProcessPriority.AboveNormal => -5,
            DedicatedServerProcessPriority.High => -10,
            _ => 0,
        };

        try
        {
            // Nice is per thread on Linux, and renicing the pid only changes
            // the main thread. Null where /proc can't be read.
            var pending = LinuxThreadsNotAtNice(processId, nice);

            // Nothing to do when every thread already runs at that nice, as a
            // plain start does for Normal.
            if (pending is { Count: 0 })
                return true;

            var useHelper = File.Exists(ReniceHelperPath);
            var tool = useHelper ? ReniceHelperPath : "renice";

            // The helper renices every thread of the process it gets, renice
            // takes all the thread ids.
            var (exitCode, stdout, stderr) = RunNiceTool(
                tool,
                useHelper ? $"{nice} {processId}" : $"-n {nice} -p {string.Join(' ', pending ?? [processId])}");
            pending = LinuxThreadsNotAtNice(processId, nice);

            // Helpers built before SE1-0260 only change the thread they get.
            if (useHelper && exitCode == 0 && pending is { Count: > 0 })
            {
                _logger.LogInformation(
                    "{Tool} only reniced the main thread of server {UniqueName}; renicing {Count} threads one by one. Reinstall it to do this in one call.",
                    tool,
                    uniqueName,
                    pending.Count);
                foreach (var threadId in pending)
                    RunNiceTool(tool, $"{nice} {threadId}");
                pending = LinuxThreadsNotAtNice(processId, nice);
            }

            // Where /proc is readable, every live thread has to have the nice.
            // Threads that exit meanwhile make renice fail for their ids.
            if (pending == null ? exitCode == 0 : pending.Count == 0)
            {
                _logger.LogInformation(
                    "Applied {Phase} nice {Nice} to server {UniqueName} using {Tool}.",
                    phase,
                    nice,
                    uniqueName,
                    tool);
                return true;
            }

            _logger.LogWarning(
                "{Tool} failed applying {Phase} nice {Nice} to server {UniqueName}. ExitCode={ExitCode}. ThreadsLeft={ThreadsLeft}. Stdout={Stdout}. Stderr={Stderr}",
                tool,
                phase,
                nice,
                uniqueName,
                exitCode,
                pending?.Count,
                TrimForLog(stdout),
                TrimForLog(stderr));

            if (DescribeNiceFailure(useHelper, nice, priority, stderr) is { } warning)
            {
                _logger.LogWarning("{Message}", warning);
                SetProcessPriorityWarning(uniqueName, warning);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed applying Unix nice for server {UniqueName}.", uniqueName);
        }

        return false;
    }

    // What the admin has to do when the nice couldn't be applied, or null
    // when there is no fix to suggest.
    internal static string? DescribeNiceFailure(bool useHelper, int nice, DedicatedServerProcessPriority priority, string stderr)
    {
        if (!useHelper)
            return nice < 0 ? $"Install {ReniceHelperPath} to use {priority} process priority on Linux." : null;

        // Quasar updates never rebuild the helper, and older ones don't know
        // the current Magnetar launcher names.
        return stderr.Contains("not a supported Magnetar launcher")
            ? $"{ReniceHelperPath} does not accept this Magnetar launcher and may be outdated. " +
              "Reinstall it with install.sh --install-renice-helper --no-build --no-enable from the Quasar install folder."
            : null;
    }

    // Kept apart from LastMessage, which status updates overwrite, so the
    // warning stays on the server until a priority applies.
    private void SetProcessPriorityWarning(string uniqueName, string warning)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state) || state.ProcessPriorityWarning == warning)
                return;

            state.ProcessPriorityWarning = warning;
        }

        NotifyChanged();
    }

    private static (int ExitCode, string Stdout, string Stderr) RunNiceTool(string fileName, string arguments)
    {
        using var tool = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };

        if (!tool.Start())
            return (-1, string.Empty, string.Empty);

        var stdout = tool.StandardOutput.ReadToEnd();
        var stderr = tool.StandardError.ReadToEnd();
        tool.WaitForExit(3000);
        return (tool.ExitCode, stdout, stderr);
    }

    private static List<int>? LinuxThreadsNotAtNice(int processId, int nice) =>
        ReadLinuxThreadNices(processId)?.Where(thread => thread.Value != nice).Select(thread => thread.Key).ToList();

    // Nice of each thread of a process by thread id, from /proc/<pid>/task.
    // Null when it can't be read, for example on macOS or after an exit.
    internal static Dictionary<int, int>? ReadLinuxThreadNices(int processId)
    {
        try
        {
            var nices = new Dictionary<int, int>();
            foreach (var task in Directory.EnumerateDirectories($"/proc/{processId}/task"))
            {
                string stat;
                try
                {
                    stat = File.ReadAllText(Path.Combine(task, "stat"));
                }
                catch (IOException)
                {
                    continue; // The thread exited.
                }

                if (!int.TryParse(Path.GetFileName(task), out var threadId) || ParseLinuxNice(stat) is not { } nice)
                    return null;

                nices[threadId] = nice;
            }

            return nices.Count > 0 ? nices : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Field 19 of a /proc stat line, counted after the command name, which
    // ends with the last ')' and may itself contain spaces.
    internal static int? ParseLinuxNice(string stat)
    {
        var end = stat.LastIndexOf(')');
        if (end < 0)
            return null;

        var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 16 && int.TryParse(fields[16], out var nice) ? nice : null;
    }

    private void TryApplyCpuAffinity(string uniqueName, string affinity, string phase)
    {
        var normalized = affinity?.Trim() ?? string.Empty;
        Process? process;
        string? previousApplied;
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            if (state.LastAppliedCpuAffinity == normalized)
                return;

            if (state.LastFailedCpuAffinity == normalized)
                return;

            process = state.Process;
            if (!IsProcessActive(process))
                return;

            previousApplied = state.LastAppliedCpuAffinity;
        }

        if (!TryApplyCpuAffinity(uniqueName, process!, normalized, previousApplied, phase))
        {
            lock (_sync)
            {
                if (_states.TryGetValue(uniqueName, out var state))
                    state.LastFailedCpuAffinity = normalized;
            }
            return;
        }

        lock (_sync)
        {
            if (_states.TryGetValue(uniqueName, out var state))
            {
                state.LastAppliedCpuAffinity = normalized;
                state.LastFailedCpuAffinity = null;
            }
        }
    }

    private bool TryApplyCpuAffinity(string uniqueName, Process process, string affinity, string? previousApplied, string phase)
    {
        try
        {
            if (affinity.Length == 0)
            {
                // No affinity requested. Release a previously pinned process back to all cores;
                // if it was never pinned there is nothing to do.
                if (string.IsNullOrEmpty(previousApplied))
                    return true;

                var allCores = Enumerable.Range(0, Environment.ProcessorCount).ToArray();
                return ApplyCpuAffinityCores(uniqueName, process, allCores, $"{phase} (clear)");
            }

            if (!CpuAffinitySpec.TryParse(affinity, Environment.ProcessorCount, out var cores, out var error))
            {
                _logger.LogWarning("Invalid CPU affinity '{Affinity}' for server {UniqueName}: {Error}", affinity, uniqueName, error);
                return false;
            }

            return ApplyCpuAffinityCores(uniqueName, process, cores, phase);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed applying {Phase} CPU affinity {Affinity} to server {UniqueName}.", phase, affinity, uniqueName);
            return false;
        }
    }

    private bool ApplyCpuAffinityCores(string uniqueName, Process process, IReadOnlyList<int> cores, string phase)
    {
        if (OperatingSystem.IsWindows())
        {
            var mask = CpuAffinitySpec.ToWindowsMask(cores);
            if (mask == 0)
            {
                _logger.LogWarning("Computed empty CPU affinity mask for server {UniqueName}; skipping.", uniqueName);
                return false;
            }

            process.ProcessorAffinity = (nint)mask;
            _logger.LogInformation("Applied {Phase} CPU affinity {Cores} to server {UniqueName}.", phase, CpuAffinitySpec.Format(cores), uniqueName);
            return true;
        }

        if (OperatingSystem.IsLinux())
            return TryApplyTaskset(uniqueName, process.Id, CpuAffinitySpec.Format(cores), phase);

        _logger.LogWarning("CPU affinity is not supported on this platform for server {UniqueName}.", uniqueName);
        return false;
    }

    private bool TryApplyTaskset(string uniqueName, int processId, string coreList, string phase)
    {
        try
        {
            using var taskset = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "taskset",
                    Arguments = $"-a -p -c {coreList} {processId}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };

            if (!taskset.Start())
                return false;

            var stdout = taskset.StandardOutput.ReadToEnd();
            var stderr = taskset.StandardError.ReadToEnd();
            taskset.WaitForExit(3000);
            if (taskset.ExitCode == 0)
            {
                _logger.LogInformation("Applied {Phase} CPU affinity {Cores} to server {UniqueName}.", phase, coreList, uniqueName);
                return true;
            }

            _logger.LogWarning(
                "taskset failed applying {Phase} CPU affinity {Cores} to server {UniqueName}. ExitCode={ExitCode}. Stdout={Stdout}. Stderr={Stderr}",
                phase,
                coreList,
                uniqueName,
                taskset.ExitCode,
                TrimForLog(stdout),
                TrimForLog(stderr));
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed running taskset for server {UniqueName}.", uniqueName);
        }

        return false;
    }

    private static string TrimForLog(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        value = value.Trim();
        return value.Length <= 2000 ? value : value[..2000] + "...";
    }

    private async Task HandleProcessExitedAsync(string uniqueName, Process process)
    {
        ManagedServerState? state;
        DedicatedServerDefinition definition;
        int exitCode;
        bool stopRequested;
        bool restartRequested;
        bool startFailed;
        bool shouldRestart = false;
        bool shouldCaptureErrorTail = false;
        DateTimeOffset? errorLogSinceUtc = null;
        int restartDelaySeconds = 0;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DedicatedServerRestartInfo? requestedRestart = null;
        DedicatedServerRestartInfo? failedRestart = null;

        // Exited can fire before the process is gone (see IsProcessActive). Every
        // restart path comes through here, so wait before dropping the process.
        await WaitForTeardownAsync(uniqueName, process);

        lock (_sync)
        {
            // The Exited event and the stop paths both report the same exit; by the
            // time the later one gets here a new process may already be running.
            if (!_states.TryGetValue(uniqueName, out state) || !ReferenceEquals(state.Process, process))
                return;

            // StartServerAsync only checks that this process is gone, so a start can be claimed
            // before this handler runs. That start owns the state now: drop the old process and
            // leave the state, the restart record and the budget alone (SE-2361).
            if (state.StartInProgress)
            {
                state.LastExitCode = SafeGetExitCode(process);
                state.Process.Dispose();
                state.Process = null;
                state.ProcessId = null;
                _logger.LogInformation(
                    "Server {UniqueName}: an earlier process exited with code {ExitCode} while a new start was under way.",
                    uniqueName,
                    state.LastExitCode);
                return;
            }

            definition = state.Definition.Clone();
            exitCode = SafeGetExitCode(state.Process);
            stopRequested = state.StopRequested || IsShuttingDown;
            restartRequested = state.IsRestartPending && IsRestartExit(state.State, state.StartedAtUtc, state.LastRestart);
            // The DS gives up a world it can't load by exiting on its own. Quasar.Agent doesn't
            // report that as a stop, so the goal is still On.
            startFailed = !stopRequested && !restartRequested &&
                definition.GoalState == DedicatedServerGoalState.On &&
                IsStartingUp(state.State, state.StartedAtUtc, state.LastRestart);
            var exitText = startFailed
                ? $"Start failed: process exited with code {exitCode} before the world was ready"
                : $"Process exited with code {exitCode}";

            if (state.StartedAtUtc.HasValue && (now - state.StartedAtUtc.Value) >= RestartCounterResetWindow)
                state.RestartAttempts = 0;

            if (state.DiagnosticDirectory is { } diagnosticDirectory)
                DiagnosticCollector.Exited(diagnosticDirectory, exitCode, stopRequested || restartRequested || exitCode == 0);
            errorLogSinceUtc = state.StartedAtUtc;
            state.Process.Dispose();
            state.Process = null;
            state.ProcessId = null;
            state.LastExitCode = exitCode;
            state.StoppedAtUtc = now;
            state.StartedAtUtc = null;
            ResetHealthTracking(state);

            if (!stopRequested &&
                restartRequested &&
                definition.GoalState == DedicatedServerGoalState.On)
            {
                state.RestartAttempts = 0;
                state.IsRestartPending = true;
                state.State = DedicatedServerProcessState.Restarting;
                state.LastMessage = $"Restart command exited with code {exitCode}. Starting.";
                shouldRestart = true;
                restartDelaySeconds = Math.Max(0, definition.RestartDelaySeconds);
            }
            else if (!stopRequested &&
                definition.GoalState == DedicatedServerGoalState.On &&
                definition.RestartOnCrash)
            {
                var nextAttempt = state.RestartAttempts + 1;
                var maxAttempts = EffectiveMaxRestartAttempts(definition);
                var hasBudget = nextAttempt <= maxAttempts;
                if (hasBudget)
                {
                    state.RestartAttempts = nextAttempt;
                    state.IsRestartPending = true;
                    state.State = DedicatedServerProcessState.Restarting;
                    state.LastMessage = $"{exitText}. Restarting.";
                    requestedRestart = SetRestartRequested(
                        state,
                        DedicatedServerRestartCause.CrashRecovery,
                        $"{exitText}; restart attempt {nextAttempt}/{maxAttempts}.",
                        now);
                    shouldRestart = true;
                    restartDelaySeconds = Math.Max(0, definition.RestartDelaySeconds);
                }
                else
                {
                    state.RestartAttempts = maxAttempts;
                    state.IsRestartPending = false;
                    state.State = DedicatedServerProcessState.Faulted;
                    state.LastMessage = $"{exitText}. Restart attempt limit ({maxAttempts}) reached.";
                    if (CompletePendingRestart(state, DedicatedServerRestartOutcome.Failed, now))
                        failedRestart = Clone(state.LastRestart!);
                }
            }

            if (!shouldRestart)
            {
                if (state.State != DedicatedServerProcessState.Faulted)
                {
                    state.IsRestartPending = false;
                    var exitedNormally = exitCode == 0 && !startFailed;
                    state.State = stopRequested || exitedNormally
                        ? DedicatedServerProcessState.Stopped
                        : DedicatedServerProcessState.Crashed;
                    state.LastMessage = stopRequested
                        ? "Stopped by supervisor."
                        : exitedNormally
                            ? "Process exited normally."
                            : $"{exitText}.";
                }
            }

            shouldCaptureErrorTail = state.State is DedicatedServerProcessState.Crashed
                or DedicatedServerProcessState.Faulted;
        }

        if (shouldCaptureErrorTail)
            CaptureLatestErrorLogTail(uniqueName, definition, errorLogSinceUtc, preferServerLog: startFailed);

        NotifyChanged();
        _logger.LogInformation("Server {UniqueName} exited with code {ExitCode}.", uniqueName, exitCode);
        if (requestedRestart is not null)
            LogRestartRequested(uniqueName, requestedRestart);
        if (failedRestart is not null)
        {
            _logger.LogWarning(
                "Server {UniqueName} failed during {RestartCause} restart requested at {RequestedAtUtc}: {Reason}",
                uniqueName,
                failedRestart.Cause,
                failedRestart.RequestedAtUtc,
                failedRestart.Reason);
        }
        PruneDedicatedServerLogFiles(uniqueName, ResolveDedicatedServerAppDataPath(definition), definition.DsLogFilesToKeep);

        if (!shouldRestart)
            return;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(restartDelaySeconds), _shutdown.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out state) || state.StopRequested || state.State != DedicatedServerProcessState.Restarting)
                return;
        }

        await StartServerAsync(uniqueName, _shutdown.Token);
    }

    private async Task WaitForTeardownAsync(string uniqueName, Process process)
    {
        if (!IsProcessActive(process))
            return;

        var stopwatch = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(ProcessTeardownTimeout);
        try
        {
            await WaitForExitAsync(process, timeout.Token);
            _logger.LogInformation(
                "Server {UniqueName} process ended {ElapsedMs} ms after its exit code was set.",
                uniqueName,
                stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Server {UniqueName} process is still ending {Timeout} s after its exit code was set; going on without it.",
                uniqueName,
                ProcessTeardownTimeout.TotalSeconds);
        }
        catch (InvalidOperationException)
        {
            // Disposed meanwhile: it's gone.
        }
    }

    private AgentRuntimeState? FindConnectedAgent(string uniqueName) =>
        _registry.GetAgents().FirstOrDefault(current =>
            current.IsConnected && !current.IsCluster &&
            string.Equals(current.UniqueNameKey, uniqueName, StringComparison.OrdinalIgnoreCase));

    private async Task RequestGracefulStopAsync(
        string uniqueName,
        AgentRuntimeState agent,
        string agentLifecycleMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            await _registry.SendCommandAndWaitAsync(new ServerCommandEnvelope
            {
                AgentId = agent.AgentId,
                UniqueName = uniqueName,
                ServerId = agent.ServerKey,
                CommandType = ServerCommandType.SaveWorld,
            }, TimeSpan.FromSeconds(15), cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Failed to request world save before stopping server {UniqueName}.", uniqueName);
        }

        try
        {
            await _registry.SendCommandAsync(new ServerCommandEnvelope
            {
                AgentId = agent.AgentId,
                UniqueName = uniqueName,
                ServerId = agent.ServerKey,
                CommandType = ServerCommandType.StopServer,
                Text = agentLifecycleMessage,
            }, cancellationToken);
        }
        catch (Exception exception)
        {
            if (string.IsNullOrWhiteSpace(agentLifecycleMessage))
            {
                _logger.LogDebug(exception, "Failed to send graceful stop to Quasar.Agent for server {UniqueName}.", uniqueName);
            }
            else
            {
                _logger.LogWarning(
                    exception,
                    "Could not deliver health-policy restart reason to Quasar.Agent for server {UniqueName}; reason remains available in Quasar logs and UI.",
                    uniqueName);
            }
        }
    }

    private void HandleCatalogChanged()
    {
        SyncDefinitions();
        NotifyChanged();
        _ = Task.Run(() => ReconcileAsync(_shutdown.Token), _shutdown.Token);
    }

    private void RestorePersistedRuntimeState()
    {
        var persisted = LoadPersistedRuntimeState();
        if (persisted?.Servers is null || persisted.Servers.Count == 0)
            return;

        lock (_sync)
        {
            foreach (var persistedState in persisted.Servers)
            {
                if (!_states.TryGetValue(persistedState.UniqueName, out var state))
                    continue;

                state.RestartAttempts = Math.Max(0, persistedState.RestartAttempts);
                state.LastExitCode = persistedState.LastExitCode;
                state.StartedAtUtc = persistedState.StartedAtUtc;
                state.DiagnosticDirectory = persistedState.DiagnosticDirectory;
                state.StoppedAtUtc = persistedState.StoppedAtUtc;
                state.StandardOutputLogPath = string.Empty;
                state.StandardErrorLogPath = string.Empty;
                state.LastHealthRecoveryActionUtc = persistedState.LastHealthRecoveryActionUtc;
                state.LastRestart = persistedState.LastRestart is null
                    ? null
                    : Clone(persistedState.LastRestart);
                state.StopRequested = false;
                state.IsRestartPending = false;

                if (persistedState.ProcessId is > 0 && TryAdoptProcess(persistedState.ProcessId.Value, out var process))
                {
                    AdoptProcess(
                        state,
                        process,
                        persistedState.State is DedicatedServerProcessState.Starting
                            ? DedicatedServerProcessState.Starting
                            : DedicatedServerProcessState.Running);
                }
                else
                {
                    state.Process = null;
                    state.ProcessId = null;

                    if (state.State is DedicatedServerProcessState.Starting
                        or DedicatedServerProcessState.Running
                        or DedicatedServerProcessState.Restarting
                        or DedicatedServerProcessState.Stopping)
                    {
                        state.State = DedicatedServerProcessState.Stopped;
                        state.LastMessage = "Previously running process not found during supervisor restore.";
                    }

                    // Quasar died between a launch and its saved pid: that process may still
                    // run. Wait for its agent to adopt it rather than start a second copy (SE-2359).
                    if (persistedState.LaunchingSinceUtc is { } launchedAt)
                    {
                        state.LaunchingSinceUtc = launchedAt;
                        state.OrphanWatchUntilAwake = AwakeClock.Now + TimeSpan.FromSeconds(OrphanWatchSeconds(state.Definition));
                        state.LastMessage = OrphanWatchMessage;
                    }
                }
            }
        }
    }

    private void SyncDefinitions()
    {
        var definitions = _catalog.GetServers();

        lock (_sync)
        {
            foreach (var definition in definitions)
            {
                if (_states.TryGetValue(definition.UniqueName, out var state))
                {
                    state.Definition = definition.Clone();
                    if (string.IsNullOrWhiteSpace(state.LastMessage))
                        state.LastMessage = "Stopped.";
                }
                else
                {
                    _states.Add(definition.UniqueName, new ManagedServerState
                    {
                        UniqueName = definition.UniqueName,
                        Definition = definition.Clone(),
                        State = DedicatedServerProcessState.Stopped,
                        LastMessage = "Stopped.",
                    });
                }
            }

            var configuredIds = definitions.Select(definition => definition.UniqueName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var stale in _states.Values
                         .Where(state => !configuredIds.Contains(state.UniqueName) && !IsProcessActive(state.Process))
                         .Select(state => state.UniqueName)
                         .ToList())
            {
                _states.Remove(stale);
            }
        }
    }

    private PersistedSupervisorState? LoadPersistedRuntimeState()
    {
        try
        {
            var path = MagnetarPaths.GetQuasarSupervisorStatePath();
            if (!File.Exists(path))
                return null;

            return JsonSerializer.Deserialize<PersistedSupervisorState>(File.ReadAllText(path), PersistedStateJsonOptions);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed loading persisted Quasar supervisor runtime state.");
            return null;
        }
    }

    private void SetFaulted(string uniqueName, string message)
    {
        DedicatedServerDefinition? definition = null;
        DateTimeOffset? errorLogSinceUtc = null;
        DedicatedServerRestartInfo? failedRestart = null;
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            definition = state.Definition.Clone();
            errorLogSinceUtc = state.StartedAtUtc;
            state.State = DedicatedServerProcessState.Faulted;
            state.Process = null;
            state.ProcessId = null;
            state.IsRestartPending = false;
            state.LastMessage = message;
            state.LatestErrorLogLine = string.Empty;
            state.LatestErrorLogKind = string.Empty;
            state.StoppedAtUtc = DateTimeOffset.UtcNow;
            if (CompletePendingRestart(state, DedicatedServerRestartOutcome.Failed, state.StoppedAtUtc.Value))
                failedRestart = Clone(state.LastRestart!);
            ResetHealthTracking(state);
        }

        if (definition is not null && errorLogSinceUtc.HasValue)
            CaptureLatestErrorLogTail(uniqueName, definition, errorLogSinceUtc);

        _logger.LogError("Server {UniqueName} faulted: {Message}", uniqueName, message);
        if (failedRestart is not null)
        {
            _logger.LogWarning(
                "Server {UniqueName} failed during {RestartCause} restart requested at {RequestedAtUtc}: {Reason}",
                uniqueName,
                failedRestart.Cause,
                failedRestart.RequestedAtUtc,
                failedRestart.Reason);
        }
        NotifyChanged();
    }

    private void CaptureLatestErrorLogTail(
        string uniqueName,
        DedicatedServerDefinition definition,
        DateTimeOffset? sinceUtc,
        bool preferServerLog = false)
    {
        var latest = FindLatestErrorLogLine(definition, sinceUtc, preferServerLog);
        if (latest is null)
            return;

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            state.LatestErrorLogLine = latest.Line;
            state.LatestErrorLogKind = latest.Kind;
        }
    }

    // A failed start ends with Magnetar's own teardown lines, so its log is written last; the
    // reason the world didn't load is in the dedicated server's log.
    private static ErrorLogLine? FindLatestErrorLogLine(
        DedicatedServerDefinition definition,
        DateTimeOffset? sinceUtc,
        bool preferServerLog)
    {
        var serverLog = FindLatestErrorLine(
            ResolveDedicatedServerAppDataPath(definition),
            "SpaceEngineersDedicated*.log",
            "server",
            sinceUtc);
        if (preferServerLog && serverLog is not null)
            return serverLog;

        var magnetarLog = FindLatestErrorLine(
            ResolveMagnetarAppDataPath(definition),
            "info*.log",
            "magnetar",
            sinceUtc);

        return new[] { serverLog, magnetarLog }
            .Where(line => line is not null)
            .Cast<ErrorLogLine>()
            .OrderByDescending(line => line.FileLastWriteUtc)
            .FirstOrDefault();
    }

    private static ErrorLogLine? FindLatestErrorLine(string appDataPath, string searchPattern, string kind, DateTimeOffset? sinceUtc)
    {
        try
        {
            if (!Directory.Exists(appDataPath))
                return null;

            var file = Directory.EnumerateFiles(appDataPath, searchPattern, SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (file is null || !file.Exists)
                return null;

            if (sinceUtc.HasValue && file.LastWriteTimeUtc < sinceUtc.Value.UtcDateTime.AddSeconds(-5))
                return null;

            foreach (var line in ReadLogTailLines(file.FullName, ErrorLogTailBytes).Reverse())
            {
                var normalized = NormalizeErrorLogLine(line, out var timestampUtc);
                if (sinceUtc.HasValue &&
                    timestampUtc.HasValue &&
                    timestampUtc.Value < sinceUtc.Value.AddSeconds(-5))
                {
                    continue;
                }

                if (!IsErrorLogLine(normalized))
                    continue;

                return new ErrorLogLine(kind, TruncateErrorStatusLine(normalized), file.LastWriteTimeUtc);
            }
        }
        catch
        {
        }

        return null;
    }

    private static IReadOnlyList<string> ReadLogTailLines(string path, int maxBytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var truncated = false;
        if (stream.Length > maxBytes)
        {
            stream.Seek(-maxBytes, SeekOrigin.End);
            truncated = true;
        }

        using var reader = new StreamReader(stream);
        if (truncated)
            reader.ReadLine();

        return reader.ReadToEnd()
            .Replace("\r\n", "\n")
            .Split('\n')
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
    }

    private static string NormalizeErrorLogLine(string line, out DateTimeOffset? timestampUtc)
    {
        timestampUtc = null;
        var text = line.Trim();
        if (TryNormalizePrefixedLogLine(text, out var parsedTimestampUtc, out var message))
        {
            timestampUtc = parsedTimestampUtc;
            text = message;
        }

        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    internal static bool IsErrorLogLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        return line.Contains("exception", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("fatal", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("critical", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("failure", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("crash", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
               line.Contains("unable to", StringComparison.OrdinalIgnoreCase);
    }

    private static string TruncateErrorStatusLine(string line) =>
        line.Length <= 500 ? line : $"{line[..500]}...";

    private static string ResolveDedicatedServerAppDataPath(DedicatedServerDefinition definition) =>
        DedicatedServerPathResolver.Resolve(definition).DedicatedServerAppDataPath;

    private static string ResolveMagnetarAppDataPath(DedicatedServerDefinition definition) =>
        DedicatedServerPathResolver.Resolve(definition).MagnetarAppDataPath;

    private void SetStopped(string uniqueName, string message)
    {
        var changed = false;
        DedicatedServerRestartInfo? failedRestart = null;
        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            changed = state.State != DedicatedServerProcessState.Stopped ||
                      state.Process is not null ||
                      state.ProcessId is not null ||
                      state.IsRestartPending ||
                      !string.Equals(state.LastMessage, message, StringComparison.Ordinal);
            if (!changed)
                return;

            state.State = DedicatedServerProcessState.Stopped;
            state.Process = null;
            state.ProcessId = null;
            state.IsRestartPending = false;
            state.LastMessage = message;
            state.StoppedAtUtc = DateTimeOffset.UtcNow;
            if (CompletePendingRestart(state, DedicatedServerRestartOutcome.Failed, state.StoppedAtUtc.Value))
                failedRestart = Clone(state.LastRestart!);
            ResetHealthTracking(state);
        }

        if (changed)
        {
            if (failedRestart is not null)
            {
                _logger.LogWarning(
                    "Server {UniqueName} stopped before {RestartCause} restart recovered: {Reason}",
                    uniqueName,
                    failedRestart.Cause,
                    failedRestart.Reason);
            }
            NotifyChanged();
        }
    }

    private void PruneDedicatedServerLogFiles(string uniqueName, string appDataPath, int dsLogFilesToKeep)
    {
        if (string.IsNullOrWhiteSpace(appDataPath) || !Directory.Exists(appDataPath))
            return;

        List<FileInfo> staleLogs;
        try
        {
            var keepCount = NormalizeDsLogFilesToKeep(dsLogFilesToKeep);
            staleLogs = new DirectoryInfo(appDataPath)
                .EnumerateFiles("SpaceEngineersDedicated*.log", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(keepCount)
                .ToList();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed enumerating Dedicated Server logs for server {UniqueName} in {Path}.",
                uniqueName,
                appDataPath);
            return;
        }

        foreach (var log in staleLogs)
        {
            try
            {
                log.Delete();
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Failed deleting old Dedicated Server log {Path} for server {UniqueName}.",
                    log.FullName,
                    uniqueName);
            }
        }
    }

    private static int NormalizeDsLogFilesToKeep(int dsLogFilesToKeep)
    {
        if (dsLogFilesToKeep < DedicatedServerDefinition.MinimumDsLogFilesToKeep)
            return DedicatedServerDefinition.DefaultDsLogFilesToKeep;

        return Math.Min(dsLogFilesToKeep, DedicatedServerDefinition.MaximumDsLogFilesToKeep);
    }

    private async Task PumpStandardOutputAsync(StreamReader reader, string uniqueName, CancellationToken cancellationToken, string? diagnosticDirectory)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line is null)
                    break;

                DiagnosticCollector.RecordOutput(diagnosticDirectory, line);

                // Plugin SDK JSON lines reach the live panel through the agent
                // path; the agent also writes a formatted copy to Magnetar
                // info.log. This pump only drains stdout so the process cannot
                // block and ordinary server output can still feed lightweight
                // detectors.
                if (PluginLogStream.TryParseSinkLine(uniqueName, line, out _))
                {
                    // Handled by Quasar.Agent.
                }
                else if (!string.IsNullOrWhiteSpace(line))
                {
                    RecordModDownloadFailure(uniqueName, line);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static async Task DrainStandardErrorAsync(StreamReader reader, CancellationToken cancellationToken, string? diagnosticDirectory)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken);
                if (line is null) break;
                DiagnosticCollector.RecordOutput(diagnosticDirectory, line);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch
        {
        }
    }

    private void RecordModDownloadFailure(string uniqueName, string line)
    {
        if (!TryBuildModDownloadFailureMessage(line, out var message))
            return;

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            if (state.ModDownloadFailures.Any(existing => string.Equals(existing, message, StringComparison.OrdinalIgnoreCase)))
                return;

            if (state.ModDownloadFailures.Count >= MaxModDownloadFailures)
                state.ModDownloadFailures.RemoveAt(0);

            state.ModDownloadFailures.Add(message);
            state.LastMessage = "Mod download failure reported by server output.";
        }
    }

    private static bool TryBuildModDownloadFailureMessage(string line, out string message)
    {
        message = string.Empty;
        var text = line.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return false;

        if (TryNormalizePrefixedLogLine(text, out _, out var parsedMessage))
            text = parsedMessage;

        var lower = text.ToLowerInvariant();
        var mentionsWorkshopMod = lower.Contains("mod") || lower.Contains("workshop") || lower.Contains("publishedfile");
        if (!mentionsWorkshopMod)
            return false;

        var mentionsDownload = lower.Contains("download") || lower.Contains("subscrib") || lower.Contains("publishedfile") || lower.Contains("workshop");
        if (!mentionsDownload)
            return false;

        var isFailure =
            lower.Contains("fail") ||
            lower.Contains("not found") ||
            lower.Contains("unavailable") ||
            lower.Contains("missing") ||
            lower.Contains("denied") ||
            lower.Contains("error");
        if (!isFailure)
            return false;

        message = text.Length <= 300 ? text : $"{text[..300]}...";
        return true;
    }

    private static bool TryNormalizePrefixedLogLine(
        string line,
        out DateTimeOffset timestampUtc,
        out string message)
    {
        timestampUtc = DateTimeOffset.UtcNow;
        message = line;

        var match = PrefixedLogLinePattern.Match(line);
        if (!match.Success)
            return false;

        var timestampText = match.Groups["timestamp"].Value;
        if (!DateTime.TryParseExact(
                timestampText,
                ["yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var localTimestamp))
        {
            return false;
        }

        timestampUtc = new DateTimeOffset(DateTime.SpecifyKind(localTimestamp, DateTimeKind.Local)).ToUniversalTime();
        message = match.Groups["message"].Value.TrimStart();
        return true;
    }

    // Process.HasExited, ExitCode, Exited and WaitForExitAsync count a process as
    // exited once its exit code is set. On Windows a dedicated server can still be
    // tearing down for seconds after that, with Magnetar's Preloader DLLs mapped,
    // and a server started over it crashes on them. WaitForExit(0) checks the
    // process handle, which is signaled only once the process is gone.
    internal static bool IsProcessActive(Process? process)
    {
        if (process is null)
            return false;

        try
        {
            return !process.WaitForExit(0);
        }
        catch (InvalidOperationException)
        {
            // "No process is associated with this object." (or ObjectDisposedException,
            // which derives from it) — the process has already exited and been disposed
            // (e.g. its Exited event handler ran concurrently with a stop). That just
            // means it is no longer active.
            return false;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            // On Windows a handle closed concurrently fails the wait with E_HANDLE
            // instead; the process is likewise gone.
            return false;
        }
    }

    /// <summary>
    /// Process.WaitForExitAsync that also waits for the process handle, see
    /// <see cref="IsProcessActive"/>.
    /// </summary>
    internal static async Task WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        await process.WaitForExitAsync(cancellationToken);
        while (IsProcessActive(process))
            await Task.Delay(50, cancellationToken);
    }

    private Dictionary<string, AgentRuntimeState> BuildAgentLookup()
    {
        return _registry.GetAgents()
            .Where(agent => agent.IsConnected && !agent.IsCluster)
            .Where(agent => !string.IsNullOrWhiteSpace(agent.UniqueNameKey))
            .GroupBy(agent => agent.UniqueNameKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(agent => agent.LastSeenUtc).First(),
                StringComparer.OrdinalIgnoreCase);
    }

    private void RefreshStartupLogActivity(
        IReadOnlyDictionary<string, AgentRuntimeState> agents,
        DateTimeOffset now)
    {
        List<StartupLogWatch> watches;
        lock (_sync)
        {
            watches = _states.Values
                .Where(state => IsProcessActive(state.Process) && state.AgentWatchSinceUtc.HasValue)
                .Where(state => !agents.TryGetValue(state.UniqueName, out var agent) || agent.Snapshot is null)
                .Select(state => new StartupLogWatch(
                    state.UniqueName,
                    state.AgentWatchSinceUtc!.Value,
                    ResolveDedicatedServerAppDataPath(state.Definition),
                    ResolveMagnetarAppDataPath(state.Definition)))
                .ToList();
        }

        foreach (var watch in watches)
        {
            var activity = FindLatestStartupLogActivity(
                watch.DedicatedServerAppDataPath,
                watch.MagnetarAppDataPath,
                watch.WatchStartedAtUtc,
                now);
            if (activity is null)
                continue;

            lock (_sync)
            {
                if (!_states.TryGetValue(watch.UniqueName, out var state) ||
                    state.AgentWatchSinceUtc != watch.WatchStartedAtUtc ||
                    state.LastStartupLogActivityUtc >= activity.Value.ObservedAtUtc)
                {
                    continue;
                }

                state.LastStartupLogActivityUtc = activity.Value.ObservedAtUtc;
                // The write's own age would include host sleep; reconcile sees a write within seconds.
                state.LastStartupLogActivityAwake = AwakeClock.Now;
                state.LastStartupLogActivityKind = activity.Value.Kind;
            }
        }
    }

    internal static StartupLogActivity? FindLatestStartupLogActivity(
        string dedicatedServerAppDataPath,
        string magnetarAppDataPath,
        DateTimeOffset watchStartedAtUtc,
        DateTimeOffset now)
    {
        var dedicatedServer = FindLatestLogWrite(
            dedicatedServerAppDataPath,
            "SpaceEngineersDedicated*.log",
            "Dedicated Server",
            watchStartedAtUtc,
            now);
        var magnetar = FindLatestLogWrite(
            magnetarAppDataPath,
            "info*.log",
            "Magnetar",
            watchStartedAtUtc,
            now);

        if (dedicatedServer is null)
            return magnetar;
        if (magnetar is null)
            return dedicatedServer;
        return dedicatedServer.Value.ObservedAtUtc >= magnetar.Value.ObservedAtUtc
            ? dedicatedServer
            : magnetar;
    }

    private static StartupLogActivity? FindLatestLogWrite(
        string directory,
        string searchPattern,
        string kind,
        DateTimeOffset watchStartedAtUtc,
        DateTimeOffset now)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return null;

            var lastWriteUtc = Directory.EnumerateFiles(directory, searchPattern, SearchOption.TopDirectoryOnly)
                .Select(File.GetLastWriteTimeUtc)
                .Where(lastWrite => lastWrite >= watchStartedAtUtc.UtcDateTime)
                .DefaultIfEmpty()
                .Max();
            if (lastWriteUtc == default)
                return null;

            var observedAtUtc = new DateTimeOffset(lastWriteUtc, TimeSpan.Zero);
            return new StartupLogActivity(observedAtUtc > now ? now : observedAtUtc, kind);
        }
        catch
        {
            return null;
        }
    }

    private void WarnIfAgentDeploymentMismatch(string uniqueName, DedicatedServerDefinition definition)
    {
        var comparison = _runtimePreparer.GetAgentDeploymentComparison(definition);
        var mismatchKey = comparison.HasMismatch
            ? $"{comparison.BundledSha256}:{comparison.DeployedSha256}"
            : string.Empty;
        var statusMessage = "Bundled Quasar.Agent differs from the deployed Magnetar local DLL; restart this server manually to load the bundled agent.";
        var shouldLog = false;
        var changed = false;

        lock (_sync)
        {
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            if (string.IsNullOrWhiteSpace(mismatchKey))
            {
                state.LastAgentDeploymentMismatchKey = string.Empty;
                return;
            }

            if (!string.Equals(state.LastAgentDeploymentMismatchKey, mismatchKey, StringComparison.Ordinal))
            {
                state.LastAgentDeploymentMismatchKey = mismatchKey;
                shouldLog = true;
            }

            if (!string.Equals(state.LastMessage, statusMessage, StringComparison.Ordinal))
            {
                state.LastMessage = statusMessage;
                changed = true;
            }
        }

        if (shouldLog)
        {
            _logger.LogWarning(
                "Bundled Quasar.Agent differs from deployed Magnetar local DLL for server {UniqueName}. Manual server restart required to load the bundled agent. Bundled={BundledPath} ({BundledHash}); Deployed={DeployedPath} ({DeployedHash}).",
                uniqueName,
                comparison.BundledPath,
                comparison.BundledSha256,
                string.IsNullOrWhiteSpace(comparison.DeployedPath) ? "(not configured)" : comparison.DeployedPath,
                string.IsNullOrWhiteSpace(comparison.DeployedSha256) ? "missing" : comparison.DeployedSha256);
        }

        if (changed)
            NotifyChanged();
    }

    private static ServerHealthAssessment EvaluateHealth(
        ManagedServerState state,
        AgentRuntimeState? agent,
        DateTimeOffset now,
        TimeSpan awakeNow,
        bool disableHealthMonitoring)
    {
        var processActive = IsProcessActive(state.Process);
        var goalState = state.Definition.GoalState;

        if (goalState == DedicatedServerGoalState.Off)
        {
            return processActive
                ? new ServerHealthAssessment(DedicatedServerHealthState.Warning, "Process still running while goal state is OFF.")
                : new ServerHealthAssessment(DedicatedServerHealthState.Healthy, "" /* normal state, no notification needed */);
        }

        if (!processActive)
        {
            // A start/stop/restart the supervisor (or the user) initiated puts the
            // server through transient phases with no process attached yet: the
            // handle is assigned late in StartProcessAsync, and a restart first
            // tears the old process down. Report these as an indeterminate status
            // with no warning/error banner — they are expected, and the corner
            // event notification already tells the user the action is happening.
            // Only a server that is down without an intentional transition in
            // flight (crashed, faulted, or otherwise stopped while the goal is ON)
            // warrants an alert.
            var transitioning = state.StartInProgress
                || state.OrphanWatchUntilAwake is not null
                || state.StopRequested
                || state.State is DedicatedServerProcessState.Starting
                    or DedicatedServerProcessState.Restarting;
            if (transitioning)
                return new ServerHealthAssessment(
                    DedicatedServerHealthState.Unknown,
                    state.State == DedicatedServerProcessState.Restarting
                        ? "Process is restarting."
                        : "Process is starting.");

            return new ServerHealthAssessment(
                DedicatedServerHealthState.Unhealthy,
                "Goal state is ON but the process is not running.");
        }

        if (disableHealthMonitoring)
            // Instance-wide condition, surfaced once at the top of the Dashboard
            // (see HealthMonitoringDisabled) rather than repeated on every card.
            return new ServerHealthAssessment(DedicatedServerHealthState.Unknown, "");

        if (!state.Definition.EnableHealthMonitoring)
            return new ServerHealthAssessment(DedicatedServerHealthState.Unknown, "Health monitoring disabled.");

        var uptime = state.StartedAtUtc.HasValue ? now - state.StartedAtUtc.Value : TimeSpan.Zero;

        if (agent is null || !agent.IsConnected)
        {
            if (!state.AgentWatchSinceUtc.HasValue && state.State == DedicatedServerProcessState.Running)
                return EvaluateMissingTelemetry(state, awakeNow,
                    "Quasar.Agent disconnected; waiting for it to reconnect.",
                    "Quasar.Agent disconnected.");

            // Count startup monitoring from when we started watching for the agent
            // (adoption time for a re-adopted process), not the original start. An
            // adopted long-running server receives a fresh activity-aware window.
            var startup = EvaluateAgentStartupHealth(state, now, awakeNow, "attach", "Waiting for Quasar.Agent to attach.");
            return state.AwaitingAdoptedAgent && startup.State == DedicatedServerHealthState.Unhealthy
                ? startup with { Summary = startup.Summary + " Automatic recovery is paused for this adopted process. Save in game before a manual restart." }
                : startup;
        }

        if (agent.Snapshot is null)
        {
            if (!state.AgentWatchSinceUtc.HasValue && state.State == DedicatedServerProcessState.Running)
                return EvaluateMissingTelemetry(state, awakeNow,
                    "Waiting for Quasar.Agent telemetry after it reconnected.",
                    "Quasar.Agent telemetry snapshot unavailable.");

            // Hello only proves the socket opened. Keep startup/adoption monitoring
            // in force until the first telemetry snapshot proves the agent can poll
            // the DS runtime and the supervisor can evaluate normal health.
            return EvaluateAgentStartupHealth(
                state,
                now,
                awakeNow,
                "send a telemetry snapshot",
                "Waiting for Quasar.Agent telemetry snapshot.");
        }

        var silence = awakeNow - agent.LastSeenAwake;
        if (silence > TimeSpan.FromSeconds(state.Definition.AgentHeartbeatTimeoutSeconds))
        {
            return new ServerHealthAssessment(
                DedicatedServerHealthState.Unhealthy,
                $"Quasar.Agent heartbeat stale beyond {state.Definition.AgentHeartbeatTimeoutSeconds}s timeout.");
        }

        var simulationProgress = EvaluateSimulationProgress(state, agent, uptime);
        if (simulationProgress.State != DedicatedServerHealthState.Healthy)
            return simulationProgress;

        if (simulationProgress.SimulationProgressScore.HasValue &&
            simulationProgress.SimulationProgressWindowSeconds.HasValue &&
            simulationProgress.SimulationProgressWindowSeconds.Value > 0)
        {
            state.LastHealthySummary = $"Server healthy. Frame progress score {simulationProgress.SimulationProgressScore.Value:0.00} over {simulationProgress.SimulationProgressWindowSeconds.Value}s.";
        }

        if (state.Definition.RecycleAfterUptimeHours > 0 &&
            uptime >= TimeSpan.FromHours(state.Definition.RecycleAfterUptimeHours))
        {
            return new ServerHealthAssessment(
                DedicatedServerHealthState.Unhealthy,
                $"Process uptime exceeded recycle threshold of {state.Definition.RecycleAfterUptimeHours}h.");
        }

        if (state.Definition.WarnAfterUptimeHours > 0 &&
            uptime >= TimeSpan.FromHours(state.Definition.WarnAfterUptimeHours))
        {
            return new ServerHealthAssessment(
                DedicatedServerHealthState.Warning,
                $"Process uptime exceeded warning threshold of {state.Definition.WarnAfterUptimeHours}h.");
        }

        return new ServerHealthAssessment(
            DedicatedServerHealthState.Healthy,
            string.IsNullOrWhiteSpace(state.LastHealthySummary) ? "Server healthy." : state.LastHealthySummary,
            state.SimulationProgressScore,
            state.SimulationProgressWindowSeconds,
            state.SimulationFramesAdvanced);
    }

    // The agent reconnects every 10 s (plus jitter) after a dropped socket, so a running
    // server gets the heartbeat timeout to come back before a missing agent counts against it.
    private static ServerHealthAssessment EvaluateMissingTelemetry(
        ManagedServerState state,
        TimeSpan awakeNow,
        string waitingSummary,
        string unhealthySummary)
    {
        var timeout = TimeSpan.FromSeconds(state.Definition.AgentHeartbeatTimeoutSeconds);
        var silence = awakeNow - (state.LastAgentTelemetryAwake ?? awakeNow);
        return silence <= timeout
            ? new ServerHealthAssessment(DedicatedServerHealthState.Warning, waitingSummary)
            : new ServerHealthAssessment(
                DedicatedServerHealthState.Unhealthy,
                $"{unhealthySummary} No telemetry for {(int)silence.TotalSeconds}s (heartbeat timeout {state.Definition.AgentHeartbeatTimeoutSeconds}s).");
    }

    private static ServerHealthAssessment EvaluateAgentStartupHealth(
        ManagedServerState state,
        DateTimeOffset now,
        TimeSpan awakeNow,
        string expectedAction,
        string waitingSummary)
    {
        TimeSpan watchStarted;
        if (state.AgentWatchSinceUtc.HasValue)
            watchStarted = state.AgentWatchSinceAwake;
        else if (state.StartedAtUtc.HasValue)
            watchStarted = awakeNow - (now - state.StartedAtUtc.Value);
        else
            return new ServerHealthAssessment(DedicatedServerHealthState.Warning, waitingSummary);

        TimeSpan? lastLogActivity = state.LastStartupLogActivityUtc.HasValue
            ? state.LastStartupLogActivityAwake
            : null;
        var timeout = EvaluateAgentStartupTimeout(
            watchStarted,
            lastLogActivity,
            awakeNow,
            state.Definition.AgentStartupGraceSeconds,
            state.Definition.AgentStartupHardLimitSeconds);
        if (timeout == AgentStartupTimeoutKind.Waiting)
        {
            if (lastLogActivity.HasValue)
            {
                var idleSeconds = Math.Max(0, (int)(awakeNow - lastLogActivity.Value).TotalSeconds);
                return new ServerHealthAssessment(
                    DedicatedServerHealthState.Warning,
                    $"{waitingSummary} {state.LastStartupLogActivityKind} log activity observed {idleSeconds}s ago; hard limit {state.Definition.AgentStartupHardLimitSeconds}s.");
            }

            return new ServerHealthAssessment(DedicatedServerHealthState.Warning, waitingSummary);
        }

        return timeout == AgentStartupTimeoutKind.HardLimitExpired
            ? new ServerHealthAssessment(
                DedicatedServerHealthState.Unhealthy,
                $"Quasar.Agent did not {expectedAction} within the {state.Definition.AgentStartupHardLimitSeconds}s hard startup limit.")
            : new ServerHealthAssessment(
                DedicatedServerHealthState.Unhealthy,
                $"Quasar.Agent did not {expectedAction}; startup logs were inactive for {state.Definition.AgentStartupGraceSeconds}s.");
    }

    // The exiting process is the one an in-game restart asked to quit, not its replacement.
    internal static bool IsRestartExit(
        DedicatedServerProcessState state,
        DateTimeOffset? processStartedAtUtc,
        DedicatedServerRestartInfo? restart) =>
        state == DedicatedServerProcessState.Restarting && IsAwaitingRestartExit(processStartedAtUtc, restart);

    // The process has not reached Running yet: a first start, or the replacement process of
    // a restart.
    internal static bool IsStartingUp(
        DedicatedServerProcessState state,
        DateTimeOffset? processStartedAtUtc,
        DedicatedServerRestartInfo? restart) =>
        state == DedicatedServerProcessState.Starting ||
        state == DedicatedServerProcessState.Restarting && !IsAwaitingRestartExit(processStartedAtUtc, restart);

    // An in-game restart is reported just before the old process saves and
    // quits, and that process still looks online until it exits. Taking it for
    // the restarted server would complete the restart early and turn the exit
    // into a crash.
    internal static bool IsAwaitingRestartExit(
        DateTimeOffset? processStartedAtUtc,
        DedicatedServerRestartInfo? restart) =>
        restart is { Outcome: DedicatedServerRestartOutcome.Pending } &&
        processStartedAtUtc < restart.RequestedAtUtc;

    // All times are AwakeClock readings.
    internal static AgentStartupTimeoutKind EvaluateAgentStartupTimeout(
        TimeSpan watchStarted,
        TimeSpan? lastLogActivity,
        TimeSpan now,
        int inactivityTimeoutSeconds,
        int hardLimitSeconds)
    {
        var inactivityTimeout = TimeSpan.FromSeconds(Math.Max(0, inactivityTimeoutSeconds));
        var hardLimit = TimeSpan.FromSeconds(Math.Max(0, Math.Max(inactivityTimeoutSeconds, hardLimitSeconds)));
        if (now - watchStarted >= hardLimit)
            return AgentStartupTimeoutKind.HardLimitExpired;

        var lastProgress = lastLogActivity.HasValue && lastLogActivity.Value > watchStarted
            ? lastLogActivity.Value
            : watchStarted;
        return now - lastProgress >= inactivityTimeout
            ? AgentStartupTimeoutKind.InactivityExpired
            : AgentStartupTimeoutKind.Waiting;
    }

    private static ServerHealthAssessment EvaluateSimulationProgress(
        ManagedServerState state,
        AgentRuntimeState agent,
        TimeSpan uptime)
    {
        var snapshot = agent.Snapshot;
        var metrics = snapshot?.Metrics;
        if (snapshot is null || metrics is null)
            return BuildExistingSimulationAssessment(state, "Waiting for Quasar.Agent snapshot.");

        var capturedAt = snapshot.CapturedAtUtc == default ? agent.LastSeenUtc : snapshot.CapturedAtUtc;
        if (capturedAt == default || metrics.SimulationFrameCounter == 0)
            return BuildExistingSimulationAssessment(state, "Collecting simulation progress baseline.");

        if (!state.LastSimulationFrameCounter.HasValue ||
            !state.LastSimulationFrameObservedAtUtc.HasValue ||
            capturedAt <= state.LastSimulationFrameObservedAtUtc.Value ||
            metrics.SimulationFrameCounter < state.LastSimulationFrameCounter.Value)
        {
            SetSimulationBaseline(state, capturedAt, agent.LastSnapshotReceivedAwake, metrics.SimulationFrameCounter);
            return BuildExistingSimulationAssessment(state, "Collecting simulation progress baseline.");
        }

        if (metrics.IsSaveInProgress)
        {
            SetSimulationBaseline(state, capturedAt, agent.LastSnapshotReceivedAwake, metrics.SimulationFrameCounter);
            return BuildExistingSimulationAssessment(state, "Collecting simulation progress baseline.");
        }

        var requiredWindow = TimeSpan.FromSeconds(Math.Max(1, state.Definition.SimulationProgressWindowSeconds));
        // The agent's capture times are wall clock and include host sleep; the receive times on the
        // AwakeClock don't. The shorter span also keeps a late delivery from lowering the score.
        var elapsed = capturedAt - state.LastSimulationFrameObservedAtUtc.Value;
        var awakeElapsed = agent.LastSnapshotReceivedAwake - state.LastSimulationFrameReceivedAwake;
        if (awakeElapsed < elapsed)
            elapsed = awakeElapsed;
        if (elapsed < requiredWindow)
            return BuildExistingSimulationAssessment(state, "Collecting simulation progress baseline.");

        var frameDelta = metrics.SimulationFrameCounter - state.LastSimulationFrameCounter.Value;
        var score = (float)(frameDelta / (elapsed.TotalSeconds * 60d));

        state.SimulationProgressScore = score;
        state.SimulationProgressWindowSeconds = (int)Math.Round(elapsed.TotalSeconds);
        state.SimulationFramesAdvanced = frameDelta;
        state.LastSimulationProgressEvaluatedAtUtc = capturedAt;

        SetSimulationBaseline(state, capturedAt, agent.LastSnapshotReceivedAwake, metrics.SimulationFrameCounter);

        if (score < state.Definition.MinimumSimulationProgressScore)
        {
            return new ServerHealthAssessment(
                DedicatedServerHealthState.Unhealthy,
                $"Simulation frame progress score {score:0.00} is below minimum {state.Definition.MinimumSimulationProgressScore:0.00} over {elapsed.TotalSeconds:0.#}s ({frameDelta} frames advanced).",
                score,
                state.SimulationProgressWindowSeconds,
                frameDelta);
        }

        return new ServerHealthAssessment(
            DedicatedServerHealthState.Healthy,
            "Server healthy.",
            score,
            state.SimulationProgressWindowSeconds,
            frameDelta);
    }

    private static ServerHealthAssessment BuildExistingSimulationAssessment(ManagedServerState state, string waitingSummary)
    {
        if (!state.SimulationProgressScore.HasValue ||
            !state.SimulationProgressWindowSeconds.HasValue ||
            !state.SimulationFramesAdvanced.HasValue)
        {
            var waitingState = string.Equals(
                waitingSummary,
                "Collecting simulation progress baseline.",
                StringComparison.Ordinal)
                ? DedicatedServerHealthState.Unknown
                : DedicatedServerHealthState.Warning;
            return new ServerHealthAssessment(waitingState, waitingSummary);
        }

        if (state.SimulationProgressScore.Value < state.Definition.MinimumSimulationProgressScore)
        {
            return new ServerHealthAssessment(
                DedicatedServerHealthState.Unhealthy,
                $"Simulation frame progress score {state.SimulationProgressScore.Value:0.00} is below minimum {state.Definition.MinimumSimulationProgressScore:0.00} over {state.SimulationProgressWindowSeconds.Value}s ({state.SimulationFramesAdvanced.Value} frames advanced).",
                state.SimulationProgressScore,
                state.SimulationProgressWindowSeconds,
                state.SimulationFramesAdvanced);
        }

        return new ServerHealthAssessment(
            DedicatedServerHealthState.Healthy,
            "Server healthy.",
            state.SimulationProgressScore,
            state.SimulationProgressWindowSeconds,
            state.SimulationFramesAdvanced);
    }

    private static void SetSimulationBaseline(
        ManagedServerState state,
        DateTimeOffset observedAtUtc,
        TimeSpan receivedAwake,
        ulong simulationFrameCounter)
    {
        state.LastSimulationFrameObservedAtUtc = observedAtUtc;
        state.LastSimulationFrameReceivedAwake = receivedAwake;
        state.LastSimulationFrameCounter = simulationFrameCounter;
    }

    private static void ResetHealthTracking(ManagedServerState state)
    {
        state.HealthState = DedicatedServerHealthState.Unknown;
        state.HealthSummary = string.Empty;
        state.LastSimulationFrameCounter = null;
        state.LastSimulationFrameObservedAtUtc = null;
        state.SimulationProgressScore = null;
        state.SimulationProgressWindowSeconds = null;
        state.SimulationFramesAdvanced = null;
        state.LastSimulationProgressEvaluatedAtUtc = null;
        state.LastHealthySummary = string.Empty;
        state.LastAgentTelemetryAwake = null;
    }

    private const string HealthRestartsPausedText = "Automatic health restarts are paused until an admin restarts or stops this server.";

    /// <summary>
    /// Counts a health-policy restart against <see cref="HealthRestartLimit"/> per
    /// <see cref="HealthRestartWindow"/>. False pauses health restarts for this server.
    /// </summary>
    private static bool TryReserveHealthRestart(ManagedServerState state, DateTimeOffset now)
    {
        state.HealthRestartTimesUtc.RemoveAll(at => now - at >= HealthRestartWindow);
        if (state.HealthRestartTimesUtc.Count >= HealthRestartLimit)
        {
            state.HealthRestartsPaused = true;
            return false;
        }

        state.HealthRestartTimesUtc.Add(now);
        return true;
    }

    private static void ResumeHealthRestarts(ManagedServerState state)
    {
        state.HealthRestartsPaused = false;
        state.HealthRestartTimesUtc.Clear();
    }

    private static bool CanScheduleHealthRestart(ManagedServerState state, DateTimeOffset now)
    {
        if (!state.LastHealthRecoveryActionUtc.HasValue)
            return true;

        return (now - state.LastHealthRecoveryActionUtc.Value) >= TimeSpan.FromSeconds(Math.Max(30, state.Definition.RestartDelaySeconds));
    }

    private bool CanRunPlannedRestart(ManagedServerState state)
    {
        // An adopted old agent may be refused after upgrade; only an admin can authorize a restart before telemetry returns.
        if (state.AwaitingAdoptedAgent) return false;
        if (!_options.AvoidSimultaneousScheduledRestarts)
            return true;

        return !_states.Values.Any(current =>
            !string.Equals(current.UniqueName, state.UniqueName, StringComparison.OrdinalIgnoreCase) &&
            current.State is DedicatedServerProcessState.Starting
                or DedicatedServerProcessState.Stopping
                or DedicatedServerProcessState.Restarting);
    }

    private static bool ShouldScheduledRestartFire(ManagedServerState state, DateTimeOffset now, bool consume)
    {
        if (!state.StartedAtUtc.HasValue)
            return false;

        if ((now - state.StartedAtUtc.Value) < TimeSpan.FromMinutes(5))
            return false;

        var nowLocal = now.ToLocalTime();
        foreach (var (scheduledHour, scheduledMinute) in ParseScheduleTimes(state.Definition.DailyRestartTimeLocal))
        {
            var scheduledLocal = new DateTimeOffset(
                nowLocal.Year, nowLocal.Month, nowLocal.Day,
                scheduledHour, scheduledMinute, 0,
                nowLocal.Offset);

            if (nowLocal < scheduledLocal)
                continue;

            if (nowLocal - scheduledLocal > TimeSpan.FromMinutes(5))
                continue;

            var scheduleKey = $"{scheduledLocal:yyyyMMddHHmm}";
            if (string.Equals(state.LastScheduledRestartKey, scheduleKey, StringComparison.Ordinal))
                continue;

            if (consume)
            {
                state.LastScheduledRestartKey = scheduleKey;
                state.LastScheduledRestartUtc = now;
            }

            return true;
        }

        return false;
    }

    private static bool ShouldMaximumUptimeRestartFire(ManagedServerState state, DateTimeOffset now)
    {
        if (!state.StartedAtUtc.HasValue)
            return false;

        if (!TryParseDurationHoursMinutes(state.Definition.MaximumUptime, out var maximumUptime))
            return false;

        if (maximumUptime <= TimeSpan.Zero)
            return false;

        return now - state.StartedAtUtc.Value >= maximumUptime;
    }

    private static IReadOnlyList<(int Hour, int Minute)> ParseScheduleTimes(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];

        return value
            .Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(TryParseDailyTime)
            .Where(item => item.HasValue)
            .Select(item => item!.Value)
            .Distinct()
            .OrderBy(item => item.Hour)
            .ThenBy(item => item.Minute)
            .ToList();
    }

    internal static (int Hour, int Minute)? TryParseDailyTime(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var parts = value.Trim().Split(':');
        if (parts.Length != 2)
            return null;

        if (!int.TryParse(parts[0], out var hour) || hour < 0 || hour > 23)
            return null;

        if (!int.TryParse(parts[1], out var minute) || minute < 0 || minute > 59)
            return null;

        return (hour, minute);
    }

    internal static bool TryParseDurationHoursMinutes(string value, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var parts = value.Trim().Split(':');
        if (parts.Length != 2)
            return false;

        if (!int.TryParse(parts[0], out var hours) || hours < 0)
            return false;

        if (!int.TryParse(parts[1], out var minutes) || minutes < 0 || minutes > 59)
            return false;

        duration = TimeSpan.FromHours(hours) + TimeSpan.FromMinutes(minutes);
        return true;
    }

    private void NotifyChanged()
    {
        SchedulePersistState();
        Changed?.Invoke();
    }

    private void HandleRuntimeWarmupChanged()
    {
        if (!_runtimeWarmup.IsReady || IsShuttingDown)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await ReconcileAsync(_shutdown.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Quasar reconciliation after managed runtime warmup failed.");
            }
        }, CancellationToken.None);
    }

    private void SchedulePersistState()
    {
        CancellationTokenSource debounce;
        lock (_sync)
        {
            _persistDebounce?.Cancel();
            _persistDebounce?.Dispose();
            _persistDebounce = new CancellationTokenSource();
            debounce = _persistDebounce;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150), debounce.Token);
                await PersistStateSnapshotAsync(debounce.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private async Task PersistStateSnapshotAsync(CancellationToken cancellationToken)
    {
        await _persistLock.WaitAsync(cancellationToken);
        try
        {
            await PersistStateSnapshotLockedAsync(cancellationToken);
        }
        finally
        {
            _persistLock.Release();
        }
    }

    private async Task PersistStateSnapshotLockedAsync(CancellationToken cancellationToken)
    {
        PersistedSupervisorState persisted;
        lock (_sync)
        {
            persisted = new PersistedSupervisorState
            {
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Servers = _states.Values
                    .Select(state => new PersistedManagedServerState
                    {
                        UniqueName = state.UniqueName,
                        State = state.State,
                        RestartAttempts = state.RestartAttempts,
                        ProcessId = state.ProcessId,
                        LaunchingSinceUtc = state.LaunchingSinceUtc,
                        LastExitCode = state.LastExitCode,
                        StartedAtUtc = state.StartedAtUtc,
                        DiagnosticDirectory = state.DiagnosticDirectory,
                        StoppedAtUtc = state.StoppedAtUtc,
                        StandardOutputLogPath = state.StandardOutputLogPath,
                        StandardErrorLogPath = state.StandardErrorLogPath,
                        LastHealthRecoveryActionUtc = state.LastHealthRecoveryActionUtc,
                        LastRestart = state.LastRestart is null ? null : Clone(state.LastRestart),
                    })
                    .OrderBy(state => state.UniqueName, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            };
        }

        var json = JsonSerializer.Serialize(persisted, PersistedStateJsonOptions);
        await AtomicFileWriter.WriteTextAsync(MagnetarPaths.GetQuasarSupervisorStatePath(), json, cancellationToken);
    }

    private void RecordRestartRequested(
        string uniqueName,
        DedicatedServerRestartCause cause,
        string reason)
    {
        DedicatedServerRestartInfo? restart;
        lock (_sync)
        {
            if (_restoreCoordinator.IsWorldImportInProgress(uniqueName))
                throw new InvalidOperationException("A world import is in progress. Wait before restarting this server.");
            if (!_states.TryGetValue(uniqueName, out var state))
                return;

            restart = SetRestartRequested(state, cause, reason, DateTimeOffset.UtcNow);
            if (cause == DedicatedServerRestartCause.Manual)
                ResumeHealthRestarts(state);
            state.IsRestartPending = true;
            MarkExpectedDiagnosticExit(state);
            state.State = DedicatedServerProcessState.Restarting;
            state.LastMessage = BuildRestartMessage(restart);
        }

        LogRestartRequested(uniqueName, restart);
        NotifyChanged();
    }

    private static DedicatedServerRestartInfo SetRestartRequested(
        ManagedServerState state,
        DedicatedServerRestartCause cause,
        string reason,
        DateTimeOffset requestedAtUtc)
    {
        state.LastRestart = new DedicatedServerRestartInfo
        {
            Cause = cause,
            Reason = reason.Trim(),
            RequestedAtUtc = requestedAtUtc,
            Outcome = DedicatedServerRestartOutcome.Pending,
        };
        return Clone(state.LastRestart);
    }

    private void LogRestartRequested(string uniqueName, DedicatedServerRestartInfo restart)
    {
        if (restart.Cause is DedicatedServerRestartCause.HealthPolicy or DedicatedServerRestartCause.AgentAttachRecovery)
        {
            _logger.LogWarning(
                "Server {UniqueName} restart requested by {RestartCause} at {RequestedAtUtc}: {Reason}",
                uniqueName,
                restart.Cause,
                restart.RequestedAtUtc,
                restart.Reason);
            return;
        }

        _logger.LogInformation(
            "Server {UniqueName} restart requested by {RestartCause} at {RequestedAtUtc}: {Reason}",
            uniqueName,
            restart.Cause,
            restart.RequestedAtUtc,
            restart.Reason);
    }

    private static bool CompletePendingRestart(
        ManagedServerState state,
        DedicatedServerRestartOutcome outcome,
        DateTimeOffset completedAtUtc)
    {
        if (state.LastRestart?.Outcome != DedicatedServerRestartOutcome.Pending)
            return false;

        state.LastRestart.Outcome = outcome;
        state.LastRestart.CompletedAtUtc = completedAtUtc;
        return true;
    }

    private static string BuildRestartMessage(DedicatedServerRestartInfo restart) =>
        $"{FormatRestartCause(restart.Cause)} restart pending: {restart.Reason}";

    private static string FormatRestartCause(DedicatedServerRestartCause cause) => cause switch
    {
        DedicatedServerRestartCause.HealthPolicy => "Health policy",
        DedicatedServerRestartCause.AgentAttachRecovery => "Agent attach recovery",
        DedicatedServerRestartCause.Scheduled => "Scheduled",
        DedicatedServerRestartCause.MaximumUptime => "Maximum uptime",
        DedicatedServerRestartCause.Manual => "Manual",
        DedicatedServerRestartCause.InGame => "In-game",
        DedicatedServerRestartCause.CrashRecovery => "Crash recovery",
        _ => "Server",
    };

    private static DedicatedServerRestartInfo Clone(DedicatedServerRestartInfo restart) => new()
    {
        Cause = restart.Cause,
        Reason = restart.Reason,
        RequestedAtUtc = restart.RequestedAtUtc,
        CompletedAtUtc = restart.CompletedAtUtc,
        Outcome = restart.Outcome,
    };

    private static int SafeGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static int EffectiveMaxRestartAttempts(DedicatedServerDefinition definition) =>
        Math.Max(1, definition.MaxRestartAttempts);

    // Quasar gives its own launch this long before its agent must attach; an orphan's agent
    // also needs a reconnect attempt after Quasar is back.
    private int OrphanWatchSeconds(DedicatedServerDefinition definition) =>
        Math.Max(definition.AgentStartupHardLimitSeconds, 3 * _options.AgentReconnectIntervalSeconds);

    private void AdoptProcess(ManagedServerState state, Process process, DedicatedServerProcessState processState)
    {
        process.EnableRaisingEvents = true;
        process.Exited += async (_, _) => await HandleProcessExitedAsync(state.UniqueName, process);

        state.Process = process;
        state.ProcessId = process.Id;
        // Give the agent a fresh grace window. If an old agent is refused,
        // recovery remains paused until authenticated telemetry returns.
        state.AgentWatchSinceUtc = DateTimeOffset.UtcNow;
        state.AgentWatchSinceAwake = AwakeClock.Now;
        state.LastStartupLogActivityUtc = null;
        state.LastStartupLogActivityKind = string.Empty;
        state.AwaitingAdoptedAgent = true;
        state.State = processState;
        state.LastMessage = "Process adopted after Quasar worker turnover.";
        state.StoppedAtUtc = null;
        state.LaunchingSinceUtc = null;
        state.OrphanWatchUntilAwake = null;
        // The adopted process was already pinned by the previous worker from the
        // same persisted config, so treat the current affinity as applied. This
        // keeps reconcile a no-op and honours "no need to set after reconnect".
        state.LastAppliedCpuAffinity = state.Definition.CpuAffinity;
    }

    private static int EffectiveAgentAttachRetryAttempts(DedicatedServerDefinition definition) =>
        Math.Max(1, definition.AgentAttachRetryAttempts);


    private static bool TryAdoptProcess(int processId, out Process process)
    {
        try
        {
            process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                process.Dispose();
                process = default!;
                return false;
            }

            return true;
        }
        catch
        {
            process = default!;
            return false;
        }
    }

    private static DedicatedServerRuntimeSnapshot CloneSnapshot(
        ManagedServerState state,
        AgentRuntimeState? agent,
        DateTimeOffset now,
        bool disableHealthMonitoring)
    {
        return new DedicatedServerRuntimeSnapshot
        {
            UniqueName = state.UniqueName,
            GoalState = state.Definition.GoalState,
            State = state.State,
            HealthState = state.HealthState,
            HealthSummary = state.HealthSummary,
            SimulationProgressScore = state.SimulationProgressScore,
            SimulationProgressWindowSeconds = state.SimulationProgressWindowSeconds,
            SimulationFramesAdvanced = state.SimulationFramesAdvanced,
            RestartAttempts = state.RestartAttempts,
            ProcessId = state.ProcessId,
            LastExitCode = state.LastExitCode,
            LastMessage = state.LastMessage,
            LastRestart = state.LastRestart is null ? null : Clone(state.LastRestart),
            AttentionMessage = state.AttentionMessage,
            AttentionAtUtc = state.AttentionAtUtc,
            LatestErrorLogLine = state.LatestErrorLogLine,
            LatestErrorLogKind = state.LatestErrorLogKind,
            AgentAttached = agent?.IsConnected == true,
            AgentLastSeenUtc = agent?.LastSeenUtc,
            StartedAtUtc = state.StartedAtUtc,
            StoppedAtUtc = state.StoppedAtUtc,
            StandardOutputLogPath = state.StandardOutputLogPath,
            StandardErrorLogPath = state.StandardErrorLogPath,
            ModDownloadFailures = state.ModDownloadFailures.ToList(),
            ProcessPriorityWarning = IsProcessActive(state.Process) ? state.ProcessPriorityWarning : string.Empty,
        };
    }

    private static void MarkExpectedDiagnosticExit(ManagedServerState state)
    {
        if (state.DiagnosticDirectory is { } directory) DiagnosticCollector.ExpectExit(directory);
    }

    private sealed class ManagedServerState
    {
        public string? DiagnosticDirectory { get; set; }
        public string UniqueName { get; set; } = string.Empty;

        public DedicatedServerDefinition Definition { get; set; } = new();

        public DedicatedServerProcessState State { get; set; } = DedicatedServerProcessState.Stopped;

        public DedicatedServerHealthState HealthState { get; set; } = DedicatedServerHealthState.Unknown;

        public string HealthSummary { get; set; } = string.Empty;

        public Process? Process { get; set; }

        public bool StopRequested { get; set; }

        public bool IsRestartPending { get; set; }

        // Set while a StartProcessAsync call is in flight for this server.
        // The OS process handle (Process) is only assigned late in that method,
        // after the potentially slow managed-runtime resolve/copy, so this flag
        // closes the window where two overlapping reconciles would both pass the
        // IsProcessActive guard and launch duplicate processes.
        public bool StartInProgress { get; set; }

        public CancellationTokenSource? StartCancellation { get; set; }

        public int RestartAttempts { get; set; }

        public int AgentAttachRetryAttempts { get; set; }

        public int? ProcessId { get; set; }

        public int? LastExitCode { get; set; }

        public string LastMessage { get; set; } = string.Empty;

        public DedicatedServerRestartInfo? LastRestart { get; set; }

        public string LatestErrorLogLine { get; set; } = string.Empty;

        public string LatestErrorLogKind { get; set; } = string.Empty;

        public DateTimeOffset? StartedAtUtc { get; set; }

        // When the supervisor began expecting an agent connection for the current
        // process. Equals StartedAtUtc for a fresh launch, but is reset to "now" when
        // a surviving process is adopted after a worker restart — so startup timeout
        // monitoring counts from adoption, not the (possibly hours-old) original start.
        public DateTimeOffset? AgentWatchSinceUtc { get; set; }

        // The properties ending in Awake are AwakeClock readings, which leave out host sleep.
        // This one is the same moment as AgentWatchSinceUtc and only valid while that is set.
        public TimeSpan AgentWatchSinceAwake { get; set; }

        // When the supervisor last had telemetry from this server's agent. A running server
        // without an agent counts as unhealthy only once this is older than the heartbeat timeout.
        public TimeSpan? LastAgentTelemetryAwake { get; set; }

        public List<DateTimeOffset> HealthRestartTimesUtc { get; } = [];

        public bool HealthRestartsPaused { get; set; }

        // Set when Quasar stops acting on its own and an admin has to decide; drives the notice.
        public string AttentionMessage { get; set; } = string.Empty;

        public DateTimeOffset? AttentionAtUtc { get; set; }

        public DateTimeOffset? LastStartupLogActivityUtc { get; set; }

        // When reconcile noticed that activity; only valid while LastStartupLogActivityUtc is set.
        public TimeSpan LastStartupLogActivityAwake { get; set; }

        public string LastStartupLogActivityKind { get; set; } = string.Empty;

        public DateTimeOffset? StoppedAtUtc { get; set; }

        public string StandardOutputLogPath { get; set; } = string.Empty;

        public string StandardErrorLogPath { get; set; } = string.Empty;

        public DateTimeOffset? LastHealthRecoveryActionUtc { get; set; }

        public DateTimeOffset? LastScheduledRestartUtc { get; set; }

        public string LastScheduledRestartKey { get; set; } = string.Empty;

        public DedicatedServerProcessPriority? LastAppliedProcessPriority { get; set; }

        public DedicatedServerProcessPriority? LastFailedProcessPriority { get; set; }

        // Why the configured priority isn't applied, with the fix. Cleared once
        // a priority applies or the process restarts.
        public string ProcessPriorityWarning { get; set; } = string.Empty;

        // Canonical affinity string last successfully applied to the running process, and the
        // last one that failed to apply (so we don't retry it every reconcile). Null means
        // "not yet applied this process lifetime".
        public string? LastAppliedCpuAffinity { get; set; }

        public string? LastFailedCpuAffinity { get; set; }

        public ulong? LastSimulationFrameCounter { get; set; }

        public DateTimeOffset? LastSimulationFrameObservedAtUtc { get; set; }

        public TimeSpan LastSimulationFrameReceivedAwake { get; set; }

        public float? SimulationProgressScore { get; set; }

        public int? SimulationProgressWindowSeconds { get; set; }

        public ulong? SimulationFramesAdvanced { get; set; }

        public DateTimeOffset? LastSimulationProgressEvaluatedAtUtc { get; set; }

        public string LastHealthySummary { get; set; } = string.Empty;

        public bool AwaitingAdoptedAgent { get; set; }

        // A launch whose process ID is not on disk yet. Saved with the state, so a worker that
        // starts after Quasar died in that window knows a process may run without a saved pid.
        public DateTimeOffset? LaunchingSinceUtc { get; set; }

        // Until then reconcile waits for the agent of such a process to adopt it, and starts nothing.
        public TimeSpan? OrphanWatchUntilAwake { get; set; }

        public string LastAgentDeploymentMismatchKey { get; set; } = string.Empty;

        public List<string> ModDownloadFailures { get; } = [];
    }

    private enum ReconcileAction
    {
        Start = 0,
        Stop = 1,
        Restart = 2,
        RetryAttach = 3,
    }

    internal enum AgentStartupTimeoutKind
    {
        Waiting = 0,
        InactivityExpired = 1,
        HardLimitExpired = 2,
    }

    internal readonly record struct StartupLogActivity(
        DateTimeOffset ObservedAtUtc,
        string Kind);

    private readonly record struct StartupLogWatch(
        string UniqueName,
        DateTimeOffset WatchStartedAtUtc,
        string DedicatedServerAppDataPath,
        string MagnetarAppDataPath);

    private readonly record struct ReconcileRequest(
        string UniqueName,
        ReconcileAction Action,
        string Reason,
        DedicatedServerRestartCause RestartCause = DedicatedServerRestartCause.Unknown);

    private readonly record struct ServerHealthAssessment(
        DedicatedServerHealthState State,
        string Summary,
        float? SimulationProgressScore = null,
        int? SimulationProgressWindowSeconds = null,
        ulong? SimulationFramesAdvanced = null);

    private sealed record ErrorLogLine(
        string Kind,
        string Line,
        DateTime FileLastWriteUtc);

    private sealed class PersistedSupervisorState
    {
        public DateTimeOffset UpdatedAtUtc { get; set; }

        public List<PersistedManagedServerState> Servers { get; set; } = [];
    }

    private sealed class PersistedManagedServerState
    {
        public string? DiagnosticDirectory { get; set; }
        public string UniqueName { get; set; } = string.Empty;

        public DedicatedServerProcessState State { get; set; } = DedicatedServerProcessState.Stopped;

        public int RestartAttempts { get; set; }

        public int? ProcessId { get; set; }

        public int? LastExitCode { get; set; }

        public DateTimeOffset? StartedAtUtc { get; set; }

        public DateTimeOffset? StoppedAtUtc { get; set; }

        // A launch whose process ID is not saved yet (SE-2359).
        public DateTimeOffset? LaunchingSinceUtc { get; set; }

        public string? StandardOutputLogPath { get; set; }

        public string? StandardErrorLogPath { get; set; }

        public DateTimeOffset? LastHealthRecoveryActionUtc { get; set; }

        public DedicatedServerRestartInfo? LastRestart { get; set; }
    }
}
