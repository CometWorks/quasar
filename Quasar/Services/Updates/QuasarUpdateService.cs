using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Magnetar.Protocol.Runtime;
using Quasar.Services;
using Quasar.Updates;

namespace Quasar.Services.Updates;

public sealed class QuasarUpdateService : BackgroundService
{
    private const string AppSettingsFileName = "appsettings.json";
    private const string AppSettingsReleaseBaseFileName = ".quasar-appsettings-release-base.json";
    private static readonly TimeSpan GitHubTokenExpiryWarningWindow = TimeSpan.FromDays(14);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly QuasarUpdateOptions _options;
    private readonly WebServiceOptions _webOptions;
    private readonly GitHubUpdateCredentialsCatalog _githubCredentials;
    private readonly ILogger<QuasarUpdateService> _logger;
    internal SemaphoreSlim MaintenanceGate { get; } = new(1, 1);
    private readonly object _sync = new();
    private QuasarUpdateSnapshot _snapshot;
    private DateTimeOffset? _githubTokenExpiresAtUtc;
    private bool _githubTokenRejected;

    public QuasarUpdateService(
        IHttpClientFactory httpClientFactory,
        QuasarUpdateOptions options,
        WebServiceOptions webOptions,
        GitHubUpdateCredentialsCatalog githubCredentials,
        ILogger<QuasarUpdateService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _webOptions = webOptions;
        _githubCredentials = githubCredentials;
        _logger = logger;
        _githubCredentials.Changed += OnGitHubCredentialsChanged;
        _snapshot = new QuasarUpdateSnapshot
        {
            Enabled = options.Enabled,
            SupportedPlatform = OperatingSystem.IsLinux() || OperatingSystem.IsWindows(),
            CurrentVersion = webOptions.Version,
            CurrentBootstrapVersion = webOptions.BootstrapVersion,
            IncludePrerelease = options.IncludePrerelease,
            AutoStageWebUpdates = options.AutoStageWebUpdates,
            GitHubTokenConfigured = githubCredentials.HasToken,
            GitHubTokenSaved = githubCredentials.HasSavedToken,
            GitHubTokenVariableName = githubCredentials.TokenVariableName,
            Status = QuasarUpdateStatus.Idle,
            Message = options.Enabled
                ? "Update checks pending."
                : "Update checks disabled.",
            LastChangedUtc = DateTimeOffset.UtcNow,
        };
        if (QuasarUpdateJournal.Read() is { WebStageDirectory.Length: > 0 } operation && Directory.Exists(operation.WebStageDirectory))
        {
            var conflict = HasUnresolvedAppSettingsConflict(operation.WebStageDirectory);
            _snapshot = _snapshot with { SelectedWebVersion = operation.Version,
                Web = new QuasarUpdateCandidate { Version = operation.Version, StagedDirectory = operation.WebStageDirectory, IsStaged = !conflict, IsNewer = IsNewerVersion(operation.Version, webOptions.Version) },
                AppSettingsConflict = conflict, AppSettingsConflictPath = Path.Combine(operation.WebStageDirectory, AppSettingsFileName), AppSettingsConflictMessage = operation.Message };
        }
    }

    public override void Dispose()
    {
        _githubCredentials.Changed -= OnGitHubCredentialsChanged;
        base.Dispose();
    }

    public event Action? Changed;

    public QuasarUpdateSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            var operation = QuasarUpdateJournal.Read();
            var snapshot = _snapshot;
            if (operation is { WebStageDirectory.Length: > 0, Stage: not (UpdateStage.Healthy or UpdateStage.Abandoned) } &&
                Directory.Exists(operation.WebStageDirectory) && snapshot.SelectedWebVersion == operation.Version)
            {
                var conflict = HasUnresolvedAppSettingsConflict(operation.WebStageDirectory);
                snapshot = snapshot with { Web = (snapshot.Web ?? new QuasarUpdateCandidate()) with {
                    Version = operation.Version, StagedDirectory = operation.WebStageDirectory, IsStaged = !conflict,
                    IsCurrent = operation.Version == _webOptions.Version, IsNewer = IsNewerVersion(operation.Version, _webOptions.Version) },
                    AppSettingsConflict = conflict, AppSettingsConflictPath = Path.Combine(operation.WebStageDirectory, AppSettingsFileName), AppSettingsConflictMessage = operation.Message };
            }
            return snapshot with
            {
                Operation = operation,
                RestartCapability = BootstrapUpdateSupport.Read(),
                Web = snapshot.Web is null ? null : snapshot.Web with { },
                WebReleases = _snapshot.WebReleases.Select(candidate => candidate with { }).ToArray(),
                Bootstrap = _snapshot.Bootstrap is null ? null : _snapshot.Bootstrap with { },
            };
        }
    }

    public async Task SetAutoApplyUpdatesAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await PersistUpdateBooleanAsync("AutoApplyUpdates", enabled, cancellationToken);
            _options.AutoApplyUpdates = enabled;
            SetSnapshot(_snapshot with { Message = "Automatic Quasar update policy saved." });
        }
        finally { MaintenanceGate.Release(); }
    }

    public async Task SetAutoUpdateUiPluginsAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await PersistUpdateBooleanAsync("AutoUpdateUiPlugins", enabled, cancellationToken);
            _options.AutoUpdateUiPlugins = enabled;
            SetSnapshot(_snapshot with { Message = "Automatic UI plugin update policy saved." });
        }
        finally { MaintenanceGate.Release(); }
    }

    public async Task SetIncludePrereleaseAsync(bool includePrerelease, CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await PersistUpdateBooleanAsync("IncludePrerelease", includePrerelease, cancellationToken).ConfigureAwait(false);
            _options.IncludePrerelease = includePrerelease;

            SetSnapshot(_snapshot with
            {
                Message = includePrerelease
                    ? "Prerelease versions are enabled for selection."
                    : "Stable update stream enabled.",
                Status = QuasarUpdateStatus.Idle,
            });

        }
        finally { MaintenanceGate.Release(); }
    }

    public async Task SetAutoStageWebUpdatesAsync(bool autoStageWebUpdates, CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await PersistUpdateBooleanAsync("AutoStageWebUpdates", autoStageWebUpdates, cancellationToken).ConfigureAwait(false);
            _options.AutoStageWebUpdates = autoStageWebUpdates;

            SetSnapshot(_snapshot with
            {
                Message = autoStageWebUpdates
                    ? "Automatic UI update staging enabled."
                    : "Manual UI update staging enabled.",
                Status = QuasarUpdateStatus.Idle,
            });

        }
        finally { MaintenanceGate.Release(); }
    }

    public async Task SelectWebReleaseAsync(string version, CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var normalizedVersion = QuasarReleaseVersion.Normalize(version);
            var selected = _snapshot.WebReleases.FirstOrDefault(candidate =>
                string.Equals(candidate.Version, normalizedVersion, StringComparison.OrdinalIgnoreCase));

            SetSnapshot(_snapshot with
            {
                Web = selected,
                SelectedWebVersion = selected?.Version ?? string.Empty,
                Message = selected is null
                    ? "No Quasar UI release selected."
                    : BuildSelectedWebReleaseMessage(selected),
                Status = selected is null
                    ? QuasarUpdateStatus.Idle
                    : selected.IsStaged ? QuasarUpdateStatus.Staged : QuasarUpdateStatus.UpdateQueued,
            });
        }
        finally { MaintenanceGate.Release(); }
    }

    public async Task CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            SetSnapshot(_snapshot with
            {
                Status = QuasarUpdateStatus.Idle,
                Message = "Update checks disabled.",
            });
            return;
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            SetSnapshot(_snapshot with
            {
                Status = QuasarUpdateStatus.Idle,
                Message = "Automatic updates are not supported on this platform.",
            });
            return;
        }

        await MaintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            SetSnapshot(_snapshot with
            {
                Status = QuasarUpdateStatus.Checking,
                Message = "Checking GitHub releases.",
            });

            var releases = await GetReleasesAsync(cancellationToken).ConfigureAwait(false);
            var webReleases = BuildCandidates(releases, _options.PackageAssetName, _webOptions.Version, requiresPrivilegedInstall: false)
                .Concat(string.IsNullOrWhiteSpace(_webOptions.BootstrapVersion) ? [] : BuildCandidates(releases, _options.WebAssetName, _webOptions.Version, requiresPrivilegedInstall: false))
                .DistinctBy(candidate => candidate.Version).ToArray();
            var bootstrap = BuildCandidates(
                    releases,
                    string.IsNullOrWhiteSpace(_webOptions.BootstrapVersion) ? _options.PackageAssetName : _options.BootstrapAssetName,
                    string.IsNullOrWhiteSpace(_webOptions.BootstrapVersion) ? _webOptions.Version : _webOptions.BootstrapVersion,
                    requiresPrivilegedInstall: true)
                .FirstOrDefault(candidate => candidate.IsNewer);

            if (webReleases.Length == 0 && bootstrap is null)
            {
                SetSnapshot(_snapshot with
                {
                    Status = QuasarUpdateStatus.Idle,
                    Message = "No GitHub release found.",
                    LastCheckedUtc = DateTimeOffset.UtcNow,
                    Web = null,
                    WebReleases = [],
                    SelectedWebVersion = string.Empty,
                    Bootstrap = null,
                });
                return;
            }

            var selectedWeb = SelectWebCandidate(webReleases, _snapshot.SelectedWebVersion);
            if (_options.AutoStageWebUpdates && selectedWeb?.IsNewer != true)
                selectedWeb = webReleases.FirstOrDefault(candidate => candidate.IsNewer) ?? selectedWeb;

            if (_options.AutoApplyUpdates && QuasarServiceInstallation.Current is null && !string.IsNullOrEmpty(_webOptions.BootstrapVersion))
            {
                var pair = SelectAutomaticRelease(webReleases,
                    BuildCandidates(releases, _options.BootstrapAssetName, _webOptions.BootstrapVersion, requiresPrivilegedInstall: true));
                selectedWeb = pair.Web;
                bootstrap = pair.Bootstrap;
            }

            SetSnapshot(_snapshot with
            {
                Status = webReleases.Any(candidate => candidate.IsNewer) || bootstrap is not null
                    ? QuasarUpdateStatus.UpdateQueued
                    : QuasarUpdateStatus.Idle,
                Message = webReleases.All(candidate => !candidate.IsNewer) && bootstrap is null
                    ? "No newer release found."
                    : BuildReleaseFoundMessage(webReleases.FirstOrDefault(candidate => candidate.IsNewer), bootstrap),
                LastCheckedUtc = DateTimeOffset.UtcNow,
                Web = selectedWeb,
                WebReleases = webReleases,
                SelectedWebVersion = selectedWeb?.Version ?? string.Empty,
                Bootstrap = bootstrap is { IsNewer: true } ? bootstrap : null,
            });

            if ((_options.AutoApplyUpdates || _options.AutoStageWebUpdates) && selectedWeb is { IsNewer: true } && selectedWeb.AssetName == _options.PackageAssetName)
            {
                var previous = QuasarUpdateJournal.Read();
                if (previous is null || previous.Stage == UpdateStage.Healthy && previous.Version != selectedWeb.Version ||
                    _options.AutoApplyUpdates && previous is { Stage: UpdateStage.Ready, ActivateWhenReady: false })
                    QuasarUpdateJournal.Submit(selectedWeb.Version, retry: false, stageOnly: !_options.AutoApplyUpdates);
            }

        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Quasar update check failed.");
            SetSnapshot(_snapshot with
            {
                Status = QuasarUpdateStatus.Failed,
                Message = exception.Message,
                LastCheckedUtc = DateTimeOffset.UtcNow,
            });
        }
        finally
        {
            MaintenanceGate.Release();
        }
    }

    public Task StageWebUpdateAsync(CancellationToken cancellationToken = default) =>
        StageWebUpdateAsync(forceAppSettingsOverride: false, cancellationToken);

    public async Task StageWebUpdateAsync(bool forceAppSettingsOverride, CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            await StageWebUpdateCoreAsync(forceAppSettingsOverride, cancellationToken);
        }
        finally { MaintenanceGate.Release(); }
    }

    private async Task StageWebUpdateCoreAsync(bool forceAppSettingsOverride, CancellationToken cancellationToken)
    {
        var candidate = GetSnapshot().Web;
        if (candidate is null)
            return;
        if (candidate.AssetName == _options.PackageAssetName)
            throw new InvalidOperationException("This is a complete Quasar package. Use Update Quasar to stage and verify the matching components.");

        if (candidate.IsCurrent)
            throw new InvalidOperationException($"Quasar UI {candidate.Version} is already active.");

        if (candidate.IsStaged && !string.IsNullOrWhiteSpace(candidate.StagedDirectory))
            return;

        SetSnapshot(_snapshot with
        {
            Status = QuasarUpdateStatus.Staging,
            Message = $"Downloading Quasar UI {candidate.Version}.",
        });

        var stageDirectory = Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), candidate.Version);
        var workerPath = Path.Combine(stageDirectory, QuasarWebReleaseLayout.WorkerExecutableFileName);
        var expectedSha256 = candidate.ExpectedSha256;
        if (!File.Exists(workerPath))
        {
            if (Directory.Exists(stageDirectory))
                Directory.Delete(stageDirectory, recursive: true);

            Directory.CreateDirectory(stageDirectory);
            var cacheDirectory = MagnetarPaths.GetQuasarManagedRuntimeCacheDirectory();
            Directory.CreateDirectory(cacheDirectory);
            var archivePath = Path.Combine(cacheDirectory, candidate.AssetName);

            using var client = CreateGitHubClient(TimeSpan.FromMinutes(10));
            using (var response = await client.GetAsync(candidate.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                ObserveGitHubTokenExpiration(response);
                response.EnsureSuccessStatusCode();
                await using var archive = File.Create(archivePath);
                await response.Content.CopyToAsync(archive, cancellationToken).ConfigureAwait(false);
            }

            expectedSha256 = await ResolveExpectedSha256Async(candidate, cancellationToken).ConfigureAwait(false);
            await VerifySha256Async(archivePath, expectedSha256, cancellationToken).ConfigureAwait(false);
            ExtractArchive(archivePath, stageDirectory);
            TryDeleteFile(archivePath);
        }

        QuasarWebReleaseLayout.ValidateDirectory(stageDirectory);
        var appSettingsResolution = await ResolveStagedAppSettingsAsync(
            stageDirectory,
            candidate.Version,
            forceAppSettingsOverride,
            cancellationToken).ConfigureAwait(false);

        if (appSettingsResolution.HasConflict)
        {
            SetSnapshot(_snapshot with
            {
                Status = QuasarUpdateStatus.Failed,
                Message = appSettingsResolution.Message,
                AppSettingsConflict = true,
                AppSettingsConflictPath = appSettingsResolution.Path,
                AppSettingsConflictMessage = appSettingsResolution.Message,
                Web = candidate with
                {
                    IsStaged = false,
                    StagedDirectory = stageDirectory,
                    ExpectedSha256 = expectedSha256,
                },
            });
            return;
        }

        EnsureExecutableBit(workerPath);
        var staged = candidate with
        {
            ExpectedSha256 = expectedSha256,
            IsStaged = true,
            StagedDirectory = stageDirectory,
        };

        var webReleases = _snapshot.WebReleases
            .Select(release => string.Equals(release.Version, staged.Version, StringComparison.OrdinalIgnoreCase)
                ? staged
                : release)
            .ToArray();

        SetSnapshot(_snapshot with
        {
            Status = QuasarUpdateStatus.Staged,
            Message = appSettingsResolution.Message,
            Web = staged,
            WebReleases = webReleases,
            SelectedWebVersion = staged.Version,
            AppSettingsConflict = false,
            AppSettingsConflictPath = string.Empty,
            AppSettingsConflictMessage = string.Empty,
        });
    }

    public async Task<(string Current, string Incoming)> ReadAppSettingsConflictDocumentsAsync(
        CancellationToken cancellationToken = default)
    {
        var stagedDirectory = GetSnapshot().Web?.StagedDirectory;
        if (string.IsNullOrWhiteSpace(stagedDirectory))
            return (string.Empty, string.Empty);

        var currentPath = ResolveCurrentAppSettingsPath(stagedDirectory);
        var incomingPath = Path.Combine(stagedDirectory, AppSettingsReleaseBaseFileName);
        var current = currentPath is not null
            ? await File.ReadAllTextAsync(currentPath, cancellationToken).ConfigureAwait(false)
            : string.Empty;
        var incoming = File.Exists(incomingPath)
            ? await File.ReadAllTextAsync(incomingPath, cancellationToken).ConfigureAwait(false)
            : string.Empty;

        return (current, incoming);
    }

    public async Task ResolveAppSettingsConflictAsync(string resolvedText, CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            using var maintenance = await QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            var snapshot = GetSnapshot();
            var candidate = snapshot.Web;
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.StagedDirectory))
                throw new InvalidOperationException("No staged appsettings.json conflict is available to resolve.");

            var appSettingsPath = snapshot.AppSettingsConflictPath;
            if (string.IsNullOrWhiteSpace(appSettingsPath))
                appSettingsPath = Path.Combine(candidate.StagedDirectory, AppSettingsFileName);

            if (ContainsConflictMarkers(resolvedText))
                throw new InvalidOperationException("Resolve all conflict markers before saving appsettings.json.");

            var resolved = ParseJsonObject(resolvedText, "resolved appsettings.json");
            await AtomicFileWriter.WritePrivateTextAsync(appSettingsPath, FormatJson(resolved), cancellationToken).ConfigureAwait(false);

            var releaseBasePath = Path.Combine(candidate.StagedDirectory, AppSettingsReleaseBaseFileName);
            if (File.Exists(releaseBasePath))
            {
                var releaseBase = await ReadJsonObjectAsync(releaseBasePath, "release appsettings.json", cancellationToken).ConfigureAwait(false);
                await PersistAppSettingsBaseAsync(releaseBase, cancellationToken).ConfigureAwait(false);
                TryDeleteFile(releaseBasePath);
            }

            if (QuasarUpdateJournal.Read() is { } operation && operation.Version == candidate.Version && operation.WebStageDirectory == candidate.StagedDirectory)
                QuasarUpdateJournal.Write(operation with { ResolvedSettings = appSettingsPath });
            if (QuasarUpdateJournal.Read()?.WebStageDirectory != candidate.StagedDirectory)
            {
                QuasarWebReleaseLayout.ValidateDirectory(candidate.StagedDirectory);
                EnsureExecutableBit(Path.Combine(candidate.StagedDirectory, QuasarWebReleaseLayout.WorkerExecutableFileName));
            }

            var staged = candidate with
            {
                IsStaged = true,
                StagedDirectory = candidate.StagedDirectory,
            };

            var webReleases = _snapshot.WebReleases
                .Select(release => string.Equals(release.Version, staged.Version, StringComparison.OrdinalIgnoreCase)
                    ? staged
                    : release)
                .ToArray();

            SetSnapshot(_snapshot with
            {
                Status = QuasarUpdateStatus.Staged,
                Message = $"Quasar UI {candidate.Version} is staged and ready to activate.",
                Web = staged,
                WebReleases = webReleases,
                SelectedWebVersion = staged.Version,
                AppSettingsConflict = false,
                AppSettingsConflictPath = string.Empty,
                AppSettingsConflictMessage = string.Empty,
            });

        }
        finally { MaintenanceGate.Release(); }
    }

    public async Task ActivateStagedWebUpdateAsync(CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            await ActivateStagedWebUpdateCoreAsync(cancellationToken);
        }
        finally { MaintenanceGate.Release(); }
    }

    private async Task ActivateStagedWebUpdateCoreAsync(CancellationToken cancellationToken)
    {
        var operation = QuasarUpdateJournal.Read();
        if (operation?.Stage is UpdateStage.Queued or UpdateStage.Downloading or UpdateStage.Verified or UpdateStage.Restarting ||
            File.Exists(MagnetarPaths.GetQuasarBootstrapUpdateRequestPath()))
            throw new InvalidOperationException("A coordinated activation is pending. Wait for its outcome before component recovery.");
        if (operation?.Stage == UpdateStage.Ready && GetSnapshot().Web is { IsNewer: true })
            QuasarUpdateJournal.Write(operation with { Stage = UpdateStage.Abandoned, Message = "Coordinated activation abandoned by explicit advanced worker-only recovery. Bootstrap is unchanged." });
        if (GetSnapshot().Web is { IsNewer: false, IsCurrent: false } rollback)
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("QUASAR_COORDINATED_ROLLBACKS"), "true", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Update Bootstrap before rolling back. This launcher cannot roll back Bootstrap and the UI together.");

            EnsureBootstrapUpdateSupported();
            var releases = await GetReleasesAsync(cancellationToken).ConfigureAwait(false);
            var bootstrap = BuildCandidates(releases, _options.BootstrapAssetName, _webOptions.BootstrapVersion, requiresPrivilegedInstall: true)
                .FirstOrDefault(candidate => string.Equals(candidate.Version, rollback.Version, StringComparison.OrdinalIgnoreCase));
            if (bootstrap is null)
                throw new InvalidOperationException($"Release {rollback.Version} has no matching Bootstrap installer. Both components are required for rollback.");

            var rollbackPointer = PrepareStagedWebRelease();
            await WriteBootstrapActivationRequestAsync(bootstrap, rollbackPointer, allowRollback: true, cancellationToken);
            return;
        }

        var pointer = PrepareStagedWebRelease();
        var path = MagnetarPaths.GetQuasarActiveReleasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await AtomicFileWriter.WriteTextAsync(path, JsonSerializer.Serialize(pointer, JsonOptions), cancellationToken);
        SetSnapshot(_snapshot with { Status = QuasarUpdateStatus.Activating, Message = $"Activating Quasar UI {pointer.Version}." });
    }

    private QuasarActiveReleasePointer PrepareStagedWebRelease(bool allowCurrent = false)
    {
        if (!allowCurrent && string.IsNullOrWhiteSpace(_webOptions.LauncherToken))
            throw new InvalidOperationException("Quasar is not running under Bootstrap, so staged UI updates cannot be activated from the UI.");

        var candidate = GetSnapshot().Web;
        if (candidate is null || !candidate.IsStaged || string.IsNullOrWhiteSpace(candidate.StagedDirectory))
            throw new InvalidOperationException("No staged Quasar UI update is ready to activate.");

        if (candidate.IsCurrent)
        {
            if (!allowCurrent) throw new InvalidOperationException($"Quasar UI {candidate.Version} is already active.");
            var active = JsonSerializer.Deserialize<QuasarActiveReleasePointer>(File.ReadAllText(MagnetarPaths.GetQuasarActiveReleasePath()), JsonOptions)
                ?? throw new InvalidDataException("No active UI release pointer.");
            if (!string.Equals(active.Version, candidate.Version, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The running UI does not match its active pointer. Recover Bootstrap supervision before updating.");
            return active;
        }

        var workerPath = Path.Combine(candidate.StagedDirectory, QuasarWebReleaseLayout.WorkerExecutableFileName);
        if (!File.Exists(workerPath))
            throw new InvalidOperationException($"Staged Quasar UI executable not found: {workerPath}");

        var activeDirectory = MagnetarPaths.GetQuasarManagedWebReleaseDirectory(candidate.Version);
        var activeWorkerPath = Path.Combine(activeDirectory, QuasarWebReleaseLayout.WorkerExecutableFileName);
        PrepareActiveWebRelease(candidate.StagedDirectory, activeDirectory);
        if (!allowCurrent) TrySyncActiveAppSettingsToInstallDirectory(activeDirectory);

        var pointer = new QuasarActiveReleasePointer
        {
            Version = candidate.Version,
            FileName = activeWorkerPath,
            Arguments = string.Empty,
            WorkingDirectory = activeDirectory,
            ActivatedAtUtc = DateTimeOffset.UtcNow,
        };

        return pointer;
    }

    public async Task RequestBootstrapUpdateActivationAsync(CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            await RequestBootstrapUpdateCoreAsync(null, cancellationToken);
        }
        finally { MaintenanceGate.Release(); }
    }

    private async Task RequestBootstrapUpdateCoreAsync(QuasarActiveReleasePointer? webRelease, CancellationToken cancellationToken)
    {
        var bootstrap = GetSnapshot().Bootstrap;
        if (bootstrap is null || !bootstrap.IsNewer)
            throw new InvalidOperationException("No Bootstrap update is available to activate.");

        await WriteBootstrapActivationRequestAsync(bootstrap, webRelease, allowRollback: false, cancellationToken);
    }

    private async Task WriteBootstrapActivationRequestAsync(QuasarUpdateCandidate bootstrap, QuasarActiveReleasePointer? webRelease,
        bool allowRollback, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_webOptions.LauncherToken))
            throw new InvalidOperationException("Quasar is not running under Bootstrap, so the launcher cannot be updated from the UI.");

        EnsureBootstrapUpdateSupported();
        if (QuasarUpdateJournal.Read()?.Stage is UpdateStage.Queued or UpdateStage.Downloading or UpdateStage.Verified or UpdateStage.Ready or UpdateStage.Restarting)
            throw new InvalidOperationException("A coordinated update is pending. Use its retry/recovery controls before component recovery.");
        var path = MagnetarPaths.GetQuasarBootstrapUpdateRequestPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var request = new JsonObject
        {
            ["requestedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["version"] = bootstrap.Version,
            ["assetName"] = bootstrap.AssetName,
            ["workerVersion"] = _webOptions.Version,
            ["webRelease"] = webRelease is null ? null : JsonSerializer.SerializeToNode(webRelease, JsonOptions),
            ["allowRollback"] = allowRollback,
        };

        await AtomicFileWriter.WriteTextAsync(path, request.ToJsonString(JsonOptions), cancellationToken).ConfigureAwait(false);

        SetSnapshot(_snapshot with
        {
            Status = QuasarUpdateStatus.Activating,
            Message = allowRollback
                ? $"Rolling back Bootstrap and Quasar UI to {bootstrap.Version}. Quasar will restart shortly."
                : $"Bootstrap {bootstrap.Version} activation requested. Quasar will restart shortly.",
        });
    }

    private void EnsureBootstrapUpdateSupported()
    {
        if (string.IsNullOrWhiteSpace(_webOptions.LauncherToken))
            throw new InvalidOperationException("This worker has no Bootstrap supervisor. Stage the complete package and restart Bootstrap manually.");
        if (_webOptions.BootstrapUpdateUnavailableReason is { } reason) throw new InvalidOperationException(reason);
    }

    public async Task<string> ResolveUpdateVersionAsync(string version, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled) throw new InvalidOperationException("Quasar updates are disabled in configuration.");
        version = QuasarReleaseVersion.Normalize(version);
        if (!QuasarUpdateJournal.IsVersion(version)) throw new ArgumentException("Select a valid Quasar release version.");
        var releases = await GetReleasesAsync(cancellationToken);
        var candidates = BuildCandidates(releases, _options.PackageAssetName, _webOptions.Version, requiresPrivilegedInstall: true)
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.ChecksumDownloadUrl)).ToArray();
        if (candidates.Any(candidate => string.Equals(candidate.Version, version, StringComparison.OrdinalIgnoreCase)))
            return version;
        var replacement = candidates.Where(candidate => !candidate.IsCurrent && QuasarReleaseVersion.IsNewer(candidate.Version, version))
            .Aggregate((QuasarUpdateCandidate?)null, (latest, candidate) => latest is null
                || QuasarReleaseVersion.IsNewer(candidate.Version, latest.Version) ? candidate : latest);
        return replacement?.Version ?? throw new InvalidOperationException(
            $"Quasar {version} is no longer available with a complete package and checksums. No later eligible release is available. Check Quasar releases and try again.");
    }

    public async Task<QuasarUpdateOperation> UpdateAsync(string? version = null, bool retry = false, CancellationToken cancellationToken = default)
    {
        await MaintenanceGate.WaitAsync(cancellationToken);
        try
        {
            using var lease = await QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            if (!_options.Enabled) throw new InvalidOperationException("Quasar updates are disabled in configuration.");
            if (retry && version is not null && QuasarUpdateJournal.Read() is { } previous
                && !string.Equals(QuasarReleaseVersion.Normalize(version), previous.Version, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The pending Quasar update changed. Review it before retrying.");
            var targetVersion = version ?? _snapshot.SelectedWebVersion;
            if (!retry && string.Equals(QuasarReleaseVersion.Normalize(targetVersion),
                    QuasarReleaseVersion.Normalize(_webOptions.Version), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Quasar {_webOptions.Version} is already installed.");
            var operation = QuasarUpdateJournal.Submit(targetVersion, retry);
            var candidate = _snapshot.WebReleases.FirstOrDefault(candidate => candidate.Version == operation.Version)
                ?? new QuasarUpdateCandidate { Version = operation.Version,
                    IsCurrent = operation.Version == _webOptions.Version, IsNewer = IsNewerVersion(operation.Version, _webOptions.Version) };
            SetSnapshot(_snapshot with { SelectedWebVersion = operation.Version, Web = candidate,
                WebReleases = _snapshot.WebReleases.Any(release => release.Version == operation.Version)
                    ? _snapshot.WebReleases : _snapshot.WebReleases.Append(candidate).ToArray() });
            return operation;
        }
        finally { MaintenanceGate.Release(); }
    }

    internal async Task ProcessUpdateAsync(CancellationToken token)
    {
        await MaintenanceGate.WaitAsync(token);
        try
        {
            using var lease = await QuasarMaintenanceLease.AcquireAsync(token);
            var operation = QuasarUpdateJournal.Read();
            if (operation?.Stage != UpdateStage.Queued) { PruneStagedPackages(operation); return; }
            try
            {
                if (!_options.Enabled) throw new InvalidOperationException("Quasar updates are disabled in configuration.");
                if (LauncherReplacement.Phase(QuasarServiceInstallation.Current?.InstallDirectory ?? AppContext.BaseDirectory) is "installing" or "ready" or "attempted")
                    throw new InvalidOperationException("The previous application replacement still needs recovery. Inspect updater status before retrying.");
                operation = operation with { Stage = UpdateStage.Downloading, PreviousVersion = _webOptions.Version, Message = $"Downloading complete Quasar {operation.Version}." };
                QuasarUpdateJournal.Write(operation); Changed?.Invoke();
                var releases = await GetReleasesAsync(token);
                var package = BuildCandidates(releases, _options.PackageAssetName, _webOptions.Version, requiresPrivilegedInstall: true)
                    .SingleOrDefault(candidate => string.Equals(candidate.Version, operation.Version, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"Release {operation.Version} has no complete {_options.PackageAssetName} package. A complete application package is required; enable prereleases first if selecting a prerelease.");
                var stage = Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), "Package-" + operation.Id.ToString("N"));
                Directory.CreateDirectory(stage);
                var archive = Path.Combine(stage, package.AssetName);
                using (var client = CreateGitHubClient(TimeSpan.FromMinutes(10)))
                using (var response = await client.GetAsync(package.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token))
                {
                    ObserveGitHubTokenExpiration(response); response.EnsureSuccessStatusCode();
                    await using var output = File.Create(archive);
                    await response.Content.CopyToAsync(output, token);
                }
                await VerifySha256Async(archive, await ResolveExpectedSha256Async(package, token), token);
                var extracted = Path.Combine(stage, "extracted"); Directory.CreateDirectory(extracted);
                ExtractArchive(archive, extracted);
                var payload = File.Exists(Path.Combine(extracted, LauncherReplacement.ManifestName)) ? extracted : Path.Combine(extracted, "Quasar");
                var application = Path.Combine(payload, OperatingSystem.IsWindows() ? "Quasar.exe" : "Quasar");
                if (!File.Exists(application)) throw new InvalidDataException("The complete package has no Quasar application executable.");
                foreach (var name in LauncherReplacement.ReadManifest(payload))
                    if (!File.Exists(Path.Combine(payload, name))) throw new InvalidDataException($"Package is incomplete: {name}");
                QuasarApplicationPackage.Validate(payload, operation.Version);
                await VerifiedUpdatePackage.SealAsync(payload, token);
                operation = operation with { Stage = UpdateStage.Verified, PackageDirectory = payload, Message = "Complete package checksum and application layout verified." };
                QuasarUpdateJournal.Write(operation); Changed?.Invoke();
                var webStage = Path.Combine(stage, "Settings"); Directory.CreateDirectory(webStage);
                var defaults = Path.Combine(payload, AppSettingsFileName);
                if (File.Exists(defaults)) File.Copy(defaults, Path.Combine(webStage, AppSettingsFileName));
                operation = operation with { WebStageDirectory = webStage };
                QuasarUpdateJournal.Write(operation);
                AppSettingsResolution merge;
                if (!string.IsNullOrWhiteSpace(operation.ResolvedSettings) && File.Exists(operation.ResolvedSettings))
                {
                    await AtomicFileWriter.WritePrivateTextAsync(Path.Combine(webStage, AppSettingsFileName), await File.ReadAllTextAsync(operation.ResolvedSettings, token), token);
                    merge = AppSettingsResolution.Clean("Using the saved administrator config resolution.", Path.Combine(webStage, AppSettingsFileName));
                }
                else merge = await ResolveStagedAppSettingsAsync(webStage, operation.Version, false, token);
                var candidate = new QuasarUpdateCandidate { Version = operation.Version, AssetName = package.AssetName,
                    StagedDirectory = webStage, IsStaged = !merge.HasConflict, IsAvailable = true,
                    IsCurrent = operation.Version == _webOptions.Version, IsNewer = IsNewerVersion(operation.Version, _webOptions.Version) };
                SetSnapshot(_snapshot with { Web = candidate, SelectedWebVersion = operation.Version,
                    AppSettingsConflict = merge.HasConflict, AppSettingsConflictPath = merge.Path, AppSettingsConflictMessage = merge.Message });
                if (merge.HasConflict) throw new InvalidOperationException(merge.Message + " Resolve the conflict on Updates, then retry.");
                operation = operation with { Stage = UpdateStage.Ready, NeedsBootstrap = false, ResolvedSettings = Path.Combine(webStage, AppSettingsFileName),
                    Message = "The complete application is ready. Waiting for native updater service verification and activation." };
                if (!operation.ActivateWhenReady) operation = operation with { Message = "Staged and verified. Select Update Quasar to activate this release." };
                else if (QuasarServiceInstallation.Current is null && !string.IsNullOrEmpty(_webOptions.BootstrapVersion))
                    operation = operation with { Message = "Staged safely. This is a legacy Bootstrap installation. Migrate using the complete current package and its installer; do not activate only the web worker." };
                else if (QuasarServiceInstallation.Current is null)
                    operation = operation with { Message = "Staged safely. Stop Quasar, run Quasar update --retry, then start Quasar manually. For unattended updates install the native main and updater services." };
                QuasarUpdateJournal.Write(operation); Changed?.Invoke();

            }
            catch (Exception exception)
            {
                QuasarUpdateJournal.Fail(exception.Message);
                _logger.LogWarning(exception, "Coordinated Quasar update failed.");
            }
            finally { Changed?.Invoke(); }
        }
        finally { MaintenanceGate.Release(); }
    }

    // DIS-0121, #3249: Staged\Package-<id> folders are removed once per settled journal state (service
    // start, and each time an update becomes Ready, Healthy or Failed); a Ready package stays for the
    // updater. The caller holds the maintenance lease. The updater cleans its own Updates\Package and
    // LauncherTransaction; a manual installation has no updater service, so Quasar does that part itself.
    private string? _prunedStagedFor;
    private void PruneStagedPackages(QuasarUpdateOperation? operation)
    {
        var key = operation is null ? "" : $"{operation.Id:N}/{operation.Stage}";
        if (key == _prunedStagedFor) return;
        _prunedStagedFor = key;
        UpdatePackageCleanup.PruneStaged(QuasarServiceInstallation.Current?.InstallDirectory ?? AppContext.BaseDirectory, _logger);
        if (QuasarServiceInstallation.Current is null) UpdatePackageCleanup.PruneLauncherTransaction(AppContext.BaseDirectory, _logger);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (QuasarServiceInstallation.Current is { } installation)
        {
            var capability = await NativeQuasarServices.VerifyAsync(installation, Environment.ProcessId, stoppingToken);
            QuasarUpdateJournal.WriteJson(BootstrapUpdateSupport.CapabilityPath, capability);
        }
        else QuasarUpdateJournal.WriteJson(BootstrapUpdateSupport.CapabilityPath,
            BootstrapUpdateSupport.Unavailable("This Quasar process has no verified native service owner. Updates stage safely and require manual restart."));
        using (await QuasarMaintenanceLease.AcquireAsync(stoppingToken))
        {
            if (QuasarUpdateJournal.Read()?.Stage is UpdateStage.Downloading or UpdateStage.Verified)
                QuasarUpdateJournal.Fail("Update preparation was interrupted. Use update --retry to download and verify again.");
        }
        var nextCheck = DateTimeOffset.UtcNow.AddSeconds(10);
        var nextCapabilityCheck = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (DateTimeOffset.UtcNow >= nextCapabilityCheck && QuasarServiceInstallation.Current is { } services)
            {
                QuasarUpdateJournal.WriteJson(BootstrapUpdateSupport.CapabilityPath, await NativeQuasarServices.VerifyAsync(services, Environment.ProcessId, stoppingToken));
                nextCapabilityCheck = DateTimeOffset.UtcNow.AddSeconds(30);
            }
            await ProcessUpdateAsync(stoppingToken);
            Changed?.Invoke(); // Refresh durable progress written by Bootstrap after reconnect.
            if (_options.Enabled && DateTimeOffset.UtcNow >= nextCheck)
            {
                await CheckNowAsync(stoppingToken);
                nextCheck = DateTimeOffset.UtcNow + _options.CheckInterval;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    internal static (QuasarUpdateCandidate? Web, QuasarUpdateCandidate? Bootstrap) SelectAutomaticRelease(
        IReadOnlyList<QuasarUpdateCandidate> web, IReadOnlyList<QuasarUpdateCandidate> bootstrap)
    {
        foreach (var candidate in web)
        {
            if (!candidate.IsNewer && !candidate.IsCurrent) continue;
            var launcher = bootstrap.FirstOrDefault(b => b.Version == candidate.Version && (b.IsNewer || b.IsCurrent));
            if (launcher is not null && (candidate.IsNewer || launcher.IsNewer)) return (candidate, launcher);
        }
        return (null, null);
    }

    private static string BuildReleaseFoundMessage(QuasarUpdateCandidate? web, QuasarUpdateCandidate? bootstrap)
    {
        if (web is not null && bootstrap is not null)
            return string.Equals(web.Version, bootstrap.Version, StringComparison.OrdinalIgnoreCase)
                ? $"Release {web.Version} found."
                : $"UI {web.Version} and Bootstrap {bootstrap.Version} found.";

        if (web is not null)
            return $"UI {web.Version} found.";

        return bootstrap is null ? "No newer release found." : $"Bootstrap {bootstrap.Version} found.";
    }

    private static string BuildSelectedWebReleaseMessage(QuasarUpdateCandidate selected)
    {
        if (selected.IsCurrent)
            return $"Quasar UI {selected.Version} is already active.";

        if (selected.IsStaged)
            return $"Quasar UI {selected.Version} is staged and ready to activate.";

        return selected.IsNewer
            ? $"Quasar UI {selected.Version} is ready to download."
            : $"Quasar UI {selected.Version} selected for rollback.";
    }

    private async Task<IReadOnlyList<GitHubRelease>> GetReleasesAsync(CancellationToken cancellationToken)
    {
        using var client = CreateGitHubClient(TimeSpan.FromSeconds(30));

        var url = $"https://api.github.com/repos/{_options.Owner}/{_options.Repository}/releases?per_page=100";
        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        ObserveGitHubTokenExpiration(response);
        if (response.StatusCode == HttpStatusCode.Unauthorized && _githubCredentials.HasToken)
            _githubTokenRejected = true;

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        var releases = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
        return releases?
            .Where(release => !release.Draft)
            .Where(release => _options.IncludePrerelease || !release.Prerelease)
            .ToArray() ?? [];
    }

    private static IReadOnlyList<QuasarUpdateCandidate> BuildCandidates(
        IReadOnlyList<GitHubRelease> releases,
        string assetName,
        string currentVersion,
        bool requiresPrivilegedInstall)
    {
        if (Path.GetFileName(assetName) != assetName || assetName.Contains('\\'))
            throw new InvalidDataException("Update asset name must be a file name.");
        return releases
            .Where(release => QuasarUpdateJournal.IsVersion(QuasarReleaseVersion.Normalize(release.TagName)))
            .Select(release =>
            {
                var asset = FindAsset(release, assetName);
                return asset is null
                    ? null
                    : BuildCandidate(release, asset, currentVersion, requiresPrivilegedInstall);
            })
            .Where(candidate => candidate is not null)
            .Select(candidate => candidate!)
            .GroupBy(candidate => candidate.Version, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static QuasarUpdateCandidate? SelectWebCandidate(
        IReadOnlyList<QuasarUpdateCandidate> webReleases,
        string selectedVersion)
    {
        if (!string.IsNullOrWhiteSpace(selectedVersion))
        {
            var selected = webReleases.FirstOrDefault(candidate =>
                string.Equals(candidate.Version, selectedVersion, StringComparison.OrdinalIgnoreCase));
            if (selected is not null)
                return selected;
        }

        return webReleases.FirstOrDefault(candidate => candidate.IsNewer) ??
               webReleases.FirstOrDefault(candidate => !candidate.IsCurrent) ??
               webReleases.FirstOrDefault();
    }

    private static async Task PersistUpdateBooleanAsync(string settingName, bool value, CancellationToken cancellationToken)
    {
        var path = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "appsettings.json");
        JsonObject root;

        if (File.Exists(path))
        {
            var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            root = string.IsNullOrWhiteSpace(text)
                ? new JsonObject()
                : JsonNode.Parse(text)?.AsObject() ?? new JsonObject();
        }
        else
        {
            root = new JsonObject();
        }

        var quasar = GetOrCreateObject(root, "Quasar");
        var updates = GetOrCreateObject(quasar, "Updates");
        updates[settingName] = value;

        await AtomicFileWriter.WritePrivateTextAsync(path, root.ToJsonString(JsonOptions), cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing)
            return existing;

        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private async Task<AppSettingsResolution> ResolveStagedAppSettingsAsync(
        string stageDirectory,
        string version,
        bool forceAppSettingsOverride,
        CancellationToken cancellationToken)
    {
        var appSettingsPath = Path.Combine(stageDirectory, AppSettingsFileName);
        if (!File.Exists(appSettingsPath))
            return AppSettingsResolution.Clean($"Quasar UI {version} is staged and ready to activate.", appSettingsPath);

        var releaseBasePath = Path.Combine(stageDirectory, AppSettingsReleaseBaseFileName);
        if (HasUnresolvedAppSettingsConflict(stageDirectory))
        {
            if (!File.Exists(releaseBasePath))
                return AppSettingsResolution.Conflict(
                    "appsettings.json rollover conflict is unresolved and the release base sidecar is missing. Resolve the staged file manually.",
                    appSettingsPath);

            var conflictRelease = await ReadJsonObjectAsync(releaseBasePath, "release appsettings.json", cancellationToken).ConfigureAwait(false);
            if (forceAppSettingsOverride)
            {
                await AtomicFileWriter.WritePrivateTextAsync(appSettingsPath, FormatJson(conflictRelease), cancellationToken).ConfigureAwait(false);
                await PersistAppSettingsBaseAsync(conflictRelease, cancellationToken).ConfigureAwait(false);
                TryDeleteFile(releaseBasePath);
                return AppSettingsResolution.Clean($"Quasar UI {version} is staged with release appsettings.json.", appSettingsPath);
            }

            return AppSettingsResolution.Conflict(
                "appsettings.json rollover conflict is unresolved. Resolve it manually or force the release defaults.",
                appSettingsPath);
        }

        var release = await ReadJsonObjectAsync(appSettingsPath, "release appsettings.json", cancellationToken).ConfigureAwait(false);
        TryDeleteFile(releaseBasePath);

        if (forceAppSettingsOverride)
        {
            await AtomicFileWriter.WritePrivateTextAsync(appSettingsPath, FormatJson(release), cancellationToken).ConfigureAwait(false);
            await PersistAppSettingsBaseAsync(release, cancellationToken).ConfigureAwait(false);
            return AppSettingsResolution.Clean($"Quasar UI {version} is staged with release appsettings.json.", appSettingsPath);
        }

        var currentPath = ResolveCurrentAppSettingsPath(stageDirectory);
        if (currentPath is null)
        {
            await PersistAppSettingsBaseAsync(release, cancellationToken).ConfigureAwait(false);
            return AppSettingsResolution.Clean($"Quasar UI {version} is staged with release appsettings.json.", appSettingsPath);
        }

        JsonObject current;
        try
        {
            current = await ReadJsonObjectAsync(currentPath, "current appsettings.json", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await WriteConflictFileAsync(
                appSettingsPath,
                releaseBasePath,
                currentPath,
                $"Current appsettings.json could not be parsed: {exception.Message}",
                string.Empty,
                release,
                cancellationToken).ConfigureAwait(false);

            return AppSettingsResolution.Conflict(
                $"appsettings.json rollover conflict: current appsettings.json is invalid. Resolve it manually or force the release defaults.",
                appSettingsPath);
        }

        var basePath = MagnetarPaths.GetQuasarAppSettingsBasePath();
        var hasBase = TryReadJsonObject(basePath, out var mergeBase, out var baseError);
        if (!hasBase)
        {
            if (!string.IsNullOrWhiteSpace(baseError))
            {
                _logger.LogWarning(
                    "Ignoring invalid appsettings.json merge base at {Path}: {Error}",
                    basePath,
                    baseError);
            }

            var overlaid = (JsonObject)release.DeepClone();
            OverlayObject(overlaid, current);
            await AtomicFileWriter.WritePrivateTextAsync(appSettingsPath, FormatJson(overlaid), cancellationToken).ConfigureAwait(false);
            await PersistAppSettingsBaseAsync(release, cancellationToken).ConfigureAwait(false);
            return AppSettingsResolution.Clean($"Quasar UI {version} is staged with current appsettings.json values.", appSettingsPath);
        }

        var conflicts = new List<string>();
        var merged = MergeObjects(mergeBase!, current, release, "root", conflicts);
        if (conflicts.Count > 0)
        {
            var message = $"appsettings.json rollover conflict at {string.Join(", ", conflicts.Take(5))}. Resolve it manually or force the release defaults.";
            await WriteConflictFileAsync(
                appSettingsPath,
                releaseBasePath,
                currentPath,
                message,
                FormatJson(current),
                release,
                cancellationToken).ConfigureAwait(false);

            return AppSettingsResolution.Conflict(message, appSettingsPath);
        }

        await AtomicFileWriter.WritePrivateTextAsync(appSettingsPath, FormatJson(merged), cancellationToken).ConfigureAwait(false);
        await PersistAppSettingsBaseAsync(release, cancellationToken).ConfigureAwait(false);
        return AppSettingsResolution.Clean($"Quasar UI {version} is staged with current appsettings.json values.", appSettingsPath);
    }

    private static async Task WriteConflictFileAsync(
        string appSettingsPath,
        string releaseBasePath,
        string currentPath,
        string message,
        string currentText,
        JsonObject release,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(currentText) && File.Exists(currentPath))
            currentText = await File.ReadAllTextAsync(currentPath, cancellationToken).ConfigureAwait(false);

        var releaseText = FormatJson(release);
        var conflictText =
            "<<<<<<< CURRENT appsettings.json (" + currentPath + ")" + Environment.NewLine +
            currentText.TrimEnd() + Environment.NewLine +
            "=======" + Environment.NewLine +
            releaseText.TrimEnd() + Environment.NewLine +
            ">>>>>>> RELEASE appsettings.json" + Environment.NewLine +
            Environment.NewLine +
            "Conflict: " + message + Environment.NewLine;

        await AtomicFileWriter.WritePrivateTextAsync(appSettingsPath, conflictText, cancellationToken).ConfigureAwait(false);
        await AtomicFileWriter.WritePrivateTextAsync(releaseBasePath, releaseText, cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject MergeObjects(JsonObject mergeBase, JsonObject current, JsonObject release, string path, ICollection<string> conflicts)
    {
        var result = new JsonObject();
        var names = mergeBase.Select(property => property.Key)
            .Concat(current.Select(property => property.Key))
            .Concat(release.Select(property => property.Key))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        foreach (var name in names)
        {
            var propertyPath = string.Equals(path, "root", StringComparison.Ordinal)
                ? name
                : $"{path}:{name}";
            var hasBase = mergeBase.TryGetPropertyValue(name, out var baseValue);
            var hasCurrent = current.TryGetPropertyValue(name, out var currentValue);
            var hasRelease = release.TryGetPropertyValue(name, out var releaseValue);

            if (hasCurrent && hasRelease && JsonNode.DeepEquals(currentValue, releaseValue))
            {
                result[name] = CloneNode(currentValue);
                continue;
            }

            if (hasBase && hasCurrent && JsonNode.DeepEquals(baseValue, currentValue))
            {
                if (hasRelease)
                    result[name] = CloneNode(releaseValue);
                continue;
            }

            if (hasBase && hasRelease && JsonNode.DeepEquals(baseValue, releaseValue))
            {
                if (hasCurrent)
                    result[name] = CloneNode(currentValue);
                continue;
            }

            if (!hasBase)
            {
                if (!hasCurrent && hasRelease)
                {
                    result[name] = CloneNode(releaseValue);
                    continue;
                }

                if (hasCurrent && !hasRelease)
                {
                    result[name] = CloneNode(currentValue);
                    continue;
                }
            }

            if (baseValue is JsonObject baseObject &&
                currentValue is JsonObject currentObject &&
                releaseValue is JsonObject releaseObject)
            {
                result[name] = MergeObjects(baseObject, currentObject, releaseObject, propertyPath, conflicts);
                continue;
            }

            conflicts.Add(propertyPath);
            if (hasRelease)
                result[name] = CloneNode(releaseValue);
            else if (hasCurrent)
                result[name] = CloneNode(currentValue);
        }

        return result;
    }

    private static void OverlayObject(JsonObject target, JsonObject source)
    {
        foreach (var property in source.ToArray())
        {
            if (property.Value is JsonObject sourceObject &&
                target[property.Key] is JsonObject targetObject)
            {
                OverlayObject(targetObject, sourceObject);
                continue;
            }

            target[property.Key] = CloneNode(property.Value);
        }
    }

    private static JsonNode? CloneNode(JsonNode? node) => node?.DeepClone();

    private static async Task<JsonObject> ReadJsonObjectAsync(string path, string label, CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return ParseJsonObject(text, label);
    }

    private static bool TryReadJsonObject(string path, out JsonObject? value, out string error)
    {
        value = null;
        error = string.Empty;
        if (!File.Exists(path))
            return false;

        try
        {
            value = ParseJsonObject(File.ReadAllText(path), path);
            return true;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static JsonObject ParseJsonObject(string text, string label)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new JsonObject();

        try
        {
            return JsonNode.Parse(text)?.AsObject()
                   ?? throw new InvalidOperationException($"{label} must contain a JSON object.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"{label} is invalid JSON: {exception.Message}", exception);
        }
    }

    private static string FormatJson(JsonObject value) => value.ToJsonString(JsonOptions);

    private static bool ContainsConflictMarkers(string text) =>
        text.Contains("<<<<<<<", StringComparison.Ordinal) ||
        text.Contains("=======", StringComparison.Ordinal) ||
        text.Contains(">>>>>>>", StringComparison.Ordinal);

    private static bool HasUnresolvedAppSettingsConflict(string stageDirectory)
    {
        var appSettingsPath = Path.Combine(stageDirectory, AppSettingsFileName);
        if (!File.Exists(appSettingsPath))
            return false;

        try
        {
            return ContainsConflictMarkers(File.ReadAllText(appSettingsPath));
        }
        catch
        {
            return true;
        }
    }

    private static string? ResolveCurrentAppSettingsPath(string stageDirectory)
    {
        var candidates = new List<string>
        {
            Path.Combine(MagnetarPaths.GetQuasarDirectory(), AppSettingsFileName),
        };

        candidates.AddRange([
            Path.Combine(AppContext.BaseDirectory, AppSettingsFileName),
            Path.Combine(Directory.GetCurrentDirectory(), AppSettingsFileName),
            Path.Combine(AppContext.BaseDirectory, "WebService", AppSettingsFileName),
        ]);

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            if (!File.Exists(candidate) || IsSamePath(candidate, Path.Combine(stageDirectory, AppSettingsFileName)))
                continue;

            return candidate;
        }

        return null;
    }

    private static async Task PersistAppSettingsBaseAsync(JsonObject release, CancellationToken cancellationToken)
    {
        var path = MagnetarPaths.GetQuasarAppSettingsBasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await AtomicFileWriter.WriteTextAsync(path, FormatJson(release), cancellationToken).ConfigureAwait(false);
    }

    private static void TrySyncActiveAppSettingsToInstallDirectory(string activeDirectory)
    {
        var installDirectory = MagnetarPaths.GetQuasarDirectory();

        var sourcePath = Path.Combine(activeDirectory, AppSettingsFileName);
        var destinationPath = Path.Combine(installDirectory, AppSettingsFileName);
        if (!File.Exists(sourcePath) || IsSamePath(sourcePath, destinationPath))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        AtomicFileWriter.WritePrivateTextAsync(destinationPath, File.ReadAllText(sourcePath)).GetAwaiter().GetResult();
    }

    private static GitHubAsset? FindAsset(GitHubRelease release, string assetName) =>
        release.Assets.FirstOrDefault(asset => string.Equals(asset.Name, assetName, StringComparison.OrdinalIgnoreCase));

    private async Task<string> ResolveExpectedSha256Async(QuasarUpdateCandidate candidate, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(candidate.ExpectedSha256))
            return candidate.ExpectedSha256;

        if (string.IsNullOrWhiteSpace(candidate.ChecksumDownloadUrl))
            return string.Empty;

        using var client = CreateGitHubClient(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(candidate.ChecksumDownloadUrl, cancellationToken).ConfigureAwait(false);
        ObserveGitHubTokenExpiration(response);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var checksums = ParseSha256Sums(text);
        return GetChecksum(checksums, candidate.AssetName);
    }

    private static Dictionary<string, string> ParseSha256Sums(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && parts[0].Length == 64)
                result[parts[^1]] = parts[0];
        }

        return result;
    }

    private static string GetChecksum(IReadOnlyDictionary<string, string> checksums, string assetName) =>
        checksums.TryGetValue(assetName, out var checksum) ? checksum : string.Empty;

    private static async Task VerifySha256Async(string path, string expectedSha256, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
            throw new InvalidOperationException("Release asset has no SHA256SUMS entry.");

        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexString(hash).ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SHA256 mismatch for {Path.GetFileName(path)}.");
    }

    private static QuasarUpdateCandidate BuildCandidate(
        GitHubRelease release,
        GitHubAsset asset,
        string currentVersion,
        bool requiresPrivilegedInstall)
    {
        var version = QuasarReleaseVersion.Normalize(release.TagName);
        var normalizedCurrent = QuasarReleaseVersion.Normalize(currentVersion);
        var stageDirectory = requiresPrivilegedInstall
            ? null
            : Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), version);
        var isStaged = stageDirectory is not null &&
                       File.Exists(Path.Combine(stageDirectory, QuasarWebReleaseLayout.WorkerExecutableFileName)) &&
                       !HasUnresolvedAppSettingsConflict(stageDirectory);
        var checksumAsset = FindAsset(release, "SHA256SUMS");

        return new QuasarUpdateCandidate
        {
            Version = version,
            AssetName = asset.Name,
            DownloadUrl = asset.BrowserDownloadUrl,
            SizeBytes = asset.Size,
            PublishedAtUtc = release.PublishedAt,
            ChecksumDownloadUrl = checksumAsset?.BrowserDownloadUrl ?? string.Empty,
            StagedDirectory = isStaged ? stageDirectory : null,
            IsAvailable = true,
            IsStaged = isStaged,
            RequiresPrivilegedInstall = requiresPrivilegedInstall,
            IsPrerelease = release.Prerelease,
            IsCurrent = string.Equals(version, normalizedCurrent, StringComparison.OrdinalIgnoreCase),
            IsNewer = IsNewerVersion(version, normalizedCurrent),
        };
    }

    private static bool IsNewerVersion(string candidate, string current) =>
        QuasarReleaseVersion.IsNewer(candidate, current);

    private static void PrepareActiveWebRelease(string stagedDirectory, string activeDirectory)
    {
        if (Directory.Exists(activeDirectory))
            Directory.Delete(activeDirectory, recursive: true);

        CopyDirectory(stagedDirectory, activeDirectory);
        TryDeleteFile(Path.Combine(activeDirectory, AppSettingsReleaseBaseFileName));
        QuasarWebReleaseLayout.ValidateDirectory(activeDirectory);
        EnsureExecutableBit(Path.Combine(activeDirectory, QuasarWebReleaseLayout.WorkerExecutableFileName));
    }

    private static bool IsSamePath(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        foreach (var sourcePath in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory, sourcePath);
            var destinationPath = Path.Combine(destinationDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(sourcePath, destinationPath, overwrite: true);
        }
    }

    private static void ExtractArchive(string archivePath, string destinationDirectory)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archivePath, destinationDirectory, overwriteFiles: true);
            return;
        }

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            using var file = File.OpenRead(archivePath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gzip, destinationDirectory, overwriteFiles: true);
            return;
        }

        throw new InvalidOperationException($"Unsupported Quasar UI archive format: {archivePath}");
    }

    private static void EnsureExecutableBit(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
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

    private HttpClient CreateGitHubClient(TimeSpan timeout)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = timeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Quasar");

        var token = _githubCredentials.Token;
        if (!string.IsNullOrWhiteSpace(token))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client;
    }

    private void ObserveGitHubTokenExpiration(HttpResponseMessage response)
    {
        if (!_githubCredentials.HasToken)
            return;

        _githubTokenRejected = response.StatusCode == HttpStatusCode.Unauthorized;
        if (!response.Headers.TryGetValues("GitHub-Authentication-Token-Expiration", out var values))
            return;

        var value = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(value) || !DateTimeOffset.TryParse(value, out var expiresAtUtc))
            return;

        _githubTokenExpiresAtUtc = expiresAtUtc.ToUniversalTime();
    }

    private void OnGitHubCredentialsChanged()
    {
        // Saving or clearing a shadowed token does not replace the environment token.
        if (_githubCredentials.TokenVariableName != GitHubUpdateCredentialsCatalog.QuasarTokenVariableName)
        {
            _githubTokenExpiresAtUtc = null;
            _githubTokenRejected = false;
        }
        SetSnapshot(_snapshot with
        {
            Message = _githubCredentials.HasSavedToken
                ? "GitHub update token saved."
                : "GitHub update token cleared.",
            Status = QuasarUpdateStatus.Idle,
        });
    }

    private GitHubTokenState GetGitHubTokenState()
    {
        var configured = _githubCredentials.HasToken;
        if (!configured)
            return new GitHubTokenState(false, null, false, false, string.Empty);

        var variable = _githubCredentials.TokenVariableName;
        var replace = variable.Length == 0
            ? "Save a new token."
            : $"Set a new token in {variable} and restart Quasar.";

        if (_githubTokenRejected)
            return new GitHubTokenState(true, _githubTokenExpiresAtUtc, true, false,
                $"GitHub update token was rejected. It may be expired or revoked. {replace}");

        if (_githubTokenExpiresAtUtc is not { } expiresAtUtc)
            return new GitHubTokenState(true, null, false, false, string.Empty);

        var now = DateTimeOffset.UtcNow;
        if (expiresAtUtc <= now)
            return new GitHubTokenState(true, expiresAtUtc, true, false,
                $"GitHub update token expired on {expiresAtUtc.ToLocalTime():yyyy-MM-dd}. {replace}");

        if (expiresAtUtc - now <= GitHubTokenExpiryWarningWindow)
            return new GitHubTokenState(true, expiresAtUtc, false, true,
                $"GitHub update token expires on {expiresAtUtc.ToLocalTime():yyyy-MM-dd}. Renew it before update checks start failing.");

        return new GitHubTokenState(true, expiresAtUtc, false, false, string.Empty);
    }

    private void SetSnapshot(QuasarUpdateSnapshot snapshot)
    {
        var gitHubToken = GetGitHubTokenState();
        lock (_sync)
        {
            _snapshot = snapshot with
            {
                Enabled = _options.Enabled,
                SupportedPlatform = OperatingSystem.IsLinux() || OperatingSystem.IsWindows(),
                CurrentVersion = _webOptions.Version,
                CurrentBootstrapVersion = _webOptions.BootstrapVersion,
                IncludePrerelease = _options.IncludePrerelease,
                AutoStageWebUpdates = _options.AutoStageWebUpdates,
                GitHubTokenConfigured = gitHubToken.Configured,
                GitHubTokenSaved = _githubCredentials.HasSavedToken,
                GitHubTokenVariableName = _githubCredentials.TokenVariableName,
                GitHubTokenExpiresAtUtc = gitHubToken.ExpiresAtUtc,
                GitHubTokenExpired = gitHubToken.Expired,
                GitHubTokenExpiringSoon = gitHubToken.ExpiringSoon,
                GitHubTokenWarning = gitHubToken.Warning,
                LastChangedUtc = DateTimeOffset.UtcNow,
            };
        }

        Changed?.Invoke();
    }

    private sealed record GitHubTokenState(
        bool Configured,
        DateTimeOffset? ExpiresAtUtc,
        bool Expired,
        bool ExpiringSoon,
        string Warning);

    private sealed record AppSettingsResolution(bool HasConflict, string Message, string Path)
    {
        public static AppSettingsResolution Clean(string message, string path) =>
            new(false, message, path);

        public static AppSettingsResolution Conflict(string message, string path) =>
            new(true, message, path);
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        public bool Draft { get; set; }

        public bool Prerelease { get; set; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }

        public IReadOnlyList<GitHubAsset> Assets { get; set; } = [];
    }

    private sealed class GitHubAsset
    {
        public string Name { get; set; } = string.Empty;

        public long Size { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = string.Empty;
    }
}
