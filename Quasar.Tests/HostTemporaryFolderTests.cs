extern alias Host;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2302: the Host's TMPDIR moved from /tmp (tmpfs on a region host) to disk under its root.
public sealed class HostTemporaryFolderTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "host-temporary-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    [Fact]
    public void StartingHostRemovesOnlyPrepareCopiesOlderThanADay()
    {
        DateTime now = DateTime.UtcNow;
        string stale = Path.Combine(root, "quasar-spec-stale");
        Directory.CreateDirectory(Path.Combine(stale + ".inputs", "world"));
        File.WriteAllText(Path.Combine(stale + ".inputs", "world", "Sandbox.sbc"), "world");
        File.WriteAllText(stale, "specification");
        string running = Path.Combine(root, "quasar-spec-running.inputs");
        Directory.CreateDirectory(running);
        string other = Path.Combine(root, "SpaceEngineers");
        Directory.CreateDirectory(other);
        foreach (string path in new[] { stale, stale + ".inputs", other })
            Directory.SetLastWriteTimeUtc(path, now.AddDays(-2));
        File.SetLastWriteTimeUtc(stale, now.AddDays(-2));

        HostApp.ManagedPreparation.SweepTemporary(root, now);

        Assert.Equal(
            new[] { "SpaceEngineers", "quasar-spec-running.inputs" },
            Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()
        );
    }

    [Fact]
    public void StartingHostCreatesAMissingTemporaryFolder()
    {
        HostApp.ManagedPreparation.SweepTemporary(root, DateTime.UtcNow);
        Assert.True(Directory.Exists(root));
    }

    [LinuxFact]
    public void DiagnosticsSocketIsLookedUpInTheNodesOwnTemporaryFolderFirst()
    {
        string own = Path.Combine(root, "node-tmp");
        Directory.CreateDirectory(own);
        var start = new System.Diagnostics.ProcessStartInfo("sleep", "30") { UseShellExecute = false };
        start.Environment["TMPDIR"] = own;
        using var node = System.Diagnostics.Process.Start(start)!;
        try
        {
            // Right after the start, /proc/<pid>/environ can still show this process's environment.
            string[] directories = [];
            for (var deadline = DateTime.UtcNow.AddSeconds(5); DateTime.UtcNow < deadline; Thread.Sleep(20))
            {
                directories = HostApp.HungNodeEvidence.DiagnosticsDirectories(node.Id).ToArray();
                if (directories[0] == own)
                    break;
            }
            Assert.Equal(own, directories[0]);
            Assert.Contains(Path.GetFullPath(Path.GetTempPath()).TrimEnd('/'), directories);
            Assert.Contains("/tmp", directories);
        }
        finally
        {
            node.Kill();
        }
    }
}
