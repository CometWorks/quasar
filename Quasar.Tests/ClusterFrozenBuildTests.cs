using Quasar.ClusterDeployment;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

// SE-2154: staging a profile again (a mod update) exports every plugin again, and the compiler's output differs between
// two builds of the same source. A plugin built from the same pinned commit by the same Magnetar keeps its frozen build,
// so the candidate differs only in the mod and a roll can carry it.
public sealed class ClusterFrozenBuildTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "frozen-build-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static void Plugin(string folder, string id, string dll, string commit = "c1", string type = "GitHubPlugin")
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, id + ".dll"), dll);
        File.WriteAllText(Path.Combine(folder, "source-metadata.xml"),
            $"""<PluginData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="{type}"><Id>{id}</Id><Commit>{commit}</Commit></PluginData>""");
    }

    private (string Exported, Dictionary<string, string> Frozen) Layout(string commit = "c1", string type = "GitHubPlugin",
        string source = "hub")
    {
        string frozen = Path.Combine(_root, "frozen"), exported = Path.Combine(_root, "exported");
        Directory.CreateDirectory(Path.Combine(frozen, "Magnetar/Libraries/MagnetarInterim"));
        File.WriteAllText(Path.Combine(frozen, "Magnetar/Libraries/MagnetarInterim/PluginSdk.dll"), "sdk-1");
        Plugin(Path.Combine(frozen, "CommonPlugins/linux-compat"), "linux-compat", "build-1");
        Plugin(Path.Combine(frozen, "DirectTransport"), "direct-transport", "build-1");
        Plugin(Path.Combine(exported, "CommonPlugins/linux-compat"), "linux-compat", "build-2", commit, type);
        Plugin(Path.Combine(exported, "DirectTransport"), "direct-transport", "build-2", commit, type);
        File.WriteAllText(Path.Combine(exported, "preparation.json"),
            $$"""{"plugins":[{"id":"linux-compat","source":"{{source}}"}]}""");
        return (exported, new()
        {
            ["Magnetar"] = Path.Combine(frozen, "Magnetar"),
            ["CommonPlugins"] = Path.Combine(frozen, "CommonPlugins"),
            ["DirectTransport"] = Path.Combine(frozen, "DirectTransport"),
        });
    }

    private static string Sdk(string content) => ClusterDeploymentFiles.Hash(System.Text.Encoding.UTF8.GetBytes(content));

    private static (string Common, string Transport) Builds(string exported) => (
        File.ReadAllText(Path.Combine(exported, "CommonPlugins/linux-compat/linux-compat.dll")),
        File.ReadAllText(Path.Combine(exported, "DirectTransport/direct-transport.dll")));

    [Fact]
    public void ARebuildOfTheSameSourceKeepsTheFrozenBuild()
    {
        var (exported, frozen) = Layout();
        ClusterUpdatePreparationService.KeepFrozenBuilds(exported, frozen, Sdk("sdk-1"));
        Assert.Equal(("build-1", "build-1"), Builds(exported));
    }

    [Fact]
    public void ANewCommitTakesTheNewBuild()
    {
        var (exported, frozen) = Layout(commit: "c2");
        ClusterUpdatePreparationService.KeepFrozenBuilds(exported, frozen, Sdk("sdk-1"));
        Assert.Equal(("build-2", "build-2"), Builds(exported));
    }

    [Fact]
    public void ANewMagnetarTakesTheNewBuild()
    {
        var (exported, frozen) = Layout();
        ClusterUpdatePreparationService.KeepFrozenBuilds(exported, frozen, Sdk("sdk-2"));
        Assert.Equal(("build-2", "build-2"), Builds(exported));
    }

    [Theory]
    [InlineData("dev-folder", "GitHubPlugin")]
    [InlineData("hub", "DevFolderPlugin")]
    // preparation.json reports a prebuilt plugin's exported hash, so its frozen build can't stand in for it.
    [InlineData("prebuilt", "GitHubPlugin")]
    public void ADevFolderOrPrebuiltBuildTakesTheNewBuild(string source, string type)
    {
        var (exported, frozen) = Layout(type: type, source: source);
        ClusterUpdatePreparationService.KeepFrozenBuilds(exported, frozen, Sdk("sdk-1"));
        Assert.Equal("build-2", Builds(exported).Common);
    }

    // SE-2429: the build of a dev folder that the cluster runs, in the active deployment's snapshot.
    private Dictionary<string, string> Running(string commit = "c1", string sdk = "sdk-1")
    {
        string running = Path.Combine(_root, "running");
        Directory.CreateDirectory(Path.Combine(running, "Magnetar/Libraries/MagnetarInterim"));
        File.WriteAllText(Path.Combine(running, "Magnetar/Libraries/MagnetarInterim/PluginSdk.dll"), sdk);
        Plugin(Path.Combine(running, "CommonPlugins/linux-compat"), "linux-compat", "build-0", commit);
        Plugin(Path.Combine(running, "DirectTransport"), "direct-transport", "build-0", commit);
        return new()
        {
            ["Magnetar"] = Path.Combine(running, "Magnetar"),
            ["CommonPlugins"] = Path.Combine(running, "CommonPlugins"),
            ["DirectTransport"] = Path.Combine(running, "DirectTransport"),
        };
    }

    // SE-2429: Magnetar compiles a dev folder again at every staging, and the build differs every time. Without this the
    // dev-folder plugin was a component of every roll, and a cluster package or mod roll had two and was refused.
    [Fact]
    public void ADevFolderBuildOfTheRunningCommitKeepsTheRunningBuild()
    {
        var (exported, frozen) = Layout(source: "dev-folder");
        ClusterUpdatePreparationService.KeepFrozenBuilds(exported, frozen, Sdk("sdk-1"), Running());
        Assert.Equal(("build-0", "build-1"), Builds(exported));
    }

    [Fact]
    public void ADevFolderBuildOfANewCommitTakesTheNewBuild()
    {
        var (exported, frozen) = Layout(source: "dev-folder");
        ClusterUpdatePreparationService.KeepFrozenBuilds(exported, frozen, Sdk("sdk-1"), Running(commit: "c0"));
        Assert.Equal("build-2", Builds(exported).Common);
    }

    [Fact]
    public void ADevFolderBuildByAnotherMagnetarTakesTheNewBuild()
    {
        var (exported, frozen) = Layout(source: "dev-folder");
        ClusterUpdatePreparationService.KeepFrozenBuilds(exported, frozen, Sdk("sdk-1"), Running(sdk: "sdk-0"));
        Assert.Equal("build-2", Builds(exported).Common);
    }

    [Fact]
    public void AHubPluginStillKeepsTheSelectedSnapshotsBuild()
    {
        var (exported, frozen) = Layout();
        ClusterUpdatePreparationService.KeepFrozenBuilds(exported, frozen, Sdk("sdk-1"), Running());
        Assert.Equal(("build-1", "build-1"), Builds(exported));
    }
}
