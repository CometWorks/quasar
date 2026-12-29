using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Plugins;
using Xunit;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class PluginHubTests : IDisposable
{
    private const string MagnetarHubUrl =
        "https://github.com/CometWorks/magnetar-hub/archive/refs/heads/main.zip";
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "quasar-plugin-hubs-" + Guid.NewGuid().ToString("N")
    );
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField(
        "_cachedQuasarDirectory",
        BindingFlags.NonPublic | BindingFlags.Static
    )!;
    private readonly object? _previousRoot;
    private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes =
        new();
    private readonly List<HttpRequestMessage> _requests = [];

    public PluginHubTests()
    {
        _previousRoot = _cache.GetValue(null);
        _cache.SetValue(null, _root);
        Directory.CreateDirectory(_root);
        _routes[MagnetarHubUrl] = _ =>
            Zip(
                "magnetar-hub-main",
                ("Plugins/Essentials.xml", Manifest("essentials", "CometWorks/essentials")),
                ("Plugins/LinuxCompat.xml", Manifest("linux-compat", "CometWorks/linux-compat")),
                ("SamplePlugin.xml", Manifest("sample", "CometWorks/sample"))
            );
    }

    [Fact]
    public async Task CatalogListsEveryHubAndNamesTheHubsOfADuplicateId()
    {
        string folder = LocalHub(
            ("Worlds/Octahedron.xml", Manifest("octahedron", "CometWorks/octahedron")),
            ("Essentials.xml", Manifest("essentials", "Someone/essentials-fork")),
            ("NotAPlugin.xml", "<Project />")
        );
        _routes["https://github.com/Owner/private-hub/archive/refs/heads/dev.zip"] = _ =>
            Zip("private-hub-dev", ("Custom.xml", Manifest("custom", "Owner/custom")));
        var hubs = new List<QuasarPluginHub>
        {
            new()
            {
                Name = "Private",
                Repo = "Owner/private-hub",
                Branch = "dev",
            },
            new() { Name = "Local", Folder = folder },
        };
        var catalog = CreateCatalog(() => hubs);

        await catalog.RefreshAsync();

        var entries = catalog.GetHubEntries().ToDictionary(entry => entry.PluginId);
        Assert.Equal(["custom", "essentials", "linux-compat", "octahedron"], entries.Keys.Order());
        Assert.Equal("Private", entries["custom"].HubName);
        Assert.Equal("Owner/private-hub", entries["custom"].ManifestRepo);
        Assert.Equal("Custom.xml", entries["custom"].ManifestFile);
        Assert.Equal("Local", entries["octahedron"].HubName);
        Assert.Equal("Worlds/Octahedron.xml", entries["octahedron"].ManifestFile);
        // Magnetar Hub is read first and keeps the entry, but the conflict is reported, not resolved.
        Assert.Equal("CometWorks/essentials", entries["essentials"].SourceRepo);
        Assert.Equal(["Magnetar Hub", "Local"], entries["essentials"].ConflictingHubs);
        Assert.Empty(entries["custom"].ConflictingHubs);
        Assert.Equal(string.Empty, catalog.LastError);

        hubs.RemoveAt(1);
        entries = catalog.GetHubEntries().ToDictionary(entry => entry.PluginId);
        Assert.False(entries.ContainsKey("octahedron"));
        Assert.Empty(entries["essentials"].ConflictingHubs);
    }

    [Fact]
    public async Task UnreachableHubKeepsItsCachedPluginsAndTheOthersRefresh()
    {
        string cachePath = Path.Combine(_root, "catalog.json");
        bool online = true;
        _routes["https://github.com/Owner/hub/archive/refs/heads/main.zip"] = _ =>
            online
                ? Zip("hub-main", ("Custom.xml", Manifest("custom", "Owner/custom")))
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        QuasarPluginHub[] hubs =
        [
            new()
            {
                Name = "Owner hub",
                Repo = "Owner/hub",
                Branch = "main",
            },
        ];
        await CreateCatalog(() => hubs, cachePath).RefreshAsync();

        online = false;
        var catalog = CreateCatalog(() => hubs, cachePath);
        await catalog.RefreshAsync();

        var custom = Assert.Single(catalog.GetHubEntries(), entry => entry.PluginId == "custom");
        Assert.Contains("Owner hub", custom.HubError);
        Assert.Empty(
            Assert.Single(catalog.GetHubEntries(), entry => entry.PluginId == "essentials").HubError
        );
        var status = Assert.Single(catalog.GetHubStatuses(), item => !item.IsDefault);
        Assert.Equal(1, status.PluginCount);
        Assert.NotEmpty(status.Error);
        Assert.Contains("Owner hub", catalog.LastError);
    }

    [Fact]
    public async Task PrivateHubDownloadsThroughTheApiWithTheTokenAndMagnetarHubStaysAnonymous()
    {
        _routes["https://api.github.com/repos/Owner/private/zipball/main"] = request =>
        {
            Assert.Equal("Bearer secret", request.Headers.Authorization?.ToString());
            return Zip(
                "Owner-private-0123abc",
                ("Plugins/Custom.xml", Manifest("custom", "Owner/custom"))
            );
        };
        var catalog = CreateCatalog(
            () =>
                [
                    new()
                    {
                        Name = "Private",
                        Repo = "Owner/private",
                        Branch = "main",
                    },
                ],
            token: "secret"
        );

        await catalog.RefreshAsync();

        Assert.Equal(
            "Plugins/Custom.xml",
            Assert.Single(catalog.GetHubEntries(), entry => entry.PluginId == "custom").ManifestFile
        );
        Assert.Null(
            Assert
                .Single(_requests, request => request.RequestUri!.ToString() == MagnetarHubUrl)
                .Headers.Authorization
        );
    }

    [Fact]
    public async Task HubRegistryRejectsDuplicatesAndInvalidSources()
    {
        var registry = new QuasarPluginHubCatalog(NullLogger<QuasarPluginHubCatalog>.Instance);
        await registry.AddAsync(new() { Repo = " Owner/hub/ " });
        var hub = Assert.Single(registry.GetHubs());
        Assert.Equal(("Owner/hub", "main", "Owner/hub"), (hub.Repo, hub.Branch, hub.Name));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.AddAsync(new() { Repo = "owner/HUB", Branch = "dev" })
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.AddAsync(new() { Repo = "CometWorks/magnetar-hub" })
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.AddAsync(new() { Repo = "not a repo" })
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.AddAsync(new() { Repo = "Other/hub", Name = "Magnetar Hub" })
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.AddAsync(new() { Folder = "relative/hub" })
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.AddAsync(new() { Folder = Path.Combine(_root, "missing") })
        );

        string folder = LocalHub();
        await registry.AddAsync(new() { Folder = folder + "/" });
        Assert.Equal(
            folder,
            new QuasarPluginHubCatalog(NullLogger<QuasarPluginHubCatalog>.Instance)
                .GetHubs()[1]
                .Folder
        );

        await registry.RemoveAsync("OWNER/hub");
        Assert.Equal(folder, Assert.Single(registry.GetHubs()).Key);
    }

    [Fact]
    public async Task PreparerWritesEveryHubAndSelectsTheirPluginsById()
    {
        string folder = LocalHub(
            ("Octahedron.xml", Manifest("octahedron", "CometWorks/octahedron"))
        );
        _routes["https://github.com/Owner/hub/archive/refs/heads/main.zip"] = _ =>
            Zip("hub-main", ("Custom.xml", Manifest("custom", "Owner/custom")));
        var registry = new QuasarPluginHubCatalog(NullLogger<QuasarPluginHubCatalog>.Instance);
        await registry.AddAsync(new() { Name = "Owner hub", Repo = "Owner/hub" });
        await registry.AddAsync(new() { Name = "Worlds", Folder = folder });
        var (preparer, catalog) = CreatePreparer(registry.GetHubs);
        await catalog.RefreshAsync();
        var profile = new QuasarConfigProfile
        {
            Plugins =
            [
                new() { PluginId = "custom" },
                new() { PluginId = "octahedron" },
                new() { PluginId = "essentials" },
            ],
        };

        var prepared = await PrepareAsync(preparer, profile);

        var sources = XDocument
            .Load(Path.Combine(prepared.MagnetarAppDataPath, "Sources/sources.xml"))
            .Root!;
        var local = Assert.Single(sources.Element("LocalHubSources")!.Elements("LocalHub"));
        Assert.Equal(
            ("Worlds", folder, "true"),
            (
                local.Element("Name")?.Value,
                local.Element("Folder")?.Value,
                local.Element("Enabled")?.Value
            )
        );
        Assert.Equal(
            ["CometWorks/magnetar-hub", "Owner/hub"],
            sources
                .Element("RemoteHubSources")!
                .Elements("RemoteHub")
                .Select(hub => hub.Element("Repo")!.Value)
        );
        // Only Magnetar Hub plugins keep their per-manifest source; a registered hub is always a source.
        Assert.Equal(
            ["Plugins/Essentials.xml"],
            sources
                .Element("RemotePluginSources")!
                .Elements("RemotePlugin")
                .Select(plugin => plugin.Element("File")!.Value)
        );
        var current = XDocument
            .Load(Path.Combine(prepared.MagnetarAppDataPath, "Profiles/Current.xml"))
            .Root!;
        Assert.Equal(
            ["custom", "essentials", "octahedron"],
            current
                .Element("GitHub")!
                .Elements("GitHubPluginConfig")
                .Select(plugin => plugin.Element("Id")!.Value)
                .Order()
        );
        Assert.Empty(prepared.UnresolvedPluginIds ?? []);
    }

    [Fact]
    public async Task PreparerRefusesAPluginTwoHubsListAndReportsUnlistedOnes()
    {
        string folder = LocalHub(
            ("Essentials.xml", Manifest("essentials", "Someone/essentials-fork"))
        );
        var (preparer, catalog) = CreatePreparer(() => [new() { Name = "Forks", Folder = folder }]);
        await catalog.RefreshAsync();

        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PrepareAsync(
                preparer,
                new QuasarConfigProfile { Plugins = [new() { PluginId = "essentials" }] }
            )
        );
        Assert.Contains("essentials (Magnetar Hub, Forks)", conflict.Message);

        var prepared = await PrepareAsync(
            preparer,
            new QuasarConfigProfile { Plugins = [new() { PluginId = "unknown" }] }
        );
        Assert.Equal(["unknown"], prepared.UnresolvedPluginIds);
    }

    [Fact]
    public async Task PreparerRefusesACoreCompatibilityPluginAnotherHubAlsoLists()
    {
        string folder = LocalHub(
            ("LinuxCompat.xml", Manifest("linux-compat", "Someone/linux-compat"))
        );
        var (preparer, catalog) = CreatePreparer(() => [new() { Name = "Forks", Folder = folder }]);
        await catalog.RefreshAsync();

        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PrepareAsync(preparer, new QuasarConfigProfile())
        );
        Assert.Contains("linux-compat (Magnetar Hub, Forks)", conflict.Message);
    }

    [Fact]
    public async Task PreparerStagesASelectedPrebuiltPluginIntoLocalByItsId()
    {
        string example = Prebuilt("example", "built", Sha256("built"),
            ("Example.Dependency.dll", "dependency"), ("runtimes/native.so", "native"));
        Prebuilt("unselected", "other", Sha256("other"));
        var (preparer, catalog) = CreatePreparer(() => []);
        await catalog.RefreshAsync();
        var entry = Assert.Single(catalog.GetEntries(), entry => entry.PluginId == "example");
        Assert.Equal(("Example plugin", QuasarPrebuiltPlugin.FileName), (entry.FriendlyName, entry.HubName));
        var profile = new QuasarConfigProfile
        {
            Plugins = [new() { PluginId = "example" }, new() { PluginId = "essentials" }],
        };

        var prepared = await PrepareAsync(preparer, profile);

        string magnetar = prepared.MagnetarAppDataPath;
        string local = Path.Combine(magnetar, "Local");
        Assert.Equal("built", File.ReadAllText(Path.Combine(local, "example/example.dll")));
        Assert.Equal("dependency", File.ReadAllText(Path.Combine(local, "example/Example.Dependency.dll")));
        Assert.Equal("native", File.ReadAllText(Path.Combine(local, "example/runtimes/native.so")));
        Assert.True(File.Exists(Path.Combine(local, "example/example.xml")));
        Assert.False(Directory.Exists(Path.Combine(local, "unselected")));
        var staged = Assert.Single(QuasarPrebuiltPlugin.ReadStaged(magnetar));
        Assert.Equal("example", staged.Key);
        Assert.Equal(["Example.Dependency.dll", "example.dll", "example.xml", "runtimes/native.so"], staged.Value.Keys);
        Assert.Equal(Sha256("built"), staged.Value["example.dll"]);
        var current = XDocument
            .Load(Path.Combine(magnetar, "Profiles/Current.xml"))
            .Root!;
        Assert.Contains("example", current.Element("Local")!.Elements().Select(item => item.Value));
        // Magnetar finds it in Local/, so it is no GitHub plugin and needs no source.
        Assert.Equal(["essentials"], GitHubIds(current));
        Assert.Empty(prepared.UnresolvedPluginIds ?? []);

        // Staging again replaces the copy with the folder as listed now.
        File.Delete(Path.Combine(example, "Example.Dependency.dll"));
        ListPrebuilt();
        await PrepareAsync(preparer, profile);
        Assert.False(File.Exists(Path.Combine(local, "example/Example.Dependency.dll")));
        var logger = new RecordingLogger();
        Assert.Equal(
            ["example"],
            await QuasarPrebuiltPlugin.StageSelectedAsync(catalog.GetPrebuiltPlugins(), new HashSet<string> { "example" },
                new HashSet<string>(), magnetar, logger, default)
        );
        Assert.Contains($"Staged prebuilt plugin example from {example}: 3 files, example.dll SHA-256 {Sha256("built")}.", logger.Messages);
        // A dev folder with the same id overrides it, and its copy is removed.
        Assert.Empty(
            await QuasarPrebuiltPlugin.StageSelectedAsync(catalog.GetPrebuiltPlugins(), new HashSet<string> { "example" },
                new HashSet<string> { "example" }, magnetar, logger, default)
        );
        Assert.False(Directory.Exists(Path.Combine(local, "example")));
        Assert.Empty(QuasarPrebuiltPlugin.ReadStaged(magnetar));
    }

    // Magnetar prefers a Local/ copy to the hub build of the same id, so no copy may outlive its listing.
    [Fact]
    public async Task PreparerRemovesTheCopiesOfPrebuiltPluginsItNoLongerStages()
    {
        Prebuilt("example", "built", Sha256("built"));
        var (preparer, _) = CreatePreparer(() => []);
        var profile = new QuasarConfigProfile { Plugins = [new() { PluginId = "example" }] };
        string magnetar = (await PrepareAsync(preparer, profile)).MagnetarAppDataPath;
        string local = Path.Combine(magnetar, "Local");
        Assert.True(File.Exists(Path.Combine(local, "example/example.dll")));

        File.Delete(Path.Combine(_root, QuasarPrebuiltPlugin.FileName));
        var prepared = await PrepareAsync(preparer, profile);

        Assert.False(Directory.Exists(Path.Combine(local, "example")));
        Assert.Empty(QuasarPrebuiltPlugin.ReadStaged(magnetar));
        Assert.Equal(["example"], GitHubIds(XDocument.Load(Path.Combine(magnetar, "Profiles/Current.xml")).Root!));
        Assert.Equal(["example"], prepared.UnresolvedPluginIds!);

        // A record Quasar can't read leaves it unable to tell its copies apart, so it prepares nothing.
        File.WriteAllText(Path.Combine(magnetar, QuasarPrebuiltPlugin.StagedFileName), """{"../example":{}}""");
        var malformed = await Assert.ThrowsAsync<InvalidDataException>(() => PrepareAsync(preparer, profile));
        Assert.Contains("is malformed", malformed.Message);
        File.WriteAllText(Path.Combine(magnetar, QuasarPrebuiltPlugin.StagedFileName), "{");
        await Assert.ThrowsAsync<InvalidDataException>(() => PrepareAsync(preparer, profile));
    }

    [Fact]
    public void PrebuiltPluginListRefusesUnusableEntries()
    {
        string example = Path.Combine(_root, "example");
        WritePrebuiltList(new { folder = example + "/", files = Listed("example", ("lib/Dependency.dll", Sha256("lib"))) });
        var plugin = Assert.Single(QuasarPrebuiltPlugin.Load());
        Assert.Equal(("example", example, Sha256("built")), (plugin.Id, plugin.Folder, plugin.AssemblySha256));
        Assert.Equal(["example.dll", "example.xml", "lib/Dependency.dll"], plugin.Files.Keys);

        void Refused(object? entry, string problem)
        {
            WritePrebuiltList(new { folder = example, files = Listed("example") }, entry);
            var refused = Assert.Throws<InvalidDataException>(QuasarPrebuiltPlugin.Load);
            Assert.Contains("entry 2", refused.Message);
            Assert.Contains(problem, refused.Message);
        }
        object Entry(string id, Dictionary<string, string>? files = null) =>
            new { folder = Path.Combine(_root, "other", id), files = files ?? Listed(id) };

        Refused(null, "needs an absolute folder path");
        Refused(new { folder = "relative/tool", files = Listed("tool") }, "needs an absolute folder path");
        Refused(Entry("EXAMPLE"), "repeats a plugin id");
        foreach (string id in new[] { "bad name", "-tool", "tool.", "...", "CON", "nul.txt", "Com1", "Tool.DLL", "linux-compat", "Quasar.Agent", "cluster-node" })
            Refused(Entry(id), "no usable plugin id");
        Refused(Entry("tool", new()), "has no file list");
        Refused(new { folder = Path.Combine(_root, "tool") }, "has no file list");
        Refused(Entry("tool", new() { ["tool.dll"] = Sha256("built") }), "must list tool.dll and tool.xml");
        foreach (string path in new[] { "../tool.dll", "lib\\tool.dll", "lib//tool.dll", "./tool.dll", "lib/tool.dll.", "C:tool.dll" })
            Refused(Entry("tool", Listed("tool", (path, Sha256("x")))), "which is no relative path inside the folder");
        Refused(Entry("tool", Listed("tool", ("lib/x.dll", Sha256("x").ToUpperInvariant()))), "without a SHA-256");
        // Magnetar would load these as plugins, or export the provenance file in place of its own.
        foreach (string path in new[] { "plugin.dll", "lib/Plugin.dll", "lib/lib.dll", "source-metadata.xml" })
            Refused(Entry("tool", Listed("tool", (path, Sha256("x")))), "which Magnetar would load or export");
        Refused(Entry("tool", Listed("tool", ("Lib.dll", Sha256("x")), ("lib.dll", Sha256("x")))), "in different case");

        File.WriteAllText(Path.Combine(_root, QuasarPrebuiltPlugin.FileName), "[{");
        Assert.Contains("can't be read", Assert.Throws<InvalidDataException>(QuasarPrebuiltPlugin.Load).Message);
    }

    [Fact]
    public async Task PreparerRefusesAPrebuiltPluginThatDoesNotMatchItsListOrThatAHubLists()
    {
        var (preparer, catalog) = CreatePreparer(() => []);
        var profile = new QuasarConfigProfile { Plugins = [new() { PluginId = "example" }] };
        async Task<string> Refused() => (await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAsync(preparer, profile))).Message;

        const string pinRule = "needs a manifest that pins its assembly in one AssemblySha256";
        string folder = Prebuilt("example", "built", pin: null);
        Assert.Contains(pinRule, await Refused());
        Prebuilt("example", "built", Sha256("other"));
        Assert.Contains($"the SHA-256 of example.dll that {QuasarPrebuiltPlugin.FileName} lists ({Sha256("built")})", await Refused());
        // Magnetar refuses the first three too; the bundle rule takes the pin only in lowercase.
        foreach (string manifest in new[]
                 {
                     $"<AssemblySha256>{Sha256("built")}</AssemblySha256><RepoId>example</RepoId>",
                     $"<AssemblySha256>{Sha256("built")}</AssemblySha256><Commit>{new string('a', 40)}</Commit>",
                     $"<AssemblySha256>{Sha256("built")}</AssemblySha256><assemblySha256>{Sha256("built")}</assemblySha256>",
                     $"<AssemblySha256>{Sha256("built").ToUpperInvariant()}</AssemblySha256>",
                 })
        {
            File.WriteAllText(Path.Combine(folder, "example.xml"),
                $"<PluginData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:type=\"GitHubPlugin\"><Id>example</Id>{manifest}</PluginData>");
            ListPrebuilt();
            Assert.Contains(pinRule, await Refused());
        }

        Prebuilt("example", "built", Sha256("built"));
        File.WriteAllText(Path.Combine(folder, "example.dll"), "rebuilt");
        Assert.Contains($"has a file example.dll with SHA-256 {Sha256("rebuilt")}, but {QuasarPrebuiltPlugin.FileName} pins {Sha256("built")}",
            await Refused());
        // The copy that failed the check is gone again.
        Assert.Equal([folder], Directory.GetDirectories(_root, "example", SearchOption.AllDirectories));

        Prebuilt("example", "built", Sha256("built"));
        File.WriteAllText(Path.Combine(folder, "extra.dll"), "extra");
        Assert.Contains("Not listed: extra.dll", await Refused());
        ListPrebuilt();
        File.Delete(Path.Combine(folder, "extra.dll"));
        Assert.Contains("Missing from", await Refused());

        if (!OperatingSystem.IsWindows())
        {
            Prebuilt("example", "built", Sha256("built"));
            File.CreateSymbolicLink(Path.Combine(folder, "linked.dll"), Path.Combine(folder, "example.dll"));
            ListPrebuilt();
            Assert.Contains("has a symbolic link", await Refused());
            File.Delete(Path.Combine(folder, "linked.dll"));
        }

        Prebuilt("example", "built", Sha256("built"));
        string hub = LocalHub(("Example.xml", Manifest("example", "Owner/example")));
        (preparer, catalog) = CreatePreparer(() => [new() { Name = "Sources", Folder = hub }]);
        await catalog.RefreshAsync();
        Assert.Equal(
            ["Sources", QuasarPrebuiltPlugin.FileName],
            Assert.Single(catalog.GetEntries(), entry => entry.PluginId == "example").ConflictingHubs
        );
        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAsync(preparer, profile));
        Assert.Contains($"example (Sources, {QuasarPrebuiltPlugin.FileName})", conflict.Message);
    }

    [Fact]
    public async Task AnUnusablePrebuiltPluginListStopsPreparationAndListsNothing()
    {
        Prebuilt("example", "built", Sha256("built"));
        File.AppendAllText(Path.Combine(_root, QuasarPrebuiltPlugin.FileName), "]");
        var (preparer, catalog) = CreatePreparer(() => []);
        await catalog.RefreshAsync();

        Assert.DoesNotContain(catalog.GetEntries(), entry => entry.PluginId == "example");
        await Assert.ThrowsAsync<InvalidDataException>(() => PrepareAsync(preparer, new QuasarConfigProfile()));
    }

    [Fact]
    public void ClusterExportMustMatchThePrebuiltPluginsQuasarStaged()
    {
        string config = Path.Combine(_root, "config"), exported = Path.Combine(_root, "exported");
        string bundle = Path.Combine(exported, "CommonPlugins", "example");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(Path.Combine(bundle, "lib"));
        File.WriteAllText(Path.Combine(config, QuasarPrebuiltPlugin.StagedFileName), System.Text.Json.JsonSerializer.Serialize(
            new { example = Listed("example", ("lib/Dependency.dll", Sha256("dependency"))) }));
        // Magnetar rewrites the manifest and adds source-metadata.xml; every other file is the staged one.
        foreach (var (path, content) in new[] { ("example.dll", "built"), ("example.xml", "exported"),
                     ("source-metadata.xml", "exported"), ("lib/Dependency.dll", "dependency") })
            File.WriteAllText(Path.Combine(bundle, path), content);
        static string Plugin(string id, string source, string sha256) =>
            $$"""{"id":"{{id}}","source":"{{source}}","assemblySha256":"{{sha256}}"}""";
        void Exported(params string[] plugins) =>
            File.WriteAllText(Path.Combine(exported, "preparation.json"), "{\"plugins\":[" + string.Join(",", plugins) + "]}");
        string Refused() => Assert.Throws<InvalidDataException>(() => ClusterSetupService.RequireStagedPrebuilts(exported, config)).Message;

        Exported(Plugin("example", "prebuilt", Sha256("built")), Plugin("essentials", "github", Sha256("hub")));
        ClusterSetupService.RequireStagedPrebuilts(exported, config);

        // Another build, a local plugin Quasar did not stage, and a staged plugin exported some other way.
        foreach (string[] plugins in new[]
                 {
                     new[] { Plugin("example", "prebuilt", Sha256("rebuilt")) },
                     [Plugin("example", "prebuilt", Sha256("built")), Plugin("nested", "prebuilt", Sha256("nested"))],
                     [Plugin("example", "local-metadata", Sha256("built"))],
                 })
        {
            Exported(plugins);
            Assert.Contains("does not match the prebuilt plugins Quasar staged", Refused());
        }

        // Magnetar loads the plugin before it copies the folder, so a file changed in between must not ship.
        Exported(Plugin("example", "prebuilt", Sha256("built")));
        File.WriteAllText(Path.Combine(bundle, "lib/Dependency.dll"), "changed");
        Assert.Contains("example (its exported files differ from the ones staged)", Refused());
        File.WriteAllText(Path.Combine(bundle, "lib/Dependency.dll"), "dependency");
        File.WriteAllText(Path.Combine(bundle, "lib/Added.dll"), "added");
        Assert.Contains("example (its exported files differ from the ones staged)", Refused());
    }

    [Fact]
    public void ContentMonitorReportsAPrebuiltPluginByItsAssemblyPin()
    {
        var item = ClusterContentMonitor.ObservePlugin(
            new ClusterPluginPin("example", "Example", "", "", Sha256("built")),
            null,
            null,
            null,
            DateTimeOffset.UtcNow
        );

        Assert.Equal("sha256:" + Sha256("built"), item.PinnedVersion);
        Assert.Null(item.LatestVersion);
        Assert.False(item.HasUpdate);
        Assert.Null(item.Error);
        Assert.StartsWith("Prebuilt plugin", item.Note);
    }

    [Fact]
    public void ContentMonitorReportsConflictsAndUnreachableHubsInsteadOfAVersion()
    {
        var pin = new ClusterPluginPin("custom", "Custom", "Owner/custom", new('a', 40));
        var entry = new QuasarPluginCatalogEntry
        {
            PluginId = "custom",
            SourceRepo = "Owner/custom",
            SourceCommit = new('b', 40),
            HubName = "Owner hub",
        };
        var prior = new ClusterContentItem(
            "plugin",
            "custom",
            "Custom",
            pin.Commit,
            null,
            new string('c', 40),
            DateTimeOffset.UnixEpoch,
            null,
            null
        );

        entry.HubError = "Owner hub: 503";
        var offline = ClusterContentMonitor.ObservePlugin(
            pin,
            entry,
            prior,
            null,
            DateTimeOffset.UtcNow
        );
        Assert.Contains("Owner hub", offline.Error);
        Assert.Equal(prior.LatestVersion, offline.LatestVersion);

        entry.HubError = string.Empty;
        entry.ConflictingHubs = ["Owner hub", "Forks"];
        Assert.Contains(
            "Owner hub, Forks",
            ClusterContentMonitor.ObservePlugin(pin, entry, null, null, DateTimeOffset.UtcNow).Error
        );
    }

    private QuasarPluginCatalogService CreateCatalog(
        Func<IReadOnlyList<QuasarPluginHub>> hubs,
        string? cachePath = null,
        string? token = null
    ) =>
        new(
            NullLogger<QuasarPluginCatalogService>.Instance,
            new Factory(new Handler(Send)),
            new QuasarDevFolderCatalog(NullLogger<QuasarDevFolderCatalog>.Instance),
            cachePath ?? Path.Combine(_root, "catalog-" + Guid.NewGuid().ToString("N") + ".json"),
            hubs,
            () => token
        );

    private (
        DedicatedServerRuntimePreparer Preparer,
        QuasarPluginCatalogService Catalog
    ) CreatePreparer(Func<IReadOnlyList<QuasarPluginHub>> hubs)
    {
        var devFolders = new QuasarDevFolderCatalog(NullLogger<QuasarDevFolderCatalog>.Instance);
        var profiles = new QuasarConfigProfileCatalog(
            NullLogger<QuasarConfigProfileCatalog>.Instance
        );
        var consent = new DataHandlingConsentCatalog(
            NullLogger<DataHandlingConsentCatalog>.Instance
        );
        var credentials = new GitHubUpdateCredentialsCatalog(
            NullLogger<GitHubUpdateCredentialsCatalog>.Instance,
            new EphemeralDataProtectionProvider()
        );
        _disposables.AddRange([profiles, consent, credentials]);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["Quasar:Plugins:SafeMode"] = "true" }
            )
            .Build();
        var uiPlugins = QuasarUiPluginCatalog.Create(
            configuration,
            new HostingEnvironment { ContentRootPath = _root }
        );
        var catalog = new QuasarPluginCatalogService(
            NullLogger<QuasarPluginCatalogService>.Instance,
            new Factory(new Handler(Send)),
            devFolders,
            Path.Combine(_root, "catalog.json"),
            hubs
        );
        return (
            new DedicatedServerRuntimePreparer(
                NullLogger<DedicatedServerRuntimePreparer>.Instance,
                new WebServiceOptions(),
                consent,
                profiles,
                catalog,
                devFolders,
                uiPlugins,
                credentials
            ),
            catalog
        );
    }

    private readonly List<IDisposable> _disposables = [];

    private async Task<PreparedDedicatedServerLaunch> PrepareAsync(
        DedicatedServerRuntimePreparer preparer,
        QuasarConfigProfile profile
    )
    {
        var definition = new DedicatedServerDefinition
        {
            UniqueName = "hub-test",
            WorldSaveName = "World",
        };
        Directory.CreateDirectory(definition.GetWorldSavePath());
        File.WriteAllText(
            Path.Combine(definition.GetWorldSavePath(), "Sandbox.sbc"),
            "<MyObjectBuilder_Checkpoint />"
        );
        return await preparer.PrepareAsync(
            definition,
            Path.Combine(_root, "DedicatedServer64"),
            MagnetarLaunchArgumentStyle.Current,
            profileOverride: profile
        );
    }

    private HttpResponseMessage Send(HttpRequestMessage request)
    {
        _requests.Add(request);
        return _routes.TryGetValue(request.RequestUri!.ToString(), out var route)
            ? route(request)
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private string LocalHub(params (string Path, string Content)[] files)
    {
        string folder = Path.Combine(_root, "hub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        foreach (var (path, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, path))!);
            File.WriteAllText(Path.Combine(folder, path), content);
        }
        return folder;
    }

    // Writes prebuilt/<id>/ with <id>.dll, a manifest that pins `pin` (null: no pin) and the other files, then
    // lists every folder in prebuilt/ in prebuilt-plugins.json with the files it holds now.
    private string Prebuilt(string id, string dll, string? pin, params (string Path, string Content)[] files)
    {
        string folder = Path.Combine(_root, "prebuilt", id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, id + ".dll"), dll);
        File.WriteAllText(
            Path.Combine(folder, id + ".xml"),
            $"<PluginData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:type=\"GitHubPlugin\"><Id>{id}</Id>"
                + $"<FriendlyName>Example plugin</FriendlyName>{(pin is null ? "" : $"<AssemblySha256>{pin}</AssemblySha256>")}</PluginData>"
        );
        foreach (var (path, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, path))!);
            File.WriteAllText(Path.Combine(folder, path), content);
        }
        ListPrebuilt();
        return folder;
    }

    private void ListPrebuilt() =>
        WritePrebuiltList([.. Directory.GetDirectories(Path.Combine(_root, "prebuilt")).Order(StringComparer.Ordinal)
            .Select(folder => new
            {
                folder,
                files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(
                    file => Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/'),
                    file => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))),
            })]);

    private void WritePrebuiltList(params object?[] entries) =>
        File.WriteAllText(Path.Combine(_root, QuasarPrebuiltPlugin.FileName), System.Text.Json.JsonSerializer.Serialize(entries));

    private static Dictionary<string, string> Listed(string id, params (string Path, string Sha256)[] files) =>
        new[] { (id + ".dll", Sha256("built")), (id + ".xml", Sha256("manifest")) }.Concat(files)
            .ToDictionary(file => file.Item1, file => file.Item2);

    private static string[] GitHubIds(XElement profile) =>
        [.. profile.Element("GitHub")!.Elements("GitHubPluginConfig").Select(plugin => plugin.Element("Id")!.Value)];

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private static string Sha256(string content) =>
        Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))
        );

    private static string Manifest(string id, string repo) =>
        $"<PluginData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:type=\"GitHubPlugin\"><Id>{id}</Id><FriendlyName>{id}</FriendlyName>"
        + $"<RepoId>{repo}</RepoId><Commit>{new string('a', 40)}</Commit></PluginData>";

    private static HttpResponseMessage Zip(string top, params (string Path, string Content)[] files)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            foreach (var (path, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(top + "/" + path).Open());
                writer.Write(content);
            }
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes.ToArray()),
        };
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        ) => Task.FromResult(send(request));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();
        _cache.SetValue(null, _previousRoot);
        TestDirectory.Delete(_root);
    }
}
