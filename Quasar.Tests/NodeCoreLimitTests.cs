using System.Diagnostics;
using Quasar.Diagnostics;
using Xunit;

namespace Quasar.Tests;

// SE-2871: a crashing node must not write its kernel core into the shared installation, its working folder.
public sealed class NodeCoreLimitTests
{
    [Theory]
    [InlineData("core\n", true)]
    [InlineData("core.%p", true)]
    [InlineData("cores/core.%e.%p", true)]
    [InlineData("|/usr/lib/systemd/systemd-coredump %P %u %g %s %t 9223372036854775808 %h %d\n", false)]
    [InlineData("/var/crash/core.%e.%p", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyARelativeCorePatternLandsInTheWorkingDirectory(string? pattern, bool lands) =>
        Assert.Equal(lands, NativeDumpCapture.CoreLandsInWorkingDirectory(pattern));

    [LinuxFact]
    public void ARelativeCorePatternDropsTheChildsSoftCoreLimit()
    {
        using var child = Process.Start(new ProcessStartInfo("sleep", "30") { UseShellExecute = false })!;
        try
        {
            NativeDumpCapture.KeepCoreOutOfWorkingDirectory(child.Id, "|/usr/lib/systemd/systemd-coredump");
            long? before = LinuxLimits.ParseRlimit(File.ReadAllText($"/proc/{child.Id}/limits"), "Max core file size");
            Assert.Equal(LinuxLimits.ParseRlimit(File.ReadAllText("/proc/self/limits"), "Max core file size"), before);

            NativeDumpCapture.KeepCoreOutOfWorkingDirectory(child.Id, "core");
            string limits = File.ReadAllText($"/proc/{child.Id}/limits");
            Assert.Equal(0, LinuxLimits.ParseRlimit(limits, "Max core file size"));
            string hard = limits.Split('\n').Single(l => l.StartsWith("Max core file size", StringComparison.Ordinal))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)[5];
            string own = File.ReadAllText("/proc/self/limits").Split('\n')
                .Single(l => l.StartsWith("Max core file size", StringComparison.Ordinal))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)[5];
            Assert.Equal(own, hard);
        }
        finally { child.Kill(); }
    }
}
