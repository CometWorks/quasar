using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterProfileRulesTests
{
    [Fact]
    public void ClusterProfilesHideOnlySettingsTheClusterWritesItself()
    {
        string[] Ignored() => QuasarConfigMetadata.Options.Where(QuasarClusterProfileRules.IsIgnored).Select(o => o.PropertyName).ToArray();
        Assert.Contains("AutoRestartEnabled", Ignored());
        Assert.Contains("WatcherInterval", Ignored());
        Assert.Contains("AutoUpdateEnabled", Ignored());
        Assert.Contains("MaxBackupSaves", Ignored());
        // The cluster takes these from the profile, or must see them to refuse them.
        foreach (var used in new[] { "MessageOfTheDay", "MessageOfTheDayUrl", "ServerPassword", "MaxPlayers", "OnlineMode", "GameMode" })
            Assert.DoesNotContain(used, Ignored());
    }

    [Fact]
    public void ProblemsListClusterSuppliedPluginsAndAccessSettings()
    {
        var profile = new QuasarConfigProfile
        {
            ClusterProfile = true,
            Plugins = [new() { PluginId = "direct-transport" }, new() { PluginId = "c88741f0-0aa5-4263-bd78-5d21467a84d3" }, new() { PluginId = "example" }],
            RootSettings = new() { ServerPassword = "secret" },
        };
        var problems = QuasarClusterProfileRules.Problems(profile);
        Assert.Contains(problems, p => p.Contains("Direct Transport, Concealment") && p.Contains("them"));
        Assert.Contains(problems, p => p.Contains("server password"));
        Assert.Empty(QuasarClusterProfileRules.Problems(new QuasarConfigProfile { ClusterProfile = true }));
    }

    [Fact]
    public void UnmarkedProfilesKeepTheirJson()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new QuasarConfigProfile());
        Assert.DoesNotContain("ClusterProfile", json);
        Assert.Contains("\"ClusterProfile\":true", System.Text.Json.JsonSerializer.Serialize(new QuasarConfigProfile { ClusterProfile = true }));
    }
}

public sealed class ClusterSuppliedPluginExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cluster-export-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ResumeDetectsAnExportHoldingPluginsTheClusterShips()
    {
        Directory.CreateDirectory(Path.Combine(_root, "CommonPlugins", "example"));
        Directory.CreateDirectory(Path.Combine(_root, "DirectTransport"));
        Assert.False(ClusterSetupService.ExportHasClusterSuppliedPlugins(_root));
        Directory.CreateDirectory(Path.Combine(_root, "CommonPlugins", "C88741F0-0AA5-4263-BD78-5D21467A84D3"));
        Assert.True(ClusterSetupService.ExportHasClusterSuppliedPlugins(_root));
        Assert.False(ClusterSetupService.ExportHasClusterSuppliedPlugins(Path.Combine(_root, "missing")));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
