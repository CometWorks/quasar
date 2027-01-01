# Daily restart

A daily restart stops a cluster at a set time of day and starts it again. By default, reminders in game chat tell players when to expect the server back. The stop is the same clean stop as the **Stop** button. By default Quasar checks for a newer cluster release and updated mods and plugins during the stop. The start can wait for a time of day and for the network. Quasar runs it on its own; nothing else needs to be running.

It's set per cluster: the cluster page, **Settings** view, the **Daily restart** card.

It is for clusters only. A standalone server already has two ways: Essentials' scheduled auto commands (announcements, then save and restart), and the server's **Restart schedule (HH:mm, server local time)** field (see [Servers](Servers.md#crash-detection-and-automatic-restart)).

## Settings

| Field | Meaning |
|---|---|
| **Restart every day** | Turns the schedule on or off. Turning it off during the reminders calls the restart off and tells the players. Turning it off while the cluster is stopped and waiting leaves it stopped; start it yourself. |
| **Update the cluster, mods and plugins during restart** | On by default, including for existing daily schedules. Turn it off to skip automatic checks. An update explicitly queued for restart still applies. Saving an enabled schedule with updates on also needs configuration editing permission. |
| **Back up during restart** | Off by default. Schedules automatic backups after a clean stop. Requires the **Servers** backup rule and configuration editing permission. See [Restart backups](#restart-backups). |
| **Restart backup timeout** | 60 minutes by default, 1 to 1440. A restart backup still running then is cancelled and counts as failed. Set it well above the measured backup time. |
| **Stop at** | Time of day the stop starts, in the time zone below. |
| **Time zone (IANA)** | Such as `Europe/Stockholm`. Daylight saving time is handled: 03:55 stays 03:55 local in summer and winter. Blank uses the Quasar machine's time zone. A time that doesn't exist on the day the clocks go forward moves an hour later. |
| **Start no earlier than** | The start waits until this time of day, the first one at or after the stop. Blank lets the cluster start as soon as maintenance and any network checks finish. |
| **Reminders (minutes before)** | Minutes before the stop at which the players are reminded, such as `10 5 2 1`. Fractions work (`0.5` is 30 seconds). |
| **Reminder message** | Placeholders: `{in}` time until the stop ("10 min"), `{back}` the time the cluster is expected back ("04:07 UTC+1"), `{backIn}` time until then ("22 min"). |
| **Message when the stop starts** | Sent at the stop. Same placeholders. |
| **Network check before the start** | Each target must answer before the start: `gateway` pings the machine's default gateway, a host name or address is pinged, `host:port` opens a TCP connection. Blank skips the check. |
| **Network up for (seconds)** | How long the check must keep passing before the start, so a network that flaps right after a router restart doesn't start the cluster too early. Default 30. |
| **Assumed startup (seconds)** | The startup time the messages promise until Quasar has measured a start. Default 300. |
| **Assumed whole restart (seconds)** | How long a whole restart takes, from the scheduled stop until the cluster serves again, backup and updates included. The messages promise it until Quasar has measured a scheduled restart. Blank by default, which leaves the promise to the stop and start times. See [When it's back](#when-its-back). |

The card also shows the next stop, the expected time back, the expected startup time, the expected whole restart when there is one, the run in progress and how the last run ended.

## What happens

1. At the first reminder Quasar checks that the cluster is running and not busy. If it is stopped, or it has an update, roll-out, incomplete activation or restore, a recovery or a guided setup in progress, that day's restart is skipped. The **Last run** line says why.
2. It sends each reminder at its time. If an update starts during the reminders, Quasar tells the players "The scheduled server restart is called off." and skips the day.
3. At the stop time it sends the stop message and sets the goal Off, as **Stop** does. A cluster saves and drains, Quasar records the clean-shutdown proof, and the Host stops the Gateway. If a cluster backup is copying the cluster's files right then, the stop waits for it, at most 10 minutes.
4. With **Back up during restart** on, Quasar follows the [backup sequence](#restart-backups). Otherwise it waits for the network to pass the configured checks for **Network up for** seconds. It can [update the cluster](#automatic-updates) while it waits for **Start no earlier than**.
5. Quasar keeps checking the network. Once maintenance finishes, the earliest start time has arrived and the network is stable, Quasar checks that the cluster can start. It retries every 5 seconds until it can set the goal On.
6. The run ends when the cluster serves again. **Last run** shows the update outcome and when the cluster was back. Look in **Maintenance** for progress and errors.

If the stop isn't clean (the cluster needs a recovery), Quasar doesn't start it again; the run ends with the reason. If someone starts the cluster by hand while Quasar waits, the run ends there. A stop or start that takes longer than an hour ends the run as failed.

With restart backups off, the regular backup scheduler waits from the first reminder until the restart ends.

If Quasar itself restarts in the middle, it picks the run up where it was: the reminders not yet sent, the stop, or the wait for the start. A stop missed by more than 5 minutes, such as while Quasar was down, is skipped, also when the reminders had already begun. If the cluster already answers at that moment, Quasar tells the players the restart is called off. A stop held up by a backup may still go ahead up to 15 minutes late. If the goal is already Off when Quasar picks the run up at or after the stop time, Quasar takes that stop as the run's own and starts the cluster again as usual. That also covers a stop made by hand in that window.

## Restart backups

Turn on **Back up during restart** in the cluster settings and enable the **Servers** rule on [Backups](Backups.md). Quasar uses that rule's retention count. Turning off the rule pauses restart backups. While the restart schedule and this option are enabled, a missed or failed backup never triggers an online catch-up. To also take the **Servers** rule's timed backup while the cluster runs, for example a second daily backup at 10:00, turn on **Also back up running clusters whose daily restart takes a backup** on [Backups](Backups.md). Then the timed backup runs at the rule's time, also after a failed restart backup, and both kinds count toward the retention: keep twice as many to cover the same number of days. A timed backup still copying when the restart stops the cluster makes the restart backup fail with the alert, and the cluster starts again without updates. Turning off the daily schedule or **Back up during restart** restores timed backups. Since nothing catches up, Quasar shows a **Restart backup overdue** warning when the cluster's newest backup of any kind is more than 26 hours old, for example after a skipped restart or while the Servers rule is paused.

After a clean stop, Quasar waits until **Start no earlier than** before it begins checking the network. All targets must answer for the full stability interval. Quasar checks again at the end of the interval. A failed check, a change to the targets or a Quasar restart resets the interval. If a target stays down, the cluster stays stopped.

Quasar then copies every Host at full speed and verifies the backup before checking for updates. An update reuses the same backup for recovery. If the backup fails, runs past **Restart backup timeout** or Quasar loses the job, it skips updates, keeps any queued deployment and continues startup once the network is stable. A critical notification stays visible until the next successful restart backup. Check **Maintenance** and the Quasar log for details. A timed-out copy is cancelled; if it ignores the cancel, the alert still appears one minute later, and the start waits until the copy lets go of the cluster.

## Automatic updates

Automatic updates need an enabled daily schedule and Quasar's global update checks. A manual cluster **Restart** also uses these checks if you [queued a deployment](Clusters.md#queue-a-deployment-for-restart) and automatic updates are enabled. Standalone servers have separate settings.

Quasar checks for a higher cluster version, Workshop mod changes and new plugin commits. Content can update even when the cluster release is current. For a managed deployment with verified inputs, Quasar prepares the changes together on every Host and activates the update once. Before activation, it verifies and reuses the restart backup if one was taken. Otherwise it takes its own backup of the stopped cluster, even while the regular backup schedule waits. The scheduled start checks that the new deployment serves and uses the usual [cluster update](Clusters.md#cluster-release-updates) recovery if startup fails.

The result names the cluster release that runs afterwards. When the restart applies other updates but keeps the release without a successful check, the result says why: the release check failed after its retries, or `QUASAR_CLUSTER_ARCHIVE_URL` names the package. With that setting Quasar offers only the named package, so a daily restart never finds a newer published release. The **Updates** page and the cluster's page show the setting next to the package version. The result also lists mod and plugin updates that were found but not applied, for example because the profile was edited after the deployment, and says when some could not be checked.

The daily restart includes changes staged in Quasar and queued content, even when no new release is available. If you staged another profile, Quasar checks that profile's mods and plugins. New Workshop versions and verified hub commits take precedence over older staged or queued versions and explicit plugin selections. This leaves the saved profile unchanged. For example, a staged server name, a new cluster version and a new plugin can all go live with one backup and one start.

Quasar checks the staged profile against its saved hash. If it changed or was deleted, stage it again in **Maintenance**. If a newer plugin cannot read custom settings from the pending deployment, Quasar keeps the changes staged for review. Finish incomplete package selections and review imported preparations yourself. To hold a queued deployment and the automatic updates that would include it, use **Cancel queued update**. To restart without any updates, turn off automatic updates and cancel any explicit queue.

If nothing changed or preparation fails, the regular restart continues with the active deployment. Quasar records one attempt per restart. If Quasar restarts during preparation, it skips an unfinished attempt and resumes an update it already accepted. A failed activation that needs recovery can still require an admin. Turning the switch off leaves an already accepted update under the normal update workflow.

## When it's back

The messages promise the later of two estimates.

The first is the stop, or **Start no earlier than** if that's later, plus the expected startup time. Quasar measures every start and stop of a cluster that has a schedule, scheduled or not: a start from the start request until the cluster serves, a stop from the stop request until it is cleanly stopped. It keeps the last 5 of each and uses their median. Until a start has been measured it uses **Assumed startup**, and 60 seconds for the stop. The clock time is rounded up to the minute and shown in the schedule's time zone with its UTC offset.

The second covers the work between the stop and the start: a restart backup, which starts after **Start no earlier than**, and the update check, preparation and activation. Quasar measures every scheduled restart that it starts again itself, from the scheduled stop until the cluster serves again, and keeps the last 7. A restart that someone else started, that failed, or that came back while Quasar itself was down isn't measured. The estimate is the stop plus the average of the kept nights. A night more than 25% away from their median is left out of the average, so one release staging or failed backup doesn't move the promise for a week. With fewer than 3 nights the nights are compared with **Assumed whole restart** instead, when it is set. If the restart time changes for good, the new time counts once it is the median, after 4 of 7 nights. Until a restart has been measured Quasar uses **Assumed whole restart**, and without one only the first estimate counts.

Example: a cluster stops at 03:55 with **Start no earlier than** 04:02. Its last stops took about 30 seconds and its starts about 4 minutes, so the first estimate is 04:06. Without a restart backup its measured restarts took about 11 minutes, so the reminders say "Back at about 04:06 UTC+1". With a 15 minute restart backup its restarts take about 26 minutes, and the reminders say "Back at about 04:21 UTC+1".

## API

Three SDK operations, which the card uses too. A `kind` of `Server` is refused with 400:

| Operation | Input | Returns |
|---|---|---|
| `restart.schedule.get` | `{ "kind": "Cluster", "uniqueName": ... }` | The schedule, next stop, expected back, expected startup and stop seconds, how many starts were measured, the expected whole restart seconds (`expectedRestartSeconds`, null without a measurement or an assumed value) and how many restarts were measured (`measuredRestarts`), the run in progress and the last result. |
| `restart.schedule.list` | `{}` | The same for every cluster that has a schedule. |
| `restart.schedule.save` | `{ "kind", "uniqueName", "schedule": { ... } }` | Saves the whole schedule. Times are `"HH:mm:ss"`. Saving needs `ClusterManage`. The `schedule.autoUpdate` field defaults to `true`, `schedule.backupBeforeStart` to `false` and `schedule.backupTimeoutMinutes` to `60`. Saving an enabled schedule with either option on also needs `CanEditConfigs`. |

From a script on the Quasar machine (loopback needs no login), get a session and its antiforgery header first:

```bash
curl -s -c jar http://127.0.0.1:8080/_quasar/sdk/v1/session   # {"requestToken": ..., "headerName": ...}
curl -s -b jar -H "Content-Type: application/json" -H "<headerName>: <requestToken>" \
  -d '{"kind":"Cluster","uniqueName":"octahedron-test"}' \
  http://127.0.0.1:8080/_quasar/sdk/v1/operations/quasar.core/restart.schedule.get
```

## Files

`restart-schedules.json` in the Quasar install directory holds every schedule, the run in progress, the measured start, stop and whole restart times, and the last result. Quasar writes it on every change. Edit schedules in the UI or through the API, not in the file, while Quasar runs. A Quasar config backup doesn't include it: restoring a run in progress could start a cluster nobody expects to start.

## Sources

- `Quasar.Client/Lifecycle/RestartSchedule.cs`
- `Quasar.Client/Lifecycle/RestartScheduleCard.razor`
- `Quasar/Services/Restart/ScheduledRestartService.cs`
- `Quasar/Services/Restart/RestartTargets.cs`
- `Quasar/Services/Restart/RestartBackupNotices.cs`
- `Quasar/Services/Restart/NetworkProbe.cs`
- `Quasar/Services/Restart/RestartScheduleStore.cs`
- `Quasar/Services/Plugins/QuasarRestartScheduleOperations.cs`
- `Quasar/Services/ClusterBackupService.cs`
- `Quasar/Services/ClusterReleaseMonitor.cs`
- `Quasar/Services/ClusterContentMonitor.cs`
- `Quasar/Services/ClusterUpdatePreparationService.cs`
- `Quasar/Services/ClusterUpdateService.cs`
