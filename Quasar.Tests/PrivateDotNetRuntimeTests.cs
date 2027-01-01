using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

/// <summary>DIS-0200: Quasar finds the private .NET runtime install.sh downloads.</summary>
public sealed class PrivateDotNetRuntimeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("quasar private runtime ").FullName;
    private string Private => Path.Combine(_root, "DotNetRuntime");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void NoPrivateRuntimeChangesNothing() => Assert.Null(PrivateDotNetRuntime.Select(Private, null));

    [Fact]
    public void PicksTheNewestCompleteRuntime()
    {
        Runtime(Path.Combine(Private, "10.0.9"), "10.0.9");
        string newest = Runtime(Path.Combine(Private, "10.0.16"), "10.0.16");
        Runtime(Path.Combine(Private, "10.0.17.new"), "10.0.17");
        Runtime(Path.Combine(Private, "10.0.18"), "10.0.18", "Microsoft.NETCore.App");
        Runtime(Path.Combine(Private, "11.0.1"), "11.0.1");
        Assert.Equal(newest, PrivateDotNetRuntime.Select(Private, null));
    }

    [Fact]
    public void SystemRuntimeWinsOnlyWhenItHasBothHalvesOfDotNet10()
    {
        if (OperatingSystem.IsWindows()) return;
        string installed = Runtime(Path.Combine(Private, "10.0.16"), "10.0.16");
        // Distributions link /usr/bin/dotnet to the folder that holds the frameworks.
        string bin = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        string system = Runtime(Path.Combine(_root, "share"), "11.0.1");
        File.CreateSymbolicLink(Path.Combine(bin, "dotnet"), Path.Combine(system, "dotnet"));
        string path = Path.Combine(_root, "empty") + Path.PathSeparator + bin;
        Assert.Equal(installed, PrivateDotNetRuntime.Select(Private, path));
        Runtime(system, "10.0.16", "Microsoft.NETCore.App");
        Assert.Equal(installed, PrivateDotNetRuntime.Select(Private, path));
        Runtime(system, "10.0.16", "Microsoft.AspNetCore.App");
        Assert.Null(PrivateDotNetRuntime.Select(Private, path));
    }

    [Fact]
    public void InstallerAndQuasarUseTheSameFolder()
    {
        string installer = File.ReadAllText(Path.Combine(RepositoryRoot(), "install.sh"));
        string relative = Path.GetRelativePath(Magnetar.Protocol.Runtime.MagnetarPaths.GetQuasarDirectory(), PrivateDotNetRuntime.Directory);
        Assert.Contains("\"$INSTALL_DIR/" + relative.Replace('\\', '/') + "\"", installer);
    }

    private static string Runtime(string root, string version, params string[] frameworks)
    {
        foreach (string framework in frameworks.Length == 0 ? ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"] : frameworks)
            Directory.CreateDirectory(Path.Combine(root, "shared", framework, version));
        File.WriteAllText(Path.Combine(root, "dotnet"), "");
        return root;
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "install.sh")) && File.Exists(Path.Combine(folder.FullName, "Quasar.sln"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
