using System.Reflection;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Plugins;
using Xunit;

namespace Quasar.Tests;

// Ticket #1998: the DS saves bans made in game, from the Players page or by Discord into the runtime
// SpaceEngineers-Dedicated.cfg (MyDedicatedServerBase.BanClient -> ConfigDedicated.Save). Launch
// preparation used to replace that list with the profile's, so those bans were lost at the next start.
[Collection("Exact server creation")]
public sealed class ServerBanPreservationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quasar-bans-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previousRoot;
    private readonly List<IDisposable> _disposables = [];

    public ServerBanPreservationTests()
    {
        _previousRoot = _cache.GetValue(null);
        _cache.SetValue(null, _root);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();
        _cache.SetValue(null, _previousRoot);
        TestDirectories.Delete(_root);
    }

    [Fact]
    public async Task BansMadeOnTheServerSurviveRestartsAndUnbansStick()
    {
        var preparer = CreatePreparer();
        var definition = CreateDefinition("bans");
        var profile = new QuasarConfigProfile { Name = "Bans" };
        profile.RootSettings.Banned = [1];

        var config = (await Launch(preparer, definition, profile)).RuntimeConfigPath;
        Assert.Equal([1UL], ReadBans(config));

        // Ban from the Players page, by Discord or in game: the DS adds the player and saves its config.
        DsSavesBans(config, 1, 5);
        await Launch(preparer, definition, profile);
        Assert.Equal([1UL, 5UL], ReadBans(config));
        await Launch(preparer, definition, profile);
        Assert.Equal([1UL, 5UL], ReadBans(config));

        // Undo of players.ban sends UnbanPlayer: the DS removes the player and saves.
        DsSavesBans(config, 1);
        await Launch(preparer, definition, profile);
        Assert.Equal([1UL], ReadBans(config));

        // The profile still owns its own entries: removing one lifts it at the next start.
        profile.RootSettings.Banned = [2];
        await Launch(preparer, definition, profile);
        Assert.Equal([2UL], ReadBans(config));

        // A profile ban lifted only on the server returns at the next start; lift it in the profile.
        DsSavesBans(config);
        await Launch(preparer, definition, profile);
        Assert.Equal([2UL], ReadBans(config));
    }

    [Fact]
    public async Task FirstLaunchAfterTheFixKeepsBansAlreadyInTheRuntimeConfig()
    {
        var preparer = CreatePreparer();
        var definition = CreateDefinition("upgraded");
        var paths = DedicatedServerPathResolver.Resolve(definition);
        Directory.CreateDirectory(paths.DedicatedServerAppDataPath);
        var config = Path.Combine(paths.DedicatedServerAppDataPath, "SpaceEngineers-Dedicated.cfg");
        new XDocument(new XElement("MyConfigDedicated", new XElement("SessionSettings"), BansElement(9))).Save(config);

        var profile = new QuasarConfigProfile { Name = "Upgraded" };
        profile.RootSettings.Banned = [3];
        await Launch(preparer, definition, profile);
        Assert.Equal([3UL, 9UL], ReadBans(config));
    }

    [Fact]
    public async Task BansAreReadFromTheRuntimeConfigWhenTheServerHasASeparateSourceConfig()
    {
        var preparer = CreatePreparer();
        var definition = CreateDefinition("source-config");
        definition.ConfigFilePath = Path.Combine(_root, "source", "SpaceEngineers-Dedicated.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(definition.ConfigFilePath)!);
        new XDocument(new XElement("MyConfigDedicated", new XElement("SessionSettings"), BansElement(4))).Save(definition.ConfigFilePath);
        var profile = new QuasarConfigProfile { Name = "Source" };

        var config = (await Launch(preparer, definition, profile)).RuntimeConfigPath;
        Assert.Empty(ReadBans(config));
        DsSavesBans(config, 7);
        await Launch(preparer, definition, profile);
        Assert.Equal([7UL], ReadBans(config));
    }

    [Fact]
    public void MergeKeepsServerBansAndDropsRemovedProfileBans() =>
        Assert.Equal(
            [1UL, 3UL, 5UL],
            DedicatedServerRuntimePreparer.MergeBans(profileBans: [1, 3, 3], lastProfileBans: [1, 2], serverBans: [1, 2, 5, 0]));

    private DedicatedServerRuntimePreparer CreatePreparer()
    {
        var devFolders = new QuasarDevFolderCatalog(NullLogger<QuasarDevFolderCatalog>.Instance);
        var profiles = Track(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        var consent = Track(new DataHandlingConsentCatalog(NullLogger<DataHandlingConsentCatalog>.Instance));
        var credentials = Track(new GitHubUpdateCredentialsCatalog(NullLogger<GitHubUpdateCredentialsCatalog>.Instance, new EphemeralDataProtectionProvider(), _ => null));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:Plugins:SafeMode"] = "true" }).Build();
        var uiPlugins = QuasarUiPluginCatalog.Create(configuration, new HostingEnvironment { ContentRootPath = _root });
        var catalog = new QuasarPluginCatalogService(NullLogger<QuasarPluginCatalogService>.Instance, new NoNetwork(), devFolders);
        return new DedicatedServerRuntimePreparer(NullLogger<DedicatedServerRuntimePreparer>.Instance,
            new WebServiceOptions(), consent, profiles, catalog, devFolders, uiPlugins, credentials);
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static DedicatedServerDefinition CreateDefinition(string name)
    {
        var definition = new DedicatedServerDefinition { UniqueName = name, WorldSaveName = "World" };
        Directory.CreateDirectory(definition.GetWorldSavePath());
        File.WriteAllText(Path.Combine(definition.GetWorldSavePath(), "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");
        return definition;
    }

    private Task<PreparedDedicatedServerLaunch> Launch(DedicatedServerRuntimePreparer preparer, DedicatedServerDefinition definition, QuasarConfigProfile profile) =>
        preparer.PrepareAsync(definition, Path.Combine(_root, "DS64"), MagnetarLaunchArgumentStyle.Current, profileOverride: profile);

    // Mirrors what the DS leaves behind after BanClient: its own serializer rewrites the whole file.
    private static void DsSavesBans(string config, params ulong[] bans)
    {
        var document = XDocument.Load(config);
        document.Root!.Element("Banned")!.ReplaceWith(BansElement(bans));
        document.Save(config);
    }

    private static XElement BansElement(params ulong[] bans) =>
        new("Banned", bans.Select(id => new XElement("unsignedLong", id)));

    private static List<ulong> ReadBans(string config) =>
        XDocument.Load(config).Root!.Element("Banned")!.Elements().Select(element => ulong.Parse(element.Value)).ToList();

    private sealed class NoNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("This test must not access the network.");
    }
}
