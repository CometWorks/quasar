# Managed Runtime Provisioning

Before any managed server can launch, Quasar must have the Space Engineers
Dedicated Server build (and SteamCMD to fetch it) installed under its managed
runtime tree. A background **warmup** service orchestrates this, and each
**component** moves through its own download/install phases. While warmup is not
`Complete`, server launches are blocked.

Relevant source:
[`ManagedRuntimeWarmupService.cs`](../../Quasar/Services/ManagedRuntimeWarmupService.cs),
[`ManagedDedicatedServerRuntimeResolver.cs`](../../Quasar/Services/ManagedDedicatedServerRuntimeResolver.cs).

---

## Warmup state (overall)

[`ManagedRuntimeWarmupState`](../../Quasar/Services/ManagedRuntimeWarmupService.cs)
is the aggregate state of the whole runtime.

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Running: ExecuteAsync starts warmup
    Running --> Complete: Magnetar and DS reach Ready
    Running --> Failed: any component Failed
    Failed --> Running: RetryAsync
    Complete --> [*]
```

![Managed runtime warmup state](diagrams/runtime-warmup.png)

| State | Meaning |
| --- | --- |
| `Pending` | Initial; components listed as waiting to be checked. |
| `Running` | `EnsureManagedRuntimeReadyAsync` is checking/downloading/installing components. |
| `Complete` | Magnetar and Dedicated Server `Ready`; `IsReady` is true and server launches are unblocked. SteamCMD is normally `Ready` too, but stays `Failed` when it can't be downloaded or run while a valid Dedicated Server is already in place. |
| `Failed` | A component failed; all incomplete components are marked `Failed` with the error, and a component that already failed keeps its own. `RetryAsync` re-runs warmup. |

---

## Component install phase

Each component (`SteamCmd`, `DedicatedServer`) advances through
[`ManagedRuntimeInstallPhase`](../../Quasar/Services/ManagedDedicatedServerRuntimeResolver.cs),
mapped onto `ManagedRuntimeComponentState` for UI progress.

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Checking: EnsureManagedRuntimeReadyAsync
    Checking --> Ready: already installed & validated
    Checking --> Downloading: component missing
    Downloading --> Installing: archive downloaded
    Downloading --> Failed: download error
    Installing --> Ready: extracted & validated
    Installing --> Failed: extraction / validation error
    Failed --> Checking: retry (up to 3x for Dedicated Server)
    Ready --> [*]
```

![Managed runtime component install phase](diagrams/runtime-install-phase.png)

| Phase | Meaning |
| --- | --- |
| `Pending` | Queued, not yet inspected. |
| `Checking` | Verifying whether the component is already installed and valid. |
| `Downloading` | Streaming the asset to disk (SteamCMD package, or the DS build via SteamCMD app `298740`). |
| `Installing` | Extracting the archive (ZIP / tar.gz / 7z auto-detected), validating required files, setting the executable bit on Linux. |
| `Ready` | Installed and validated (terminal). |
| `Failed` | Any phase errored or validation failed; the DS component retries up to 3 times. |

DS validation requires `DedicatedServer64` to contain the SpaceEngineers
dedicated executable plus `VRage.dll`, `Sandbox.Game.dll`, and
`SpaceEngineers.Game.dll`; Linux additionally prepares the native steam runtime.

Updating an installed DS (`app_update` at a server launch, **Check Dedicated
Server**, cluster setup) checks under `_dedicatedServerInstallLock` whether another
managed server has a claimed start or a live process
(`DedicatedServerSupervisor.GetServersUsingInstall`). If one has, the update is
postponed and the component goes `Ready` with "Dedicated Server update postponed
while ... run from this install" (SE-2360). A start that comes later waits on the
lock until the update ends; one that got past it earlier counts as a user.

Updating an installed Magnetar (every hour, **Check Magnetar**, each server start)
never touches the install in place (DIS-0171). Under `_magnetarInstallLock`:

1. The new release is downloaded and extracted into `<install>.next`. Its release
   marker is written last, so a folder without one is incomplete and made again.
2. The same question as for the DS decides whether it can be installed now. Quasar also
   looks for any process that runs from the folder: a server it has not adopted yet after
   its own restart, or one of another Quasar. With a user the component goes `Ready` with
   "Magnetar ... is downloaded, but ... runs from the installed ...", and a starting server
   uses the installed release.
3. Otherwise the install is renamed to `<install>.old` and `<install>.next` to the
   install. If the second rename fails, the first is undone. `<install>.old` is deleted.

If Quasar stops between the renames, the next check finds no install folder and finishes
the swap from a complete `<install>.next`, or else brings `<install>.old` back.

---

## Related

- [Self-Update and Release Cutover](SelfUpdateAndRelease.md) — updating the Quasar worker itself.
- [Dedicated Server Lifecycle](DedicatedServerLifecycle.md) — a `Faulted` server can be caused by runtime-not-ready.
- Back to the [State Machine Index](Index.md).
