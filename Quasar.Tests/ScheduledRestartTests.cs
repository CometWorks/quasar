using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;
using Quasar.Services.Plugins;
using Quasar.Services.Restart;
using Xunit;

namespace Quasar.Tests;

// SE-2377: the daily restart of a cluster, driven second by second on a fake clock.
public sealed class ScheduledRestartTests : IDisposable
{
    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById(
        "Europe/Stockholm"
    );
    private readonly string _path = Path.Combine(
        Path.GetTempPath(),
        "quasar-restart-" + Guid.NewGuid().ToString("N") + ".json"
    );
    private readonly FakeTarget _target = new();
    private readonly FakeNetwork _network = new();

    public void Dispose() => File.Delete(_path);

    // Octahedron's schedule: 03:55 Stockholm time, back from 04:02, reminders 10, 5, 2 and 1 minutes before.
    private static RestartSchedule Octahedron() =>
        new()
        {
            Enabled = true,
            TimeOfDay = new(3, 55),
            TimeZone = "Europe/Stockholm",
            ReminderMinutes = [10, 5, 2, 1],
            EarliestStart = new(4, 2),
            NetworkCheck = ["gateway", "1.1.1.1"],
            NetworkStableSeconds = 30,
            ExpectedStartupSeconds = 300,
        };

    private (RestartScheduleStore Store, ScheduledRestartService Service) Create(
        RestartSchedule schedule
    )
    {
        var store = new RestartScheduleStore(_path);
        store.Update(
            RestartTargetKind.Cluster,
            "octahedron-test",
            entry => entry.Schedule = schedule
        );
        return (store, Service(store));
    }

    private ScheduledRestartService Service(RestartScheduleStore store) =>
        new(
            store,
            new FakeTargets(_target),
            _network,
            NullLogger<ScheduledRestartService>.Instance
        );

    // 2026-12-07 is a Monday in CET (UTC+1): 03:55 local is 02:55Z.
    private static DateTimeOffset Utc(int hour, int minute, int second = 0, int day = 7) =>
        new(2026, 12, day, hour, minute, second, TimeSpan.Zero);

    private async Task RunAsync(
        ScheduledRestartService service,
        DateTimeOffset from,
        DateTimeOffset to,
        Action<DateTimeOffset>? world = null
    )
    {
        for (var now = from; now <= to; now += TimeSpan.FromSeconds(1))
        {
            _target.Now = now;
            _network.Now = now;
            world?.Invoke(now);
            await service.TickAsync(now, CancellationToken.None);
        }
    }

    // The fake cluster stops 20 s after the stop request and serves 120 s after the start request.
    private void Lifecycle(DateTimeOffset now)
    {
        if (
            _target.State == RestartTargetState.Stopping
            && now - _target.StopRequested >= TimeSpan.FromSeconds(20)
        )
            _target.State = RestartTargetState.Stopped;
        if (
            _target.State == RestartTargetState.Starting
            && now - _target.StartRequested >= TimeSpan.FromSeconds(120)
        )
            _target.State = RestartTargetState.Running;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartBackupWaitsForFreshStableNetworkThenFinishesBeforeAnyStart(
        bool success
    )
    {
        var schedule = Octahedron();
        schedule.TimeOfDay = new(3, 57);
        schedule.EarliestStart = new(4, 1);
        schedule.BackupBeforeStart = true;
        var (store, service) = Create(schedule);
        _target.UpdateQueued = true;
        _network.Down = now => now >= Utc(3, 1, 15) && now < Utc(3, 2);
        await RunAsync(service, Utc(2, 52), Utc(3, 3), Lifecycle);
        Assert.Equal([Utc(2, 57)], _target.Stops);
        var (at, id) = Assert.Single(_target.Backups);
        Assert.Equal(Utc(3, 2, 30), at);
        Assert.Empty(_target.Updates);
        Assert.Empty(_target.Starts);
        Assert.True(service.UsesRestartBackup("octahedron-test"));

        store = new RestartScheduleStore(_path);
        service = Service(store);
        _target.Stored = success;
        _target.BlockStart = true;
        await RunAsync(service, Utc(3, 3, 1), Utc(3, 4), Lifecycle);
        _target.BlockStart = false;
        await RunAsync(service, Utc(3, 4, 1), Utc(3, 7), Lifecycle);
        Assert.Single(_target.Backups);
        Assert.Single(_target.Starts);
        var entry = Assert.Single(store.GetAll());
        Assert.True(entry.LastResult!.Success);
        var alerts = await new RestartBackupNotices(
            new RestartScheduleStore(_path),
            _ => Utc(3, 6),
            new FakeTimeProvider(Utc(3, 7))
        ).GetNoticesAsync(new(), default);
        if (success)
        {
            Assert.Equal(id, Assert.Single(_target.Updates).Id);
            Assert.Empty(alerts);
        }
        else
        {
            Assert.Empty(_target.Updates);
            Assert.Contains("Backup failed", entry.LastResult.Message);
            Assert.Equal("critical", Assert.Single(alerts).Severity);
        }
    }

    [Fact]
    public async Task AHungRestartBackupAlertsAtItsTimeoutAndStartsOnceTheJobLetsGo()
    {
        var schedule = Octahedron();
        schedule.TimeOfDay = new(3, 57);
        schedule.EarliestStart = new(4, 1);
        schedule.BackupBeforeStart = true;
        schedule.BackupTimeoutMinutes = 2;
        var (store, service) = Create(schedule);
        _target.UpdateQueued = true;
        // The job never reports; it holds the cluster until 03:07Z, when the cancel lands.
        await RunAsync(
            service,
            Utc(2, 52),
            Utc(3, 10),
            now =>
            {
                Lifecycle(now);
                _target.Busy = _target.Backups.Count > 0 && now < Utc(3, 7) ? "copying" : null;
            }
        );
        var (at, _) = Assert.Single(_target.Backups);
        Assert.Equal(Utc(3, 1, 30), at);
        Assert.Equal(TimeSpan.FromMinutes(2), _target.BackupTimeout);
        Assert.Empty(_target.Updates);
        Assert.Equal([Utc(3, 7)], _target.Starts);
        var entry = Assert.Single(store.GetAll());
        Assert.Equal(Utc(3, 4, 30), entry.BackupFailedAtUtc);
        Assert.Contains("Backup failed", entry.LastResult!.Message);
    }

    [Theory]
    [InlineData(true, true, 25, null)]
    [InlineData(true, true, 27, "warning")]
    [InlineData(true, true, null, "warning")]
    [InlineData(true, false, 27, null)]
    [InlineData(false, true, 27, null)]
    public async Task AnOverdueRestartBackupWarns(
        bool enabled,
        bool backupBeforeStart,
        int? hoursSinceBackup,
        string? severity
    )
    {
        var schedule = Octahedron();
        schedule.Enabled = enabled;
        schedule.BackupBeforeStart = backupBeforeStart;
        var (store, _) = Create(schedule);
        var now = Utc(3, 0, day: 9);
        var notices = await new RestartBackupNotices(
            store,
            _ => hoursSinceBackup is { } hours ? now - TimeSpan.FromHours(hours) : null,
            new FakeTimeProvider(now)
        ).GetNoticesAsync(new(), default);
        Assert.Equal(severity, notices.SingleOrDefault()?.Severity);
    }

    [Fact]
    public async Task BackupDoesNotCountNetworkTimeBeforeTheWindowOrRequireAnUpdate()
    {
        var schedule = Octahedron();
        schedule.BackupBeforeStart = true;
        schedule.AutoUpdate = false;
        _target.Stored = true;
        var (_, service) = Create(schedule);
        await RunAsync(service, Utc(2, 55), Utc(3, 3), Lifecycle);
        Assert.Equal(Utc(3, 2, 30), Assert.Single(_target.Backups).At);
        Assert.Empty(_target.Updates);
        Assert.Single(_target.Starts);
    }

    [Fact]
    public async Task RestartBackupRequiresAFreshIntervalForNewNetworkTargets()
    {
        var schedule = Octahedron();
        schedule.BackupBeforeStart = true;
        var (store, service) = Create(schedule);
        await RunAsync(service, Utc(2, 55), Utc(3, 2, 28), Lifecycle);
        store.Update(
            RestartTargetKind.Cluster,
            "octahedron-test",
            entry => entry.Schedule.NetworkCheck = ["gateway", "10.8.0.2"]
        );
        await RunAsync(service, Utc(3, 2, 29), Utc(3, 3), Lifecycle);
        Assert.Equal(Utc(3, 2, 59), Assert.Single(_target.Backups).At);
    }

    [Fact]
    public async Task RestartBackupConfirmsTheNetworkAtTheEndOfTheInterval()
    {
        var schedule = Octahedron();
        schedule.BackupBeforeStart = true;
        schedule.NetworkStableSeconds = 32;
        var (_, service) = Create(schedule);
        _network.Down = now => now >= Utc(3, 2, 32);
        await RunAsync(service, Utc(2, 55), Utc(3, 3), Lifecycle);
        Assert.Empty(_target.Backups);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServiceRestartRequiresFreshNetworkEvidenceAndADeployPauseSkipsCapture(
        bool offline
    )
    {
        var schedule = Octahedron();
        schedule.BackupBeforeStart = true;
        schedule.AutoUpdate = false;
        var (_, service) = Create(schedule);
        _target.BackupRule.Enabled = false;
        await RunAsync(service, Utc(2, 55), Utc(3, 2, 20), Lifecycle);
        service = Service(new RestartScheduleStore(_path));
        _network.Down = now => offline && now < Utc(3, 6);
        await RunAsync(service, Utc(3, 4), Utc(3, 7), Lifecycle);
        Assert.Empty(_target.Backups);
        Assert.Equal([offline ? Utc(3, 6, 30) : Utc(3, 4, 30)], _target.Starts);
    }

    [Fact]
    public async Task OctahedronNightRemindsStopsCleanlyAndStartsOnceTheNetworkIsBackAfter0402()
    {
        var (store, service) = Create(Octahedron());
        // The network goes away with the stop and comes back at 04:05 local (03:05Z).
        _network.Down = now => now >= Utc(2, 55) && now < Utc(3, 5);

        await RunAsync(service, Utc(2, 40), Utc(3, 20), Lifecycle);

        // Reminders at 10, 5, 2 and 1 minutes before the stop, then the shutdown message at the stop itself.
        Assert.Equal(
            [Utc(2, 45), Utc(2, 50), Utc(2, 53), Utc(2, 54), Utc(2, 55)],
            _target.Chats.Select(chat => chat.At).ToArray()
        );
        // Nothing measured yet: stopped at 03:56 + the 300 s fallback, but no start before 04:02, so 04:07.
        Assert.Equal(
            "Daily server restart in 10 min. Back at about 04:07 UTC+1, in ~22 min.",
            _target.Chats[0].Text
        );
        Assert.Equal(
            "Daily server restart in 1 min. Back at about 04:07 UTC+1, in ~13 min.",
            _target.Chats[3].Text
        );
        Assert.StartsWith(
            "Daily server restart now. Your progress is saved. Back at about 04:07 UTC+1",
            _target.Chats[4].Text
        );
        Assert.Equal([Utc(2, 55)], _target.Stops);
        // The network was back at 03:05:00Z and stayed up for 30 s.
        Assert.Equal([Utc(3, 5, 30)], _target.Starts);
        var entry = store.Get(RestartTargetKind.Cluster, "octahedron-test")!;
        Assert.Null(entry.Run);
        Assert.True(entry.LastResult!.Success, entry.LastResult.Message);
        Assert.Equal(Utc(2, 55, 20), entry.LastResult.StoppedUtc);
        Assert.Equal([20.0], entry.StopSeconds);
        Assert.Equal([120.0], entry.StartSeconds);
        // SE-2821: the whole restart, from the scheduled stop at 02:55Z until it served again at 03:07:30Z.
        Assert.Equal([750.0], entry.RestartSeconds);
    }

    [Fact]
    public async Task ExistingSchedulesCheckForUpdatesByDefaultAndAnOptOutSurvivesReload()
    {
        File.WriteAllText(_path, """[{"kind":"Cluster","uniqueName":"octahedron-test","schedule":{"enabled":true}}]""");
        var store = new RestartScheduleStore(_path);
        var schedule = Assert.Single(store.GetAll()).Schedule;
        Assert.True(schedule.Normalize().AutoUpdate);
        Assert.False(new RestartSchedule().Enabled);
        schedule = Octahedron();
        schedule.AutoUpdate = false;
        store.Update(RestartTargetKind.Cluster, "octahedron-test", e => e.Schedule = schedule.Normalize());
        await RunAsync(Service(new RestartScheduleStore(_path)), Utc(2, 55), Utc(3, 10), Lifecycle);
        Assert.Empty(_target.Updates);
        Assert.Equal([Utc(3, 2)], _target.Starts);
    }

    [Fact]
    public async Task ExplicitQueueStillRunsOnceWithAutomaticUpdatesOff()
    {
        var schedule = Octahedron();
        schedule.AutoUpdate = false;
        var (_, service) = Create(schedule);
        _target.UpdateQueued = true;
        await RunAsync(service, Utc(2, 55), Utc(3, 10), Lifecycle);
        Assert.Equal(Assert.Single(_target.Updates).Id, _target.StartUpdateId);
        Assert.Equal([Utc(3, 2)], _target.Starts);
        Assert.Single(_target.Stops);
    }

    [Fact]
    public async Task UpdatesOnceWhileStoppedAndKeepsTheTimeAndNetworkGatesAcrossQuasarRestarts()
    {
        var (store, service) = Create(Octahedron());
        _target.Status = new("Preparing.", Pending: true);
        _network.Down = now => now < Utc(2, 56) || now >= Utc(3, 1) && now < Utc(3, 3);
        await RunAsync(service, Utc(2, 45), Utc(2, 58), Lifecycle);
        var (at, id) = Assert.Single(_target.Updates);
        Assert.Equal(Utc(2, 56, 30), at);
        Assert.Equal(id, Assert.Single(store.GetAll()).Run!.UpdateId);
        Assert.Equal(RestartTargetState.Stopped, _target.State);
        _target.Busy = "an update is in progress";
        store = new RestartScheduleStore(_path);
        service = Service(store);
        await RunAsync(service, Utc(2, 58, 1), Utc(3, 2, 30), Lifecycle);
        Assert.Empty(_target.Starts);

        _target.Busy = null;
        _target.Status = new("Activated.");
        await RunAsync(service, Utc(3, 2, 31), Utc(3, 4), Lifecycle);
        Assert.Equal([Utc(3, 3, 31)], _target.Starts);
        Assert.Equal(id, _target.StartUpdateId);
        Assert.Single(_target.Updates);
        _target.Status = new("Checking the new deployment.", Pending: true, Started: true);
        await RunAsync(service, Utc(3, 4, 1), Utc(3, 6), Lifecycle);
        Assert.NotNull(Assert.Single(store.GetAll()).Run);
        _target.Status = new("Updated to 1.2.3.", Started: true);
        await RunAsync(service, Utc(3, 6, 1), Utc(3, 7), Lifecycle);
        var result = Assert.Single(store.GetAll()).LastResult!;
        Assert.True(result.Success);
        Assert.Contains("Updated to 1.2.3.", result.Message);
        Assert.Single(_target.Stops);
        Assert.Single(_target.Starts);
        // SE-2821: the whole restart counts until the update workflow let go of the start, at 03:06:01Z.
        Assert.Equal([661.0], Assert.Single(store.GetAll()).RestartSeconds);
    }

    [Fact]
    public async Task FailedPreparationStillStartsTheCurrentDeploymentAndDoesNotRetryOnAStartDelay()
    {
        var schedule = Octahedron();
        schedule.NetworkCheck = [];
        schedule.EarliestStart = null;
        schedule.ReminderMinutes = [];
        var (store, service) = Create(schedule);
        _target.Status = new("Update failed.");
        _target.BlockStart = true;
        await RunAsync(service, Utc(2, 54), Utc(2, 56), Lifecycle);
        Assert.Equal(Utc(2, 55, 20), Assert.Single(_target.Updates).At);
        Assert.Empty(_target.Starts);
        _target.BlockStart = false;
        await RunAsync(service, Utc(2, 56, 1), Utc(3, 0), Lifecycle);
        Assert.Single(_target.Updates);
        Assert.Single(_target.Starts);
        var result = Assert.Single(store.GetAll()).LastResult!;
        Assert.True(result.Success);
        Assert.Contains("Update failed.", result.Message);
    }

    [Fact]
    public async Task TheStartWaitsFor0402EvenWhenTheNetworkNeverWentAway()
    {
        // The network counts as stable from the stop on (30 s here), so the start is at 04:02 itself, not 30 s
        // later: the msi rig found the start 6 s late when the stable time only began counting at the earliest start.
        var (_, service) = Create(Octahedron());

        await RunAsync(service, Utc(2, 54, 30), Utc(3, 10), Lifecycle);

        Assert.Equal([Utc(3, 2)], _target.Starts);
    }

    [Fact]
    public async Task ANetworkThatGoesAwayAfterTheStopHoldsTheStart()
    {
        // The msi rig: the network answered right after the stop, then went away before 04:02. The run kept
        // the "up since" of that first answer, as only a changed message saved the run, and started at 04:02.
        var schedule = Octahedron();
        // 04:02:02, so that no network check falls on the earliest start itself (one every 5 s from 03:55:20).
        schedule.EarliestStart = new(4, 2, 2);
        var (_, service) = Create(schedule);
        _network.Down = now => now >= Utc(2, 57) && now < Utc(3, 10);

        await RunAsync(service, Utc(2, 54, 30), Utc(3, 15), Lifecycle);

        Assert.Equal([Utc(3, 10, 30)], _target.Starts);
    }

    [Fact]
    public async Task MeasuredTimesSetTheNextNightsPromise()
    {
        var (store, service) = Create(Octahedron());
        await RunAsync(service, Utc(2, 44), Utc(3, 10), Lifecycle);
        Assert.Equal(
            [120.0],
            store.Get(RestartTargetKind.Cluster, "octahedron-test")!.StartSeconds
        );
        _target.Chats.Clear();

        await RunAsync(service, Utc(2, 44, day: 8), Utc(2, 45, day: 8), Lifecycle);

        // The stop took 20 s, before 04:02: back at 04:02 + the measured 120 s start.
        Assert.Equal(
            "Daily server restart in 10 min. Back at about 04:04 UTC+1, in ~19 min.",
            Assert.Single(_target.Chats).Text
        );
        var view = service.GetView(
            RestartTargetKind.Cluster,
            "octahedron-test",
            Utc(2, 45, day: 8)
        );
        Assert.Equal(120, view.ExpectedStartupSeconds);
        Assert.Equal(20, view.ExpectedStopSeconds);
        Assert.Equal(Utc(2, 55, day: 8), view.NextStopUtc);
    }

    [Fact]
    public void TheEstimateIsTheMedianOfRecentStarts()
    {
        var entry = new RestartScheduleEntry
        {
            Schedule = Octahedron(),
            StartSeconds = [100, 400, 130],
            StopSeconds = [30],
        };
        Assert.Equal(130, ScheduledRestartService.ExpectedStartSeconds(entry));
        Assert.Equal(
            Utc(3, 2) + TimeSpan.FromSeconds(130),
            ScheduledRestartService.EstimateBack(entry, Stockholm, Utc(2, 55))
        );
        // Without an earliest start, back after the stop and the start.
        entry.Schedule.EarliestStart = null;
        Assert.Equal(
            Utc(2, 55, 30) + TimeSpan.FromSeconds(130),
            ScheduledRestartService.EstimateBack(entry, Stockholm, Utc(2, 55))
        );
        Assert.Equal(
            300,
            ScheduledRestartService.ExpectedStartSeconds(
                new RestartScheduleEntry { Schedule = Octahedron() }
            )
        );
    }

    // SE-2821: live Octahedron, 03:57 Stockholm (02:57Z on 2026-12-17), backup and updates in the restart, start
    // and stop medians that alone promise 03:05Z.
    private static RestartScheduleEntry LiveRestart(int? assumed, params double[] nights) =>
        new()
        {
            Schedule = new()
            {
                Enabled = true,
                BackupBeforeStart = true,
                TimeOfDay = new(3, 57),
                TimeZone = "Europe/Stockholm",
                EarliestStart = new(4, 1),
                ExpectedRestartSeconds = assumed,
            },
            StartSeconds = [234],
            StopSeconds = [36],
            RestartSeconds = [.. nights],
        };

    private static readonly DateTimeOffset LiveStop = Utc(2, 57, day: 17);

    [Fact]
    public void WithoutAMeasuredRestartTheAssumedRestartTimeIsPromised()
    {
        // 22 min 16 s, the 2026-12-17 night: back at 03:19:16Z, 04:20 Stockholm time rounded up.
        var entry = LiveRestart(1336);
        Assert.Equal(
            Utc(3, 19, 16, day: 17),
            ScheduledRestartService.EstimateBack(entry, Stockholm, LiveStop)
        );
        Assert.Equal(
            "Back at about 04:20 UTC+1",
            ScheduledRestartService.Render(
                "Back at about {back}",
                TimeSpan.Zero,
                ScheduledRestartService.EstimateBack(entry, Stockholm, LiveStop),
                Stockholm,
                LiveStop
            )
        );
        // A schedule without one keeps the estimate from the earliest start and the startup time.
        Assert.Equal(
            Utc(3, 1, day: 17) + TimeSpan.FromSeconds(234),
            ScheduledRestartService.EstimateBack(LiveRestart(null), Stockholm, LiveStop)
        );
    }

    [Fact]
    public void OneMeasuredRestartReplacesTheAssumedOne()
    {
        var entry = LiveRestart(1336, 1400);
        Assert.Equal(1400, ScheduledRestartService.ExpectedRestartSeconds(entry));
        Assert.Equal(
            LiveStop + TimeSpan.FromSeconds(1400),
            ScheduledRestartService.EstimateBack(entry, Stockholm, LiveStop)
        );
        // Measured on a schedule with no assumed restart time too.
        Assert.Equal(1400, ScheduledRestartService.ExpectedRestartSeconds(LiveRestart(null, 1400)));
        // A release staging on the first nights is judged against the assumed time and left out, until three
        // nights give a median.
        Assert.Equal(1336, ScheduledRestartService.ExpectedRestartSeconds(LiveRestart(1336, 2400)));
        Assert.Equal(
            1336,
            ScheduledRestartService.ExpectedRestartSeconds(LiveRestart(1336, 2400, 1336))
        );
        Assert.Equal(2400, ScheduledRestartService.ExpectedRestartSeconds(LiveRestart(null, 2400)));
        // A stop held up by a backup moves the promise with it.
        Assert.Equal(
            LiveStop + TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1400),
            ScheduledRestartService.EstimateBack(
                entry,
                Stockholm,
                LiveStop,
                LiveStop + TimeSpan.FromMinutes(5)
            )
        );
        // A restart shorter than the stop and start estimate never promises an earlier return.
        Assert.Equal(
            Utc(3, 1, day: 17) + TimeSpan.FromSeconds(234),
            ScheduledRestartService.EstimateBack(LiveRestart(null, 60), Stockholm, LiveStop)
        );
    }

    [Fact]
    public void OnlyTheLastSevenNightsCountAndAnUnusualNightIsLeftOut()
    {
        var store = new RestartScheduleStore(_path);
        var nights = new double[] { 3000, 3000, 1300, 1340, 1320, 1360, 1336, 2400, 1324 };
        foreach (var night in nights)
            store.Update(
                RestartTargetKind.Cluster,
                "octahedron-test",
                entry => entry.RestartSeconds.Add(night)
            );
        var kept = store.Get(RestartTargetKind.Cluster, "octahedron-test")!;
        Assert.Equal(nights[^7..], kept.RestartSeconds);
        // The two 3000 s nights fell off; the 2400 s release night is more than a quarter off the median and left
        // out: the average of the other six.
        Assert.Equal(1330, ScheduledRestartService.ExpectedRestartSeconds(kept));
        // Without the filter a failed backup night (600 s) would pull the promise ten minutes early.
        Assert.Equal(
            1336,
            ScheduledRestartService.ExpectedRestartSeconds(LiveRestart(null, 1336, 600, 1336))
        );
    }

    [Fact]
    public void AnAssumedRestartTimeIsValidated()
    {
        Assert.Null(new RestartSchedule { ExpectedRestartSeconds = 1336 }.Validate());
        Assert.NotNull(new RestartSchedule { ExpectedRestartSeconds = -1 }.Validate());
        Assert.Equal(
            1336,
            new RestartSchedule { ExpectedRestartSeconds = 1336 }
                .Clone()
                .ExpectedRestartSeconds
        );
    }

    [Fact]
    public async Task AnUpdateDuringTheCountdownCallsTheRestartOff()
    {
        var (store, service) = Create(Octahedron());
        await RunAsync(
            service,
            Utc(2, 44),
            Utc(3, 10),
            now =>
            {
                if (now == Utc(2, 51))
                    _target.Busy = "an update is in progress";
            }
        );

        Assert.Equal(3, _target.Chats.Count);
        Assert.Equal(ScheduledRestartService.CalledOffMessage, _target.Chats[^1].Text);
        Assert.Empty(_target.Stops);
        var result = store.Get(RestartTargetKind.Cluster, "octahedron-test")!.LastResult!;
        Assert.False(result.Success);
        Assert.Contains("an update is in progress", result.Message);
    }

    [Fact]
    public async Task AStoppedOrBusyTargetIsSkippedWithoutMessages()
    {
        var (store, service) = Create(Octahedron());
        _target.State = RestartTargetState.Stopped;
        await RunAsync(service, Utc(2, 44), Utc(3, 10));
        Assert.Empty(_target.Chats);
        Assert.Empty(_target.Starts);
        Assert.Contains(
            "not running",
            store.Get(RestartTargetKind.Cluster, "octahedron-test")!.LastResult!.Message
        );

        _target.State = RestartTargetState.Running;
        _target.Busy = "a roll-out is in progress";
        await RunAsync(service, Utc(2, 44, day: 8), Utc(3, 10, day: 8));
        Assert.Empty(_target.Chats);
        Assert.Empty(_target.Stops);
    }

    [Fact]
    public async Task ABackupHoldsTheStopUntilItIsDone()
    {
        var (_, service) = Create(Octahedron());
        _target.Hold = "a backup is running";
        await RunAsync(
            service,
            Utc(2, 54, 30),
            Utc(3, 10),
            now =>
            {
                if (now == Utc(2, 57))
                    _target.Hold = null;
                Lifecycle(now);
            }
        );

        Assert.Equal([Utc(2, 57)], _target.Stops);
        Assert.Equal(Utc(2, 57), _target.Chats[^1].At);
    }

    [Fact]
    public async Task AnUncleanStopIsNotStartedAgain()
    {
        var (store, service) = Create(Octahedron());
        await RunAsync(
            service,
            Utc(2, 54, 30),
            Utc(3, 10),
            now =>
            {
                if (
                    _target.State == RestartTargetState.Stopping
                    && now - _target.StopRequested >= TimeSpan.FromSeconds(20)
                )
                    _target.State = RestartTargetState.Failed;
            }
        );

        Assert.Empty(_target.Starts);
        Assert.Empty(_target.Updates);
        var entry = store.Get(RestartTargetKind.Cluster, "octahedron-test")!;
        Assert.Contains("not clean", entry.LastResult!.Message);
        Assert.Empty(entry.RestartSeconds);
    }

    [Fact]
    public async Task AQuasarRestartWhileWaitingResumesTheRun()
    {
        var (store, service) = Create(Octahedron());
        await RunAsync(service, Utc(2, 54, 30), Utc(2, 58), Lifecycle);
        Assert.Equal(
            RestartRunPhase.Waiting,
            store.Get(RestartTargetKind.Cluster, "octahedron-test")!.Run!.Phase
        );

        var restarted = Service(new RestartScheduleStore(_path));
        await RunAsync(restarted, Utc(3, 0), Utc(3, 10), Lifecycle);

        Assert.Equal([Utc(3, 2)], _target.Starts);
    }

    [Fact]
    public async Task AClusterThatCameUpWhileQuasarWasDownIsNotMeasured()
    {
        // SE-2821: the start is requested at 03:02Z, then Quasar is down until 03:30Z while the cluster comes up.
        var (store, service) = Create(Octahedron());
        await RunAsync(service, Utc(2, 54, 30), Utc(3, 3), Lifecycle);
        Assert.Equal(
            RestartRunPhase.Starting,
            store.Get(RestartTargetKind.Cluster, "octahedron-test")!.Run!.Phase
        );
        _target.State = RestartTargetState.Running;

        var reloaded = new RestartScheduleStore(_path);
        await RunAsync(Service(reloaded), Utc(3, 30), Utc(3, 31), Lifecycle);

        var entry = reloaded.Get(RestartTargetKind.Cluster, "octahedron-test")!;
        Assert.Null(entry.Run);
        Assert.True(entry.LastResult!.Success, entry.LastResult.Message);
        Assert.Empty(entry.RestartSeconds);
    }

    [Fact]
    public async Task TurningTheScheduleOffWhileStoppedLeavesItStopped()
    {
        var (store, service) = Create(Octahedron());
        await RunAsync(service, Utc(2, 54, 30), Utc(2, 58), Lifecycle);
        var schedule = Octahedron();
        schedule.Enabled = false;
        store.Update(
            RestartTargetKind.Cluster,
            "octahedron-test",
            entry => entry.Schedule = schedule
        );

        await RunAsync(service, Utc(2, 58), Utc(3, 10), Lifecycle);

        Assert.Empty(_target.Starts);
        Assert.Equal(RestartTargetState.Stopped, _target.State);
    }

    [Fact]
    public async Task AStopMissedWhileQuasarWasDownIsSkipped()
    {
        var (_, service) = Create(Octahedron());
        await RunAsync(service, Utc(3, 1), Utc(3, 5));
        Assert.Empty(_target.Stops);
    }

    // SE-2415: the goal went Off but the run's Stopping phase was not saved. The retry finds the cluster stopping.
    [Fact]
    public async Task AStopThatFailsAfterTheGoalWentOffStillStartsTheClusterAgain()
    {
        var (store, service) = Create(Octahedron());
        _target.FailNextStop = true;

        await RunAsync(service, Utc(2, 54, 30), Utc(3, 10), Lifecycle);

        Assert.Equal([Utc(2, 55)], _target.Stops);
        Assert.Equal([Utc(3, 2)], _target.Starts);
        var result = store.Get(RestartTargetKind.Cluster, "octahedron-test")!.LastResult!;
        Assert.True(result.Success, result.Message);
    }

    // SE-2415: Quasar dies between the goal Off and the saved Stopping phase; the next one resumes the countdown.
    [Fact]
    public async Task AQuasarCrashRightAfterTheGoalWentOffStillStartsTheClusterAgain()
    {
        var (store, service) = Create(Octahedron());
        _target.FailNextStop = true;
        await RunAsync(service, Utc(2, 54, 30), Utc(2, 55), Lifecycle);
        Assert.Equal(RestartTargetState.Stopping, _target.State);
        Assert.Equal(
            RestartRunPhase.Countdown,
            store.Get(RestartTargetKind.Cluster, "octahedron-test")!.Run!.Phase
        );

        var reopened = new RestartScheduleStore(_path);
        var restarted = Service(reopened);
        await RunAsync(restarted, Utc(2, 57), Utc(3, 10), Lifecycle);

        Assert.Equal([Utc(2, 55)], _target.Stops);
        Assert.Equal([Utc(3, 2)], _target.Starts);
        var result = reopened.Get(RestartTargetKind.Cluster, "octahedron-test")!.LastResult!;
        Assert.True(result.Success, result.Message);
    }

    // SE-2416: Quasar was down from the countdown until 10 minutes past the stop time.
    [Fact]
    public async Task AStopMissedWhileQuasarWasDownDuringTheCountdownIsSkipped()
    {
        var (store, service) = Create(Octahedron());
        await RunAsync(service, Utc(2, 45), Utc(2, 51));
        Assert.Equal(2, _target.Chats.Count);

        var reopened = new RestartScheduleStore(_path);
        var restarted = Service(reopened);
        await RunAsync(restarted, Utc(3, 5), Utc(3, 10));

        Assert.Empty(_target.Stops);
        Assert.Equal(RestartTargetState.Running, _target.State);
        Assert.Equal(ScheduledRestartService.CalledOffMessage, _target.Chats[^1].Text);
        var entry = reopened.Get(RestartTargetKind.Cluster, "octahedron-test")!;
        Assert.Null(entry.Run);
        Assert.StartsWith("Skipped: the stop time passed 10 min ago", entry.LastResult!.Message);
    }

    // SE-2416: right after a Quasar restart the cluster reads Starting until the reconciler has caught up.
    [Fact]
    public async Task AMissedStopIsSkippedWhileTheClusterStillReadsStartingAfterAQuasarRestart()
    {
        var (_, service) = Create(Octahedron());
        await RunAsync(service, Utc(2, 45), Utc(2, 51));

        var reopened = new RestartScheduleStore(_path);
        var restarted = Service(reopened);
        _target.State = RestartTargetState.Starting;
        await RunAsync(
            restarted,
            Utc(3, 5),
            Utc(3, 10),
            now =>
            {
                if (now == Utc(3, 5, 10))
                    _target.State = RestartTargetState.Running;
            }
        );

        Assert.Empty(_target.Stops);
        Assert.StartsWith(
            "Skipped: the stop time passed 10 min ago",
            reopened.Get(RestartTargetKind.Cluster, "octahedron-test")!.LastResult!.Message
        );
    }

    // SE-2416: back within the 5 minute grace, the stop still goes ahead.
    [Fact]
    public async Task AStopMissedByLessThanTheGraceStillRuns()
    {
        var (_, service) = Create(Octahedron());
        await RunAsync(service, Utc(2, 45), Utc(2, 51));

        var restarted = Service(new RestartScheduleStore(_path));
        await RunAsync(restarted, Utc(2, 59), Utc(3, 10), Lifecycle);

        Assert.Equal([Utc(2, 59)], _target.Stops);
        Assert.Equal([Utc(3, 2)], _target.Starts);
    }

    // SE-2416: a backup may hold the stop past the 5 minute grace, up to the hold limit.
    [Fact]
    public async Task ABackupHoldsTheStopPastTheGrace()
    {
        var (_, service) = Create(Octahedron());
        _target.Hold = "a backup is running";
        await RunAsync(
            service,
            Utc(2, 54, 30),
            Utc(3, 20),
            now =>
            {
                if (now == Utc(3, 3))
                    _target.Hold = null;
                Lifecycle(now);
            }
        );

        Assert.Equal([Utc(3, 3)], _target.Stops);
        Assert.Single(_target.Starts);
    }

    [Fact]
    public void LocalTimesFollowDaylightSavingTime()
    {
        // Winter: CET, UTC+1. Summer: CEST, UTC+2.
        Assert.Equal(
            Utc(2, 55),
            ScheduledRestartService.ToUtc(new(2026, 12, 7), new(3, 55), Stockholm)
        );
        Assert.Equal(
            new DateTimeOffset(2026, 7, 7, 1, 55, 0, TimeSpan.Zero),
            ScheduledRestartService.ToUtc(new(2026, 7, 7), new(3, 55), Stockholm)
        );
        // 02:30 does not exist on 2026-03-29: it moves to 03:30 CEST.
        Assert.Equal(
            new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero),
            ScheduledRestartService.ToUtc(new(2026, 3, 29), new(2, 30), Stockholm)
        );
        Assert.Equal(
            "04:07 UTC+2",
            ScheduledRestartService.FormatClock(
                new DateTimeOffset(2026, 7, 7, 2, 6, 1, TimeSpan.Zero),
                Stockholm
            )
        );
    }

    [Fact]
    public void TheEarliestStartIsTheFirstOneAfterTheStop()
    {
        var schedule = Octahedron();
        Assert.Equal(
            Utc(3, 2),
            ScheduledRestartService.EarliestStart(schedule, Stockholm, Utc(2, 55))
        );
        schedule.EarliestStart = new(3, 0);
        Assert.Equal(
            Utc(2, 0, day: 8),
            ScheduledRestartService.EarliestStart(schedule, Stockholm, Utc(2, 55))
        );
        schedule.EarliestStart = null;
        Assert.Null(ScheduledRestartService.EarliestStart(schedule, Stockholm, Utc(2, 55)));
    }

    [Fact]
    public void MessagesFillTheirPlaceholders()
    {
        Assert.Equal(
            "in 30 s, back 04:02 UTC+1 in ~8 min",
            ScheduledRestartService.Render(
                "in {in}, back {back} in ~{backIn}",
                TimeSpan.FromSeconds(30),
                Utc(3, 2),
                Stockholm,
                Utc(2, 54, 30)
            )
        );
        Assert.Equal("1 h 5 min", ScheduledRestartService.FormatSpan(TimeSpan.FromMinutes(65)));
        Assert.Equal("2 h", ScheduledRestartService.FormatSpan(TimeSpan.FromMinutes(120)));
    }

    [Fact]
    public void ValidationRejectsWhatCannotRun()
    {
        Assert.Null(Octahedron().Validate());
        Assert.Contains("time zone", new RestartSchedule { TimeZone = "Mars/Olympus" }.Validate());
        Assert.NotNull(new RestartSchedule { ReminderMinutes = [0] }.Validate());
        Assert.NotNull(new RestartSchedule { ShutdownTemplate = " " }.Validate());
        Assert.NotNull(new RestartSchedule { NetworkStableSeconds = -1 }.Validate());
        Assert.NotNull(new RestartSchedule { BackupTimeoutMinutes = 0 }.Validate());
        Assert.Equal(
            [10.0, 2, 1],
            new RestartSchedule { ReminderMinutes = [1, 10, 2, 10] }
                .Normalize()
                .ReminderMinutes
        );
    }

    [Fact]
    public void ThePortOfANetworkTargetIsSplitOff()
    {
        Assert.Equal(("example.com", 443), NetworkProbe.SplitPort("example.com:443"));
        Assert.Equal(("::1", 22), NetworkProbe.SplitPort("[::1]:22"));
        Assert.Null(NetworkProbe.SplitPort("1.1.1.1"));
        Assert.Null(NetworkProbe.SplitPort("fe80::1"));
    }

    [Fact]
    public async Task AClusterManagerWithoutConfigEditingCanSaveARestartOnly()
    {
        using var fixture = new OfflineGatewayFixture();
        var store = new RestartScheduleStore(_path);
        var services = new ServiceCollection()
            .AddLogging()
            .AddAuthorization(Program.ConfigureAuthorizationPolicies)
            .AddSingleton(fixture.Catalog)
            .AddSingleton(store)
            .AddSingleton(Service(store));
        services.AddQuasarRestartScheduleOperations();
        await using var provider = services.BuildServiceProvider();
        var save = provider
            .GetServices<QuasarOperation>()
            .Single(op => op.OperationId == "restart.schedule.save");
        var identity = new ClaimsIdentity(
            [new Claim(QuasarClaimTypes.Scope, QuasarScopes.ClusterManage)],
            "fixture"
        );
        var caller = new QuasarOperationContext(new ClaimsPrincipal(identity), provider)
        {
            Undo = new(Path.GetTempPath()),
        };
        Task<object?> Submit(object schedule) =>
            save.InvokeAsync(
                caller,
                JsonSerializer.SerializeToElement(
                    new
                    {
                        kind = "Cluster",
                        uniqueName = "demo",
                        schedule,
                    },
                    QuasarCoreOperations.Json
                ),
                default
            );

        var error = await Assert.ThrowsAsync<QuasarOperationException>(() =>
            Submit(new { enabled = true })
        );
        Assert.Equal(403, error.StatusCode);
        await Assert.ThrowsAsync<QuasarOperationException>(() =>
            Submit(
                new
                {
                    enabled = true,
                    autoUpdate = false,
                    backupBeforeStart = true,
                }
            )
        );
        Assert.Empty(store.GetAll());
        await Submit(new { enabled = true, autoUpdate = false });
        Assert.False(Assert.Single(store.GetAll()).Schedule.AutoUpdate);
        identity.AddClaim(new Claim(ClaimTypes.Role, QuasarRoles.Editor));
        await Submit(new { enabled = true });
        Assert.True(Assert.Single(store.GetAll()).Schedule.AutoUpdate);
    }

    [Theory]
    [InlineData("restart.schedule.get")]
    [InlineData("restart.schedule.save")]
    public async Task AStandaloneServerIsRefused(string operation)
    {
        var services = new ServiceCollection();
        services.AddQuasarRestartScheduleOperations();
        await using var provider = services.BuildServiceProvider();
        var error = await Assert.ThrowsAsync<QuasarOperationException>(() =>
            provider
                .GetServices<QuasarOperation>()
                .Single(candidate => candidate.OperationId == operation)
                .InvokeAsync(
                    new QuasarOperationContext(new ClaimsPrincipal(), provider),
                    JsonSerializer.SerializeToElement(
                        new
                        {
                            kind = "Server",
                            uniqueName = "lobby",
                            schedule = new RestartSchedule(),
                        },
                        QuasarCoreOperations.Json
                    ),
                    default
                )
        );
        Assert.Equal(400, error.StatusCode);
        Assert.Equal(QuasarRestartScheduleOperations.ServersRefused, error.Message);
    }

    private sealed class FakeTargets(FakeTarget target) : IRestartTargets
    {
        public IRestartTarget Resolve(string uniqueName) => target;
    }

    private sealed class FakeNetwork : INetworkProbe
    {
        public Func<DateTimeOffset, bool> Down { get; set; } = _ => false;
        public DateTimeOffset Now { get; set; }

        public Task<string?> CheckAsync(IReadOnlyList<string> targets, CancellationToken token) =>
            Task.FromResult(Down(Now) ? "gateway does not answer" : null);
    }

    private sealed class FakeTarget : IRestartTarget
    {
        public DateTimeOffset Now { get; set; }

        public RestartTargetState State { get; set; } = RestartTargetState.Running;
        public string? Busy { get; set; }
        public string? Hold { get; set; }
        public string Detail => "fake";
        public List<(DateTimeOffset At, string Text)> Chats { get; } = [];
        public List<DateTimeOffset> Stops { get; } = [];
        public List<DateTimeOffset> Starts { get; } = [];
        public DateTimeOffset StopRequested => Stops[^1];
        public DateTimeOffset StartRequested => Starts[^1];

        public Task SendChatAsync(string text, CancellationToken token)
        {
            Chats.Add((Now, text));
            return Task.CompletedTask;
        }

        /// <summary>The next stop sets the goal Off and then fails, as when its operation record can't be saved.</summary>
        public bool FailNextStop { get; set; }

        public Task StopAsync(CancellationToken token)
        {
            Stops.Add(Now);
            State = RestartTargetState.Stopping;
            if (FailNextStop)
            {
                FailNextStop = false;
                throw new InvalidOperationException("the operation record was not saved");
            }
            return Task.CompletedTask;
        }

        public QuasarBackupRuleSettings BackupRule { get; } = new() { Enabled = true };
        public List<(DateTimeOffset At, Guid Id)> Backups { get; } = [];
        public TimeSpan BackupTimeout { get; private set; }
        public bool? Stored { get; set; }

        public void BeginBackup(Guid id, int retention, TimeSpan timeout)
        {
            Backups.Add((Now, id));
            BackupTimeout = timeout;
        }

        public bool? BackupStatus(Guid id) => Stored;

        public List<(DateTimeOffset At, Guid Id)> Updates { get; } = [];
        public bool UpdateQueued { get; set; }
        public RestartUpdateStatus Status { get; set; } = new("No updates found.");

        public void BeginUpdate(Guid id) => Updates.Add((Now, id));

        public RestartUpdateStatus UpdateStatus(Guid id)
        {
            Assert.Equal(Updates[^1].Id, id);
            return Status;
        }

        public bool BlockStart { get; set; }
        public Guid? StartUpdateId { get; private set; }

        public Task<string?> StartAsync(Guid? updateId, CancellationToken token)
        {
            if (BlockStart)
                return Task.FromResult<string?>("still stopping");
            StartUpdateId = updateId;
            Starts.Add(Now);
            State = RestartTargetState.Starting;
            return Task.FromResult<string?>(null);
        }
    }
}
