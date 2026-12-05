using Xunit;

namespace Quasar.Tests;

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
            int before = Watches();
            var builder = Program.CreateBuilder([], root);
            // The watcher adds its directories on its own thread.
            for (int i = 0; i < 20 && Watches() - before < directories; i++)
                await Task.Delay(50);
            Assert.InRange(Watches() - before, 0, directories - 1);
            GC.KeepAlive(builder);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private static int Watches() =>
        Directory
            .EnumerateFiles("/proc/self/fdinfo")
            .Sum(file =>
            {
                try
                {
                    return File.ReadLines(file)
                        .Count(line => line.StartsWith("inotify wd:", StringComparison.Ordinal));
                }
                catch (IOException)
                {
                    return 0;
                }
            });
}
