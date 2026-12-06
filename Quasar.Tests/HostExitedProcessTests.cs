extern alias Host;
using System.Diagnostics;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2402: a node that exited stays in the process table while it is torn down (a zombie until it is reaped, and a
// big process takes seconds to release its memory). Its PID and start time still match the launch record, but
// /proc/<pid>/exe is gone, and NodeActualizer called it "unmanaged_conflict:recorded process identity does not match":
// a failed slot that stopped the online roll at the next errors gate.
public sealed class HostExitedProcessTests
{
    [Fact]
    public void AnExitedProcessNotYetReapedHasExited()
    {
        if (!OperatingSystem.IsLinux())
            return;
        // The parent forks a child that exits at once and is not reaped while the parent sleeps.
        using var parent = Process.Start(new ProcessStartInfo("python3",
            ["-c", "import os,time\npid=os.fork()\nif pid==0: os._exit(0)\nprint(pid,flush=True)\ntime.sleep(10)"])
        {
            RedirectStandardOutput = true,
        })!;
        try
        {
            int zombie = int.Parse(parent.StandardOutput.ReadLine()!);
            Assert.NotNull(HostApp.ProcessIdentity.Capture(zombie)); // the identity still matches the record
            Assert.True(HostApp.ProcessIdentity.Exited(zombie));
            Assert.False(HostApp.ProcessIdentity.Exited(parent.Id));
            Assert.False(HostApp.ProcessIdentity.Exited(Environment.ProcessId));
        }
        finally
        {
            parent.Kill();
        }
    }
}
