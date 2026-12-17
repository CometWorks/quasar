using Quasar.Client.Ui;
using Quasar.Ui;
using Quasar.Components.Shared;
using System.Collections;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Channels;
using Bunit;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Runtime;
using Magnetar.Protocol.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Components.Pages;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Backup;
using Xunit;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class WorldBackupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "quasar-world-backup-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? previousRoot;
    private readonly DedicatedServerCatalog servers;
    private readonly KnownPlayerCatalog players;
    private readonly AgentRegistry registry;
    private readonly ServerRestoreCoordinator operations = new();
    private readonly DedicatedServerSupervisor supervisor;
    private readonly QuasarBackupService backups;
    private readonly WebServiceOptions options;
    private readonly QuasarBackupSettingsService settings;
    private readonly AutomaticBackupService queue;
    private readonly Channel<ServerCommandEnvelope> commands = Channel.CreateUnbounded<ServerCommandEnvelope>();

    public WorldBackupTests()
    {
        previousRoot = cache.GetValue(null);
        cache.SetValue(null, root);
        Directory.CreateDirectory(root);
        servers = new(NullLogger<DedicatedServerCatalog>.Instance);
        players = new(NullLogger<KnownPlayerCatalog>.Instance);
        registry = new(players, null!, null!, null!);
        options = new() { BackupDirectory = Path.Combine(root, "backups"), Version = "1.4.0" };
        supervisor = new(servers, registry, null!, null!, null!, options, operations, NullLogger<DedicatedServerSupervisor>.Instance);
        servers.Changed += typeof(DedicatedServerSupervisor)
            .GetMethod("SyncDefinitions", BindingFlags.NonPublic | BindingFlags.Instance)!.CreateDelegate<Action>(supervisor);
        backups = new(NullLogger<QuasarBackupService>.Instance, options, players, null!, servers, supervisor, operations);
        settings = new(NullLogger<QuasarBackupSettingsService>.Instance, options);
        queue = new(backups, settings, servers, NullLogger<AutomaticBackupService>.Instance);
        registry.UpsertHello(new AgentHello { AgentId = "agent", UniqueName = "test", ServerId = "test" }, "connection",
            (message, _) => { commands.Writer.TryWrite(message.Command!); return Task.CompletedTask; });
    }

    private async Task<string> CreateWorld(bool running = false)
    {
        await servers.UpsertAsync(new DedicatedServerDefinition
        {
            UniqueName = "test", DisplayName = "Test", WorldSaveName = "World",
            GoalState = running ? DedicatedServerGoalState.On : DedicatedServerGoalState.Off,
        });
        typeof(DedicatedServerSupervisor).GetMethod("SyncDefinitions", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(supervisor, null);
        if (running)
            SetProcessState(DedicatedServerProcessState.Running);
        var world = servers.GetServer("test")!.GetWorldSavePath();
        Directory.CreateDirectory(world);
        await File.WriteAllTextAsync(Path.Combine(world, "Sandbox.sbc"), "latest save");
        return world;
    }

    // The game copies each save into a new World/Backup/<time> folder when MaxBackupSaves is above 0.
    private static async Task WriteSnapshot(string world, string name, string content)
    {
        var snapshot = Path.Combine(world, "Backup", name);
        Directory.CreateDirectory(snapshot);
        await File.WriteAllTextAsync(Path.Combine(snapshot, "Sandbox.sbc"), content);
    }

    private void SetProcessState(DedicatedServerProcessState state, Process? process = null)
    {
        var states = (IDictionary)typeof(DedicatedServerSupervisor).GetField("_states", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(supervisor)!;
        var managed = states["test"]!;
        managed.GetType().GetProperty("State")!.SetValue(managed, state);
        managed.GetType().GetProperty("Process")!.SetValue(managed, process);
    }

    private void CompleteSave(ServerCommandEnvelope command, bool success = true) =>
        registry.UpdateCommandResult(new ServerCommandResult
        {
            AgentId = command.AgentId, CommandId = command.CommandId, UniqueName = "test", ServerId = "test",
            Success = success, Message = success ? "World saved." : "Save failed.",
        }, "connection");

    // Staging copies a prebuilt plugin from its listed folder; a restored copy would outlive its listing.
    [Fact]
    public async Task ServerBackupLeavesOutStagedPrebuiltPluginCopies()
    {
        await CreateWorld();
        string magnetar = DedicatedServerPathResolver.Resolve(servers.GetServer("test")!).MagnetarAppDataPath;
        foreach (string id in new[] { "example", "examples" })
        {
            Directory.CreateDirectory(Path.Combine(magnetar, "Local", id));
            await File.WriteAllTextAsync(Path.Combine(magnetar, "Local", id, id + ".dll"), id);
        }
        await File.WriteAllTextAsync(Path.Combine(magnetar, QuasarPrebuiltPlugin.StagedFileName),
            $$$"""{"example":{"example.dll":"{{{new string('a', 64)}}}","example.xml":"{{{new string('b', 64)}}}"}}""");

        string backup = await backups.WriteServerBackupFileAsync("test", DateTimeOffset.Now);

        using var zip = ZipFile.OpenRead(backup);
        string[] names = [.. zip.Entries.Select(entry => entry.FullName)];
        Assert.Contains(names, name => name.EndsWith("Local/examples/examples.dll", StringComparison.Ordinal));
        Assert.DoesNotContain(names, name => name.Contains("Local/example/", StringComparison.Ordinal)
            || name.EndsWith(QuasarPrebuiltPlugin.StagedFileName, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(WorldBackupAction.SaveAndBackUp)]
    [InlineData(WorldBackupAction.StopAndBackUp)]
    public async Task FreshBackupWaitsForSaveAndDoesNotUseAnOlderSnapshot(WorldBackupAction action)
    {
        var world = await CreateWorld(running: true);
        var old = Path.Combine(world, "Backup", "old");
        Directory.CreateDirectory(old);
        await File.WriteAllTextAsync(Path.Combine(old, "Sandbox.sbc"), "old save");
        File.SetLastWriteTimeUtc(Path.Combine(old, "Sandbox.sbc"), DateTime.UtcNow.AddDays(-1));
        await File.WriteAllTextAsync(Path.Combine(world, "Sandbox_config.sbc"), "keep config");
        Directory.CreateDirectory(Path.Combine(world, ".new"));
        await File.WriteAllTextAsync(Path.Combine(world, ".new", "partial.sbc"), "partial");

        var backup = backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now, action: action);
        var save = await commands.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ServerCommandType.SaveWorld, save.CommandType);
        Assert.False(backup.IsCompleted);
        Assert.False(Directory.Exists(options.BackupDirectory));
        Assert.False(operations.TryBeginRestore("test", out _));
        await File.WriteAllTextAsync(Path.Combine(world, "Sandbox.sbc"), "fresh save");
        if (action == WorldBackupAction.SaveAndBackUp)
            await WriteSnapshot(world, "fresh", "fresh save");
        CompleteSave(save);

        var path = await backup.WaitAsync(TimeSpan.FromSeconds(5));
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("world/Sandbox.sbc")!.Open());
        Assert.Equal("fresh save", await reader.ReadToEndAsync());
        Assert.DoesNotContain(zip.Entries, entry => entry.FullName.StartsWith("world/Backup/") || entry.FullName.StartsWith("world/.new/"));
        Assert.Null(zip.GetEntry("world/Sandbox_config.sbc"));
        Assert.False(operations.IsFileOperationInProgress("test"));
        Assert.Equal(action == WorldBackupAction.StopAndBackUp ? DedicatedServerGoalState.Off : DedicatedServerGoalState.On,
            servers.GetServer("test")!.GoalState);
        if (action == WorldBackupAction.StopAndBackUp)
            Assert.False(servers.GetServer("test")!.AutoStart);
    }

    [Theory]
    [InlineData(WorldBackupAction.SaveAndBackUp)]
    [InlineData(WorldBackupAction.StopAndBackUp)]
    public async Task FailedSaveDoesNotCreateBackupOrStopServer(WorldBackupAction action)
    {
        await CreateWorld(running: true);
        var backup = backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now, action: action);
        CompleteSave(await commands.Reader.ReadAsync(), success: false);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => backup);
        Assert.Contains("Save failed", error.Message);
        Assert.False(Directory.Exists(options.BackupDirectory));
        Assert.False(operations.IsFileOperationInProgress("test"));
        Assert.Equal(DedicatedServerGoalState.On, servers.GetServer("test")!.GoalState);
    }

    [Fact]
    public async Task CancelledSaveReleasesReservationWithoutCreatingBackup()
    {
        await CreateWorld(running: true);
        using var cancel = new CancellationTokenSource();
        var backup = backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now,
            cancellationToken: cancel.Token, action: WorldBackupAction.SaveAndBackUp);
        await commands.Reader.ReadAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup);
        Assert.False(operations.IsFileOperationInProgress("test"));
        Assert.False(Directory.Exists(options.BackupDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopBackupWaitsForProcessExitAndCancellationDoesNotPublishAZip(bool cancelStop)
    {
        await CreateWorld(running: true);
        using var process = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul")
            : new ProcessStartInfo("sleep", "60"))!;
        SetProcessState(DedicatedServerProcessState.Running, process);
        using var cancellation = new CancellationTokenSource();
        var exited = true;
        try
        {
            var backup = backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now,
                cancellationToken: cancellation.Token, action: WorldBackupAction.StopAndBackUp);
            CompleteSave(await commands.Reader.ReadAsync());
            // The existing graceful-stop path saves once more before sending StopServer.
            CompleteSave(await commands.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            var stop = await commands.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ServerCommandType.StopServer, stop.CommandType);
            Assert.False(backup.IsCompleted);
            Assert.False(Directory.Exists(options.BackupDirectory));
            Assert.Equal(DedicatedServerGoalState.Off, servers.GetServer("test")!.GoalState);
            Assert.False(servers.GetServer("test")!.AutoStart);
            await (Task)typeof(DedicatedServerSupervisor).GetMethod("ReconcileAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(supervisor, [CancellationToken.None])!;
            Assert.False(commands.Reader.TryRead(out _));
            if (cancelStop)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backup);
                Assert.False(Directory.Exists(options.BackupDirectory));
                Assert.False(process.HasExited);
            }
            else
            {
                process.Kill(entireProcessTree: true);
                Assert.True(File.Exists(await backup.WaitAsync(TimeSpan.FromSeconds(5))));
                Assert.Equal(DedicatedServerProcessState.Stopped, Assert.Single(supervisor.GetSnapshots()).State);
            }
            Assert.False(operations.IsFileOperationInProgress("test"));
        }
        finally
        {
            // The supervisor disposes its process handle when the process exits, and
            // its exit handler can do that right after Kill. Kill and wait through the
            // supervisor's own liveness check, which treats a disposed handle as exited.
            if (DedicatedServerSupervisor.IsProcessActive(process))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Already exited and disposed.
                }

                exited = await WaitUntilInactiveAsync(process);
            }
        }

        // Asserted here, not in the finally, so a failure in the body is never replaced by this one.
        Assert.True(exited, "The test process did not exit after Kill.");
    }

    private static async Task<bool> WaitUntilInactiveAsync(Process process)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DedicatedServerSupervisor.IsProcessActive(process))
        {
            if (DateTime.UtcNow >= deadline)
                return false;

            await Task.Delay(20);
        }

        return true;
    }

    // SE-2357: without a game-made snapshot the only source is the live world folder, which a
    // running server saves into and a starting one rewrites.
    [Theory]
    [InlineData(DedicatedServerProcessState.Running, WorldBackupAction.LatestSave)]
    [InlineData(DedicatedServerProcessState.Starting, WorldBackupAction.LatestSave)]
    [InlineData(DedicatedServerProcessState.Restarting, WorldBackupAction.LatestSave)]
    [InlineData(DedicatedServerProcessState.Stopping, WorldBackupAction.LatestSave)]
    [InlineData(DedicatedServerProcessState.Running, WorldBackupAction.SaveAndBackUp)]
    public async Task BackupOfAnActiveServerWithoutSnapshotIsRefused(DedicatedServerProcessState state, WorldBackupAction action)
    {
        var world = await CreateWorld(running: true);
        SetProcessState(state);
        var backup = backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now, action: action);
        if (action == WorldBackupAction.SaveAndBackUp)
            CompleteSave(await commands.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        var error = await Assert.ThrowsAsync<LiveWorldBackupRefusedException>(() => backup);
        Assert.Contains("Stop and back up", error.Message);
        Assert.False(Directory.Exists(options.BackupDirectory));
        Assert.False(operations.IsFileOperationInProgress("test"));
        Assert.True(File.Exists(Path.Combine(world, "Sandbox.sbc")));
    }

    [Fact]
    public async Task LatestSaveOfARunningServerArchivesTheNewestSnapshot()
    {
        var world = await CreateWorld(running: true);
        await WriteSnapshot(world, "2026-12-09 100000", "snapshot");
        var path = await backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now);
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("world/Sandbox.sbc")!.Open());
        Assert.Equal("snapshot", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task LatestSaveOfAStoppedServerArchivesTheWorldFolder()
    {
        await CreateWorld();
        var path = await backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now);
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("world/Sandbox.sbc")!.Open());
        Assert.Equal("latest save", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task ScheduledWorldBackupSkipsARefusedServerAndBacksUpTheOthers()
    {
        await CreateWorld(running: true);
        await servers.UpsertAsync(new DedicatedServerDefinition { UniqueName = "other", DisplayName = "Other", WorldSaveName = "World" });
        typeof(DedicatedServerSupervisor).GetMethod("SyncDefinitions", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(supervisor, null);
        var otherWorld = servers.GetServer("other")!.GetWorldSavePath();
        Directory.CreateDirectory(otherWorld);
        await File.WriteAllTextAsync(Path.Combine(otherWorld, "Sandbox.sbc"), "other save");
        var current = settings.GetSettings();
        current.World.Enabled = true;
        await settings.SaveAsync(current);

        Assert.Equal(1, await queue.RunEnabledBackupsNowAsync());
        var backup = Assert.Single(backups.ListBackups());
        Assert.Equal("other", backup.ServerUniqueName);
        Assert.NotNull(settings.GetSettings().World.LastBackupUtc);
    }

    // SE-2358: the restore slot is in memory only. A restore cut off midway (here by a file it
    // can't write; a Quasar stop or crash leaves the same files behind) must keep the server
    // from starting after a Quasar restart, until a restore completes.
    [Fact]
    public async Task InterruptedRestoreBlocksTheStartAfterAQuasarRestartUntilRestoredAgain()
    {
        var world = await CreateWorld();
        var sectors = Path.Combine(world, "SANDBOX_0_0_0_.sbs");
        await File.WriteAllTextAsync(sectors, "sectors");
        var zip = Path.GetFileName(await backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now));
        File.Delete(sectors);
        Directory.CreateDirectory(sectors);
        await Assert.ThrowsAnyAsync<Exception>(() => backups.RestoreFromFileAsync(zip));

        // A new supervisor with a new, empty slot coordinator: what Quasar has after a restart.
        var warmup = new ManagedRuntimeWarmupService(
            new ManagedDedicatedServerRuntimeResolver(NullLogger<ManagedDedicatedServerRuntimeResolver>.Instance, null!, new(), null!, null!),
            NullLogger<ManagedRuntimeWarmupService>.Instance);
        using var restarted = new DedicatedServerSupervisor(servers, registry, null!, null!, warmup, options, new(),
            NullLogger<DedicatedServerSupervisor>.Instance);
        typeof(DedicatedServerSupervisor).GetMethod("SyncDefinitions", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(restarted, null);
        await restarted.StartServerAsync("test");
        var faulted = Assert.Single(restarted.GetSnapshots());
        Assert.Equal(DedicatedServerProcessState.Faulted, faulted.State);
        Assert.Contains("Restore was interrupted", faulted.LastMessage);

        Directory.Delete(sectors);
        Assert.True((await backups.RestoreFromFileAsync(zip)).Success);
        Assert.Equal("sectors", await File.ReadAllTextAsync(sectors));
        Assert.False(File.Exists(ServerRestoreMarker.GetPath("test")));
        // Past the marker the start goes on to the next launch check: the runtime warmup, not started here.
        await restarted.StartServerAsync("test");
        var next = Assert.Single(restarted.GetSnapshots());
        Assert.Equal(DedicatedServerProcessState.Stopped, next.State);
        Assert.Equal(warmup.BlockLaunchMessage, next.LastMessage);
    }

    [Fact]
    public async Task WorldBackupReservationBlocksStartsAndRestores()
    {
        await CreateWorld();
        Assert.True(operations.TryBeginBackup("test", out var reservation));
        using (reservation)
        {
            Assert.False(operations.TryBeginRestore("test", out _));
            await supervisor.StartServerAsync("test");
            Assert.Contains("world backup is in progress", Assert.Single(supervisor.GetSnapshots()).LastMessage);
        }
        Assert.True(operations.TryBeginRestore("test", out var restore));
        using (restore)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => backups.WriteWorldBackupFileAsync("test", DateTimeOffset.Now));
        }
    }

    [Fact]
    public async Task DisconnectedAgentFailsFreshBackupWithoutCreatingZip()
    {
        await CreateWorld(running: true);
        registry.MarkDisconnected("connection");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => backups.WriteWorldBackupFileAsync(
            "test", DateTimeOffset.Now, action: WorldBackupAction.SaveAndBackUp));
        Assert.Contains("No connected agent", error.Message);
        Assert.False(Directory.Exists(options.BackupDirectory));
        Assert.False(operations.IsFileOperationInProgress("test"));
    }

    [Fact]
    public async Task QueueExecutesTheSelectedSaveActionBeforePublishingSuccess()
    {
        await CreateWorld(running: true);
        var completed = new TaskCompletionSource<QueuedBackupJobResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.QueuedBackupCompleted += result => completed.TrySetResult(result);
        await queue.StartAsync(CancellationToken.None);
        try
        {
            var id = queue.QueueWorldBackup("test", WorldBackupAction.SaveAndBackUp);
            var save = await commands.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(completed.Task.IsCompleted);
            await WriteSnapshot(servers.GetServer("test")!.GetWorldSavePath(), "fresh", "fresh save");
            CompleteSave(save);
            var result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(id, result.Id);
            Assert.True(result.Success);
            Assert.Equal(1, result.CreatedCount);
            Assert.Single(backups.ListBackups());
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(DedicatedServerProcessState.Running, "Save and back up", WorldBackupAction.SaveAndBackUp)]
    [InlineData(DedicatedServerProcessState.Running, "Stop and back up", WorldBackupAction.StopAndBackUp)]
    [InlineData(DedicatedServerProcessState.Running, "Cancel", null)]
    [InlineData(DedicatedServerProcessState.Stopped, null, WorldBackupAction.LatestSave)]
    [InlineData(DedicatedServerProcessState.Starting, null, null)]
    [InlineData(DedicatedServerProcessState.Stopping, null, null)]
    [InlineData(DedicatedServerProcessState.Restarting, null, null)]
    public async Task ManualActionShowsChoicesOnlyWhenRunningAndQueuesChosenAction(
        DedicatedServerProcessState state, string? choice, WorldBackupAction? expected)
    {
        await CreateWorld(running: state != DedicatedServerProcessState.Stopped);
        SetProcessState(state);
        await using var context = new QuasarBunitContext();
        context.Services.AddQuasarUi();
        context.AddAuthorization().SetAuthorized("admin");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(servers).AddSingleton(supervisor).AddSingleton(queue)
            .AddSingleton(backups).AddSingleton(settings).AddSingleton(options).AddDirectCoreOperations();
        context.Services.AddSingleton(provider => new Quasar.Client.DashboardSdk(new DashboardTestTransport(provider)));
        var provider = context.Render<QuasarDialogHost>();
        var page = context.Render<Quasar.Client.Administration.Backups>();
        var action = page.Find("button[aria-label='Back up world']").ClickAsync();
        if (state == DedicatedServerProcessState.Running)
        {
            await provider.WaitForAssertionAsync(() => Assert.Contains("Back up world now?", provider.Markup));
            var labels = provider.FindAll("button.quasar-button").Select(b => b.TextContent.Trim()).ToArray();
            Assert.Equal(new[] { "Cancel", "Stop and back up", "Save and back up" }, labels);
            await provider.FindAll("button").Single(b => b.TextContent.Trim() == choice).ClickAsync();
        }
        await action.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = typeof(AutomaticBackupService).GetField("_queue", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(queue)!;
        var reader = pending.GetType().GetProperty("Reader")!.GetValue(pending)!;
        var arguments = new object?[] { null };
        Assert.Equal(expected.HasValue, (bool)reader.GetType().GetMethod("TryRead")!.Invoke(reader, arguments)!);
        if (expected.HasValue)
            Assert.Equal(expected.Value, arguments[0]!.GetType().GetProperty("WorldAction")!.GetValue(arguments[0]));
        Assert.Empty(provider.FindAll("dialog"));
        Assert.False(commands.Reader.TryRead(out _));
    }

    public void Dispose()
    {
        queue.Dispose();
        settings.Dispose();
        supervisor.Dispose();
        servers.Dispose();
        cache.SetValue(null, previousRoot);
        TestDirectory.Delete(root);
    }
}
