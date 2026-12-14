using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Magnetar.Protocol.Model;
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
    AgentRegistry Registry,
    Process Child,
    RunningServer.StoppingLifetime Lifetime)
{
    /// <param name="pidSaved">False: Quasar died after launching the process and before saving its pid.</param>
    public static async Task Run(
        Func<RunningServer, Task> test,
        Action<DedicatedServerDefinition>? configure = null,
        bool pidSaved = true)
    {
        if (!OperatingSystem.IsLinux()) return;
        string root = Path.Combine(Path.GetTempPath(), "recovery-policy-" + Guid.NewGuid().ToString("N"));
        var cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? oldRoot = cache.GetValue(null);
        cache.SetValue(null, root);
        RunningServer? server = null;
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
            object saved = pidSaved
                ? new { uniqueName = "live", processId = child.Id,
                    state = (int)DedicatedServerProcessState.Running, startedAtUtc = DateTimeOffset.UtcNow.AddHours(-2) }
                : new { uniqueName = "live", state = (int)DedicatedServerProcessState.Starting,
                    launchingSinceUtc = DateTimeOffset.UtcNow.AddSeconds(-5) };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { servers = new[] { saved } }));
            var coordinator = new ServerRestoreCoordinator();
            var options = new WebServiceOptions();
            var preparer = new DedicatedServerRuntimePreparer(NullLogger<DedicatedServerRuntimePreparer>.Instance,
                options, null!, null!, null!, null!, null!, null!);
            var registry = new AgentRegistry(null!, null!, null!, null!);
            using var supervisor = new DedicatedServerSupervisor(catalog, registry,
                preparer, null!, null!, options, coordinator,
                NullLogger<DedicatedServerSupervisor>.Instance, lifetime: lifetime);
            server = new RunningServer(supervisor, catalog, coordinator, registry, child, lifetime);
            server.Invoke("SyncDefinitions");
            server.Invoke("RestorePersistedRuntimeState");
            if (pidSaved)
            {
                // A running server whose agent had been online: past adoption, no startup watch.
                server.Set("AwaitingAdoptedAgent", false);
                server.Set("AgentWatchSinceUtc", null);
            }
            await test(server);
        }
        finally
        {
            // The exit handler must not run after the supervisor is gone.
            if (server?.Get("Process") is Process adopted) adopted.EnableRaisingEvents = false;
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

    /// <summary>An agent says hello for "live" from the given process; returns what it is sent.</summary>
    public List<object> ConnectAgent(int processId)
    {
        var sent = new List<object>();
        Assert.True(Registry.TryUpsertHello(
            new AgentHello { AgentId = "live:" + processId, UniqueName = "live", ProcessId = processId },
            "connection-" + processId,
            (message, _) =>
            {
                lock (sent) sent.Add(message);
                return Task.CompletedTask;
            },
            DateTimeOffset.MaxValue));
        return sent;
    }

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

    public static async Task WaitUntilAsync(
        Func<bool> condition,
        string timeoutMessage = "Timed out waiting for the supervisor."
    )
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, timeoutMessage);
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
