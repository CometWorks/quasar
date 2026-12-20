using Xunit;

namespace Quasar.Tests;

public sealed class TestDirectoryTests
{
    // SE-2912: a test class's Dispose failed with DirectoryNotFoundException for its own temp root, because
    // something else removed the whole root while Directory.Delete was emptying it. Each round here races the
    // cleanup against a second delete of the same root, started a little earlier each time. A plain
    // Directory.Delete(root, true) fails in about one round of fifty on Linux.
    [Fact]
    public async Task DeleteToleratesARootThatAnotherCleanupRemovesFirst()
    {
        string parent = Path.Combine(Path.GetTempPath(), "test-directory-" + Guid.NewGuid().ToString("N"));
        try
        {
            for (int round = 0; round < 500; round++)
            {
                string root = Path.Combine(parent, round.ToString());
                Directory.CreateDirectory(Path.Combine(root, "child"));
                File.WriteAllText(Path.Combine(root, "child", "file"), "");
                using var started = new ManualResetEventSlim();
                var other = Task.Run(() =>
                {
                    started.Set();
                    try { Directory.Delete(root, true); }
                    // This side may lose the race too: Linux reports a vanished entry, Windows a sharing violation.
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                });
                started.Wait();
                Thread.SpinWait(round % 100 * 20);

                TestDirectory.Delete(root);

                await other;
                Assert.False(Directory.Exists(root));
            }
        }
        finally { TestDirectory.Delete(parent); }
    }
}
