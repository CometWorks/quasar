using System.Reflection;

namespace Quasar.Bootstrap;

// A single-file launcher loads each assembly out of its own executable, by path, the
// first time the assembly is needed. Once an update has put a new executable at that
// path, every assembly the process has not loaded yet is gone: "Could not load file or
// assembly 'System.IO.Pipes'". Code that keeps running after the launcher is replaced
// loads everything it references first.
internal static class SingleFileAssemblies
{
    private static int _loaded;

    /// <summary>
    /// Loads every assembly the launcher references, directly or indirectly. Runs once
    /// per process; later calls return straight away.
    /// </summary>
    internal static void LoadBeforeReplacement()
    {
        if (Interlocked.Exchange(ref _loaded, 1) == 0)
            LoadReferencedClosure(typeof(SingleFileAssemblies).Assembly);
    }

    /// <summary>Loads the assemblies <paramref name="root"/> references, recursively, and returns them.</summary>
    internal static IReadOnlyCollection<Assembly> LoadReferencedClosure(Assembly root)
    {
        var loaded = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase) { [root.GetName().Name!] = root };
        var pending = new Stack<Assembly>([root]);
        while (pending.Count > 0)
        {
            foreach (var reference in pending.Pop().GetReferencedAssemblies())
            {
                if (reference.Name is null || loaded.ContainsKey(reference.Name))
                    continue;
                try
                {
                    var assembly = Assembly.Load(reference);
                    loaded[reference.Name] = assembly;
                    pending.Push(assembly);
                }
                catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or BadImageFormatException)
                {
                    // Not shipped for this platform, so this process cannot need it either.
                    loaded[reference.Name] = null!;
                }
            }
        }

        return loaded.Values.Where(assembly => assembly is not null).ToArray();
    }
}
