using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Quasar.Plugin.Abstractions.Manifests;
using Quasar.Models;
using Quasar.Services.Plugins;

namespace Quasar.Services;

public sealed class DedicatedServerRuntimePreparer
{
    private static readonly Regex IgnoreLastSessionPattern = new(@"(?<!\S)-ignorelastsession(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ConsolePattern = new(@"(?<!\S)-console(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex NoConsolePattern = new(@"(?<!\S)-noconsole(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PathOptionPattern = new(@"(?<!\S)-path(?!\S)(?:\s+(?:""(?:""""|\\.|[^""])*""|\S+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ConfigOptionPattern = new(@"(?<!\S)-config(?!\S)(?:\s+(?:""(?:""""|\\.|[^""])*""|\S+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Ds64OptionPattern = new(@"(?<!\S)-ds64(?!\S)(?:\s+(?:""(?:""""|\\.|[^""])*""|\S+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex NoSplashPattern = new(@"(?<!\S)-nosplash(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DaemonPattern = new(@"(?<!\S)-daemon(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex NoImplicitModPattern = new(@"(?<!\S)-noimplicitmod(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // The server definition owns the log retention limits; a repeated value would stop Magnetar.
    private static readonly Regex LogRetentionOptionPattern = new(@"(?<!\S)-logmax(?:agedays|sizemb)(?:[=:]\S*|(?!\S)(?:\s+(?!-)\S+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // Quasar owns the consent choice, so every user-supplied form is stripped: the
    // value-taking -consent <accept|deny|withdraw> (the value is only consumed when it
    // does not look like another option) plus the legacy bare -consent, -noconsent and
    // -withdraw-consent flags.
    private static readonly Regex ConsentOptionPattern = new(@"(?<!\S)-consent(?!\S)(?:\s+(?!-)(?:""(?:""""|\\.|[^""])*""|\S+))?|(?<!\S)-(?:noconsent|withdraw-consent)(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // Magnetar no longer takes the GitHub token on the command line (it reads
    // PULSAR_GITHUB_TOKEN from the environment, which the supervisor sets). This pattern
    // stays permanently so a token pasted into LaunchArguments never reaches a command
    // line, where /proc/<pid>/cmdline would expose it to every local user.
    private static readonly Regex GitHubTokenOptionPattern = new(@"(?<!\S)-github-token(?!\S)(?:\s+(?:""(?:""""|\\.|[^""])*""|\S+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // Magnetar also takes the Steam game server login token as -loginToken, but Quasar passes it only through
    // MAGNETAR_STEAM_LOGIN_TOKEN (the server's GSLT setting). A token typed into LaunchArguments is stripped, so it
    // never reaches /proc/<pid>/cmdline or the launch log. -loginToken=VALUE and -loginToken:VALUE forms included.
    internal static readonly Regex SteamLoginTokenOptionPattern = new(@"(?<!\S)-logintoken(?:[=:]\S*|(?!\S)(?:\s+(?:""(?:""""|\\.|[^""])*""|\S+))?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly XNamespace XsiNamespace = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly XNamespace XsdNamespace = "http://www.w3.org/2001/XMLSchema";

    private readonly ILogger<DedicatedServerRuntimePreparer> _logger;
    private readonly WebServiceOptions _options;
    private readonly DataHandlingConsentCatalog _dataHandlingConsent;
    private readonly QuasarConfigProfileCatalog _configProfiles;
    private readonly QuasarPluginCatalogService _pluginCatalog;
    private readonly QuasarDevFolderCatalog _devFolderCatalog;
    private readonly QuasarUiPluginCatalog _uiPluginCatalog;
    private readonly GitHubUpdateCredentialsCatalog _githubCredentials;
    private readonly SteamLoginTokenStore? _steamLoginTokens;

    public DedicatedServerRuntimePreparer(
        ILogger<DedicatedServerRuntimePreparer> logger,
        WebServiceOptions options,
        DataHandlingConsentCatalog dataHandlingConsent,
        QuasarConfigProfileCatalog configProfiles,
        QuasarPluginCatalogService pluginCatalog,
        QuasarDevFolderCatalog devFolderCatalog,
        QuasarUiPluginCatalog uiPluginCatalog,
        GitHubUpdateCredentialsCatalog githubCredentials,
        SteamLoginTokenStore? steamLoginTokens = null)
    {
        _logger = logger;
        _options = options;
        _dataHandlingConsent = dataHandlingConsent;
        _configProfiles = configProfiles;
        _pluginCatalog = pluginCatalog;
        _devFolderCatalog = devFolderCatalog;
        _uiPluginCatalog = uiPluginCatalog;
        _githubCredentials = githubCredentials;
        _steamLoginTokens = steamLoginTokens;
    }

    // LEGACY-MAGNETAR-COMPAT: the launchArgumentStyle parameter exists only to support
    // pre-2.3.3.0 Magnetar builds. Remove it in the first 2027 Quasar release.
    public async Task<PreparedDedicatedServerLaunch> PrepareAsync(
        DedicatedServerDefinition definition,
        string dedicatedServer64Path,
        MagnetarLaunchArgumentStyle launchArgumentStyle,
        CancellationToken cancellationToken = default, QuasarConfigProfile? profileOverride = null, string? magnetarExecutablePath = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var paths = DedicatedServerPathResolver.Resolve(definition);
        var dedicatedServerAppDataPath = paths.DedicatedServerAppDataPath;
        var magnetarAppDataPath = paths.MagnetarAppDataPath;
        var configProfile = profileOverride ?? ResolveConfigProfile(definition);
        QuasarCommandAliases.RequireRuntime(configProfile, magnetarExecutablePath ?? definition.ExecutablePath);
        var worldPath = ResolveConfiguredWorldPath(paths);
        var runtimeConfigPath = Path.Combine(dedicatedServerAppDataPath, "SpaceEngineers-Dedicated.cfg");
        var lastSessionPath = Path.Combine(dedicatedServerAppDataPath, "Saves", "LastSession.sbl");

        Directory.CreateDirectory(dedicatedServerAppDataPath);
        Directory.CreateDirectory(magnetarAppDataPath);
        Directory.CreateDirectory(Path.Combine(dedicatedServerAppDataPath, "Saves"));

        var workshopCacheRepair = await SteamWorkshopCacheRepairer.RepairIfNeededAsync(
            dedicatedServerAppDataPath,
            cancellationToken);
        if (workshopCacheRepair.Repaired)
        {
            if (workshopCacheRepair.ManifestQuarantined)
            {
                _logger.LogWarning(
                    "Quarantined invalid Steam Workshop manifest for server {UniqueName} ({Issue}). Steam will rebuild required item state on launch. Quarantine: {QuarantinePath}",
                    definition.UniqueName,
                    workshopCacheRepair.Issue,
                    workshopCacheRepair.QuarantinePath);
            }
            else
            {
                _logger.LogWarning(
                    "Repaired inconsistent Steam Workshop cache for server {UniqueName} ({Issue}). Steam will fetch only missing required items on launch.",
                    definition.UniqueName,
                    workshopCacheRepair.Issue);
            }
        }

        await AtomicFileWriter.WriteTextAsync(Path.Combine(magnetarAppDataPath, QuasarCommandAliases.FileName),
            QuasarCommandAliases.Serialize(configProfile), cancellationToken);
        await PrepareRuntimeConfigAsync(definition, configProfile, worldPath, runtimeConfigPath, cancellationToken);
        var unresolvedPluginIds = await PrepareMagnetarConfigAsync(definition, configProfile, magnetarAppDataPath, launchArgumentStyle, cancellationToken);
        await PrepareWorldConfigAsync(definition, configProfile, worldPath, cancellationToken);
        await WriteLastSessionAsync(definition, worldPath, dedicatedServerAppDataPath, lastSessionPath, cancellationToken);

        var gitHubToken = _githubCredentials.Token;
        var magnetarVersion = MagnetarLogRetention.TryReadMagnetarVersion(magnetarExecutablePath ?? definition.ExecutablePath);
        if (!MagnetarLogRetention.IsSupported(magnetarVersion) &&
            (definition.LogMaxAgeDays != DedicatedServerDefinition.DefaultLogMaxAgeDays ||
             definition.LogMaxSizeMB != DedicatedServerDefinition.DefaultLogMaxSizeMB))
        {
            _logger.LogWarning(
                "Server {UniqueName} runs Magnetar {MagnetarVersion}; the log retention limits need {FirstSupportedVersion} or newer and are not passed.",
                definition.UniqueName,
                magnetarVersion?.ToString() ?? "of unknown version",
                MagnetarLogRetention.FirstSupportedVersion);
        }

        var arguments = BuildLaunchArguments(
            definition,
            dedicatedServerAppDataPath,
            magnetarAppDataPath,
            dedicatedServer64Path,
            worldPath,
            runtimeConfigPath,
            _options,
            _dataHandlingConsent.GetSettings().ConsentGranted,
            launchArgumentStyle,
            gitHubToken,
            magnetarVersion);

        return new PreparedDedicatedServerLaunch(
            dedicatedServerAppDataPath,
            magnetarAppDataPath,
            dedicatedServer64Path,
            worldPath,
            runtimeConfigPath,
            lastSessionPath,
            arguments,
            gitHubToken,
            unresolvedPluginIds)
        {
            SteamLoginToken = PrepareSteamLoginToken(definition, magnetarVersion),
        };
    }

    private string? PrepareSteamLoginToken(DedicatedServerDefinition definition, Version? magnetarVersion)
    {
        string? token = _steamLoginTokens?.Get(SteamLoginTokenOwner.Server(definition.UniqueName));
        if (string.IsNullOrEmpty(token))
            return null;
        // Older builds ignore the variable and log in anonymously; it is set anyway, so the token works as soon as
        // Magnetar is updated.
        if (!MagnetarSteamLoginToken.IsSupported(magnetarVersion))
        {
            _logger.LogWarning(
                "Server {UniqueName} runs Magnetar {MagnetarVersion}; the Steam game server login token needs {FirstSupportedVersion} or newer, so this server logs in to Steam anonymously.",
                definition.UniqueName,
                magnetarVersion?.ToString() ?? "of unknown version",
                MagnetarSteamLoginToken.FirstSupportedVersion);
        }
        return token;
    }

    public AgentDeploymentComparison GetAgentDeploymentComparison(DedicatedServerDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var sourceDirectory = LocateAgentSourceDirectory();
        var bundledPath = sourceDirectory is null ? string.Empty : Path.Combine(sourceDirectory, AgentPluginFileName);
        var deployedPath = Path.Combine(
            DedicatedServerPathResolver.Resolve(definition).MagnetarAppDataPath,
            "Local",
            AgentPluginFileName);

        return new AgentDeploymentComparison(
            bundledPath,
            TryComputeSha256Hex(bundledPath),
            deployedPath,
            TryComputeSha256Hex(deployedPath));
    }

    private async Task PrepareRuntimeConfigAsync(
        DedicatedServerDefinition definition,
        QuasarConfigProfile configProfile,
        string worldPath,
        string runtimeConfigPath,
        CancellationToken cancellationToken)
    {
        var configuredSourcePath = DedicatedServerPathResolver.Resolve(definition).ConfigFilePath;

        var sourcePath = File.Exists(configuredSourcePath)
            ? configuredSourcePath
            : File.Exists(runtimeConfigPath)
                ? runtimeConfigPath
                : null;

        XDocument document;
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            document = CreateEmptyDedicatedConfigDocument();
        }
        else
        {
            try
            {
                document = XDocument.Load(sourcePath, LoadOptions.PreserveWhitespace);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Failed to load DS config '{sourcePath}'.", exception);
            }
        }

        var root = document.Root ?? throw new InvalidOperationException($"DS config '{sourcePath ?? runtimeConfigPath}' has no root element.");
        UpsertElement(root, "IgnoreLastSession", "false");

        // The DS saves bans made in game, from the Players page or by Discord into the runtime
        // config. Keep them: the profile's ban list is merged in, not written over them.
        var profileBansPath = Path.Combine(Path.GetDirectoryName(runtimeConfigPath)!, ProfileBansFileName);
        var serverBans = ReadServerBans(definition, runtimeConfigPath);
        var lastProfileBans = await ReadProfileBansAsync(profileBansPath, cancellationToken);
        var bans = MergeBans(configProfile.RootSettings.Banned, lastProfileBans, serverBans);

        if (definition.ServerPort > 0)
        {
            UpsertElement(root, "ServerPort", definition.ServerPort.ToString(CultureInfo.InvariantCulture));

            // Derive the Steam and Remote API ports from the game port so multiple servers on
            // one host never collide on the SE defaults (8766 / 8080). A shared SteamPort leaves
            // the later-starting server unreachable even though its ServerPort is bound.
            UpsertElement(root, "SteamPort", (definition.ServerPort + 1000).ToString(CultureInfo.InvariantCulture));
            UpsertElement(root, "RemoteApiPort", (definition.ServerPort + 2000).ToString(CultureInfo.InvariantCulture));
        }

        var serverIp = configProfile.SessionSettings.OnlineMode == 0
            ? "127.0.0.1"
            : definition.ServerIP;
        if (!string.IsNullOrWhiteSpace(serverIp))
            UpsertElement(root, "IP", serverIp.Trim());

        ApplyConfigProfile(root, configProfile, bans);
        UpsertElement(root, "ServerName", GetServerDisplayName(definition));
        UpsertElement(root, "WorldName", GetWorldDisplayName(definition, worldPath));

        var content = SerializeXml(document);
        await AtomicFileWriter.WriteTextAsync(runtimeConfigPath, content, cancellationToken);
        await AtomicFileWriter.WriteTextAsync(
            profileBansPath,
            string.Concat(configProfile.RootSettings.Banned.Distinct().Select(id => id.ToString(CultureInfo.InvariantCulture) + "\n")),
            cancellationToken);
        var kept = bans.Count - configProfile.RootSettings.Banned.Distinct().Count();
        if (kept > 0)
        {
            _logger.LogInformation(
                "Kept {Count} ban(s) made on server {UniqueName} in addition to the profile's ban list.",
                kept, definition.UniqueName);
        }

        _logger.LogInformation("Prepared runtime DS config for server {UniqueName} at {Path}.", definition.UniqueName, runtimeConfigPath);
    }

    private async Task WriteLastSessionAsync(
        DedicatedServerDefinition definition,
        string worldPath,
        string dedicatedServerAppDataPath,
        string lastSessionPath,
        CancellationToken cancellationToken)
    {
        var savesPath = Path.Combine(dedicatedServerAppDataPath, "Saves");
        var relativePath = TryGetRelativePath(savesPath, worldPath);
        var gameName = GetWorldDisplayName(definition, worldPath);

        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(
                "MyObjectBuilder_LastSession",
                new XAttribute(XNamespace.Xmlns + "xsi", XsiNamespace),
                new XAttribute(XNamespace.Xmlns + "xsd", XsdNamespace),
                new XElement("Path", worldPath),
                new XElement("IsContentWorlds", "false"),
                new XElement("IsOnline", "false"),
                new XElement("IsLobby", "false"),
                new XElement("GameName", gameName),
                string.IsNullOrWhiteSpace(relativePath) ? null : new XElement("RelativePath", relativePath)));

        await AtomicFileWriter.WriteTextAsync(lastSessionPath, SerializeXml(document), cancellationToken);
        _logger.LogInformation("Prepared LastSession.sbl for server {UniqueName} at {Path}.", definition.UniqueName, lastSessionPath);
    }

    // Returns the selected plugin ids that no hub or dev folder lists. A regular server starts
    // without them; a cluster export refuses them.
    private async Task<IReadOnlyList<string>> PrepareMagnetarConfigAsync(
        DedicatedServerDefinition definition,
        QuasarConfigProfile configProfile,
        string magnetarAppDataPath,
        MagnetarLaunchArgumentStyle launchArgumentStyle,
        CancellationToken cancellationToken)
    {
        var sourcesDirectory = Path.Combine(magnetarAppDataPath, "Sources");
        var profilesDirectory = Path.Combine(magnetarAppDataPath, "Profiles");
        var localDirectory = Path.Combine(magnetarAppDataPath, "Local");
        Directory.CreateDirectory(sourcesDirectory);
        Directory.CreateDirectory(profilesDirectory);
        Directory.CreateDirectory(localDirectory);

        var agentLocalFileNames = await DeployQuasarAgentAsync(definition, localDirectory, cancellationToken);
        var companionLocalFileNames = await DeployUiPluginOwnedCompanionsAsync(localDirectory, cancellationToken);
        var localPluginFileNames = agentLocalFileNames
            .Concat(companionLocalFileNames)
            .Where(fileName => !string.IsNullOrWhiteSpace(fileName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var currentTemplateName = string.IsNullOrWhiteSpace(configProfile.Name)
            ? "Quasar Current"
            : configProfile.Name.Trim();
        var remotePluginSources = await BuildRemotePluginSourcesAsync(configProfile, launchArgumentStyle, cancellationToken);
        var devFolders = _devFolderCatalog.GetDevFolders();
        var registeredHubs = _pluginCatalog.GetRegisteredHubs();
        var localDevFolderIds = GetDevFolderPluginIdSet(devFolders);
        var selectedPluginIds = GetSelectedPluginIdSet(configProfile);
        var selectedDevFolders = devFolders
            .Where(devFolder => selectedPluginIds.Contains(QuasarPluginCatalogService.GetDevFolderPluginId(devFolder)))
            .ToList();
        var prebuiltPluginIds = await QuasarPrebuiltPlugin.StageSelectedAsync(
            _pluginCatalog.GetPrebuiltPlugins(), selectedPluginIds, localDevFolderIds, magnetarAppDataPath, _logger, cancellationToken);

        var sourcesDocument = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(
                "SourcesConfig",
                new XElement("ShowWarning", "true"),
                new XElement("MaxSourceAge", "2"),
                new XElement(
                    "LocalHubSources",
                    registeredHubs.Where(hub => hub.IsLocal).Select(hub => new XElement(
                        "LocalHub",
                        new XElement("Name", hub.Name),
                        new XElement("Folder", hub.Folder),
                        new XElement("Enabled", "true")))),
                new XElement(
                    "RemoteHubSources",
                    remotePluginSources.UseDefaultHub
                        ? CreateDefaultRemoteHubElement()
                        : null,
                    registeredHubs.Where(hub => !hub.IsLocal).Select(hub => CreateRemoteHubElement(hub.Name, hub.Repo, hub.Branch))),
                new XElement(
                    "RemotePluginSources",
                    remotePluginSources.Entries.Select(CreateRemotePluginElement)),
                new XElement(
                    "LocalPluginSources",
                    devFolders
                    .Select(devFolder => new XElement(
                        "LocalPlugin",
                        new XElement("Name", QuasarPluginCatalogService.GetDevFolderPluginId(devFolder)),
                        new XElement("Folder", devFolder.FolderPath),
                        new XElement("File", devFolder.DataFile),
                        new XElement("Enabled", "true")))),
                new XElement(
                    "ModSources",
                    configProfile.Mods
                    .Select(mod => new XElement(
                        "Mod",
                        new XElement("Name", string.IsNullOrWhiteSpace(mod.DisplayName) ? mod.WorkshopId.ToString(CultureInfo.InvariantCulture) : mod.DisplayName),
                        new XElement("ID", mod.WorkshopId.ToString(CultureInfo.InvariantCulture)),
                        new XElement("Enabled", "true"))))));

        // Mods are written authoritatively into the world's Sandbox_config.sbc by
        // PrepareWorldConfigAsync; Magnetar's profile override is intentionally
        // empty so it cannot drift from the world's mod list.
        var currentProfileDocument = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(
                "Profile",
                new XElement("Name", currentTemplateName),
                new XElement(
                    "GitHub",
                    configProfile.Plugins
                    .Where(plugin => QuasarPluginCatalogService.IsManualSelectionAllowed(plugin.PluginId))
                    .Where(plugin => !localDevFolderIds.Contains(plugin.PluginId.Trim()))
                    .Where(plugin => !prebuiltPluginIds.Contains(plugin.PluginId.Trim(), StringComparer.OrdinalIgnoreCase))
                    .Select(plugin => new XElement(
                        "GitHubPluginConfig",
                        new XElement("Id", plugin.PluginId),
                        new XElement("SelectedVersion", plugin.SelectedVersion)))),
                new XElement(
                    "DevFolder",
                    selectedDevFolders
                    .Select(devFolder =>
                    {
                        var manifestId = PluginManifestReader.ReadMetadata(Path.Combine(devFolder.FolderPath, devFolder.DataFile)).Id;
                        // Magnetar loads the manifest before matching the active profile.
                        var runtimeId = string.IsNullOrWhiteSpace(manifestId) ? devFolder.SourceFolderName : manifestId;
                        return new XElement(
                            "LocalFolderConfig",
                            new XElement("Id", runtimeId),
                            new XElement("DebugBuild", devFolder.DebugBuild ? "true" : "false"));
                    })),
                new XElement(
                    "Local",
                    localPluginFileNames.Concat(prebuiltPluginIds).Select(fileName => new XElement("string", fileName))),
                new XElement("Mods")));

        await AtomicFileWriter.WriteTextAsync(
            Path.Combine(sourcesDirectory, "sources.xml"),
            SerializeXml(sourcesDocument),
            cancellationToken);

        await AtomicFileWriter.WriteTextAsync(
            Path.Combine(profilesDirectory, "Current.xml"),
            SerializeXml(currentProfileDocument),
            cancellationToken);

        var coreOverrides = devFolders
            .Where(devFolder => QuasarPluginCatalogService.CorePluginIds.Contains(QuasarPluginCatalogService.GetDevFolderPluginId(devFolder), StringComparer.OrdinalIgnoreCase))
            .Select(devFolder => $"{QuasarPluginCatalogService.GetDevFolderPluginId(devFolder)} from {devFolder.FolderPath}")
            .ToList();
        if (coreOverrides.Count != 0)
            _logger.LogWarning(
                "Server {UniqueName} loads dev overrides of Magnetar core plugins instead of their hub builds: {Plugins}",
                definition.UniqueName,
                string.Join(", ", coreOverrides));

        if (remotePluginSources.UnresolvedPluginIds.Count != 0)
            _logger.LogWarning(
                "Server {UniqueName} selects plugins that no plugin hub or dev folder lists, Magnetar won't load them: {Plugins}",
                definition.UniqueName,
                string.Join(", ", remotePluginSources.UnresolvedPluginIds));
        return remotePluginSources.UnresolvedPluginIds;
    }

    private async Task<RemotePluginSourceSet> BuildRemotePluginSourcesAsync(
        QuasarConfigProfile configProfile,
        MagnetarLaunchArgumentStyle launchArgumentStyle,
        CancellationToken cancellationToken)
    {
        var catalogEntries = _pluginCatalog.GetEntries();
        var localDevFolderIds = GetDevFolderPluginIdSet(_devFolderCatalog.GetDevFolders());
        var selectedPluginIds = configProfile.Plugins
            .Where(plugin => QuasarPluginCatalogService.IsManualSelectionAllowed(plugin.PluginId))
            .Select(plugin => plugin.PluginId.Trim())
            .Where(pluginId => !string.IsNullOrWhiteSpace(pluginId))
            .Where(pluginId => !localDevFolderIds.Contains(pluginId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var catalogById = ToCatalogById(catalogEntries);

        if (selectedPluginIds.Any(pluginId => !catalogById.ContainsKey(pluginId)))
        {
            try
            {
                await _pluginCatalog.RefreshAsync(cancellationToken);
                catalogById = ToCatalogById(_pluginCatalog.GetEntries());
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed refreshing plugin catalog before preparing Magnetar plugin sources.");
            }
        }

        // Magnetar loads a plugin listed by two hubs from whichever it reads first, so name
        // the hubs instead. A dev folder overrides hub entries, so its id never conflicts.
        var conflicts = selectedPluginIds
            .Concat(launchArgumentStyle == MagnetarLaunchArgumentStyle.Legacy ? [] : QuasarPluginCatalogService.CorePluginIds)
            .Where(pluginId => !localDevFolderIds.Contains(pluginId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(pluginId => catalogById.TryGetValue(pluginId, out var entry) && entry.ConflictingHubs.Count > 1)
            .Select(pluginId => $"{pluginId} ({string.Join(", ", catalogById[pluginId].ConflictingHubs)})")
            .ToList();
        if (conflicts.Count != 0)
            throw new InvalidOperationException(
                $"More than one plugin hub lists {string.Join("; ", conflicts)}. Remove the plugin from all but one hub, or remove a hub, then try again.");

        var entries = new Dictionary<string, QuasarPluginCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new List<string>();
        var useDefaultHub = false;

        foreach (var pluginId in selectedPluginIds)
        {
            if (!catalogById.TryGetValue(pluginId, out var catalogEntry))
            {
                unresolved.Add(pluginId);
                useDefaultHub = true;
                continue;
            }

            // A registered hub is always a source, so its plugins need no source of their own.
            if (!QuasarPluginCatalogService.IsDefaultHubEntry(catalogEntry))
                continue;

            if (HasRemoteManifest(catalogEntry))
            {
                entries[pluginId] = catalogEntry;
                continue;
            }

            useDefaultHub = true;
        }

        if (launchArgumentStyle == MagnetarLaunchArgumentStyle.Legacy)
        {
            // LEGACY-MAGNETAR-COMPAT: pre-2.3.3.0 builds force-load the se- prefixed core
            // plugins and got them as per-file sources. Remove in the first 2027 Quasar release.
            foreach (var core in QuasarPluginCatalogService.GetLegacyCorePluginManifests(OperatingSystem.IsLinux()))
                AddCoreRemotePluginSource(entries, catalogById, core.PluginId, core.ManifestFile);
        }
        else
        {
            // Modern Magnetar force-loads error-reporting, dotnet-compat and linux-compat on Linux by id
            // from any configured source; they never need to be in the profile. They must come
            // from the hub source rather than per-file RemotePlugin entries: Pulsar keys those
            // by repository, so two manifests from the hub repo would collapse into one and the
            // server would exit with "Failed to load core plugin". This mirrors a standalone
            // Magnetar, whose default sources.xml carries only the hub.
            useDefaultHub = true;
        }

        return new RemotePluginSourceSet(useDefaultHub, entries.Values.OrderBy(entry => entry.Hidden).ThenBy(entry => entry.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList(), unresolved);
    }

    private static Dictionary<string, QuasarPluginCatalogEntry> ToCatalogById(IReadOnlyList<QuasarPluginCatalogEntry> entries) =>
        entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.PluginId))
            .ToDictionary(entry => entry.PluginId, StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> GetSelectedPluginIdSet(QuasarConfigProfile configProfile) =>
        configProfile.Plugins
            .Where(plugin => QuasarPluginCatalogService.IsManualSelectionAllowed(plugin.PluginId))
            .Select(plugin => plugin.PluginId.Trim())
            .Where(pluginId => !string.IsNullOrWhiteSpace(pluginId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> GetDevFolderPluginIdSet(IReadOnlyList<QuasarDevFolderSelection> devFolders) =>
        devFolders
            .Select(QuasarPluginCatalogService.GetDevFolderPluginId)
            .Where(pluginId => !string.IsNullOrWhiteSpace(pluginId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void AddCoreRemotePluginSource(
        Dictionary<string, QuasarPluginCatalogEntry> entries,
        IReadOnlyDictionary<string, QuasarPluginCatalogEntry> catalogById,
        string pluginId,
        string manifestFile)
    {
        if (catalogById.TryGetValue(pluginId, out var catalogEntry) &&
            HasRemoteManifest(catalogEntry))
        {
            entries[pluginId] = catalogEntry;
            return;
        }

        entries[pluginId] = new QuasarPluginCatalogEntry
        {
            PluginId = pluginId,
            FriendlyName = pluginId,
            ManifestRepo = QuasarPluginCatalogService.DefaultHubRepo,
            ManifestBranch = QuasarPluginCatalogService.DefaultHubBranch,
            ManifestFile = manifestFile,
            Hidden = true,
        };
    }

    private static bool HasRemoteManifest(QuasarPluginCatalogEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.ManifestRepo) &&
        !string.IsNullOrWhiteSpace(entry.ManifestBranch) &&
        !string.IsNullOrWhiteSpace(entry.ManifestFile);

    private static XElement CreateDefaultRemoteHubElement() =>
        CreateRemoteHubElement(
            QuasarPluginCatalogService.DefaultHubName,
            QuasarPluginCatalogService.DefaultHubRepo,
            QuasarPluginCatalogService.DefaultHubBranch);

    private static XElement CreateRemoteHubElement(string name, string repo, string branch) =>
        new(
            "RemoteHub",
            new XElement("Name", name),
            new XElement("Repo", repo),
            new XElement("Branch", branch),
            new XElement("Enabled", "true"),
            new XElement("Trusted", "true"));

    private static XElement CreateRemotePluginElement(QuasarPluginCatalogEntry entry) =>
        new(
            "RemotePlugin",
            new XElement("Name", string.IsNullOrWhiteSpace(entry.FriendlyName) ? entry.PluginId : entry.FriendlyName),
            new XElement("Repo", entry.ManifestRepo),
            new XElement("Branch", entry.ManifestBranch),
            new XElement("File", entry.ManifestFile),
            new XElement("Enabled", "true"),
            new XElement("Trusted", "true"));

    private async Task<IReadOnlyList<string>> DeployQuasarAgentAsync(
        DedicatedServerDefinition definition,
        string localPluginDirectory,
        CancellationToken cancellationToken)
    {
        var sourceDirectory = LocateAgentSourceDirectory();
        if (sourceDirectory is null)
        {
            _logger.LogWarning("Quasar.Agent.dll could not be located on disk; the agent plugin will not be deployed.");
            return Array.Empty<string>();
        }

        var enabledNames = new List<string>();
        foreach (var fileName in AgentDeploymentFiles)
        {
            var sourcePath = Path.Combine(sourceDirectory, fileName);
            if (!File.Exists(sourcePath))
                continue;

            var destinationPath = Path.Combine(localPluginDirectory, fileName);
            await CopyFileIfChangedAsync(sourcePath, destinationPath, cancellationToken);

            if (string.Equals(fileName, AgentPluginFileName, StringComparison.OrdinalIgnoreCase))
                enabledNames.Add(fileName);
        }

        await DeployHarmonyAsync(definition.ManagedRuntime, sourceDirectory, localPluginDirectory, cancellationToken);

        if (enabledNames.Count == 0)
            _logger.LogWarning("Quasar.Agent.dll was not found in {SourceDirectory}; the agent plugin will not be enabled.", sourceDirectory);

        return enabledNames;
    }

    private async Task<IReadOnlyList<string>> DeployUiPluginOwnedCompanionsAsync(
        string localPluginDirectory,
        CancellationToken cancellationToken)
    {
        var enabledNames = new List<string>();

        foreach (var companion in GetOwnedCompanions())
        {
            if (!Directory.Exists(companion.OutputDirectory))
            {
                _logger.LogWarning(
                    "Quasar UI plugin companion {CompanionId} for {PluginId} has no built output at {OutputDirectory}; it will not be deployed.",
                    companion.Id,
                    companion.PluginId,
                    companion.OutputDirectory);
                continue;
            }

            if (!File.Exists(companion.EntryAssemblyPath))
            {
                _logger.LogWarning(
                    "Quasar UI plugin companion {CompanionId} for {PluginId} entry assembly was not found at {EntryAssemblyPath}; it will not be enabled.",
                    companion.Id,
                    companion.PluginId,
                    companion.EntryAssemblyPath);
                continue;
            }

            foreach (var sourcePath in Directory.EnumerateFiles(companion.OutputDirectory))
            {
                var fileName = Path.GetFileName(sourcePath);
                if (ShouldSkipCompanionDeploymentFile(fileName))
                    continue;

                await CopyFileIfChangedAsync(sourcePath, Path.Combine(localPluginDirectory, fileName), cancellationToken);
            }

            enabledNames.Add(Path.GetFileName(companion.EntryAssemblyPath));
        }

        return enabledNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal IReadOnlyList<UiPluginCompanion> GetOwnedCompanions() =>
        _uiPluginCatalog.Packages
            .SelectMany(package => package.Manifest.CompanionPluginManifests
                .Where(companion => companion.IsOwned)
                .Select(companion =>
                {
                    var outputDirectory = Path.Combine(
                        package.PluginDirectory,
                        CompanionOutputRelativeDirectory,
                        SanitizePathSegment(companion.Id));
                    return new UiPluginCompanion(
                        companion.Id,
                        package.Manifest.Id,
                        package.Manifest.DisplayName,
                        package.PluginDirectory,
                        outputDirectory,
                        Path.Combine(outputDirectory, GetCompanionEntryAssemblyName(companion)));
                }))
            .ToList();

    internal static string GetCompanionEntryAssemblyName(QuasarCompanionPluginManifest companion)
    {
        var entryAssembly = companion.EntryAssembly;
        if (string.IsNullOrWhiteSpace(entryAssembly))
            entryAssembly = $"{Path.GetFileNameWithoutExtension(companion.ProjectPath ?? companion.Id)}.dll";

        return Path.GetFileName(entryAssembly);
    }

    internal static bool ShouldSkipCompanionDeploymentFile(string fileName) =>
        string.Equals(fileName, AgentPluginFileName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, MagnetarProtocolFileName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, HarmonyFileName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, "PluginSdk.dll", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, "Quasar.Plugin.Abstractions.dll", StringComparison.OrdinalIgnoreCase);

    private async Task DeployHarmonyAsync(
        ManagedServerRuntime runtime,
        string sourceDirectory,
        string localPluginDirectory,
        CancellationToken cancellationToken)
    {
        var effectiveRuntime = OperatingSystem.IsWindows() ? runtime : ManagedServerRuntime.DotNet10;
        var runtimeFolder = effectiveRuntime == ManagedServerRuntime.NetFramework48 ? "NetFramework48" : "DotNet10";
        var sourcePath = Path.Combine(sourceDirectory, runtimeFolder, HarmonyFileName);
        if (!File.Exists(sourcePath))
        {
            _logger.LogWarning(
                "{HarmonyFileName} for runtime {Runtime} was not found under {SourceDirectory}; profiler telemetry will not be available.",
                HarmonyFileName,
                effectiveRuntime,
                sourceDirectory);
            return;
        }

        await CopyFileIfChangedAsync(sourcePath, Path.Combine(localPluginDirectory, HarmonyFileName), cancellationToken);
    }

    private static async Task CopyFileIfChangedAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        if (File.Exists(destinationPath))
        {
            var sourceHash = await ComputeSha256HexAsync(sourcePath, cancellationToken);
            var destinationHash = await ComputeSha256HexAsync(destinationPath, cancellationToken);
            if (string.Equals(sourceHash, destinationHash, StringComparison.OrdinalIgnoreCase))
                return;
        }

        await using var source = File.OpenRead(sourcePath);
        await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(destination, cancellationToken);
    }

    private static async Task<string> ComputeSha256HexAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

    private static string TryComputeSha256Hex(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return string.Empty;

        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? LocateAgentSourceDirectory()
    {
        foreach (var stagedDirectory in EnumerateAgentSourceCandidates())
        {
            if (File.Exists(Path.Combine(stagedDirectory, AgentPluginFileName)))
                return stagedDirectory;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            var devBin = Path.Combine(directory.FullName, "Quasar.Agent", "bin");
            if (!Directory.Exists(devBin))
                continue;

            var candidate = Directory
                .EnumerateFiles(devBin, AgentPluginFileName, SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();

            if (candidate is not null)
                return Path.GetDirectoryName(candidate);
        }

        return null;
    }

    private static IEnumerable<string> EnumerateAgentSourceCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in EnumerateInstallCandidateDirectories())
        {
            var candidate = Path.Combine(directory, "Agent");
            if (seen.Add(Path.GetFullPath(candidate)))
                yield return candidate;
        }
    }

    private static IEnumerable<string> EnumerateInstallCandidateDirectories()
    {
        var installDirectory = Environment.GetEnvironmentVariable("QUASAR_INSTALL_DIR");
        if (!string.IsNullOrWhiteSpace(installDirectory))
            yield return installDirectory.Trim();

        yield return MagnetarPaths.GetQuasarDirectory();
        yield return AppContext.BaseDirectory;
        yield return Directory.GetCurrentDirectory();
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (value ?? string.Empty).Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var sanitized = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "plugin" : sanitized;
    }

    private const string AgentPluginFileName = "Quasar.Agent.dll";
    private const string MagnetarProtocolFileName = "Magnetar.Protocol.dll";
    private const string HarmonyFileName = "0Harmony.dll";
    private const string CompanionOutputRelativeDirectory = ".quasar/companions";

    private static readonly string[] AgentDeploymentFiles =
    [
        AgentPluginFileName,
        MagnetarProtocolFileName,
    ];

    private sealed record RemotePluginSourceSet(bool UseDefaultHub, IReadOnlyList<QuasarPluginCatalogEntry> Entries, IReadOnlyList<string> UnresolvedPluginIds);

    private QuasarConfigProfile ResolveConfigProfile(DedicatedServerDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.ConfigProfileId))
            throw new InvalidOperationException(
                $"Server '{definition.UniqueName}' has no config profile assigned. " +
                "Assign a profile from the Configs page before starting the server.");

        var template = _configProfiles.GetProfile(definition.ConfigProfileId);
        if (template is null)
            throw new InvalidOperationException(
                $"Unknown Quasar config profile '{definition.ConfigProfileId}' for server '{definition.UniqueName}'.");

        return template;
    }

    private async Task PrepareWorldConfigAsync(
        DedicatedServerDefinition definition,
        QuasarConfigProfile configProfile,
        string worldPath,
        CancellationToken cancellationToken)
    {
        var sandboxConfigPath = Path.Combine(worldPath, WorldSandboxConfigEditor.SandboxConfigFileName);
        if (!File.Exists(sandboxConfigPath))
        {
            _logger.LogWarning(
                "Skipping mod list rewrite for server {UniqueName}: {File} not found at {Path}.",
                definition.UniqueName, WorldSandboxConfigEditor.SandboxConfigFileName, sandboxConfigPath);
            return;
        }

        await WorldSandboxConfigEditor.WriteProfileAsync(
            sandboxConfigPath,
            configProfile,
            GetWorldDisplayName(definition, worldPath),
            cancellationToken);
        _logger.LogInformation(
            "Wrote profile '{ProfileName}' settings and {Count} mod entr(y/ies) into {Path}.",
            configProfile.Mods.Count, configProfile.Name, sandboxConfigPath);
    }

    private static XDocument CreateEmptyDedicatedConfigDocument()
    {
        return new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(
                "MyConfigDedicated",
                new XAttribute(XNamespace.Xmlns + "xsd", XsdNamespace),
                new XAttribute(XNamespace.Xmlns + "xsi", XsiNamespace),
                new XElement("SessionSettings")));
    }

    /// <summary>Lists the profile bans Quasar wrote at the last launch, so later launches can tell bans made on the server from profile entries removed since.</summary>
    internal const string ProfileBansFileName = "Quasar-ProfileBans.txt";

    /// <summary>
    /// The ban list for the next launch: the profile's bans plus every ban the server added
    /// since the last launch. A ban the profile listed at the last launch and lists no more is
    /// lifted; a ban the server lifted stays lifted unless the profile lists it.
    /// </summary>
    internal static IReadOnlyList<ulong> MergeBans(
        IEnumerable<ulong> profileBans,
        IEnumerable<ulong> lastProfileBans,
        IEnumerable<ulong> serverBans)
    {
        var lastProfile = lastProfileBans.ToHashSet();
        return profileBans
            .Concat(serverBans.Where(id => !lastProfile.Contains(id)))
            .Where(id => id != 0)
            .Distinct()
            .ToList();
    }

    private List<ulong> ReadServerBans(DedicatedServerDefinition definition, string runtimeConfigPath)
    {
        // The DS saves its bans to the runtime config, even when the server has a separate source config.
        XElement? root = null;
        if (File.Exists(runtimeConfigPath))
        {
            try
            {
                root = XDocument.Load(runtimeConfigPath).Root;
            }
            catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception,
                    "Could not read bans made on server {UniqueName} from {Path}; only the profile's ban list applies.",
                    definition.UniqueName, runtimeConfigPath);
            }
        }

        return (root?.Element("Banned")?.Elements() ?? [])
            .Select(element => ulong.TryParse(element.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id != 0)
            .ToList();
    }

    private static async Task<List<ulong>> ReadProfileBansAsync(string path, CancellationToken cancellationToken)
    {
        // Missing before the first launch with this file: every ban in the runtime config is kept.
        if (!File.Exists(path))
            return [];

        var lines = await File.ReadAllLinesAsync(path, cancellationToken);
        return lines
            .Select(line => ulong.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id != 0)
            .ToList();
    }

    private static void ApplyConfigProfile(XElement root, QuasarConfigProfile configProfile, IEnumerable<ulong> bans)
    {
        var sessionSettings = root.Element("SessionSettings");
        if (sessionSettings is null)
        {
            sessionSettings = new XElement("SessionSettings");
            root.AddFirst(sessionSettings);
        }

        foreach (var option in QuasarConfigMetadata.Options)
        {
            if (string.IsNullOrWhiteSpace(option.ElementName))
                continue;
            if (option.Kind == QuasarConfigOptionKind.KeyValueText)
                continue;

            var target = option.Scope == QuasarConfigOptionScope.Root
                ? (object)configProfile.RootSettings
                : configProfile.SessionSettings;
            var value = QuasarConfigMetadata.FormatValue(option, target);

            if (option.Scope == QuasarConfigOptionScope.Root)
                UpsertElement(root, option.ElementName, value);
            else
                UpsertElement(sessionSettings, option.ElementName, value);
        }

        UpsertBlockTypeLimits(sessionSettings, configProfile.SessionSettings.BlockTypeLimits);

        UpsertElement(root, "GroupID", configProfile.RootSettings.GroupId.ToString(CultureInfo.InvariantCulture));
        UpsertArray(root, "Administrators", "unsignedLong", configProfile.RootSettings.Administrators);
        UpsertArray(root, "Reserved", "unsignedLong", configProfile.RootSettings.Reserved.Select(value => value.ToString(CultureInfo.InvariantCulture)));
        UpsertArray(root, "Banned", "unsignedLong", bans.Select(value => value.ToString(CultureInfo.InvariantCulture)));
        UpsertPassword(root, configProfile.RootSettings.ServerPassword);
    }

    private static void UpsertBlockTypeLimits(XElement sessionSettings, IReadOnlyDictionary<string, int> limits)
    {
        var element = sessionSettings.Element("BlockTypeLimits");
        if (element is null)
        {
            element = new XElement("BlockTypeLimits");
            sessionSettings.Add(element);
        }

        element.RemoveNodes();
        element.Add(
            new XElement(
                "dictionary",
                limits
                    .Where(limit => !string.IsNullOrWhiteSpace(limit.Key))
                    .Select(limit =>
                        new XElement(
                            "item",
                            new XElement("Key", limit.Key),
                            new XElement("Value", Math.Clamp(limit.Value, 0, short.MaxValue).ToString(CultureInfo.InvariantCulture))))));
    }

    private static void UpsertPassword(XElement root, string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            UpsertElement(root, "ServerPasswordHash", string.Empty);
            UpsertElement(root, "ServerPasswordSalt", string.Empty);
            return;
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 10000, HashAlgorithmName.SHA1, 20);
        UpsertElement(root, "ServerPasswordHash", Convert.ToBase64String(hash));
        UpsertElement(root, "ServerPasswordSalt", Convert.ToBase64String(salt));
    }

    internal static string BuildLaunchArguments(
        DedicatedServerDefinition definition,
        string dedicatedServerAppDataPath,
        string magnetarAppDataPath,
        string dedicatedServer64Path,
        string worldPath,
        string runtimeConfigPath,
        WebServiceOptions options,
        bool? dataHandlingConsent,
        // LEGACY-MAGNETAR-COMPAT: both parameters below exist only for pre-2.3.3.0 Magnetar
        // builds. Remove them in the first 2027 Quasar release.
        MagnetarLaunchArgumentStyle launchArgumentStyle,
        string gitHubToken,
        Version? magnetarVersion = null)
    {
        var baseArguments = ExpandLaunchArguments(
            definition,
            dedicatedServerAppDataPath,
            magnetarAppDataPath,
            dedicatedServer64Path,
            worldPath,
            runtimeConfigPath,
            options);
        if (IgnoreLastSessionPattern.IsMatch(baseArguments))
            throw new InvalidOperationException("Launch arguments cannot include -ignorelastsession for Quasar-managed servers.");

        var sanitizedArguments = StripManagedArguments(baseArguments);
        var additions = new List<string>
        {
            "-noconsole",
            // Detach Magnetar from Quasar's session (Linux setsid / Windows FreeConsole),
            // in place so the PID and stdout pipe stay valid. This keeps managed
            // servers alive when Quasar stops and shields them from terminal-driven signals.
            "-daemon",
        };

        if (definition.DisableImplicitMagnetarModLoad)
            additions.Add("-noimplicitmod");
        additions.AddRange(MagnetarLogRetention.BuildArguments(definition, magnetarVersion));

        additions.Add($"-path {QuoteArgument(dedicatedServerAppDataPath)}");
        additions.Add($"-config {QuoteArgument(magnetarAppDataPath)}");
        additions.Add($"-ds64 {QuoteArgument(dedicatedServer64Path)}");
        if (launchArgumentStyle == MagnetarLaunchArgumentStyle.Legacy)
        {
            // LEGACY-MAGNETAR-COMPAT: Magnetar before 2.3.3.0 only understands the bare
            // consent flags and reads the GitHub token from the command line. Remove this
            // branch in the first 2027 Quasar release.
            additions.Add(dataHandlingConsent == true ? "-consent" : "-noconsent");
            if (!string.IsNullOrWhiteSpace(gitHubToken))
                additions.Add($"-github-token {QuoteArgument(gitHubToken.Trim())}");
        }
        else
        {
            // Telemetry consent is a single value-taking flag on Magnetar; an undecided
            // operator counts as a denial. The GitHub token deliberately never appears here:
            // the supervisor delivers it through the PULSAR_GITHUB_TOKEN environment variable.
            additions.Add(dataHandlingConsent == true ? "-consent accept" : "-consent deny");
        }

        if (string.IsNullOrWhiteSpace(sanitizedArguments))
            return string.Join(" ", additions);

        return $"{sanitizedArguments} {string.Join(" ", additions)}";
    }

    private static string ExpandLaunchArguments(
        DedicatedServerDefinition definition,
        string dedicatedServerAppDataPath,
        string magnetarAppDataPath,
        string dedicatedServer64Path,
        string worldPath,
        string runtimeConfigPath,
        WebServiceOptions options)
    {
        return definition.LaunchArguments
            .Trim()
            .Replace("{uniqueName}", definition.UniqueName, StringComparison.OrdinalIgnoreCase)
            .Replace("{configPath}", QuoteArgument(runtimeConfigPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{quasarBaseUrl}", QuoteArgument(options.BaseUrl), StringComparison.OrdinalIgnoreCase)
            .Replace("{hostId}", options.HostId, StringComparison.OrdinalIgnoreCase)
            .Replace("{dsAppDataPath}", QuoteArgument(dedicatedServerAppDataPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{magnetarAppDataPath}", QuoteArgument(magnetarAppDataPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{ds64Path}", QuoteArgument(dedicatedServer64Path), StringComparison.OrdinalIgnoreCase)
            .Replace("{worldPath}", QuoteArgument(worldPath), StringComparison.OrdinalIgnoreCase);
    }

    internal static string StripManagedArguments(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return string.Empty;

        var sanitized = arguments;
        sanitized = ConsolePattern.Replace(sanitized, string.Empty);
        sanitized = NoConsolePattern.Replace(sanitized, string.Empty);
        sanitized = PathOptionPattern.Replace(sanitized, string.Empty);
        sanitized = ConfigOptionPattern.Replace(sanitized, string.Empty);
        sanitized = Ds64OptionPattern.Replace(sanitized, string.Empty);
        sanitized = NoSplashPattern.Replace(sanitized, string.Empty);
        sanitized = DaemonPattern.Replace(sanitized, string.Empty);
        sanitized = NoImplicitModPattern.Replace(sanitized, string.Empty);
        sanitized = LogRetentionOptionPattern.Replace(sanitized, string.Empty);
        sanitized = ConsentOptionPattern.Replace(sanitized, string.Empty);
        sanitized = GitHubTokenOptionPattern.Replace(sanitized, string.Empty);
        sanitized = SteamLoginTokenOptionPattern.Replace(sanitized, string.Empty);
        sanitized = Regex.Replace(sanitized, @"\s{2,}", " ");
        return sanitized.Trim();
    }

    private static string ResolveConfiguredWorldPath(ResolvedDedicatedServerPaths paths)
    {
        return ResolveWorldPath(paths.WorldSavePath);
    }

    private static string ResolveWorldPath(string worldPath)
    {
        var path = RequirePath(worldPath, "WorldPath");
        if (File.Exists(path))
        {
            if (string.Equals(Path.GetFileName(path), "Sandbox.sbc", StringComparison.OrdinalIgnoreCase))
                path = Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"Invalid world path '{worldPath}'.");
            else
                throw new InvalidOperationException($"World path '{worldPath}' points to a file instead of a world directory.");
        }

        if (!Directory.Exists(path))
            throw new InvalidOperationException($"World directory not found: {path}");

        var checkpointPath = Path.Combine(path, "Sandbox.sbc");
        if (!File.Exists(checkpointPath))
            throw new InvalidOperationException($"World directory '{path}' does not contain Sandbox.sbc.");

        return path;
    }

    private static string RequirePath(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{name} is not configured.");

        return value.Trim();
    }

    private static string GetWorldDisplayName(DedicatedServerDefinition definition, string worldPath)
    {
        if (!string.IsNullOrWhiteSpace(definition.InGameWorldName))
            return definition.InGameWorldName.Trim();

        if (!string.IsNullOrWhiteSpace(definition.UniqueName))
            return definition.UniqueName.Trim();

        return Path.GetFileName(worldPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private static string GetServerDisplayName(DedicatedServerDefinition definition)
    {
        if (!string.IsNullOrWhiteSpace(definition.InGameServerName))
            return definition.InGameServerName.Trim();

        if (!string.IsNullOrWhiteSpace(definition.DisplayName))
            return definition.DisplayName.Trim();

        return definition.UniqueName.Trim();
    }

    private static string? TryGetRelativePath(string rootPath, string fullPath)
    {
        try
        {
            var relativePath = Path.GetRelativePath(rootPath, fullPath);
            if (relativePath.StartsWith("..", StringComparison.Ordinal))
                return null;

            return relativePath;
        }
        catch
        {
            return null;
        }
    }

    private static string SerializeXml(XDocument document)
    {
        using var stringWriter = new Utf8StringWriter();
        using var xmlWriter = XmlWriter.Create(stringWriter, new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            OmitXmlDeclaration = false,
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
        });

        document.Save(xmlWriter);
        xmlWriter.Flush();
        return stringWriter.ToString();
    }

    private static void UpsertElement(XElement root, string name, string value)
    {
        var element = root.Element(name);
        if (element is null)
        {
            root.Add(new XElement(name, value));
            return;
        }

        element.Value = value;
    }

    private static void UpsertArray(XElement root, string name, string itemName, IEnumerable<string> values)
    {
        var element = root.Element(name);
        if (element is null)
        {
            element = new XElement(name);
            root.Add(element);
        }
        else
        {
            element.RemoveNodes();
        }

        foreach (var value in values.Where(value => !string.IsNullOrWhiteSpace(value)))
            element.Add(new XElement(itemName, value));
    }

    private static string QuoteArgument(string value) => $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    }
}

public sealed record PreparedDedicatedServerLaunch(
    string DedicatedServerAppDataPath,
    string MagnetarAppDataPath,
    string DedicatedServer64Path,
    string WorldPath,
    string RuntimeConfigPath,
    string LastSessionPath,
    string Arguments,
    string GitHubToken,
    IReadOnlyList<string>? UnresolvedPluginIds = null)
{
    /// <summary>The server's Steam game server login token, passed only as MAGNETAR_STEAM_LOGIN_TOKEN.</summary>
    public string? SteamLoginToken { get; init; }
}

/// <summary>A Magnetar companion built from an installed Quasar UI plugin package.</summary>
public sealed record UiPluginCompanion(
    string Id,
    string PluginId,
    string PluginDisplayName,
    string PluginDirectory,
    string OutputDirectory,
    string EntryAssemblyPath);

public sealed record AgentDeploymentComparison(
    string BundledPath,
    string BundledSha256,
    string DeployedPath,
    string DeployedSha256)
{
    public bool CanCompare =>
        !string.IsNullOrWhiteSpace(BundledSha256) &&
        !string.IsNullOrWhiteSpace(DeployedSha256);

    public bool HasMismatch =>
        !string.IsNullOrWhiteSpace(BundledSha256) &&
        !string.Equals(BundledSha256, DeployedSha256, StringComparison.OrdinalIgnoreCase);
}
