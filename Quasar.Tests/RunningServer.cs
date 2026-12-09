using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Backup;
using Xunit;

namespace Quasar.Tests;

/// <summary>
/// A supervisor that adopted a running server "live" (a sleep process) after a worker turnover.
/// Tests using it change a static path cache, so they belong to the "Exact server creation" collection.
/// </summary>
internal sealed record RunningServer(
    DedicatedServerSupervisor Supervisor,
    DedicatedServerCatalog Catalog,
    ServerRestoreCoordinator Coordinator,
    Process Child,
    RunningServer.StoppingLifetime Lifetime)
{
    public static async Task Run(Func<RunningServer, Task> test, Action<DedicatedServerDefinition>? configure = null)
    {
        if (!OperatingSystem.IsLinux()) return;
        string root = Path.Combine(Path.GetTempPath(), "recovery-policy-" + Guid.NewGuid().ToString("N"));
        var cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? oldRoot = cache.GetValue(null);
        cache.SetValue(null, root);
        Process? adoptedProcess = null;
        using var child = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        using var lifetime = new StoppingLifetime();
        try
        {
            using var catalog = new DedicatedServerCatalog(NullLogger<DedicatedServerCatalog>.Instance);
            var definition = new DedicatedServerDefinition
            {
                UniqueName = "live", WorldSaveName = "World", AutoStart = true, GoalState = DedicatedServerGoalState.On,
                AutoRestartOnUnhealthy = true, EnableHealthMonitoring = true, AgentHeartbeatTimeoutSeconds = 20,
            };
            configure?.Invoke(definition);
            await catalog.UpsertAsync(definition);
            string path = MagnetarPaths.GetQuasarSupervisorStatePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
            {
                servers = new[] { new { uniqueName = "live", processId = child.Id,
                    state = (int)DedicatedServerProcessState.Running, startedAtUtc = DateTimeOffset.UtcNow.AddHours(-2) } },
            }));
            var coordinator = new ServerRestoreCoordinator();
            var options = new WebServiceOptions();
            var preparer = new DedicatedServerRuntimePreparer(NullLogger<DedicatedServerRuntimePreparer>.Instance,
                options, null!, null!, null!, null!, null!, null!);
            using var supervisor = new DedicatedServerSupervisor(catalog, new(null!, null!, null!, null!),
                preparer, null!, null!, options, coordinator,
                NullLogger<DedicatedServerSupervisor>.Instance, lifetime: lifetime);
            var server = new RunningServer(supervisor, catalog, coordinator, child, lifetime);
            server.Invoke("SyncDefinitions");
            server.Invoke("RestorePersistedRuntimeState");
            adoptedProcess = (Process)server.Get("Process")!;
            // A running server whose agent had been online: past adoption, no startup watch.
            server.Set("AwaitingAdoptedAgent", false);
            server.Set("AgentWatchSinceUtc", null);
            await test(server);
        }
        finally
        {
            if (adoptedProcess is not null) adoptedProcess.EnableRaisingEvents = false;
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            cache.SetValue(null, oldRoot);
            TestDirectory.Delete(root);
        }
    }

    private object State => ((IDictionary)typeof(DedicatedServerSupervisor)
        .GetField("_states", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Supervisor)!)["live"]!;

    public object? Invoke(string name, params object[] args) => typeof(DedicatedServerSupervisor)
        .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance, args.Select(a => a.GetType()).ToArray())!
        .Invoke(Supervisor, args);

    public object? Get(string property) => State.GetType().GetProperty(property)!.GetValue(State);

    public void Set(string property, object? value) => State.GetType().GetProperty(property)!.SetValue(State, value);

    public Task ReconcileAsync() =>
        ((Task)Invoke("ReconcileAsync", CancellationToken.None)!).WaitAsync(TimeSpan.FromSeconds(5));

    /// <summary>Catalog writes no longer start a reconcile pass; the test runs each one itself.</summary>
    public void DetachCatalogReconcile() => Catalog.Changed -= typeof(DedicatedServerSupervisor)
        .GetMethod("HandleCatalogChanged", BindingFlags.NonPublic | BindingFlags.Instance)!
        .CreateDelegate<Action>(Supervisor);

    public Task RestartAsync(DedicatedServerRestartCause cause) =>
        ((Task)Invoke("RestartServerAsync", "live", cause, "test", CancellationToken.None)!)
            .WaitAsync(TimeSpan.FromSeconds(60));

    /// <summary>What StartServerAsync's locked block does: a start in launch preparation.</summary>
    public CancellationTokenSource ClaimStart(DedicatedServerProcessState state)
    {
        var launch = new CancellationTokenSource();
        Set("StartCancellation", launch);
        Set("StartInProgress", true);
        Set("State", state);
        return launch;
    }

    public DedicatedServerDefinition Definition => (DedicatedServerDefinition)Get("Definition")!;

    /// <summary>The server process dies; returns once its exit handler has dropped it.</summary>
    public async Task CrashAsync()
    {
        Child.Kill();
        await Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => Get("Process") is null);
    }

    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the supervisor.");
            await Task.Delay(20);
        }
    }

    public DedicatedServerRuntimeSnapshot Snapshot() => Assert.Single(Supervisor.GetSnapshots());

    internal sealed class StoppingLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }
}
