using System.Globalization;
using Quasar.Models;

namespace Quasar.Services.Restart;

/// <summary>
/// Runs the daily restart schedules of clusters: reminders in game chat, the clean stop the Stop button
/// does, and a start once the earliest start time has come and the network answers. It also measures how long the
/// starts, stops and whole scheduled restarts of scheduled targets take, which the reminders use to say when the
/// server is back.
/// Plain code on a one-second tick; a run in progress is kept in the store, so a Quasar restart resumes it.
/// </summary>
public sealed class ScheduledRestartService : BackgroundService
{
    internal static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    /// <summary>A stop missed by more than this, such as while Quasar was down, is skipped.</summary>
    internal static readonly TimeSpan MissedStopGrace = TimeSpan.FromMinutes(5);

    /// <summary>How long the stop waits for a backup that copies the files.</summary>
    internal static readonly TimeSpan HoldLimit = TimeSpan.FromMinutes(10);

    /// <summary>A stop or start that takes longer ends the run as failed.</summary>
    internal static readonly TimeSpan PhaseLimit = TimeSpan.FromHours(1);

    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long past its timeout a restart backup job may take to report its cancel.</summary>
    internal static readonly TimeSpan BackupTimeoutGrace = TimeSpan.FromMinutes(1);

    /// <summary>The stop time the messages assume until a stop has been measured.</summary>
    internal const int DefaultExpectedStopSeconds = 60;

    /// <summary>A measured restart further than this share from the median of the kept ones is left out of the
    /// average, so one unusual night, such as a release staging or a failed backup, does not move the promise.</summary>
    internal const double RestartOutlierShare = 0.25;

    /// <summary>With fewer measured restarts the schedule's assumed restart time, when it has one, is what they are
    /// judged against: one or two nights have no median worth the name.</summary>
    internal const int RestartsForMedian = 3;

    internal const string CalledOffMessage = "The scheduled server restart is called off.";

    private readonly RestartScheduleStore _store;
    private readonly IRestartTargets _targets;
    private readonly INetworkProbe _network;
    private readonly ILogger<ScheduledRestartService> _logger;
    private readonly Dictionary<string, Observation> _observations = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly Dictionary<string, DateTimeOffset> _nextAttempt = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly Dictionary<string, NetworkCheck> _networkChecks = new(
        StringComparer.OrdinalIgnoreCase
    );

    private sealed record NetworkCheck(
        string[] Targets,
        bool BackupBeforeStart,
        DateTimeOffset At,
        string? Failure
    );

    public ScheduledRestartService(
        RestartScheduleStore store,
        IServiceProvider services,
        ILogger<ScheduledRestartService> logger
    )
        : this(store, new RestartTargets(services), new NetworkProbe(), logger) { }

    internal ScheduledRestartService(
        RestartScheduleStore store,
        IRestartTargets targets,
        INetworkProbe network,
        ILogger<ScheduledRestartService> logger
    )
    {
        _store = store;
        _targets = targets;
        _network = network;
        _logger = logger;
    }

    /// <summary>True while a scheduled restart of this target is under way, from the first reminder to the start.
    /// The automatic cluster backup waits meanwhile.</summary>
    public bool IsRestarting(RestartTargetKind kind, string uniqueName) =>
        _store.Get(kind, uniqueName)?.Run is not null;

    internal bool UsesRestartBackup(string uniqueName) =>
        _store.Get(RestartTargetKind.Cluster, uniqueName)?.Schedule
            is { Enabled: true, BackupBeforeStart: true };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TickInterval);
        try
        {
            do
            {
                try
                {
                    await TickAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(error, "Scheduled restart check failed.");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task TickAsync(DateTimeOffset now, CancellationToken token)
    {
        foreach (var entry in _store.GetAll())
        {
            var target = _targets.Resolve(entry.UniqueName);
            try
            {
                if (entry.Run is not null)
                    await AdvanceAsync(entry, target, now, token);
                else if (entry.Schedule.Enabled)
                    await BeginAsync(entry, target, now, token);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning(
                    error,
                    "Scheduled restart of {Kind} {Name} failed a step; it tries again.",
                    entry.Kind,
                    entry.UniqueName
                );
                _nextAttempt[Key(entry)] = now + RetryInterval;
            }
            // After the run's step, so a stop or start requested in this tick is timed from this tick.
            Observe(entry, target, now);
        }
    }

    /// <summary>The schedule as the UI and the API show it.</summary>
    public RestartScheduleView GetView(
        RestartTargetKind kind,
        string uniqueName,
        DateTimeOffset now
    )
    {
        var entry =
            _store.Get(kind, uniqueName)
            ?? new RestartScheduleEntry { Kind = kind, UniqueName = uniqueName };
        var zone = RestartSchedule.ResolveTimeZone(entry.Schedule.TimeZone);
        DateTimeOffset? nextStop =
            entry.Run?.StopAtUtc
            ?? (
                entry.Schedule.Enabled && zone is not null
                    ? NextStop(entry.Schedule, zone, now, entry.LastStopAtUtc)
                    : null
            );
        DateTimeOffset? nextBack =
            entry.Run?.BackAtUtc
            ?? (nextStop is { } stop && zone is not null ? EstimateBack(entry, zone, stop) : null);
        return new RestartScheduleView(
            kind,
            entry.UniqueName,
            entry.Schedule,
            nextStop,
            nextBack,
            ExpectedStartSeconds(entry),
            ExpectedStopSeconds(entry),
            entry.StartSeconds.Count,
            entry.Run,
            entry.LastResult,
            zone?.Id ?? entry.Schedule.TimeZone,
            ExpectedRestartSeconds(entry),
            entry.RestartSeconds.Count
        );
    }

    private async Task BeginAsync(
        RestartScheduleEntry entry,
        IRestartTarget target,
        DateTimeOffset now,
        CancellationToken token
    )
    {
        if (RestartSchedule.ResolveTimeZone(entry.Schedule.TimeZone) is not { } zone)
            return;
        var stop = DueStop(entry.Schedule, zone, now, entry.LastStopAtUtc);
        if (stop is null)
            return;
        var state = target.State;
        var why =
            state != RestartTargetState.Running ? $"it is not running ({state})" : target.Busy;
        if (why is not null)
        {
            _logger.LogInformation(
                "Scheduled restart of {Kind} {Name} at {Stop:u} skipped: {Why}.",
                entry.Kind,
                entry.UniqueName,
                stop,
                why
            );
            Finish(entry, new(stop.Value, now, false, $"Skipped: {why}."), run: null);
            return;
        }
        var run = new RestartRun
        {
            StopAtUtc = stop.Value,
            Phase = RestartRunPhase.Countdown,
            BackAtUtc = EstimateBack(entry, zone, stop.Value),
            // A reminder whose time has passed, such as when the schedule is turned on late, is not sent.
            Reminded =
            [
                .. entry.Schedule.ReminderMinutes.Where(minutes =>
                    stop.Value - TimeSpan.FromMinutes(minutes) < now - TickInterval * 2
                ),
            ],
            Message = "Reminding the players.",
        };
        _logger.LogInformation(
            "Scheduled restart of {Kind} {Name}: stop at {Stop:u}, back at about {Back:u}.",
            entry.Kind,
            entry.UniqueName,
            run.StopAtUtc,
            run.BackAtUtc
        );
        Save(entry, run, lastStop: stop.Value);
        await AdvanceAsync(_store.Get(entry.Kind, entry.UniqueName)!, target, now, token);
    }

    private async Task AdvanceAsync(
        RestartScheduleEntry entry,
        IRestartTarget target,
        DateTimeOffset now,
        CancellationToken token
    )
    {
        var run = entry.Run!;
        var zone = RestartSchedule.ResolveTimeZone(entry.Schedule.TimeZone) ?? TimeZoneInfo.Utc;
        var state = target.State;
        if (state == RestartTargetState.Missing)
        {
            End(entry, run, now, false, "Ended: the target is gone.");
            return;
        }
        if (_nextAttempt.TryGetValue(Key(entry), out var next) && now < next)
            return;
        // The workflow may have committed the start before Quasar saved the run. It owns
        // startup and any revert until it reports the outcome, even if the goal goes Off.
        if (
            run.UpdateMessage is not null
            && run.UpdateId is { } id
            && target.UpdateStatus(id) is { Started: true } update
        )
        {
            if (run.Phase == RestartRunPhase.Waiting)
            {
                run.Phase = RestartRunPhase.Starting;
                run.StartRequestedUtc = now;
                Save(entry, run);
            }
            if (update.Pending)
            {
                Note(entry, run, update.Message);
                return;
            }
            run.UpdateMessage = update.Message;
        }
        switch (run.Phase)
        {
            case RestartRunPhase.Countdown:
                await CountDownAsync(entry, run, target, state, zone, now, token);
                break;

            case RestartRunPhase.Stopping:
                if (state == RestartTargetState.Stopped)
                {
                    run.Phase = RestartRunPhase.Waiting;
                    run.StoppedUtc = now;
                    run.Message = "Stopped cleanly.";
                    _logger.LogInformation(
                        "Scheduled restart of {Kind} {Name}: stopped cleanly.",
                        entry.Kind,
                        entry.UniqueName
                    );
                    Save(entry, run);
                    await WaitToStartAsync(entry, run, target, state, zone, now, token);
                }
                else if (state == RestartTargetState.Failed)
                    End(
                        entry,
                        run,
                        now,
                        false,
                        $"The stop was not clean, so Quasar does not start it again: {target.Detail}"
                    );
                else if (
                    state is RestartTargetState.Running or RestartTargetState.Starting
                    && run.StopRequestedUtc is { } requested
                    && now - requested > TimeSpan.FromSeconds(30)
                )
                    End(entry, run, now, false, "Ended: someone started it again during the stop.");
                else if (run.StopRequestedUtc is { } since && now - since > PhaseLimit)
                    End(
                        entry,
                        run,
                        now,
                        false,
                        $"The stop did not finish within {PhaseLimit.TotalMinutes:0} minutes: {target.Detail}"
                    );
                break;

            case RestartRunPhase.Waiting:
                await WaitToStartAsync(entry, run, target, state, zone, now, token);
                break;

            case RestartRunPhase.Starting:
                if (state == RestartTargetState.Running)
                {
                    // On the first tick after a Quasar restart the cluster may have come up while Quasar was down.
                    if (_observations.ContainsKey(Key(entry)))
                        Measure(entry, run, now);
                    var late = now - run.BackAtUtc;
                    End(
                        entry,
                        run,
                        now,
                        true,
                        late > TimeSpan.Zero
                            ? $"Back at {FormatClock(now, zone)}, {FormatSpan(late)} later than promised."
                            : $"Back at {FormatClock(now, zone)}."
                    );
                }
                else if (
                    state == RestartTargetState.Stopped
                    && run.StartRequestedUtc is { } requested
                    && now - requested > TimeSpan.FromSeconds(30)
                )
                    End(entry, run, now, false, "Ended: someone stopped it during the start.");
                else if (run.StartRequestedUtc is { } since && now - since > PhaseLimit)
                    End(
                        entry,
                        run,
                        now,
                        false,
                        $"The start did not finish within {PhaseLimit.TotalMinutes:0} minutes: {target.Detail}"
                    );
                break;
        }
    }

    private async Task CountDownAsync(
        RestartScheduleEntry entry,
        RestartRun run,
        IRestartTarget target,
        RestartTargetState state,
        TimeZoneInfo zone,
        DateTimeOffset now,
        CancellationToken token
    )
    {
        var schedule = entry.Schedule;
        // The goal went Off at the stop time but the Stopping phase was not saved: Quasar died between the two, or
        // the stop request failed after the goal was written. The stop is this run's, so it starts the cluster
        // again (SE-2415). Before the schedule check: a run that stopped the cluster must not drop it.
        if (
            now >= run.StopAtUtc
            && state
                is RestartTargetState.Stopping
                    or RestartTargetState.Stopped
                    or RestartTargetState.Failed
        )
        {
            _logger.LogWarning(
                "Scheduled restart of {Kind} {Name}: the goal is already Off, the run takes the stop as its own.",
                entry.Kind,
                entry.UniqueName
            );
            Stopping(
                entry,
                run,
                zone,
                now,
                "Stopping; the stop was requested before Quasar saved it."
            );
            return;
        }
        // A stop missed while Quasar was down is skipped, as one that had not begun (SE-2416). A backup may hold it
        // up to HoldLimit; the grace counts from there. Before the state check: right after a Quasar restart the
        // cluster reads Starting until the reconciler has caught up.
        var late = now - run.StopAtUtc;
        if (late > (run.HeldUtc is null ? TimeSpan.Zero : HoldLimit) + MissedStopGrace)
        {
            if (run.Reminded.Count > 0 && state == RestartTargetState.Running)
                await SayAsync(entry, target, CalledOffMessage, token);
            End(
                entry,
                run,
                now,
                false,
                $"Skipped: the stop time passed {FormatSpan(late)} ago, such as while Quasar was down."
            );
            return;
        }
        if (!schedule.Enabled)
        {
            await CallOffAsync(entry, run, target, now, "the schedule was turned off", token);
            return;
        }
        if (state != RestartTargetState.Running)
        {
            End(entry, run, now, false, $"Called off: it is not running ({state}).");
            return;
        }
        if (target.Busy is { } busy)
        {
            await CallOffAsync(entry, run, target, now, busy, token);
            return;
        }
        if (now < run.StopAtUtc)
        {
            var due = schedule
                .ReminderMinutes.Where(minutes =>
                    !run.Reminded.Contains(minutes)
                    && now >= run.StopAtUtc - TimeSpan.FromMinutes(minutes)
                )
                .ToArray();
            if (due.Length == 0)
                return;
            run.Reminded.AddRange(due);
            // After a pause, such as a Quasar restart, only the latest due reminder is sent.
            var text = Render(
                schedule.ReminderTemplate,
                TimeSpan.FromMinutes(due.Min()),
                run.BackAtUtc,
                zone,
                now
            );
            run.Message =
                await SayAsync(entry, target, text, token)
                ?? $"Reminded the players {due.Min():0.##} min before.";
            Save(entry, run);
            return;
        }
        if (target.Hold is { } hold && late < HoldLimit)
        {
            if (run.Message != $"The stop waits: {hold}.")
            {
                run.Message = $"The stop waits: {hold}.";
                run.HeldUtc ??= now;
                _logger.LogInformation(
                    "Scheduled restart of {Kind} {Name}: the stop waits, {Hold}.",
                    entry.Kind,
                    entry.UniqueName,
                    hold
                );
                Save(entry, run);
            }
            return;
        }
        run.BackAtUtc = EstimateBack(entry, zone, run.StopAtUtc, now);
        var said = await SayAsync(
            entry,
            target,
            Render(schedule.ShutdownTemplate, TimeSpan.Zero, run.BackAtUtc, zone, now),
            token
        );
        await target.StopAsync(token);
        Stopping(entry, run, zone, now, said ?? "Stopping.");
    }

    private void Stopping(
        RestartScheduleEntry entry,
        RestartRun run,
        TimeZoneInfo zone,
        DateTimeOffset now,
        string message
    )
    {
        run.Phase = RestartRunPhase.Stopping;
        run.StopRequestedUtc = now;
        run.EarliestStartUtc = EarliestStart(entry.Schedule, zone, run.StopAtUtc);
        run.BackAtUtc = EstimateBack(entry, zone, run.StopAtUtc, now);
        run.Message = message;
        _logger.LogInformation(
            "Scheduled restart of {Kind} {Name}: stop requested, back at about {Back:u}.",
            entry.Kind,
            entry.UniqueName,
            run.BackAtUtc
        );
        Save(entry, run);
    }

    private async Task WaitToStartAsync(
        RestartScheduleEntry entry,
        RestartRun run,
        IRestartTarget target,
        RestartTargetState state,
        TimeZoneInfo zone,
        DateTimeOffset now,
        CancellationToken token
    )
    {
        if (state is RestartTargetState.Running or RestartTargetState.Starting)
        {
            End(entry, run, now, true, "Started by someone else before the scheduled start.");
            return;
        }
        if (state != RestartTargetState.Stopped)
        {
            End(entry, run, now, false, $"Ended: it is {state}. {target.Detail}");
            return;
        }
        if (!entry.Schedule.Enabled)
        {
            End(
                entry,
                run,
                now,
                false,
                "The schedule was turned off while stopped; start it yourself."
            );
            return;
        }
        // A restart backup needs a fresh interval after the outage, including for an update's snapshot.
        var backupWindow = entry.Schedule.BackupBeforeStart && run.UpdateId is null;
        if (backupWindow && run.EarliestStartUtc is { } window && now < window)
        {
            Note(
                entry,
                run,
                $"Stopped. Waiting until {FormatClock(window, zone)} to check the network."
            );
            return;
        }
        string? network = null;
        var key = Key(entry);
        var targets = entry.Schedule.NetworkCheck;
        if (targets.Length == 0)
            _networkChecks.Remove(key);
        else
        {
            var check = _networkChecks.GetValueOrDefault(key);
            var stable = TimeSpan.FromSeconds(entry.Schedule.NetworkStableSeconds);
            // A restart backup needs observations from this process and the current targets.
            var resetInterval = check is null
                ? entry.Schedule.BackupBeforeStart
                : check.BackupBeforeStart != entry.Schedule.BackupBeforeStart
                    || !check.Targets.SequenceEqual(targets, StringComparer.OrdinalIgnoreCase);
            // The interval can end between retries. Confirm it with a successful probe.
            if (
                check is null
                || resetInterval
                || now >= check.At + RetryInterval
                || (
                    run.NetworkUpSinceUtc is { } since
                    && check.At < since + stable
                    && now >= since + stable
                )
            )
            {
                var failure = await _network.CheckAsync(targets, token);
                check = new(targets, entry.Schedule.BackupBeforeStart, now, failure);
                _networkChecks[key] = check;
                var previous = resetInterval ? null : run.NetworkUpSinceUtc;
                var upSince = failure is null ? previous ?? now : (DateTimeOffset?)null;
                if (upSince != run.NetworkUpSinceUtc)
                {
                    // The store hands out copies: an unsaved change is gone by the next tick.
                    run.NetworkUpSinceUtc = upSince;
                    Save(entry, run);
                }
            }
            if (run.NetworkUpSinceUtc is not { } up)
                network = $"the start waits for the network: {check.Failure}";
            else if (now - up < stable)
                network = "the network is back, the start waits until it stays up";
        }
        if (
            backupWindow
            && run.BackupId is null
            && network is null
            && target.Busy is null
            && target.BackupRule is { Enabled: true } rule
        )
        {
            run.BackupId = Guid.NewGuid();
            run.Message = "Backing up the stopped cluster.";
            run.BackupStartedUtc = now;
            Save(entry, run);
            target.BeginBackup(
                run.BackupId.Value,
                rule.RetentionCount,
                TimeSpan.FromMinutes(entry.Schedule.BackupTimeoutMinutes)
            );
            return;
        }
        if (run.BackupId is { } snapshot && run.BackupSucceeded is null)
        {
            bool succeeded;
            if (target.BackupStatus(snapshot) is { } status)
                succeeded = status;
            // The job cancels itself at the timeout. Raise the alert even if the copy ignores the cancel;
            // the start still waits until the job lets go of the cluster.
            else if (
                run.BackupStartedUtc is { } began
                && now
                    >= began
                        + TimeSpan.FromMinutes(entry.Schedule.BackupTimeoutMinutes)
                        + BackupTimeoutGrace
            )
            {
                succeeded = false;
                _logger.LogError(
                    "Restart backup {Snapshot} of {Cluster} is still running after {Minutes} minutes.",
                    snapshot,
                    entry.UniqueName,
                    entry.Schedule.BackupTimeoutMinutes
                );
            }
            else
                return;
            run.BackupSucceeded = succeeded;
            if (succeeded)
                _logger.LogInformation(
                    "Restart backup {Snapshot} of {Cluster} took {Seconds:F0} s.",
                    snapshot,
                    entry.UniqueName,
                    (now - run.BackupStartedUtc)?.TotalSeconds
                );
            else
                _logger.LogError(
                    "Restart backup {Snapshot} failed for {Cluster}. Skipping updates and continuing startup.",
                    snapshot,
                    entry.UniqueName
                );
            _store.Update(
                entry.Kind,
                entry.UniqueName,
                stored =>
                {
                    stored.Run = run;
                    stored.BackupFailedAtUtc = succeeded ? null : now;
                }
            );
        }
        // Without a restart backup, maintenance can begin before the earliest start.
        // Persist the attempt first. Never enqueue it again on a start retry or after a crash.
        if (
            run.BackupSucceeded != false
            && run.UpdateId is null
            && (entry.Schedule.AutoUpdate || target.UpdateQueued)
            && network is null
            && target.Busy is null
        )
        {
            // CaptureCoreAsync verifies and reuses an existing snapshot of the same stopped lifecycle.
            run.UpdateId = run.BackupId ?? Guid.NewGuid();
            Save(entry, run);
            target.BeginUpdate(run.UpdateId.Value);
        }
        if (run.UpdateId is { } id && run.UpdateMessage is null)
        {
            var update = target.UpdateStatus(id);
            if (update.Pending)
            {
                Note(entry, run, update.Message);
                return;
            }
            run.UpdateMessage = update.Message;
            Save(entry, run);
        }
        if (run.EarliestStartUtc is { } earliest && now < earliest)
        {
            Note(entry, run, $"Stopped; the start waits until {FormatClock(earliest, zone)}.");
            return;
        }
        if (network is not null)
        {
            Note(entry, run, $"Stopped; {network}.");
            return;
        }
        if (target.Busy is { } busy)
        {
            Note(entry, run, $"Stopped; the start waits: {busy}.");
            return;
        }
        if (await target.StartAsync(run.UpdateId, token) is { } why)
        {
            _nextAttempt[Key(entry)] = now + RetryInterval;
            Note(entry, run, $"Stopped; the start waits: {why}.");
            return;
        }
        run.Phase = RestartRunPhase.Starting;
        run.StartRequestedUtc = now;
        run.Message = "Starting.";
        _logger.LogInformation(
            "Scheduled restart of {Kind} {Name}: start requested.",
            entry.Kind,
            entry.UniqueName
        );
        Save(entry, run);
    }

    private async Task CallOffAsync(
        RestartScheduleEntry entry,
        RestartRun run,
        IRestartTarget target,
        DateTimeOffset now,
        string why,
        CancellationToken token
    )
    {
        if (run.Reminded.Count > 0 && target.State == RestartTargetState.Running)
            await SayAsync(entry, target, CalledOffMessage, token);
        End(entry, run, now, false, $"Called off: {why}.");
    }

    /// <summary>Sends a chat message. Returns null when sent, otherwise why not; the restart goes on either way.</summary>
    private async Task<string?> SayAsync(
        RestartScheduleEntry entry,
        IRestartTarget target,
        string text,
        CancellationToken token
    )
    {
        try
        {
            await target.SendChatAsync(text, token);
            _logger.LogInformation(
                "Scheduled restart of {Kind} {Name}: told the players {Text}",
                entry.Kind,
                entry.UniqueName,
                text
            );
            return null;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Scheduled restart of {Kind} {Name}: the chat message failed: {Error}",
                entry.Kind,
                entry.UniqueName,
                error.Message
            );
            return $"The chat message failed: {error.Message}";
        }
    }

    private void Note(RestartScheduleEntry entry, RestartRun run, string message)
    {
        if (run.Message == message)
            return;
        run.Message = message;
        _logger.LogInformation(
            "Scheduled restart of {Kind} {Name}: {Message}",
            entry.Kind,
            entry.UniqueName,
            message
        );
        Save(entry, run);
    }

    private void End(
        RestartScheduleEntry entry,
        RestartRun run,
        DateTimeOffset now,
        bool success,
        string message
    )
    {
        if (run.BackupSucceeded is { } saved)
            message += saved ? " Backup complete." : " Backup failed. Updates skipped.";
        if (run.UpdateMessage is { } update)
            message += " " + update;
        if (success)
            _logger.LogInformation(
                "Scheduled restart of {Kind} {Name} done: {Message}",
                entry.Kind,
                entry.UniqueName,
                message
            );
        else
            _logger.LogWarning(
                "Scheduled restart of {Kind} {Name} ended: {Message}",
                entry.Kind,
                entry.UniqueName,
                message
            );
        Finish(
            entry,
            new(
                run.StopAtUtc,
                now,
                success,
                message,
                run.StoppedUtc,
                run.StartRequestedUtc,
                run.BackAtUtc
            ),
            run: null
        );
    }

    private void Finish(RestartScheduleEntry entry, RestartRunResult result, RestartRun? run)
    {
        _nextAttempt.Remove(Key(entry));
        _networkChecks.Remove(Key(entry));
        _store.Update(
            entry.Kind,
            entry.UniqueName,
            stored =>
            {
                stored.Run = run;
                stored.LastResult = result;
                if (stored.LastStopAtUtc is not { } last || last < result.StopAtUtc)
                    stored.LastStopAtUtc = result.StopAtUtc;
            }
        );
    }

    private void Save(RestartScheduleEntry entry, RestartRun run, DateTimeOffset? lastStop = null)
    {
        _store.Update(
            entry.Kind,
            entry.UniqueName,
            stored =>
            {
                stored.Run = run;
                if (lastStop is { } stop)
                    stored.LastStopAtUtc = stop;
            }
        );
    }

    /// <summary>
    /// Measures the stops and starts of the target, scheduled or not: a stop from Running until cleanly Stopped,
    /// a start from Stopped until Running. The first tick that sees the change counts as its beginning.
    /// </summary>
    private void Observe(RestartScheduleEntry entry, IRestartTarget target, DateTimeOffset now)
    {
        var state = target.State;
        var key = Key(entry);
        if (!_observations.TryGetValue(key, out var previous))
        {
            _observations[key] = new(state, state, now);
            return;
        }
        if (state == previous.State)
            return;
        var stable = previous.State is RestartTargetState.Running or RestartTargetState.Stopped
            ? previous.State
            : previous.From;
        // The beginning of a transition is the first tick that left the stable state.
        var since = previous.State is RestartTargetState.Running or RestartTargetState.Stopped
            ? now
            : previous.Since;
        _observations[key] = new(state, stable, since);
        double seconds = (now - since).TotalSeconds;
        // A stop that needed a recovery, or a start an admin made hours later, says nothing about the next one.
        if (seconds > PhaseLimit.TotalSeconds)
            return;
        if (state == RestartTargetState.Running && stable == RestartTargetState.Stopped)
        {
            _logger.LogInformation(
                "{Kind} {Name} started in {Seconds:0} s.",
                entry.Kind,
                entry.UniqueName,
                seconds
            );
            _store.Update(
                entry.Kind,
                entry.UniqueName,
                stored => stored.StartSeconds.Add(Math.Round(seconds, 1))
            );
        }
        else if (state == RestartTargetState.Stopped && stable == RestartTargetState.Running)
        {
            _logger.LogInformation(
                "{Kind} {Name} stopped in {Seconds:0} s.",
                entry.Kind,
                entry.UniqueName,
                seconds
            );
            _store.Update(
                entry.Kind,
                entry.UniqueName,
                stored => stored.StopSeconds.Add(Math.Round(seconds, 1))
            );
        }
    }

    /// <summary>Records how long the whole restart took, from the scheduled stop until it serves again.</summary>
    private void Measure(RestartScheduleEntry entry, RestartRun run, DateTimeOffset now)
    {
        var seconds = (now - run.StopAtUtc).TotalSeconds;
        _logger.LogInformation(
            "Scheduled restart of {Kind} {Name} took {Seconds:0} s from the scheduled stop.",
            entry.Kind,
            entry.UniqueName,
            seconds
        );
        _store.Update(
            entry.Kind,
            entry.UniqueName,
            stored => stored.RestartSeconds.Add(Math.Round(seconds, 1))
        );
    }

    private sealed record Observation(
        RestartTargetState State,
        RestartTargetState From,
        DateTimeOffset Since
    );

    private static string Key(RestartScheduleEntry entry) => entry.Kind + "/" + entry.UniqueName;

    internal static int ExpectedStartSeconds(RestartScheduleEntry entry) =>
        Median(entry.StartSeconds) ?? entry.Schedule.ExpectedStartupSeconds;

    internal static int ExpectedStopSeconds(RestartScheduleEntry entry) =>
        Median(entry.StopSeconds) ?? DefaultExpectedStopSeconds;

    /// <summary>
    /// The average of the measured restarts, leaving out those further than <see cref="RestartOutlierShare"/> from
    /// their median, or from the schedule's assumed restart time while fewer than <see cref="RestartsForMedian"/>
    /// are measured. The assumed time until one is measured or when all are left out, and null without either.
    /// </summary>
    internal static int? ExpectedRestartSeconds(RestartScheduleEntry entry)
    {
        var assumed = entry.Schedule.ExpectedRestartSeconds;
        if (MedianOf(entry.RestartSeconds) is not { } median)
            return assumed;
        double reference =
            entry.RestartSeconds.Count < RestartsForMedian && assumed is { } value ? value : median;
        var typical = entry
            .RestartSeconds.Where(seconds =>
                Math.Abs(seconds - reference) <= reference * RestartOutlierShare
            )
            .ToArray();
        return (int)Math.Ceiling(typical.Length > 0 ? typical.Average() : reference);
    }

    private static int? Median(List<double> values) =>
        MedianOf(values) is { } median ? (int)Math.Ceiling(median) : null;

    private static double? MedianOf(List<double> values)
    {
        if (values.Count == 0)
            return null;
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    /// <summary>
    /// When the target is expected back: the stop, or the earliest start time if that is later, plus the expected
    /// startup time. <paramref name="stopRequested"/> moves the stop when it began late, such as after a backup.
    /// The stop plus the expected whole restart, which includes the restart backup and updates, is later on a
    /// cluster that backs up in the restart, and then wins.
    /// </summary>
    internal static DateTimeOffset EstimateBack(
        RestartScheduleEntry entry,
        TimeZoneInfo zone,
        DateTimeOffset stopAt,
        DateTimeOffset? stopRequested = null
    )
    {
        var stop = stopRequested is { } requested && requested > stopAt ? requested : stopAt;
        var stopped = stop + TimeSpan.FromSeconds(ExpectedStopSeconds(entry));
        var start =
            EarliestStart(entry.Schedule, zone, stopAt) is { } earliest && earliest > stopped
                ? earliest
                : stopped;
        var back = start + TimeSpan.FromSeconds(ExpectedStartSeconds(entry));
        return
            ExpectedRestartSeconds(entry) is { } restart
            && stop + TimeSpan.FromSeconds(restart) > back
            ? stop + TimeSpan.FromSeconds(restart)
            : back;
    }

    /// <summary>The first earliest start time of day at or after the stop, or null when the schedule has none.</summary>
    internal static DateTimeOffset? EarliestStart(
        RestartSchedule schedule,
        TimeZoneInfo zone,
        DateTimeOffset stopAt
    )
    {
        if (schedule.EarliestStart is not { } time)
            return null;
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(stopAt, zone).DateTime);
        var candidate = ToUtc(localDate, time, zone);
        return candidate >= stopAt ? candidate : ToUtc(localDate.AddDays(1), time, zone);
    }

    /// <summary>
    /// The scheduled stop whose countdown is under way now: the first reminder has come and the stop is no more
    /// than <see cref="MissedStopGrace"/> ago. Null when none is, or it already ran.
    /// </summary>
    internal static DateTimeOffset? DueStop(
        RestartSchedule schedule,
        TimeZoneInfo zone,
        DateTimeOffset now,
        DateTimeOffset? lastStop
    )
    {
        var lead = TimeSpan.FromMinutes(schedule.ReminderMinutes.DefaultIfEmpty(0).Max());
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        foreach (var day in new[] { today.AddDays(-1), today, today.AddDays(1) })
        {
            var stop = ToUtc(day, schedule.TimeOfDay, zone);
            if (
                now >= stop - lead
                && now < stop + MissedStopGrace
                && (lastStop is not { } last || stop > last)
            )
                return stop;
        }
        return null;
    }

    /// <summary>The next stop after <paramref name="now"/> that has not run yet.</summary>
    internal static DateTimeOffset NextStop(
        RestartSchedule schedule,
        TimeZoneInfo zone,
        DateTimeOffset now,
        DateTimeOffset? lastStop
    )
    {
        if (DueStop(schedule, zone, now, lastStop) is { } due)
            return due;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        while (true)
        {
            var stop = ToUtc(day, schedule.TimeOfDay, zone);
            if (stop > now && (lastStop is not { } last || stop > last))
                return stop;
            day = day.AddDays(1);
        }
    }

    /// <summary>A local time of day in the zone as an instant. A time skipped by the DST change moves an hour later;
    /// a repeated one is its first occurrence.</summary>
    internal static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            local = local.AddHours(1);
        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>Fills a message template: {in} time until the stop, {back} expected time back, {backIn} time until then.</summary>
    internal static string Render(
        string template,
        TimeSpan left,
        DateTimeOffset back,
        TimeZoneInfo zone,
        DateTimeOffset now
    ) =>
        template
            .Replace("{in}", FormatSpan(left), StringComparison.Ordinal)
            .Replace(
                "{backIn}",
                FormatSpan(back > now ? back - now : TimeSpan.Zero, roundUp: true),
                StringComparison.Ordinal
            )
            .Replace("{back}", FormatClock(back, zone), StringComparison.Ordinal);

    /// <summary>A clock time in the zone, rounded up to the minute, with its UTC offset: "04:07 UTC+1".</summary>
    internal static string FormatClock(DateTimeOffset time, TimeZoneInfo zone)
    {
        var minutes = (time.UtcTicks + TimeSpan.TicksPerMinute - 1) / TimeSpan.TicksPerMinute;
        var local = TimeZoneInfo.ConvertTime(
            new DateTimeOffset(minutes * TimeSpan.TicksPerMinute, TimeSpan.Zero),
            zone
        );
        var offset = local.Offset;
        var zoneText =
            offset == TimeSpan.Zero
                ? "UTC"
                : "UTC"
                    + (offset < TimeSpan.Zero ? "-" : "+")
                    + (
                        offset.Minutes == 0
                            ? Math.Abs(offset.Hours).ToString(CultureInfo.InvariantCulture)
                            : offset.ToString(@"h\:mm", CultureInfo.InvariantCulture)
                    );
        return local.ToString("HH:mm", CultureInfo.InvariantCulture) + " " + zoneText;
    }

    /// <summary>"10 min", "1 h 5 min", "30 s"; whole minutes are rounded up with <paramref name="roundUp"/>.</summary>
    internal static string FormatSpan(TimeSpan span, bool roundUp = false)
    {
        if (span < TimeSpan.FromMinutes(1) && !roundUp)
            return $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))} s";
        var minutes = roundUp
            ? (int)Math.Ceiling(span.TotalMinutes)
            : (int)Math.Round(span.TotalMinutes);
        minutes = Math.Max(roundUp ? 1 : 0, minutes);
        return minutes >= 60
            ? minutes % 60 == 0
                ? $"{minutes / 60} h"
                : $"{minutes / 60} h {minutes % 60} min"
            : $"{minutes} min";
    }
}
