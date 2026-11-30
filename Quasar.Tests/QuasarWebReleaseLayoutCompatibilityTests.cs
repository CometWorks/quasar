using Magnetar.Protocol.Runtime;
using Xunit;

namespace Quasar.Tests;

/// <summary>
/// Installed Quasar versions check update packages against their own copy of
/// <see cref="QuasarWebReleaseLayout.RequiredWebAssetFiles"/>. v1.7.1.32 dropped the MudBlazor
/// entries and its files, and every older install refused the update.
/// </summary>
public sealed class QuasarWebReleaseLayoutCompatibilityTests
{
    // The list as shipped by v1.7.1.31 and earlier. Entries may be added, never removed.
    private static readonly string[] RequiredByInstalledVersions =
    [
        "wwwroot/_framework/blazor.web.js",
        "wwwroot/_content/MudBlazor/MudBlazor.min.css",
        "wwwroot/_content/MudBlazor/MudBlazor.min.js",
        "wwwroot/app.css",
        "wwwroot/quasar-configs.js",
        "wwwroot/quasar-charts.js",
        "wwwroot/lib/uplot/uPlot.min.css",
        "wwwroot/lib/uplot/uPlot.iife.min.js",
    ];

    [Fact]
    public void RequiredFilesKeepEveryEntryInstalledVersionsCheck() =>
        Assert.Empty(RequiredByInstalledVersions.Except(QuasarWebReleaseLayout.RequiredWebAssetFiles));

    [Fact]
    public void WebRootShipsEveryRequiredFileThatIsNotGenerated()
    {
        var root = FindRepositoryRoot();
        var missing = QuasarWebReleaseLayout.RequiredWebAssetFiles
            .Where(path => !path.StartsWith("wwwroot/_framework/", StringComparison.Ordinal))
            .Where(path => !File.Exists(Path.Combine(root, "Quasar", path)))
            .ToArray();

        Assert.Empty(missing);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
