extern alias Host;
using System.Diagnostics;
using System.Security.Cryptography;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2402: a node that exited stays in the process table while it is torn down (a zombie until it is reaped, and a
// big process takes seconds to release its memory). Its PID and start time still match the launch record, but
// /proc/<pid>/exe is gone, and NodeActualizer called it "unmanaged_conflict:recorded process identity does not match":
// a failed slot that stopped the online roll at the next errors gate. The zombie here is a forked child its parent
// does not reap; WNOWAIT waits for its exit and leaves it a zombie.
public sealed class HostExitedProcessTests
{
    [Fact]
    public void ANodeTornDownAfterItsExitIsGoneNotAConflict()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var parent = Process.Start(new ProcessStartInfo("python3",
            ["-c", "import os,time\npid=os.fork()\nif pid==0: os._exit(0)\nos.waitid(os.P_PID,pid,os.WEXITED|os.WNOWAIT)\nprint(pid,flush=True)\ntime.sleep(10)"])
        {
            RedirectStandardOutput = true,
        })!;
        try
        {
            int zombie = int.Parse(parent.StandardOutput.ReadLine()!);
            string executable = File.ResolveLinkTarget($"/proc/{parent.Id}/exe", returnFinalTarget: true)!.FullName;
            var record = new HostApp.LaunchRecord(1, "c", "local-node-0", "attempt", "local-node-0", 2, null, "rev",
                "sha", executable, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable))), "/tmp", zombie,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, HostApp.LaunchStatus.Running, null,
                HostApp.ProcessIdentity.Capture(zombie));
            Assert.NotNull(record.ProcessIdentity); // the recorded identity still matches the exited process

            Assert.Equal(HostApp.NodeActualizer.ProcessMatchState.Missing, HostApp.NodeActualizer.Inspect(record).State);

            var running = record with
            {
                ProcessId = parent.Id,
                ProcessIdentity = HostApp.ProcessIdentity.Capture(parent.Id),
            };
            HostApp.NodeActualizer.ProcessMatch alive = HostApp.NodeActualizer.Inspect(running);
            alive.Process?.Dispose();
            Assert.Equal(HostApp.NodeActualizer.ProcessMatchState.Alive, alive.State);
        }
        finally
        {
            parent.Kill();
        }
    }
}
