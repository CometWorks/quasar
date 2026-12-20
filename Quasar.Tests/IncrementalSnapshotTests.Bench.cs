extern alias Host;
using System.Diagnostics;
using System.Security.Cryptography;
using Quasar.Host.Contract.V1;
using Quasar.Models;
using Quasar.Services;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2873: before and after timing of a stopped cluster backup, on a runtime big enough to show the difference.
// Runs only when QUASAR_CAPTURE_BENCH_DIR names a folder (QUASAR_CAPTURE_BENCH_GB sizes the runtime, 12 GB by
// default). It drives the Host's command routes, the client and the backup store as an update backup does:
//   before: Host writes the archive, the store takes it sparse and checks its hash, Verify reads it back, release
//   after:  Host plans and streams, the store keeps references and seals, release
// then restores the last backup through the Host and compares the runtime with what it was. The summary goes to
// results.txt in that folder.
public sealed partial class IncrementalSnapshotTests
{
    [Fact]
    public async Task CaptureBench()
    {
        string? bench = Environment.GetEnvironmentVariable("QUASAR_CAPTURE_BENCH_DIR");
        if (bench is null || !OperatingSystem.IsLinux())
            return;
        double gigabytes = double.Parse(
            Environment.GetEnvironmentVariable("QUASAR_CAPTURE_BENCH_GB") ?? "12",
            System.Globalization.CultureInfo.InvariantCulture
        );
        _root = Path.Combine(bench, "run-" + Guid.NewGuid().ToString("N")[..8]);
        var results = new List<string>();
        void Report(string line)
        {
            results.Add(line);
            Console.Error.WriteLine("bench: " + line);
            File.WriteAllLines(Path.Combine(bench, "results.txt"), results);
        }

        // A runtime shaped like the live one, scaled: 69 GB in 460,000 files there, about 150 kB a file.
        var watch = Stopwatch.StartNew();
        var (snapshots, hash) = CreateHost(TimeSpan.FromSeconds(2));
        int files = (int)(gigabytes * 1024 * 1024 * 1024 / 150_000);
        var random = new Random(1);
        byte[] buffer = new byte[4 << 20];
        long total = 0;
        for (int i = 0; i < files; i++)
        {
            // Half small files (configuration, sbc, small saves), the rest saves and voxel files of 20 kB to 2 MB.
            int size = i % 2 == 0 ? random.Next(500, 4000) : random.Next(20_000, 560_000) * (i % 10 == 1 ? 4 : 1);
            string relative = $"nodes/n{i % 8}/data/cluster/saves/P-{i % 97}/f{i}." + (i % 2 == 0 ? "sbc" : "mps");
            string path = Path.Combine(Runtime, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            random.NextBytes(buffer.AsSpan(0, size));
            File.WriteAllBytes(path, buffer.AsSpan(0, size));
            total += size;
        }
        Report($"runtime: {files} files, {total / (1024 * 1024)} MiB, written in {watch.Elapsed.TotalSeconds:F0} s");

        string state = Path.Combine(_root, "state");
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        var config = new HostApp.HostExecutorConfig("executor", "us", 2, [], state, new(url, _variable));
        using var shutdown = new CancellationTokenSource();
        using var server = new HostApp.HostCommandServer(
            config.Command!,
            config,
            new HostApp.AttachmentStore(
                state,
                [new("cluster", "http://127.0.0.1:29417", _variable, Bundle, hash, Runtime)]
            ),
            new HostApp.GatewaySpecStore(state),
            new HostApp.GatewayActualizer(state, "us")
        );
        server.Start(shutdown.Token);
        try
        {
            var client = new ClusterHostClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
            var cluster = new ClusterDefinition
            {
                UniqueName = "cluster",
                HostCommandUrl = url,
                HostCommandTokenEnvironmentVariable = _variable,
            };
            var backups = new ClusterBackupService(
                null!,
                client,
                null!,
                null!,
                new WebServiceOptions { BackupDirectory = Store },
                null!,
                null!,
                new BenchLogger(line => Report("  " + line))
            );
            string clusterRoot = ClusterBackupService.Root(Store, "cluster");

            async Task<(HostSnapshot Snapshot, string Path)> BackupAsync(string label, bool incremental)
            {
                var id = Guid.NewGuid();
                string directory = Path.Combine(clusterRoot, id.ToString("N"));
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "us.tar");
                var phase = Stopwatch.StartNew();
                var snapshot = (
                    await client.CaptureSnapshotAsync(
                        cluster,
                        new("cluster", id, hash, new string('a', 64), Incremental: incremental),
                        default
                    )
                ).Data;
                double capture = phase.Elapsed.TotalSeconds;
                phase.Restart();
                snapshot = await backups.StoreArchiveAsync(cluster, snapshot, path, default, incremental);
                double store = phase.Elapsed.TotalSeconds;
                phase.Restart();
                if (!incremental)
                {
                    // What Verify does for a host's archive once the backup is written.
                    using var input = ClusterBackupStore.Open(clusterRoot, path);
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    byte[] chunk = new byte[1 << 20];
                    for (int read; (read = input.Read(chunk)) > 0; )
                        sha.AppendData(chunk, 0, read);
                    Assert.Equal(
                        snapshot.ArchiveSha256,
                        Convert.ToHexString(sha.GetHashAndReset()),
                        ignoreCase: true
                    );
                }
                double verify = phase.Elapsed.TotalSeconds;
                phase.Restart();
                await client.ReleaseSnapshotAsync(cluster, snapshot, default);
                double release = phase.Elapsed.TotalSeconds;
                Report(
                    $"{label}: {capture + store + verify + release:F1} s = Host capture {capture:F1} + transfer and store "
                        + $"{store:F1} + verify {verify:F1} + release {release:F1}; archive {snapshot.ArchiveBytes / (1024 * 1024)} MiB"
                );
                return (snapshot, path);
            }

            // What a stop changes: some new saves, some rewritten, small files touched. About 0.5 % of the bytes.
            void Play(int seed)
            {
                var change = new Random(seed);
                for (int i = 0; i < files / 1000 + 1; i++)
                {
                    change.NextBytes(buffer.AsSpan(0, 1 << 20));
                    File.WriteAllBytes(
                        Path.Combine(Runtime, $"nodes/n{i % 8}/data/cluster/saves/P-{i % 97}/new-{seed}-{i}.mps"),
                        buffer.AsSpan(0, 1 << 20)
                    );
                }
                for (int i = 0; i < files / 500; i++)
                {
                    int file = change.Next(files);
                    string path = Path.Combine(
                        Runtime,
                        $"nodes/n{file % 8}/data/cluster/saves/P-{file % 97}/f{file}." + (file % 2 == 0 ? "sbc" : "mps")
                    );
                    var bytes = File.ReadAllBytes(path);
                    change.NextBytes(bytes.AsSpan(0, Math.Min(bytes.Length, 4096)));
                    File.WriteAllBytes(path, bytes);
                }
            }

            await BackupAsync("before, first backup into an empty store", false);
            Play(1);
            await Task.Delay(2500); // the capture cache leaves files changed in the last 2 s out
            await BackupAsync("before, next backup after a stop", false);
            await BackupAsync("after, first backup with no capture cache", true);
            Play(2);
            await Task.Delay(2500);
            var last = await BackupAsync("after, next backup after a stop", true);
            Play(3);
            await Task.Delay(2500);
            last = await BackupAsync("after, the one after", true);

            // The restore of the last backup brings the runtime back as it was when the backup took it.
            var expected = Contents();
            expected.Remove("gateway/gateway.log");
            Play(4);
            watch.Restart();
            using (var archive = ClusterBackupStore.Open(clusterRoot, last.Path))
                await client.TransferSnapshotAsync(cluster, last.Snapshot, "", true, default, archive);
            string candidate = Path.Combine(_root, "config", "restored.json");
            await client.RestoreSnapshotAsync(
                cluster,
                new(
                    "cluster",
                    Guid.NewGuid(),
                    last.Snapshot.SnapshotId,
                    last.Snapshot.ArchiveSha256,
                    candidate,
                    WriteBundle(candidate, "restored"),
                    _restoredVariable
                ),
                default
            );
            double restore = watch.Elapsed.TotalSeconds;
            var restored = Contents();
            bool same = expected.Count == restored.Count && !expected.Except(restored).Any();
            Report(
                $"restore of the last backup: {restore:F1} s, {restored.Count} files, "
                    + (same ? "PASS the runtime is as it was at the backup" : "FAIL the runtime differs")
            );
            Assert.True(same);
        }
        finally
        {
            shutdown.Cancel();
        }
    }

    private sealed class BenchLogger(Action<string> report)
        : Microsoft.Extensions.Logging.ILogger<ClusterBackupService>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => report(formatter(state, exception));
    }
}
