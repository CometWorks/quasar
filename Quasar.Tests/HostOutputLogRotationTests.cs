extern alias Host;
using System.Diagnostics;
using System.Globalization;
using Xunit;
using Rotation = Host::Quasar.Hosting.OutputLogRotation;

namespace Quasar.Tests;

// SE-1184: the local Host's host.log (Host, Gateway and node output) was rotated only when Quasar launched the
// Host, and grew without a limit while it ran. The writers append through an inherited ">>" redirect.
public sealed class HostOutputLogRotationTests : IDisposable
{
    private const int Cap = 4096;
    private static readonly string[] BoundedFiles = new[] { "host.log", "host.log.1", "host.log.2", "host.log.3" };
    private static readonly string[] OneRotationFiles = new[] { "host.log", "host.log.1" };
    private static readonly int[] RotatedIndexes = new[] { 3, 2, 1 };
    private readonly string _root = Directory
        .CreateTempSubdirectory("host-output-rotation-")
        .FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task ALogAChildKeepsAppendingToStaysBounded()
    {
        if (!OperatingSystem.IsLinux())
            return;
        string log = Path.Combine(_root, "host.log");
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardInput = true };
        foreach (
            string argument in new[]
            {
                "-c",
                // The child holds the log open with ">>" (O_APPEND) and writes only when the test sends a line,
                // so no append can race the rotation and the size before each rotation is known.
                """
                while IFS= read -r line; do echo "$line"; done >>"$1"
                """,
                "sh",
                log,
            }
        )
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        try
        {
            await WaitForFileAsync(log);
            int next = 0;
            for (int rotations = 0; rotations < 6; rotations++)
            {
                while (new FileInfo(log).Length < Cap)
                {
                    long before = new FileInfo(log).Length;
                    await child.StandardInput.WriteLineAsync($"line {(++next).ToString(CultureInfo.InvariantCulture)}");
                    await child.StandardInput.FlushAsync();
                    await WaitForLengthAsync(log, before);
                }
                long size = new FileInfo(log).Length;
                Assert.True(Rotation.RotateIfOver(log, Cap, 4));
                Assert.Equal(0L, new FileInfo(log).Length);
                Assert.Equal(size, new FileInfo(log + ".1").Length);
                // The child still appends at the start of the emptied file: no hole of NULs.
                await child.StandardInput.WriteLineAsync($"line {(++next).ToString(CultureInfo.InvariantCulture)}");
                await child.StandardInput.FlushAsync();
                await WaitForLengthAsync(log, 0);
            }
            Assert.False(child.HasExited);
            Assert.Equal(
                BoundedFiles,
                Directory.GetFiles(_root).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray()
            );
            string[] rotated = await Task.WhenAll(RotatedIndexes
                .Select(i => File.ReadAllTextAsync($"{log}.{i.ToString(CultureInfo.InvariantCulture)}", CancellationToken.None)));
            foreach (string content in rotated.Append(await File.ReadAllTextAsync(log, CancellationToken.None)))
            {
                Assert.DoesNotContain('\0', content);
                Assert.True(content.Length < 4 * Cap,
                    $"{content.Length.ToString(CultureInfo.InvariantCulture)} bytes");
            }
            // Oldest first: each rotated file continues the count where the older one stopped.
            int[] counts = rotated
                .SelectMany(content => content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .Where(line => line.StartsWith("line ", StringComparison.Ordinal))
                .Select(line => int.Parse(line[5..], CultureInfo.InvariantCulture))
                .ToArray();
            Assert.Equal(counts.Order(), counts);
        }
        finally
        {
            child.Kill();
            await child.WaitForExitAsync(CancellationToken.None);
        }
    }

    // The test above never appends during RotateIfOver. This one keeps a writer appending while the
    // copy runs, so it checks that the copy terminates and leaves the files intact. It cannot assert a
    // size bound: the copy deliberately includes whatever the writer appends while it runs.
    [Fact]
    public async Task ARotationCompletesWhileAWriterAppends()
    {
        if (!OperatingSystem.IsLinux())
            return;
        const int raceCap = 8 * 1024 * 1024;
        string log = Path.Combine(_root, "host.log");
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (
            string argument in new[]
            {
                "-c",
                // 64 KB every 10 ms: enough to append during the copy of an 8 MB file, slow enough that
                // the copy cannot chase the writer forever, and few enough sleeps for a loaded CI box.
                """
                s=$(head -c 65536 /dev/zero | tr '\0' x); while :; do printf '%s\n' "$s"; sleep 0.01; done >>"$1"
                """,
                "sh",
                log,
            }
        )
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        Task<bool>? rotation = null;
        try
        {
            await WaitForFileAsync(log);
            var fillDeadline = Stopwatch.StartNew();
            while (new FileInfo(log).Length < raceCap && fillDeadline.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(5, CancellationToken.None);
            Assert.True(new FileInfo(log).Length >= raceCap, "the writer did not fill the log");
            long before = new FileInfo(log).Length;
            var rotationTask = Task.Run(() => Rotation.RotateIfOver(log, raceCap, 4));
            rotation = rotationTask;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var finished = await Task.WhenAny(rotationTask, Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token));
            Assert.True(ReferenceEquals(rotationTask, finished), "rotation did not finish while the writer appended");
            Assert.True(await rotationTask);
            Assert.True(new FileInfo(log + ".1").Length >= before, ".1 lost bytes that were in the live file");
            Assert.True(new FileInfo(log).Length < before, "the live file was not emptied by the rotation");
            Assert.False(child.HasExited);
            // The writer goes on at the start of the emptied file.
            long live = new FileInfo(log).Length;
            var liveDeadline = Stopwatch.StartNew();
            while (new FileInfo(log).Length <= live && liveDeadline.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(5, CancellationToken.None);
            Assert.True(new FileInfo(log).Length > live, "the writer did not resume after the rotation");
            // One rotation from an empty directory leaves the live file and .1 only.
            Assert.Equal(
                OneRotationFiles,
                Directory.GetFiles(_root).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray()
            );
            foreach (string path in Directory.GetFiles(_root))
                Assert.DoesNotContain('\0', await File.ReadAllTextAsync(path, CancellationToken.None));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
            await child.WaitForExitAsync(CancellationToken.None);
            if (rotation is { IsCompleted: false })
            {
                try
                {
                    await rotation.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException exception)
                {
                    // The test already failed; the cleanup wait is best effort.
                    System.Diagnostics.Debug.WriteLine(exception.Message);
                }
            }
        }
    }

    [Fact]
    public void ASmallLogIsLeftAloneAndALaunchRotationKeepsTheOlderFiles()
    {
        string log = Path.Combine(_root, "host.log");
        File.WriteAllText(log, "small");
        Assert.False(Rotation.RotateIfOver(log, Cap, 4));
        File.WriteAllText(log + ".1", "previous");
        File.WriteAllText(log, new string('x', Cap));
        Assert.True(Rotation.RotateIfOver(log, Cap, 4));
        Assert.Equal("", File.ReadAllText(log));
        Assert.Equal(new string('x', Cap), File.ReadAllText(log + ".1"));
        Assert.Equal("previous", File.ReadAllText(log + ".2"));
    }

    private static async Task WaitForFileAsync(string path)
    {
        var deadline = Stopwatch.StartNew();
        while (!File.Exists(path) && deadline.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(1, CancellationToken.None);
        Assert.True(File.Exists(path), "the child did not open the log");
    }

    private static async Task WaitForLengthAsync(string path, long previous)
    {
        var deadline = Stopwatch.StartNew();
        while (new FileInfo(path).Length <= previous && deadline.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(1, CancellationToken.None);
        Assert.True(
            new FileInfo(path).Length > previous,
            $"{Path.GetFileName(path)} did not grow past {previous.ToString(CultureInfo.InvariantCulture)} bytes"
        );
    }
}
