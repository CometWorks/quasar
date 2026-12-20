namespace Quasar.Tests;

// #3253: many test classes point MagnetarPaths._cachedQuasarDirectory at a temp root and delete it in Dispose.
// Work an earlier test left running can still write into a root while it is deleted: a debounced
// KnownPlayerCatalog save (it keeps the path it resolved at construction), a file watcher releasing
// its handle, a hosted service stopping. Directory.Delete then fails with "Directory not empty" (Linux)
// or a sharing violation (Windows) and fails a test that passed. SE-2912: when something removes the whole
// root while Directory.Delete empties it, it fails with DirectoryNotFoundException for the root. A leftover
// in the temp folder is harmless, so retry briefly and then leave it. Every Dispose that deletes a temp root
// uses this.
internal static class TestDirectory
{
    private const int Attempts = 5;

    public static void Delete(string path)
    {
        for (var attempt = 1; Directory.Exists(path); attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == Attempts)
                    return;
                Thread.Sleep(50 * attempt);
            }
        }
    }
}
