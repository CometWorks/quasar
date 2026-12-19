using System.Threading.Channels;
using Quasar.Models;

namespace Quasar.Services.Backup;

public enum QueuedBackupJobKind
{
    EnabledRules,
    Server,
    World,
}

public sealed record QueuedBackupJobResult(
    Guid Id,
    QueuedBackupJobKind Kind,
    string? ServerUniqueName,
    bool Success,
    int CreatedCount,
    string Message,
    Exception? Exception = null);

internal sealed record QueuedBackupJob(
    Guid Id, QueuedBackupJobKind Kind, string? ServerUniqueName,
    WorldBackupAction WorldAction = WorldBackupAction.LatestSave);

/// <summary>
/// Background scheduler and manual queue for stored backup creation. Work is
/// serialized so long-running ZIP creation does not run on the Blazor circuit.
/// </summary>
public sealed class AutomaticBackupService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

    private readonly ClusterBackupService? _clusters;
    private readonly QuasarBackupService _backupService;
    private readonly QuasarBackupSettingsService _settingsService;
    private readonly DedicatedServerCatalog _servers;
    private readonly ILogger<AutomaticBackupService> _logger;
    private readonly Channel<QueuedBackupJob> _queue = Channel.CreateUnbounded<QueuedBackupJob>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly SemaphoreSlim _backupGate = new(1, 1);

    public AutomaticBackupService(
        QuasarBackupService backupService,
        QuasarBackupSettingsService settingsService,
        DedicatedServerCatalog servers,
        ILogger<AutomaticBackupService> logger, ClusterBackupService? clusters = null)
    {
        _clusters = clusters;
        _backupService = backupService;
        _settingsService = settingsService;
        _servers = servers;
        _logger = logger;
    }

    public event Action<QueuedBackupJobResult>? QueuedBackupCompleted;

    private readonly Queue<Quasar.Client.Administration.BackupJobNotice> _recentJobs = new();

    internal Quasar.Client.Administration.BackupJobNotice[] GetRecentJobs()
    {
        lock (_recentJobs) return _recentJobs.ToArray();
    }

    private void ReportJob(QueuedBackupJobResult result)
    {
        lock (_recentJobs)
        {
            _recentJobs.Enqueue(new(result.Id, result.Success, result.Message));
            if (_recentJobs.Count > 32) _recentJobs.Dequeue();
        }
        QueuedBackupCompleted?.Invoke(result);
    }

    /// <summary>Queues all enabled automatic-backup rules to run in the background.</summary>
    public Guid QueueEnabledBackupsNow(string? server = null) =>
        QueueBackup(QueuedBackupJobKind.EnabledRules, server);

    /// <summary>Queues a server-scope backup for one configured server.</summary>
    public Guid QueueServerBackup(string uniqueName) =>
        QueueBackup(QueuedBackupJobKind.Server, uniqueName);

    /// <summary>Queues a world-scope backup for one configured server.</summary>
    public Guid QueueWorldBackup(string uniqueName, WorldBackupAction action = WorldBackupAction.LatestSave) =>
        QueueBackup(QueuedBackupJobKind.World, uniqueName, action);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _backupService.CleanupIncompleteBackupFiles();

        var scheduler = RunSchedulerAsync(stoppingToken);
        var queue = RunQueueAsync(stoppingToken);
        await Task.WhenAll(scheduler, queue);
    }

    /// <summary>
    /// Performs all enabled automatic-backup rules immediately, regardless of
    /// schedule. The scheduler and manual queue share this path.
    /// </summary>
    public async Task<int> RunEnabledBackupsNowAsync(CancellationToken cancellationToken = default, string? server = null)
    {
        await _backupGate.WaitAsync(cancellationToken);
        try
        {
            return await RunRulesAsync(false, server, cancellationToken);
        }
        finally
        {
            _backupGate.Release();
        }
    }

    private Guid QueueBackup(
        QueuedBackupJobKind kind, string? uniqueName = null,
        WorldBackupAction worldAction = WorldBackupAction.LatestSave)
    {
        var id = Guid.NewGuid();
        if (!_queue.Writer.TryWrite(new QueuedBackupJob(id, kind, uniqueName, worldAction)))
            throw new InvalidOperationException("Backup queue is not accepting new work.");

        return id;
    }

    private async Task RunSchedulerAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);

            using var timer = new PeriodicTimer(TickInterval);
            do
            {
                await RunDueBackupAsync(stoppingToken);
                if (_clusters is not null)
                    try { await _clusters.CaptureDueAsync(stoppingToken); }
                    catch (Exception error) when (!stoppingToken.IsCancellationRequested) { _logger.LogWarning(error, "Cluster backup scheduling failed."); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunQueueAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
                await RunQueuedBackupAsync(job, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunQueuedBackupAsync(QueuedBackupJob job, CancellationToken cancellationToken)
    {
        try
        {
            var created = job.Kind switch
            {
                QueuedBackupJobKind.Server => await RunSingleServerBackupAsync(job, QuasarBackupKind.Server, cancellationToken),
                QueuedBackupJobKind.World => await RunSingleServerBackupAsync(job, QuasarBackupKind.World, cancellationToken),
                _ => await RunEnabledBackupsNowAsync(cancellationToken, job.ServerUniqueName),
            };

            ReportJob(new QueuedBackupJobResult(
                job.Id,
                job.Kind,
                job.ServerUniqueName,
                Success: true,
                CreatedCount: created,
                Message: CreateSuccessMessage(job, created)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Queued {Kind} backup failed.", job.Kind);
            ReportJob(new QueuedBackupJobResult(
                job.Id,
                job.Kind,
                job.ServerUniqueName,
                Success: false,
                CreatedCount: 0,
                Message: CreateFailureMessage(job, exception),
                Exception: exception));
        }
    }

    private async Task<int> RunRulesAsync(bool dueOnly, string? selected, CancellationToken token)
    {
        var settings = _settingsService.GetSettings();
        var now = DateTimeOffset.Now;
        var created = 0;
        var failures = new List<string>();
        var completed = new HashSet<(QuasarBackupKind Kind, string? Override)>();

        if (selected is null)
            await RunRuleAsync(QuasarBackupKind.Configuration, null);
        foreach (var server in _servers.GetServers())
        {
            if (selected is not null && !string.Equals(selected, server.UniqueName, StringComparison.OrdinalIgnoreCase))
                continue;
            await RunRuleAsync(QuasarBackupKind.Server, server.UniqueName);
            await RunRuleAsync(QuasarBackupKind.World, server.UniqueName);
        }

        if (completed.Count > 0)
            await _settingsService.RecordRunsAsync(completed, now, token);
        if (!dueOnly && failures.Count > 0)
            throw new InvalidOperationException($"Created {created} backup(s). {string.Join(" ", failures)}");
        return created;

        async Task RunRuleAsync(QuasarBackupKind kind, string? name)
        {
            var rule = settings.GetRule(kind, name);
            if (!rule.Enabled || (dueOnly && !IsDue(rule, now)))
                return;

            token.ThrowIfCancellationRequested();
            try
            {
                switch (kind)
                {
                    case QuasarBackupKind.Server:
                        await _backupService.WriteServerBackupFileAsync(name!, now, automatic: true, token);
                        break;
                    case QuasarBackupKind.World:
                        await _backupService.WriteWorldBackupFileAsync(name!, now, automatic: true, token);
                        break;
                    default:
                        await _backupService.WriteBackupFileAsync(now, automatic: true, token);
                        break;
                }
                created++;
                _backupService.PruneAutomaticBackups(kind, rule.RetentionCount, name);
            }
            catch (LiveWorldBackupRefusedException exception) when (kind == QuasarBackupKind.World)
            {
                _logger.LogWarning("Scheduled world backup skipped: {Message}", exception.Message);
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning(exception, "Automatic {Kind} backup failed for {Server}.", kind, name);
                failures.Add($"{name} {kind}: {exception.Message}");
                return;
            }

            // A one-server run must never postpone the default schedule for other servers.
            if (name is not null && settings.ServerOverrides.ContainsKey(name))
                completed.Add((kind, name));
            else if (selected is null)
                completed.Add((kind, null));
        }
    }

    private async Task<int> RunSingleServerBackupAsync(
        QueuedBackupJob job,
        QuasarBackupKind kind,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(job.ServerUniqueName))
            throw new InvalidOperationException("Backup target server was not specified.");

        await _backupGate.WaitAsync(cancellationToken);
        try
        {
            var timestamp = DateTimeOffset.Now;
            if (kind == QuasarBackupKind.World)
                await _backupService.WriteWorldBackupFileAsync(job.ServerUniqueName, timestamp,
                    cancellationToken: cancellationToken, action: job.WorldAction);
            else
                await _backupService.WriteServerBackupFileAsync(job.ServerUniqueName, timestamp, cancellationToken: cancellationToken);

            return 1;
        }
        finally
        {
            _backupGate.Release();
        }
    }

    internal async Task RunDueBackupAsync(CancellationToken cancellationToken)
    {
        await _backupGate.WaitAsync(cancellationToken);
        try
        {
            await RunRulesAsync(true, null, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Scheduled backup check failed.");
        }
        finally { _backupGate.Release(); }
    }

    private static string CreateSuccessMessage(QueuedBackupJob job, int created) =>
        job.Kind switch
        {
            QueuedBackupJobKind.Server => "Server backup created with its world save.",
            QueuedBackupJobKind.World => "World backup created in the configured backup folder.",
            _ when created == 0 => "No enabled automatic backup rules created a backup.",
            _ => $"Created {created} backup(s) in the configured backup folder.",
        };

    private static string CreateFailureMessage(QueuedBackupJob job, Exception exception) =>
        job.Kind switch
        {
            QueuedBackupJobKind.Server => $"Server backup failed: {exception.Message}",
            QueuedBackupJobKind.World => $"World backup failed: {exception.Message}",
            _ => $"Automatic backup failed: {exception.Message}",
        };

    internal static bool IsDue(QuasarBackupRuleSettings settings, DateTimeOffset now)
    {
        // First run after enabling happens at the next tick.
        if (settings.LastBackupUtc is not { } last)
            return true;

        var nextDue = ComputeNextDueLocal(last.ToLocalTime().DateTime, settings);
        return now.ToLocalTime().DateTime >= nextDue;
    }

    private static DateTime ComputeNextDueLocal(DateTime lastLocal, QuasarBackupRuleSettings settings)
    {
        switch (settings.Frequency)
        {
            case BackupFrequency.Hourly:
                return lastLocal.AddHours(1);

            case BackupFrequency.Weekly:
            {
                var candidate = lastLocal.Date + settings.TimeOfDay.ToTimeSpan();
                while (candidate <= lastLocal || candidate.DayOfWeek != settings.DayOfWeek)
                    candidate = candidate.AddDays(1);
                return candidate;
            }

            case BackupFrequency.Daily:
            default:
            {
                var candidate = lastLocal.Date + settings.TimeOfDay.ToTimeSpan();
                while (candidate <= lastLocal)
                    candidate = candidate.AddDays(1);
                return candidate;
            }
        }
    }
}
