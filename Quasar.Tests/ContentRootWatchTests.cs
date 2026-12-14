using Xunit;

namespace Quasar.Tests;

// /proc/self/fdinfo includes watches created by every test host in this process.
[CollectionDefinition("Content root watches", DisableParallelization = true)]
public sealed class ContentRootWatchCollection;

[Collection("Content root watches")]
public sealed class ContentRootWatchTests
{
    // SE-2229: the default appsettings.json sources reload on change, and their watch covers the whole content
    // root. That is the data directory with every server in it: 520,530 inotify watches on a live cluster.
    [Fact]
    public async Task BuilderDoesNotWatchTheContentRootTree()
    {
        if (!OperatingSystem.IsLinux())
            return;
        const int directories = 300;
        string root = Path.Combine(Path.GetTempPath(), "quasar-content-root-" + Guid.NewGuid());
        try
        {
            for (int i = 0; i < directories; i++)
                Directory.CreateDirectory(Path.Combine(root, "data", i.ToString()));
            File.WriteAllText(Path.Combine(root, "appsettings.json"), "{}");
            var before = Watches();
            // Earlier hosts can release watches during GC. Count additions, not the net change.
            int AddedWatches() => Watches().Except(before).Count();
            var builder = Program.CreateBuilder([], root);
            // The watcher adds its directories on its own thread.
            for (int i = 0; i < 20 && AddedWatches() < directories; i++)
                await Task.Delay(50);
            Assert.InRange(AddedWatches(), 0, directories - 1);
            GC.KeepAlive(builder);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static HashSet<string> Watches()
    {
        var watches = new HashSet<string>();
        foreach (string file in Directory.EnumerateFiles("/proc/self/fdinfo"))
        {
            try
            {
                foreach (string line in File.ReadLines(file))
                    if (line.StartsWith("inotify wd:", StringComparison.Ordinal))
                        watches.Add(line);
            }
            catch (IOException)
            {
                // A descriptor can close between enumeration and reading.
            }
        }
        return watches;
    }
}
