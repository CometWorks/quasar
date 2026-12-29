using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Quasar.Plugin.Abstractions.Manifests;
using Quasar.Services;

namespace Quasar.Services.Plugins;

public sealed class QuasarUiPluginHubCatalogService
{
    private const int CacheSchemaVersion = 1;
    internal const string InstallMetadataFileName = "quasar-ui-plugin-install.json";
    private const string PluginAbstractionsAssemblyFileName = "Quasar.Plugin.Abstractions.dll";
    private const string UiAbstractionsAssemblyFileName = "Quasar.Ui.Abstractions.dll";
    private const string MagnetarProtocolAssemblyFileName = "Magnetar.Protocol.dll";
    private const string CompanionOutputRelativeDirectory = ".quasar/companions";
    public const string DefaultHubName = "Quasar Hub";
    public const string DefaultHubRepo = "CometWorks/quasar-hub";
    public const string DefaultHubBranch = "main";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private readonly object _sync = new();
    private readonly SemaphoreSlim _installGate;
    private readonly Quasar.Services.Updates.QuasarUpdateOptions _updateOptions;
    private readonly WebServiceOptions _webOptions;
    private bool AutomaticRestartPending { get; set; }
    private volatile bool _packageChangesPending;
    private readonly HashSet<string> _initialDisabledPlugins;
    private readonly bool _initialSafeModeMarker;

    public bool RestartRequired => _packageChangesPending
        || !_initialDisabledPlugins.SetEquals(_pluginStates.GetStates().Where(state => !state.Enabled).Select(state => state.PluginId))
        || _initialSafeModeMarker != File.Exists(QuasarUiPluginCatalog.SafeModeMarkerPath);

    public async Task RestartAfterAutomaticUpdatesAsync(QuasarShutdownService shutdown, CancellationToken cancellationToken)
    {
        await _installGate.WaitAsync(cancellationToken);
        try
        {
            if (_updateOptions.AutoUpdateUiPlugins && AutomaticRestartPending && !_uiPluginCatalog.SafeMode
                && _webOptions.RestartCapability.CanRestart && shutdown.PendingRestartUpdate is null)
            {
                await shutdown.RestartWorkerAsync();
                AutomaticRestartPending = false;
            }
        }
        finally { _installGate.Release(); }
    }

    private readonly ILogger<QuasarUiPluginHubCatalogService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly QuasarUiPluginStateStore _pluginStates;
    private readonly QuasarUiPluginCatalog _uiPluginCatalog;
    private readonly ManagedDedicatedServerRuntimeResolver _dedicatedServerRuntimeResolver;
    private readonly QuasarManagedDotNetSdkService _managedDotNetSdk;
    private List<QuasarUiPluginHubEntry> _entries;

    public QuasarUiPluginHubCatalogService(
        ILogger<QuasarUiPluginHubCatalogService> logger,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IHostEnvironment environment,
        QuasarUiPluginStateStore pluginStates,
        QuasarUiPluginCatalog uiPluginCatalog,
        ManagedDedicatedServerRuntimeResolver dedicatedServerRuntimeResolver,
        QuasarManagedDotNetSdkService managedDotNetSdk,
        Quasar.Services.Updates.QuasarUpdateOptions updateOptions,
        WebServiceOptions webOptions,
        Quasar.Services.Updates.QuasarUpdateService updates)
    {
        _installGate = updates.MaintenanceGate;
        _updateOptions = updateOptions;
        _webOptions = webOptions;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _environment = environment;
        _pluginStates = pluginStates;
        _initialDisabledPlugins = pluginStates.GetStates().Where(state => !state.Enabled)
            .Select(state => state.PluginId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _initialSafeModeMarker = File.Exists(QuasarUiPluginCatalog.SafeModeMarkerPath);
        _uiPluginCatalog = uiPluginCatalog;
        _dedicatedServerRuntimeResolver = dedicatedServerRuntimeResolver;
        _managedDotNetSdk = managedDotNetSdk;
        _entries = LoadCache();
    }

    public event Action? Changed;

    public DateTimeOffset? LastRefreshUtc { get; private set; }

    public string LastError { get; private set; } = string.Empty;

    public bool DotNetSdkInstallInProgress => _managedDotNetSdk.InstallInProgress;

    public IReadOnlyList<QuasarUiPluginHubEntry> GetEntries()
    {
        lock (_sync)
        {
            return _entries
                .Select(Clone)
                .OrderBy(entry => entry.Hidden)
                .ThenByDescending(entry => entry.Recommended)
                .ThenBy(entry => entry.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.CatalogId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public QuasarDotNetSdkStatus GetDotNetSdkStatus() => _managedDotNetSdk.GetStatus();

    public QuasarDotNetSdkStatus RefreshDotNetSdkStatus()
    {
        var status = _managedDotNetSdk.RefreshStatus();
        Changed?.Invoke();
        return status;
    }

    public QuasarDotNetSdkInstallAvailability GetDotNetSdkInstallAvailability() =>
        _managedDotNetSdk.GetInstallAvailability();

    public async Task<QuasarDotNetSdkInstallResult> InstallDotNetSdkAsync(CancellationToken cancellationToken = default, IProgress<string>? progress = null)
    {
        var result = await _managedDotNetSdk.InstallAsync(cancellationToken, progress);
        Changed?.Invoke();
        return result;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var entries = new Dictionary<string, QuasarUiPluginHubEntry>(StringComparer.OrdinalIgnoreCase);
        var archiveUrl = $"https://github.com/{DefaultHubRepo}/archive/refs/heads/{DefaultHubBranch}.zip";

        try
        {
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(30);

            await using var archiveStream = await client.GetStreamAsync(archiveUrl, cancellationToken);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.Contains("/Plugins/", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    continue;

                await using var entryStream = entry.Open();
                try
                {
                    var document = XDocument.Load(entryStream, LoadOptions.None);
                    var root = document.Root;
                    if (root is null)
                        continue;

                    if (!string.Equals(GetValue(root, "PluginKind"), "QuasarUiPlugin", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var catalogId = GetValue(root, "Id");
                    if (string.IsNullOrWhiteSpace(catalogId))
                        continue;

                    entries[catalogId] = new QuasarUiPluginHubEntry
                    {
                        CatalogId = catalogId,
                        RepoId = GetValue(root, "RepoId"),
                        FriendlyName = GetValue(root, "FriendlyName", catalogId),
                        Author = GetValue(root, "Author"),
                        Tooltip = GetValue(root, "Tooltip"),
                        Description = GetValue(root, "Description"),
                        PluginKind = GetValue(root, "PluginKind"),
                        ProjectPath = GetValue(root, "ProjectPath"),
                        PackageManifest = GetValue(root, "PackageManifest", QuasarPluginPackageManifestReader.ManifestFileName),
                        QuasarVersion = GetValue(root, "QuasarVersion"),
                        Commit = GetValue(root, "Commit"),
                        ManifestRepo = DefaultHubRepo,
                        ManifestBranch = DefaultHubBranch,
                        ManifestFile = GetArchiveEntryRelativePath(entry.FullName),
                        Hidden = GetBoolean(root, "Hidden"),
                        Recommended = GetBoolean(root, "Recommended"),
                        ImplicitLoading = GetBoolean(root, "ImplicitLoading"),
                        DependencyIds = GetList(root, "DependencyIds", "DependencyId"),
                        CompanionPluginIds = GetList(root, "CompanionPluginIds", "CompanionPluginId"),
                        Platforms = GetList(root, "Platforms", "Platform"),
                    };
                }
                catch (Exception exception)
                {
                    _logger.LogDebug(exception, "Failed to parse Quasar Hub entry {EntryName}", entry.FullName);
                }
            }

            var normalized = entries.Values
                .OrderBy(entry => entry.Hidden)
                .ThenByDescending(entry => entry.Recommended)
                .ThenBy(entry => entry.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.CatalogId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            lock (_sync)
                _entries = normalized;

            LastRefreshUtc = DateTimeOffset.UtcNow;
            LastError = string.Empty;
            await SaveCacheAsync(normalized, cancellationToken);
            await InstallOrUpdateImplicitPluginsAsync(normalized, cancellationToken);
            Changed?.Invoke();
            _logger.LogInformation("Downloaded Quasar Hub catalog with {Count} entries.", normalized.Count);
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
            Changed?.Invoke();
            _logger.LogWarning(exception, "Failed to refresh Quasar Hub catalog.");
            throw;
        }
    }

    public QuasarUiPluginInstallState GetInstallState(QuasarUiPluginHubEntry entry)
    {
        var installDirectory = GetInstallDirectory(entry);
        var manifestPath = Path.Combine(installDirectory, QuasarPluginPackageManifestReader.ManifestFileName);
        var metadata = ReadInstallMetadata(installDirectory);

        QuasarPluginManifest? manifest = null;
        string error = string.Empty;
        if (File.Exists(manifestPath))
        {
            try
            {
                manifest = QuasarPluginPackageManifestReader.Read(manifestPath);
            }
            catch (Exception exception)
            {
                error = exception.Message;
            }
        }

        var runtimePluginId = manifest?.Id ?? string.Empty;
        var pluginState = string.IsNullOrWhiteSpace(runtimePluginId)
            ? new QuasarUiPluginPackageState { Enabled = true }
            : _pluginStates.GetState(runtimePluginId);

        return new QuasarUiPluginInstallState
        {
            InstallDirectory = installDirectory,
            Installed = Directory.Exists(installDirectory),
            ManifestPath = manifestPath,
            RuntimePluginId = runtimePluginId,
            RuntimeDisplayName = manifest?.DisplayName ?? string.Empty,
            InstalledCommit = metadata?.Commit ?? string.Empty,
            InstalledAtUtc = metadata?.InstalledAtUtc,
            CompanionUpdatedAtUtc = metadata?.CompanionUpdatedAtUtc,
            CompanionRuntimeIds = metadata?.CompanionUpdatedAtUtc is null ? [] : entry.CompanionPluginIds
                .Concat(manifest?.CompanionPluginManifests.Select(companion => companion.Id) ?? [])
                .Concat(manifest?.CompanionPluginManifests.Where(companion => companion.IsOwned)
                    .Select(companion => Path.GetFileNameWithoutExtension(DedicatedServerRuntimePreparer.GetCompanionEntryAssemblyName(companion))) ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Enabled = pluginState.Enabled,
            ImplicitInstallSuppressed = _pluginStates.IsImplicitInstallSuppressed(entry.CatalogId),
            Error = error,
        };
    }

    public async Task InstallOrUpdateAsync(QuasarUiPluginHubEntry entry,
        CancellationToken cancellationToken = default, bool enableAfterInstall = true, IProgress<string>? progress = null)
    {
        await _installGate.WaitAsync(cancellationToken);
        try { await InstallOrUpdateCoreAsync(entry, cancellationToken, enableAfterInstall, progress); }
        finally { _installGate.Release(); }
    }

    public static bool HasUpdate(QuasarUiPluginHubEntry entry, QuasarUiPluginInstallState state) =>
        state.Installed && !string.IsNullOrWhiteSpace(state.InstalledCommit)
        && !string.IsNullOrWhiteSpace(entry.Commit)
        && !string.Equals(state.InstalledCommit, entry.Commit, StringComparison.OrdinalIgnoreCase);

    internal static bool CanAutomaticallyUpdate(QuasarUiPluginHubEntry entry, QuasarUiPluginInstallState state, string version) =>
        state.Enabled && string.IsNullOrWhiteSpace(state.Error) && HasUpdate(entry, state) && SupportsAutomaticUpdate(entry, version);

    internal static bool SupportsAutomaticUpdate(QuasarUiPluginHubEntry entry, string version)
    {
        // Catalogs currently use exact versions or minimum versions. Unknown constraints
        // require manual review instead of automatically installing an incompatible plugin.
        if (!System.Version.TryParse(version.Split('-')[0], out _)) return false;
        var requirement = entry.QuasarVersion.Trim();
        if (requirement.Length == 0) return true;
        var minimum = requirement.StartsWith(">=", StringComparison.Ordinal);
        var target = (minimum ? requirement[2..] : requirement).Trim();
        if (!System.Version.TryParse(target, out _)) return false;
        return minimum ? !QuasarReleaseVersion.IsNewer(target, version)
            : string.Equals(QuasarReleaseVersion.Normalize(target), QuasarReleaseVersion.Normalize(version), StringComparison.OrdinalIgnoreCase);
    }

    private async Task InstallOrUpdateCoreAsync(
        QuasarUiPluginHubEntry entry,
        CancellationToken cancellationToken = default,
        bool? enableAfterInstall = true, IProgress<string>? progress = null)
    {
        using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
        var sdkStatus = RefreshDotNetSdkStatus();
        if (!sdkStatus.CanBuildUiPlugins)
            throw new InvalidOperationException(sdkStatus.Message);

        if (string.IsNullOrWhiteSpace(entry.RepoId))
            throw new InvalidOperationException("Quasar Hub entry has no repository.");

        if (string.IsNullOrWhiteSpace(entry.Commit))
            throw new InvalidOperationException("Quasar Hub entry has no pinned commit.");

        var packageManifest = string.IsNullOrWhiteSpace(entry.PackageManifest)
            ? QuasarPluginPackageManifestReader.ManifestFileName
            : entry.PackageManifest.Trim().Replace('\\', '/');
        if (!string.Equals(packageManifest, QuasarPluginPackageManifestReader.ManifestFileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only root quasar-plugin.json package manifests are supported in this installer.");

        var installDirectory = GetInstallDirectory(entry);
        var previousMetadata = ReadInstallMetadata(installDirectory);
        var installerRoot = GetInstallerCacheDirectory();
        var stagingDirectory = Path.Combine(installerRoot, $"staging-{SanitizePathSegment(entry.CatalogId)}-{Guid.NewGuid():N}");
        var backupDirectory = Path.Combine(installerRoot, $"backup-{SanitizePathSegment(entry.CatalogId)}-{Guid.NewGuid():N}");
        var installDirectoryReplaced = false;

        Directory.CreateDirectory(installerRoot);
        Directory.CreateDirectory(stagingDirectory);

        try
        {
            OperationStageProgress.Report(progress, 1, 4, "Preparing the pinned plugin source…");
            var repositoryRoot = await PrepareRepositoryRootAsync(entry, stagingDirectory, cancellationToken);

            var manifestPath = Path.Combine(repositoryRoot, QuasarPluginPackageManifestReader.ManifestFileName);
            var manifest = QuasarPluginPackageManifestReader.Read(manifestPath);

            var projectPath = Path.GetFullPath(Path.Combine(repositoryRoot, manifest.ProjectPath));
            if (!File.Exists(projectPath))
                throw new FileNotFoundException("Quasar UI plugin project file was not found.", projectPath);

            OperationStageProgress.Report(progress, 2, 4, "Building the UI plugin…");
            await RunQuasarUiPluginBuildAsync(projectPath, cancellationToken);
            OperationStageProgress.Report(progress, 3, 4, "Checking and building companion plugins…");
            await BuildOwnedCompanionPluginsAsync(repositoryRoot, manifest, cancellationToken);

            OperationStageProgress.Report(progress, 4, 4, "Installing the built plugin…");
            if (Directory.Exists(installDirectory))
                Directory.Move(installDirectory, backupDirectory);

            Directory.CreateDirectory(Path.GetDirectoryName(installDirectory)!);
            Directory.Move(repositoryRoot, installDirectory);
            installDirectoryReplaced = true;
            await WriteInstallMetadataAsync(installDirectory, entry, manifest, previousMetadata, cancellationToken);
            if (enableAfterInstall is { } enabled)
                await _pluginStates.SetEnabledAsync(manifest.Id, enabled, cancellationToken);
            await _pluginStates.SetImplicitInstallSuppressedAsync(
                entry.CatalogId,
                suppressed: false,
                cancellationToken: cancellationToken);

            if (Directory.Exists(backupDirectory))
                Directory.Delete(backupDirectory, recursive: true);

            _logger.LogInformation(
                "Installed Quasar UI plugin {Plugin} from {Repo}@{Commit} into {Directory}.",
                entry.FriendlyName,
                entry.RepoId,
                entry.Commit,
                installDirectory);
            _packageChangesPending = true;
        }
        catch
        {
            if (Directory.Exists(backupDirectory))
            {
                if (installDirectoryReplaced)
                    TryDeleteDirectory(installDirectory);
                Directory.Move(backupDirectory, installDirectory);
            }
            else if (installDirectoryReplaced && Directory.Exists(installDirectory))
            {
                TryDeleteDirectory(installDirectory);
            }

            throw;
        }
        finally
        {
            TryDeleteDirectory(stagingDirectory);
            TryDeleteDirectory(backupDirectory);
            Changed?.Invoke();
        }
    }

    private async Task InstallOrUpdateImplicitPluginsAsync(
        IReadOnlyList<QuasarUiPluginHubEntry> entries,
        CancellationToken cancellationToken)
    {
        if (_uiPluginCatalog.SafeMode)
            return;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await _installGate.WaitAsync(cancellationToken);
            try
            {
                var installState = GetInstallState(entry);
                var autoUpdate = _updateOptions.AutoUpdateUiPlugins && _webOptions.RestartCapability.CanRestart
                    && CanAutomaticallyUpdate(entry, installState, _webOptions.Version);
                if (!autoUpdate && !ShouldInstallImplicitPlugin(entry, _pluginStates)) continue;
                // Implicit catalog entries may install initially; all installed revisions follow the update policy.
                if (installState.Installed && !autoUpdate) continue;
                var currentCommitInstalled = installState.Installed &&
                    string.Equals(installState.InstalledCommit, entry.Commit, StringComparison.OrdinalIgnoreCase);
                if (currentCommitInstalled && string.IsNullOrWhiteSpace(installState.Error))
                    continue;

                if (string.IsNullOrWhiteSpace(entry.RepoId) || string.IsNullOrWhiteSpace(entry.Commit))
                {
                    _logger.LogWarning(
                        "Scheduled Quasar UI plugin {Plugin} cannot be installed because its Quasar Hub entry has no repository or commit.",
                        GetEntryLogName(entry));
                    continue;
                }

                bool? enableAfterInstall = installState.Installed ? null : true;
                try
                {
                    await InstallOrUpdateCoreAsync(entry, cancellationToken, enableAfterInstall);
                    if (autoUpdate) AutomaticRestartPending = true;
                    _logger.LogInformation(
                        "Scheduled Quasar UI plugin {Plugin} installed or updated from Quasar Hub.",
                        GetEntryLogName(entry));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        exception,
                        "Scheduled Quasar UI plugin {Plugin} install or update failed.",
                        GetEntryLogName(entry));
                }
            }
            finally { _installGate.Release(); }
        }
    }

    public async Task RemoveAsync(QuasarUiPluginHubEntry entry, CancellationToken cancellationToken = default)
    {
        await _installGate.WaitAsync(cancellationToken);
        try
        {
            var installState = GetInstallState(entry);
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            var installDirectory = GetInstallDirectory(entry);
            await _pluginStates.SetImplicitInstallSuppressedAsync(
                entry.CatalogId,
                suppressed: true,
                cancellationToken: cancellationToken);
            if (Directory.Exists(installDirectory))
                Directory.Delete(installDirectory, recursive: true);

            if (!string.IsNullOrWhiteSpace(installState.RuntimePluginId))
                await _pluginStates.RemoveAsync(installState.RuntimePluginId, cancellationToken);

            _packageChangesPending = true;
            Changed?.Invoke();
            _logger.LogInformation("Removed Quasar UI plugin package {Plugin} from {Directory}.", entry.FriendlyName, installDirectory);
        }
        finally { _installGate.Release(); }
    }

    public string GetInstallDirectory(QuasarUiPluginHubEntry entry) =>
        Path.Combine(GetPluginRootDirectory(), SanitizePathSegment(GetInstallKey(entry)));

    public static string GetRepositoryUrl(string sourceRepo) => QuasarUiPluginHubEntry.GetRepositoryUrl(sourceRepo);

    private async Task DownloadArchiveAsync(QuasarUiPluginHubEntry entry, string archivePath, CancellationToken cancellationToken)
    {
        var archiveUrl = $"https://github.com/{entry.RepoId.Trim().Trim('/')}/archive/{entry.Commit.Trim()}.zip";
        using var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(5);

        await using var stream = await client.GetStreamAsync(archiveUrl, cancellationToken);
        await using var output = File.Create(archivePath);
        await stream.CopyToAsync(output, cancellationToken);
    }

    private async Task<string> PrepareRepositoryRootAsync(
        QuasarUiPluginHubEntry entry,
        string stagingDirectory,
        CancellationToken cancellationToken)
    {
        var archivePath = Path.Combine(stagingDirectory, "source.zip");
        await DownloadArchiveAsync(entry, archivePath, cancellationToken);

        var extractDirectory = Path.Combine(stagingDirectory, "extract");
        ZipFile.ExtractToDirectory(archivePath, extractDirectory);
        return GetExtractedRepositoryRoot(extractDirectory);
    }

    private async Task BuildOwnedCompanionPluginsAsync(
        string repositoryRoot,
        QuasarPluginManifest manifest,
        CancellationToken cancellationToken)
    {
        foreach (var companion in manifest.CompanionPluginManifests.Where(companion => companion.IsOwned))
        {
            var projectPath = Path.GetFullPath(Path.Combine(repositoryRoot, companion.ProjectPath!));
            EnsurePathInside(repositoryRoot, projectPath, "Companion plugin project path escapes the plugin repository.");
            if (!File.Exists(projectPath))
                throw new FileNotFoundException($"Companion plugin project file was not found for '{companion.Id}'.", projectPath);

            var outputDirectory = Path.Combine(
                repositoryRoot,
                CompanionOutputRelativeDirectory,
                SanitizePathSegment(companion.Id));
            TryDeleteDirectory(outputDirectory);
            Directory.CreateDirectory(outputDirectory);

            await RunCompanionPluginBuildAsync(projectPath, outputDirectory, cancellationToken);
        }
    }

    private async Task RunQuasarUiPluginBuildAsync(string projectPath, CancellationToken cancellationToken)
    {
        var buildConfiguration = GetBuildConfiguration();
        var startInfo = _managedDotNetSdk.CreateBuildProcessStartInfo();
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(projectPath);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(buildConfiguration);
        startInfo.ArgumentList.Add("-v:minimal");

        var abstractionsAssemblyPath = GetPluginAbstractionsAssemblyPath();
        if (string.IsNullOrWhiteSpace(abstractionsAssemblyPath))
        {
            throw new InvalidOperationException(
                "Quasar.Plugin.Abstractions.dll was not found on disk. Quasar UI plugin installs require the abstraction assembly beside the running worker so plugin adapters can build against the active contract.");
        }

        startInfo.ArgumentList.Add($"-p:QuasarPluginAbstractionsAssembly={abstractionsAssemblyPath}");

        // Optional for compatibility with older workers that predate the
        // native UI contract. When present, a plugin may reference it; when
        // absent, its build simply sees no QuasarUiAbstractionsAssembly and
        // should fall back to its own project reference or skip UI hosts.
        var uiAbstractionsAssemblyPath = GetUiAbstractionsAssemblyPath();
        if (!string.IsNullOrWhiteSpace(uiAbstractionsAssemblyPath))
            startInfo.ArgumentList.Add($"-p:QuasarUiAbstractionsAssembly={uiAbstractionsAssemblyPath}");

        await RunProcessAsync(startInfo, "dotnet build", cancellationToken);
    }

    private async Task RunCompanionPluginBuildAsync(
        string projectPath,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        var buildConfiguration = GetBuildConfiguration();
        var startInfo = _managedDotNetSdk.CreateBuildProcessStartInfo();
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(projectPath);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(buildConfiguration);
        startInfo.ArgumentList.Add("-v:minimal");
        startInfo.ArgumentList.Add("-o");
        startInfo.ArgumentList.Add(outputDirectory);
        startInfo.ArgumentList.Add("-p:Platform=x64");
        startInfo.ArgumentList.Add("-p:CopyLocalLockFileAssemblies=true");

        var protocolAssemblyPath = GetMagnetarProtocolAssemblyPath();
        if (string.IsNullOrWhiteSpace(protocolAssemblyPath))
        {
            throw new InvalidOperationException(
                "Magnetar.Protocol.dll was not found on disk. Quasar UI plugin companion builds require the protocol assembly from the running Quasar worker or staged Agent folder.");
        }

        startInfo.ArgumentList.Add($"-p:MagnetarProtocolAssembly={protocolAssemblyPath}");

        // Companion plugins reference the Space Engineers DedicatedServer64 assemblies via
        // the $(DS64) property. Point that at Quasar's managed DS install so the plugin builds
        // against the internal runtime instead of requiring a separately-installed DS64. When no
        // managed install is present the property is left unset and the project's own $(DS64)
        // fallbacks (registry / Steam library path) take over.
        var dedicatedServer64Path = _dedicatedServerRuntimeResolver.ResolveInstalledDedicatedServer64Path();
        if (!string.IsNullOrWhiteSpace(dedicatedServer64Path))
            startInfo.ArgumentList.Add($"-p:DS64={dedicatedServer64Path}");

        // Companion plugins also reference PluginSdk.dll via the $(Magnetar) property (which
        // defaults to a separately-installed %APPDATA%/Magnetar). Point it at Quasar's managed
        // Magnetar install so PluginSdk resolves from the internal runtime; when that install is
        // missing the property is left unset and the project's own $(Magnetar) fallback applies.
        var magnetarInstallDirectory = _dedicatedServerRuntimeResolver.ResolveInstalledMagnetarInstallDirectory();
        if (!string.IsNullOrWhiteSpace(magnetarInstallDirectory))
            startInfo.ArgumentList.Add($"-p:Magnetar={magnetarInstallDirectory}");

        await RunProcessAsync(startInfo, "dotnet build", cancellationToken);
    }

    private static string GetPluginAbstractionsAssemblyPath()
    {
        return EnumerateInstallCandidateDirectories()
            .Select(directory => Path.Combine(directory, PluginAbstractionsAssemblyFileName))
            .FirstOrDefault(File.Exists)
            ?? string.Empty;
    }

    /// <summary>
    /// Finds the <c>Quasar.Ui.Abstractions.dll</c> that matches the running
    /// host. The path is passed to plugin builds as
    /// <c>QuasarUiAbstractionsAssembly</c> so a browser plugin compiles against
    /// the exact contract of the running host.
    /// </summary>
    /// <remarks>
    /// Only the worker directory and the Quasar data directory are searched;
    /// the working directory and adjacent installs are not trusted. A file
    /// whose assembly name or version does not match the host is ignored.
    /// </remarks>
    /// <returns>The full path, or an empty string on older installs that do not
    /// ship the contract yet.</returns>
    private static string GetUiAbstractionsAssemblyPath()
    {
        var host = typeof(Quasar.Ui.IQuasarDialogService).Assembly.GetName();
        foreach (var directory in new[] { AppContext.BaseDirectory, MagnetarPaths.GetQuasarDirectory() })
        {
            var path = Path.Combine(directory, UiAbstractionsAssemblyFileName);
            if (File.Exists(path) && IsMatchingUiAbstractionsAssembly(path, host))
                return path;
        }

        return string.Empty;
    }

    private static bool IsMatchingUiAbstractionsAssembly(string path, AssemblyName host)
    {
        try
        {
            var candidate = AssemblyName.GetAssemblyName(path);
            return string.Equals(candidate.Name, host.Name, StringComparison.OrdinalIgnoreCase)
                && candidate.Version == host.Version;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
        catch (FileLoadException)
        {
            return false;
        }
    }

    private static string GetMagnetarProtocolAssemblyPath()
    {
        foreach (var directory in EnumerateInstallCandidateDirectories())
        {
            var baseDirectoryPath = Path.Combine(directory, MagnetarProtocolAssemblyFileName);
            if (File.Exists(baseDirectoryPath))
                return baseDirectoryPath;

            var agentDirectoryPath = Path.Combine(directory, "Agent", MagnetarProtocolAssemblyFileName);
            if (File.Exists(agentDirectoryPath))
                return agentDirectoryPath;
        }

        return string.Empty;
    }

    private static async Task RunProcessAsync(ProcessStartInfo startInfo, string label, CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException($"Failed to start {label}.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            var output = string.Join(Environment.NewLine, [stdout.Trim(), stderr.Trim()])
                .Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(output)
                ? $"{label} failed with exit code {process.ExitCode}."
                : output);
        }
    }

    private string GetBuildConfiguration() =>
        Environment.GetEnvironmentVariable("QUASAR_UI_PLUGIN_BUILD_CONFIGURATION")
        ?? _configuration["Quasar:Plugins:BuildConfiguration"]
        ?? (_environment.IsDevelopment() ? "Debug" : "Release");

    private List<QuasarUiPluginHubEntry> LoadCache()
    {
        try
        {
            var path = GetCachePath();
            if (!File.Exists(path))
                return [];

            var json = File.ReadAllText(path);
            var cache = JsonSerializer.Deserialize<QuasarUiPluginHubCatalogCache>(json, JsonOptions);
            if (cache?.SchemaVersion != CacheSchemaVersion)
                return [];

            LastRefreshUtc = cache.LastRefreshUtc;
            return cache.Entries
                .Select(Clone)
                .OrderBy(entry => entry.Hidden)
                .ThenByDescending(entry => entry.Recommended)
                .ThenBy(entry => entry.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.CatalogId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Failed to load Quasar Hub catalog cache.");
            return [];
        }
    }

    private async Task SaveCacheAsync(IReadOnlyList<QuasarUiPluginHubEntry> entries, CancellationToken cancellationToken)
    {
        var payload = new QuasarUiPluginHubCatalogCache
        {
            SchemaVersion = CacheSchemaVersion,
            LastRefreshUtc = LastRefreshUtc,
            Entries = entries.Select(Clone).ToList(),
        };

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await AtomicFileWriter.WriteTextAsync(GetCachePath(), json, cancellationToken);
    }

    internal static async Task WriteInstallMetadataAsync(
        string installDirectory,
        QuasarUiPluginHubEntry entry,
        QuasarPluginManifest manifest,
        QuasarUiPluginInstallMetadata? previous,
        CancellationToken cancellationToken)
    {
        var installedAt = DateTimeOffset.UtcNow;
        var hasCompanion = manifest.CompanionPluginManifests.Count > 0 || entry.CompanionPluginIds.Count > 0;
        var changedRevision = !string.IsNullOrWhiteSpace(previous?.Commit)
            && !string.Equals(previous.Commit, entry.Commit, StringComparison.OrdinalIgnoreCase);
        var metadata = new QuasarUiPluginInstallMetadata
        {
            CatalogId = entry.CatalogId,
            RepoId = entry.RepoId,
            Commit = entry.Commit,
            RuntimePluginId = manifest.Id,
            RuntimeDisplayName = manifest.DisplayName,
            InstalledAtUtc = installedAt,
            CompanionUpdatedAtUtc = hasCompanion
                ? changedRevision ? installedAt : previous?.CompanionUpdatedAtUtc
                : null,
        };

        var json = JsonSerializer.Serialize(metadata, JsonOptions);
        await AtomicFileWriter.WriteTextAsync(Path.Combine(installDirectory, InstallMetadataFileName), json, cancellationToken);
    }

    internal static QuasarUiPluginInstallMetadata? ReadInstallMetadata(string installDirectory)
    {
        var path = Path.Combine(installDirectory, InstallMetadataFileName);
        try
        {
            if (!File.Exists(path))
                return null;

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<QuasarUiPluginInstallMetadata>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static string GetExtractedRepositoryRoot(string extractDirectory)
    {
        var childDirectories = Directory.EnumerateDirectories(extractDirectory).ToList();
        return childDirectories.Count == 1
            ? childDirectories[0]
            : extractDirectory;
    }

    private static string GetValue(XElement root, string name, string fallback = "") =>
        root.Element(name)?.Value?.Trim() ?? fallback;

    private static bool GetBoolean(XElement root, string name)
    {
        return bool.TryParse(root.Element(name)?.Value?.Trim(), out var value) && value;
    }

    private static IReadOnlyList<string> GetList(XElement root, string containerName, string itemName)
    {
        var container = root.Element(containerName);
        if (container is null)
            return [];

        var values = container.Elements(itemName)
            .Select(element => element.Value?.Trim() ?? string.Empty)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();
        if (values.Count > 0)
            return values;

        return (container.Value ?? string.Empty)
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();
    }

    private static string GetArchiveEntryRelativePath(string fullName)
    {
        var normalized = (fullName ?? string.Empty).Replace('\\', '/').Trim('/');
        var slash = normalized.IndexOf('/', StringComparison.Ordinal);
        return slash >= 0 ? normalized[(slash + 1)..] : normalized;
    }

    private static QuasarUiPluginHubEntry Clone(QuasarUiPluginHubEntry entry) =>
        new()
        {
            CatalogId = entry.CatalogId,
            RepoId = entry.RepoId,
            FriendlyName = entry.FriendlyName,
            Author = entry.Author,
            Tooltip = entry.Tooltip,
            Description = entry.Description,
            PluginKind = entry.PluginKind,
            ProjectPath = entry.ProjectPath,
            PackageManifest = entry.PackageManifest,
            QuasarVersion = entry.QuasarVersion,
            Commit = entry.Commit,
            ManifestRepo = entry.ManifestRepo,
            ManifestBranch = entry.ManifestBranch,
            ManifestFile = entry.ManifestFile,
            Hidden = entry.Hidden,
            Recommended = entry.Recommended,
            ImplicitLoading = entry.ImplicitLoading,
            DependencyIds = entry.DependencyIds.ToList(),
            CompanionPluginIds = entry.CompanionPluginIds.ToList(),
            Platforms = entry.Platforms.ToList(),
        };

    private static string GetEntryLogName(QuasarUiPluginHubEntry entry) =>
        string.IsNullOrWhiteSpace(entry.FriendlyName) ? entry.CatalogId : entry.FriendlyName;

    internal static bool ShouldInstallImplicitPlugin(
        QuasarUiPluginHubEntry entry,
        QuasarUiPluginStateStore pluginStates) =>
        entry.ImplicitLoading && !pluginStates.IsImplicitInstallSuppressed(entry.CatalogId);

    private static string GetInstallKey(QuasarUiPluginHubEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.CatalogId))
            return entry.CatalogId;

        return string.IsNullOrWhiteSpace(entry.RepoId)
            ? entry.FriendlyName
            : entry.RepoId.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? entry.RepoId;
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (value ?? string.Empty).Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var sanitized = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "plugin" : sanitized;
    }

    private static void EnsurePathInside(string rootDirectory, string path, string message)
    {
        var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(path);
        if (!candidate.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException(message);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static IEnumerable<string> EnumerateInstallCandidateDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in EnumerateRawInstallCandidateDirectories())
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;

            var fullPath = Path.GetFullPath(directory.Trim());
            if (seen.Add(fullPath))
                yield return fullPath;
        }
    }

    private static IEnumerable<string?> EnumerateRawInstallCandidateDirectories()
    {
        yield return Environment.GetEnvironmentVariable("QUASAR_INSTALL_DIR");
        yield return MagnetarPaths.GetQuasarDirectory();
        yield return AppContext.BaseDirectory;
        yield return Directory.GetCurrentDirectory();
    }

    private static string GetPluginRootDirectory() =>
        Path.Combine(MagnetarPaths.GetQuasarDirectory(), "Plugins");

    private static string GetInstallerCacheDirectory() =>
        Path.Combine(MagnetarPaths.GetQuasarDirectory(), "Caches", "ui-plugin-installer");

    private static string GetCachePath() =>
        Path.Combine(MagnetarPaths.GetQuasarDirectory(), "Caches", "ui-plugin-hub-catalog.json");

    private sealed class QuasarUiPluginHubCatalogCache
    {
        public int SchemaVersion { get; set; } = CacheSchemaVersion;

        public DateTimeOffset? LastRefreshUtc { get; set; }

        public List<QuasarUiPluginHubEntry> Entries { get; set; } = [];
    }

}

public sealed class QuasarUiPluginInstallMetadata
{
    public string CatalogId { get; set; } = string.Empty;

    public string RepoId { get; set; } = string.Empty;

    public string Commit { get; set; } = string.Empty;

    public string RuntimePluginId { get; set; } = string.Empty;

    public string RuntimeDisplayName { get; set; } = string.Empty;

    public DateTimeOffset InstalledAtUtc { get; set; }

    public DateTimeOffset? CompanionUpdatedAtUtc { get; set; }
}
