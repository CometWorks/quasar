extern alias Host;
using System.Diagnostics;
using System.Text.Json;
using Quasar.Host.Contract.V1;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2104: a Gateway swap gives the Host the spec on another bundle while the old Gateway runs. The Host leaves that
// process alone and verifies the new bundle meanwhile; when the old one exits, the new one starts in the same pass.
public sealed class HostGatewaySwapTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "host-gateway-swap-" + Guid.NewGuid().ToString("N"));
    private readonly string _tokenVariable = "QSR_SWAP_TEST_" + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, null);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void SupervisorAllowsTheFullMaintenanceBudget()
    {
        Assert.True(Quasar.Services.ClusterGatewaySwapService.StartLimit >= TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task TheSwappedSpecStartsAsSoonAsTheOldGatewayExits()
    {
        if (!OperatingSystem.IsLinux()) return;
        Environment.SetEnvironmentVariable(_tokenVariable, Guid.NewGuid().ToString("N"));
        GatewaySpec active = Bundle("active", "revision-1", null);
        GatewaySpec candidate = Bundle("candidate", "revision-2", active);
        var actualizer = new HostApp.GatewayActualizer(Path.Combine(_root, "state"), "host");

        GatewayStatus running = await ReconcileUntilAsync(actualizer, active, GatewayObservedState.Running);
        int old = running.ProcessId!.Value;

        GatewayStatus waiting = await actualizer.ReconcileAsync(candidate, CancellationToken.None);
        Assert.Equal("running_spec_mismatch", waiting.Failure);
        Assert.True(Alive(old), "the old Gateway keeps running until it exits on its own");

        using (Process process = Process.GetProcessById(old)) process.Kill();
        await WaitUntil(() => !Alive(old));
        var watch = Stopwatch.StartNew();
        GatewayStatus swapped = await actualizer.ReconcileAsync(candidate, CancellationToken.None);
        Assert.Equal(GatewayObservedState.Running, swapped.Observed);
        Assert.NotEqual(old, swapped.ProcessId);
        Assert.Equal(candidate.BundleManifestSha256, swapped.BundleManifestSha256);
        Assert.Equal("revision-2", swapped.ConfigRevision);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"started in {watch.Elapsed}");

        await actualizer.ReconcileAsync(candidate with
        {
            Goal = GatewayGoal.Off,
            StopFence = new(swapped.ProcessId!.Value, swapped.LaunchedAt!.Value),
        }, CancellationToken.None);
        actualizer.EnsureStopped(candidate.ClusterId);
    }

    private GatewaySpec Bundle(string name, string revision, GatewaySpec? like)
    {
        string bundle = Path.Combine(_root, name);
        Directory.CreateDirectory(bundle);
        // Named sleep: a multicall coreutils binary picks its tool by argv[0].
        string executable = Path.Combine(bundle, "sleep");
        File.Copy("/bin/sleep", executable);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string Hash(string path) => HostApp.ExecutionBundle.Hash(File.ReadAllBytes(path));
        var manifest = new HostApp.BundleManifest(1, revision, [new("sleep", Hash(executable))], [],
            new HostApp.GatewaySpawnSpec("sleep", "", ["60"], new() { ["CLUSTER_CONTROL"] = "127.0.0.1:1" },
                new() { ["CLUSTER_ADMIN_TOKEN"] = _tokenVariable }),
            RuntimeRoot: Path.Combine(_root, "runtime"), ClusterId: "cluster", HostId: "host");
        string path = Path.Combine(bundle, "bundle.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return like is null
            ? new GatewaySpec("cluster", GatewayGoal.On, path, Hash(path), revision, [29999],
                Path.Combine(_root, "runtime/gateway"), StartGeneration: Guid.NewGuid())
            : like with { BundleManifestPath = path, BundleManifestSha256 = Hash(path), ConfigRevision = revision };
    }

    private static bool Alive(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done() && watch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
    }

    private static async Task<GatewayStatus> ReconcileUntilAsync(HostApp.GatewayActualizer actualizer, GatewaySpec spec,
        GatewayObservedState wanted)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            GatewayStatus status = await actualizer.ReconcileAsync(spec, CancellationToken.None);
            if (status.Observed == wanted || watch.Elapsed > TimeSpan.FromSeconds(20)) return status;
            await Task.Delay(200);
        }
    }
}
