using Magnetar.Protocol.Runtime;

namespace Quasar.Services;

/// <summary>
/// DIS-0200: install.sh can download a private .NET 10 ASP.NET Core runtime when the distribution has none.
/// Quasar, its updater and the Host are self-contained. Magnetar, the cluster Gateway and the world tools are
/// not: their programs look in DOTNET_ROOT and the tools run `dotnet` from PATH. Setting both once here covers
/// every child, including the local Host and what it starts, for a service and a foreground Quasar alike.
/// </summary>
internal static class PrivateDotNetRuntime
{
    private const int RequiredMajor = 10;
    private static readonly string[] Frameworks = ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"];

    // install.sh's private_runtime_dir uses the same folder.
    internal static string Directory => Path.Combine(MagnetarPaths.GetQuasarManagedRuntimeToolsDirectory(), "DotNetRuntime");

    /// <summary>Adds the private runtime to this process's environment when it is needed. Returns its folder.</summary>
    internal static string? Apply()
    {
        if (!OperatingSystem.IsLinux()) return null;
        string? path = Environment.GetEnvironmentVariable("PATH");
        string? root;
        try { root = Select(Directory, path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Cannot read the private .NET runtime: " + exception.Message);
            return null;
        }
        if (root is null) return null;
        Environment.SetEnvironmentVariable("PATH", string.IsNullOrEmpty(path) ? root : root + Path.PathSeparator + path);
        Environment.SetEnvironmentVariable("DOTNET_ROOT", root);
        // The architecture-specific name wins over DOTNET_ROOT.
        Environment.SetEnvironmentVariable("DOTNET_ROOT_X64", null);
        return root;
    }

    /// <summary>
    /// The newest complete private runtime, or null when there is none or the `dotnet` on <paramref name="path"/>
    /// has .NET 10. The system's copy wins, because the distribution updates it and it can hold an SDK.
    /// </summary>
    internal static string? Select(string directory, string? path)
    {
        if (!System.IO.Directory.Exists(directory)) return null;
        string? newest = System.IO.Directory.GetDirectories(directory)
            .Select(candidate => (Path: candidate, Version: VersionOf(candidate)))
            .Where(candidate => candidate.Version is not null && IsComplete(candidate.Path))
            .OrderByDescending(candidate => candidate.Version)
            .Select(candidate => candidate.Path).FirstOrDefault();
        return newest is null || SystemRoot(path) is { } system && IsComplete(system) ? null : newest;
    }

    private static string? SystemRoot(string? path)
    {
        foreach (string folder in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(folder, "dotnet");
            if (!File.Exists(candidate)) continue;
            // Packages put a link in /usr/bin; the frameworks are beside the real file.
            return Path.GetDirectoryName(File.ResolveLinkTarget(candidate, returnFinalTarget: true)?.FullName ?? candidate);
        }
        return null;
    }

    private static bool IsComplete(string root) => File.Exists(Path.Combine(root, "dotnet")) && Frameworks.All(framework =>
    {
        string versions = Path.Combine(root, "shared", framework);
        return System.IO.Directory.Exists(versions) &&
            System.IO.Directory.EnumerateDirectories(versions).Any(version => VersionOf(version)?.Major == RequiredMajor);
    });

    private static Version? VersionOf(string folder) =>
        Version.TryParse(Path.GetFileName(folder), out var version) ? version : null;
}
