extern alias Bootstrap;

using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Quasar.Tests;

public sealed class SingleFileAssembliesTests(ITestOutputHelper output)
{
    private static readonly System.Reflection.Assembly LauncherAssembly = typeof(Bootstrap::Quasar.Bootstrap.UpdateCli).Assembly;

    // Quasar update failed after a successful update with "Could not load file or assembly
    // 'System.IO.Pipes'": the service check starts systemctl through Process, which needs
    // System.IO.Pipes, after the update had replaced the launcher executable.
    [Fact]
    public void ClosureIncludesWhatTheUpdateCommandUsesAfterReplacement()
    {
        var watch = Stopwatch.StartNew();
        var names = Bootstrap::Quasar.Bootstrap.SingleFileAssemblies.LoadReferencedClosure(LauncherAssembly)
            .Select(assembly => assembly.GetName().Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        output.WriteLine($"{names.Count} assemblies in {watch.ElapsedMilliseconds} ms");

        Assert.Contains("System.IO.Pipes", names);
        Assert.Contains("System.Diagnostics.Process", names);
        Assert.Contains("System.Text.Json", names);
        Assert.Contains("System.Net.Http", names);
        Assert.Contains("Magnetar.Protocol", names);
    }

    [Fact]
    public void ClosureContainsEachAssemblyOnce()
    {
        var assemblies = Bootstrap::Quasar.Bootstrap.SingleFileAssemblies.LoadReferencedClosure(LauncherAssembly);
        Assert.Equal(assemblies.Count, assemblies.Select(assembly => assembly.GetName().Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
