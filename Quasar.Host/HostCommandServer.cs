using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Quasar.Diagnostics;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

internal sealed class AttachmentStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private readonly object _sync = new();
    private readonly string _directory;
    private readonly Dictionary<string, HostContract.HostAttachmentSpec> _attachments =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _configured = new(StringComparer.OrdinalIgnoreCase);

    public AttachmentStore(string stateDirectory, IEnumerable<HostContract.HostAttachmentSpec> configured)
    {
        _directory = Path.Combine(stateDirectory, "attachments");
        foreach (HostContract.HostAttachmentSpec attachment in configured)
        {
            _attachments[attachment.ClusterId] = Validate(attachment);
            _configured.Add(attachment.ClusterId);
        }
        if (!Directory.Exists(_directory))
            return;
        foreach (string path in Directory.GetFiles(_directory, "*.json").OrderBy(path => path, StringComparer.Ordinal))
        {
            try
            {
                HostContract.HostAttachmentSpec attachment = JsonSerializer.Deserialize<HostContract.HostAttachmentSpec>(
                    File.ReadAllText(path), JsonOptions) ?? throw new InvalidDataException("Host attachment is empty");
                _attachments[attachment.ClusterId] = Validate(attachment);
            }
            // One invalid file must not stop the Host; the cluster stays detached until it is applied again.
            catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException
                or IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Host attachment {path} is invalid and was ignored: {exception.Message}");
            }
        }
    }

    public HostContract.HostAttachmentSpec[] GetAll()
    {
        lock (_sync)
            return _attachments.Values.OrderBy(item => item.ClusterId, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public HostContract.HostAttachmentSpec Apply(HostContract.HostAttachmentSpec attachment)
    {
        attachment = Validate(attachment);
        lock (_sync)
        {
            WriteAtomic(AttachmentPath(attachment.ClusterId), attachment);
            _attachments[attachment.ClusterId] = attachment;
            return attachment;
        }
    }

    public bool IsConfigured(string clusterId)
    {
        lock (_sync)
            return _configured.Contains(clusterId);
    }

    /// <summary>Moves the cluster's attachment file into <paramref name="archive"/>; false when there is none.</summary>
    public bool Detach(string clusterId, string archive)
    {
        lock (_sync)
        {
            if (!_attachments.TryGetValue(clusterId, out HostContract.HostAttachmentSpec? attachment))
                return false;
            if (_configured.Contains(clusterId))
                throw new InvalidOperationException("This attachment comes from the Host configuration file; remove it there.");
            string path = AttachmentPath(attachment.ClusterId);
            if (File.Exists(path))
                File.Move(path, Path.Combine(archive, "attachment.json"));
            _attachments.Remove(clusterId);
            return true;
        }
    }

    public static HostContract.HostAttachmentSpec Validate(HostContract.HostAttachmentSpec attachment)
    {
        string clusterId = attachment.ClusterId?.Trim() ?? string.Empty;
        if (clusterId.Length == 0 || clusterId.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new ArgumentException("Cluster ID must contain only letters, digits, underscores, and hyphens");
        string gatewayUrl = attachment.GatewayUrl?.Trim().TrimEnd('/') ?? string.Empty;
        if (!Uri.TryCreate(gatewayUrl, UriKind.Absolute, out Uri? gateway)
            || gateway.Scheme is not ("http" or "https"))
            throw new ArgumentException("Gateway URL must be absolute HTTP(S)");
        string tokenVariable = attachment.TokenEnvironmentVariable?.Trim() ?? string.Empty;
        if (tokenVariable.Length == 0)
            throw new ArgumentException("Executor credential environment variable is required");
        bool hasManifest = !string.IsNullOrWhiteSpace(attachment.BundleManifestPath);
        if (hasManifest != !string.IsNullOrWhiteSpace(attachment.BundleManifestSha256)
            || hasManifest != !string.IsNullOrWhiteSpace(attachment.RunRoot))
            throw new ArgumentException(
                "BundleManifestPath, BundleManifestSha256, and RunRoot must be configured together");
        string? manifest = hasManifest ? RequireAbsolute(attachment.BundleManifestPath!, "Bundle manifest") : null;
        string? runRoot = hasManifest ? RequireAbsolute(attachment.RunRoot!, "Run root") : null;
        string? hash = hasManifest ? NormalizeSha256(attachment.BundleManifestSha256!) : null;
        bool hasCandidate = !string.IsNullOrWhiteSpace(attachment.CandidateBundleManifestPath);
        if (hasCandidate != !string.IsNullOrWhiteSpace(attachment.CandidateBundleManifestSha256)
            || hasCandidate && !hasManifest)
            throw new ArgumentException(
                "A candidate bundle needs both its manifest path and hash, and an active bundle");
        string? candidateHash = hasCandidate ? NormalizeSha256(attachment.CandidateBundleManifestSha256!) : null;
        if (hasCandidate && candidateHash == hash)
            throw new ArgumentException("The candidate bundle is the active bundle");
        return attachment with
        {
            ClusterId = clusterId,
            GatewayUrl = gatewayUrl,
            TokenEnvironmentVariable = tokenVariable,
            BundleManifestPath = manifest,
            BundleManifestSha256 = hash,
            RunRoot = runRoot,
            CandidateBundleManifestPath = hasCandidate
                ? RequireAbsolute(attachment.CandidateBundleManifestPath!, "Candidate bundle manifest") : null,
            CandidateBundleManifestSha256 = candidateHash,
        };
    }

    private string AttachmentPath(string clusterId)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clusterId))).ToLowerInvariant();
        return Path.Combine(_directory, key + ".json");
    }

    private static string RequireAbsolute(string path, string label)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException(label + " path must be absolute on the executor host");
        return Path.GetFullPath(path);
    }

    private static string NormalizeSha256(string value)
    {
        string normalized = value.Trim().ToLowerInvariant();
        if (normalized.Length != 64 || normalized.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Bundle manifest SHA-256 must contain 64 hexadecimal characters");
        return normalized;
    }

    private static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.GetDirectoryName(path)!,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string temporary = path + ".tmp";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                   4096, FileOptions.WriteThrough))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, path, overwrite: true);
    }
}

internal sealed class GatewaySpecStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        WriteIndented = true,
    };
    private readonly object _sync = new();
    private readonly string _directory;
    private readonly string _kind;
    private readonly Dictionary<string, HostContract.GatewaySpec> _specs =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HostContract.GatewayStatus> _statuses =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary><paramref name="kind"/>: "gateways" for the Gateway goals, "relays" for the region relay goals (SE-2198),
    /// "storages" for the shared storage services (SE-2296).</summary>
    public GatewaySpecStore(string stateDirectory, string kind = "gateways")
    {
        _directory = Path.Combine(stateDirectory, kind);
        _kind = kind;
        if (!Directory.Exists(_directory))
            return;
        foreach (string path in Directory.GetFiles(_directory, "*.json").OrderBy(path => path,
                     StringComparer.Ordinal))
        {
            try
            {
                HostContract.GatewaySpec spec = JsonSerializer.Deserialize<HostContract.GatewaySpec>(
                    File.ReadAllText(path), JsonOptions) ?? throw new InvalidDataException("Gateway spec is empty");
                spec = Validate(spec);
                _specs[spec.ClusterId] = spec;
            }
            // One invalid file must not stop the Host; that Gateway stays unmanaged until its spec is applied again.
            catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException
                or IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Gateway spec {path} is invalid and was ignored: {exception.Message}");
            }
        }
    }

    public HostContract.GatewaySpec[] GetAll()
    {
        lock (_sync)
            return _specs.Values.OrderBy(item => item.ClusterId, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public HostContract.GatewaySpec Apply(HostContract.GatewaySpec spec)
    {
        spec = Validate(spec);
        lock (_sync)
        {
            if (_specs.TryGetValue(spec.ClusterId, out var previous) && previous.PlayerAccess is { } intent)
            {
                if (spec.PlayerAccess is null) spec = spec with { PlayerAccess = intent };
                else if (spec.PlayerAccess.Revision < intent.Revision
                    || spec.PlayerAccess.Revision == intent.Revision && spec.PlayerAccess != intent)
                    throw new InvalidOperationException("Stale or conflicting Gateway player access intent.");
            }
            WriteAtomic(SpecPath(spec.ClusterId), spec);
            _specs[spec.ClusterId] = spec;
            return spec;
        }
    }

    public HostContract.GatewayPlayerAccessIntent ApplyPlayerAccessIntent(string clusterId, HostContract.GatewayPlayerAccessIntent intent)
    {
        lock (_sync)
        {
            if (!_specs.TryGetValue(clusterId, out var spec))
                throw new InvalidOperationException("The Gateway has no configured launch specification.");
            return Apply(spec with { PlayerAccess = intent }).PlayerAccess!;
        }
    }

    /// <summary>Forgets the cluster's spec and deletes its file: the deployment no longer has this process.</summary>
    public void Remove(string clusterId)
    {
        lock (_sync)
        {
            if (!_specs.Remove(clusterId, out HostContract.GatewaySpec? spec))
                return;
            File.Delete(SpecPath(spec.ClusterId));
            _statuses.Remove(clusterId);
        }
    }

    /// <summary>Moves the cluster's Gateway spec file into <paramref name="archive"/>; false when there is none.</summary>
    public bool Detach(string clusterId, string archive)
    {
        lock (_sync)
        {
            if (!_specs.TryGetValue(clusterId, out HostContract.GatewaySpec? spec))
                return false;
            string path = SpecPath(spec.ClusterId);
            if (File.Exists(path))
                File.Move(path, Path.Combine(archive, _kind.TrimEnd('s') + ".json"));
            _specs.Remove(clusterId);
            _statuses.Remove(clusterId);
            return true;
        }
    }

    public void SetStatus(HostContract.GatewayStatus status)
    {
        lock (_sync)
            _statuses[status.ClusterId] = status;
    }

    public HostContract.GatewayStatus[] GetStatuses()
    {
        lock (_sync)
            return _specs.Values.Select(spec => _statuses.GetValueOrDefault(spec.ClusterId)
                    ?? new HostContract.GatewayStatus(spec.ClusterId, spec.Goal,
                        HostContract.GatewayObservedState.Missing, spec.BundleManifestSha256,
                        spec.ConfigRevision, spec.Ports, spec.RunRoot, null, null, null))
                .OrderBy(item => item.ClusterId, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static HostContract.GatewaySpec Validate(HostContract.GatewaySpec spec)
    {
        string clusterId = spec.ClusterId?.Trim() ?? string.Empty;
        if (clusterId.Length == 0 || clusterId.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new ArgumentException("Cluster ID must contain only letters, digits, underscores, and hyphens");
        if (!Enum.IsDefined(spec.Goal))
            throw new ArgumentException("Gateway goal is invalid");
        if (spec.StopFence is { } fence && (spec.Goal != HostContract.GatewayGoal.Off || fence.ProcessId <= 0))
            throw new ArgumentException("A stop fence requires goal Off and a positive process ID");
        string manifest = RequireAbsolute(spec.BundleManifestPath, "Bundle manifest");
        string runRoot = RequireAbsolute(spec.RunRoot, "Run root");
        string hash = NormalizeSha256(spec.BundleManifestSha256);
        string revision = spec.ConfigRevision?.Trim() ?? string.Empty;
        if (revision.Length is 0 or > 256)
            throw new ArgumentException("Gateway config revision is required and cannot exceed 256 characters");
        if (spec.PlayerAccess is { } intent && (intent.Revision < 0 || intent.Whitelist && !intent.Enabled))
            throw new ArgumentException("Invalid Gateway player access intent.");
        int[] ports = spec.Ports ?? [];
        if (ports.Length == 0 || ports.Any(port => port is < 1 or > 65535)
            || ports.Distinct().Count() != ports.Length)
            throw new ArgumentException("Gateway ports must contain unique values between 1 and 65535");
        return spec with
        {
            ClusterId = clusterId,
            BundleManifestPath = manifest,
            BundleManifestSha256 = hash,
            ConfigRevision = revision,
            Ports = ports.Order().ToArray(),
            RunRoot = runRoot,
        };
    }

    private string SpecPath(string clusterId)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clusterId))).ToLowerInvariant();
        return Path.Combine(_directory, key + ".json");
    }

    private static string RequireAbsolute(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException(label + " path must be absolute on the executor host");
        return Path.GetFullPath(path);
    }

    private static string NormalizeSha256(string value)
    {
        string normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Length != 64 || normalized.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Bundle manifest SHA-256 must contain 64 hexadecimal characters");
        return normalized;
    }

    private static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.GetDirectoryName(path)!,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string temporary = path + ".tmp";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                   4096, FileOptions.WriteThrough))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, path, overwrite: true);
    }
}

internal sealed class HostCommandServer : IDisposable
{
    private const int MaxRequestBytes = 20 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
    // Long enough that no capture is still being copied off this Host.
    internal static readonly TimeSpan OrphanArchiveAge = TimeSpan.FromHours(24);
    // Well inside Quasar's 30 s Host command deadline, so a collection never outlives the request that named its references.
    internal TimeSpan CollectionWait { get; init; } = TimeSpan.FromSeconds(20);
    internal const string ModStorageHashHeader = "X-Quasar-Sha256";
    private readonly HttpListener _listener = new();
    private readonly byte[] _tokenHash;
    private readonly Quasar.Networking.MachineEndpointPolicy _policy;
    private readonly HostExecutorConfig _config;
    private readonly AttachmentStore _attachments;
    private readonly GatewaySpecStore _gateways;
    private readonly GatewayActualizer _gatewayActualizer;
    private readonly GatewaySpecStore _relays;
    private readonly GatewayActualizer _relayActualizer;
    private readonly GatewaySpecStore _storages;
    private readonly GatewayActualizer _storageActualizer;
    private readonly SemaphoreSlim _executionGate;
    private readonly DeploymentActivation _deployments;
    private readonly DeploymentSnapshots _snapshots;
    private readonly DiagnosticCollector _diagnostics;
    private CancellationTokenSource? _shutdown;
    private Task? _loop;
    private int _disposed;

    public HostCommandServer(HostCommandConfig command, HostExecutorConfig config,
        AttachmentStore attachments, GatewaySpecStore gateways, GatewayActualizer gatewayActualizer,
        SemaphoreSlim? executionGate = null, DeploymentActivation? deployments = null, DiagnosticCollector? diagnostics = null,
        GatewaySpecStore? relays = null, GatewayActualizer? relayActualizer = null,
        GatewaySpecStore? storages = null, GatewayActualizer? storageActualizer = null)
    {
        string? token = Environment.GetEnvironmentVariable(command.TokenEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException(
                $"host command credential environment variable '{command.TokenEnvironmentVariable}' is not set");
        _policy = new(command.AllowedSources ?? Quasar.Networking.MachineEndpointPolicy.LoopbackSources,
            command.AllowedHosts ?? [new Uri(command.Url).Authority]);
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        _config = config;
        _attachments = attachments;
        _gateways = gateways;
        _gatewayActualizer = gatewayActualizer;
        _executionGate = executionGate ?? new SemaphoreSlim(1, 1);
        _diagnostics = diagnostics ?? DiagnosticStorage.Create(Path.Combine(config.StateDirectory, "diagnostics"), config.HostId,
            config.DiagnosticsDirectory);
        _relays = relays ?? new GatewaySpecStore(config.StateDirectory, "relays");
        _relayActualizer = relayActualizer ?? new GatewayActualizer(config.StateDirectory, config.HostId, _diagnostics, GatewayProcessRole.Relay);
        _storages = storages ?? new GatewaySpecStore(config.StateDirectory, "storages");
        _storageActualizer = storageActualizer ?? new GatewayActualizer(config.StateDirectory, config.HostId, _diagnostics, GatewayProcessRole.Storage);
        _deployments = deployments ?? new DeploymentActivation(config.StateDirectory, config.HostId,
            attachments, gateways, new NodeActualizer(config.StateDirectory, config.HostId, _diagnostics), gatewayActualizer,
            _relays, _relayActualizer, _storages, _storageActualizer);
        _snapshots = new(config.StateDirectory, config.HostId, attachments, new NodeActualizer(config.StateDirectory, config.HostId, _diagnostics), gatewayActualizer);
        _listener.Prefixes.Add(command.Url.TrimEnd('/') + "/");
    }

    public void Start(CancellationToken cancellationToken)
    {
        _listener.Start();
        _shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = RunAsync(_shutdown.Token);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _shutdown?.Cancel();
        try
        {
            _loop?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _shutdown?.Dispose();
            _shutdown = null;
            // Close once. Stop() already removes the prefix, and closing after it makes HttpListener
            // rebuild the endpoint listener and fail with "Address already in use" during shutdown.
            if (_listener.IsListening)
            {
                try
                {
                    _listener.Close();
                }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
                {
                    Console.Error.WriteLine($"Host command server close failed: {exception.Message}");
                }
            }
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(cancellationToken);
            }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            _ = HandleProtectedAsync(context, cancellationToken);
        }
    }

    private static bool OnlineCapture(HttpListenerRequest request) => request.HttpMethod == "POST"
        && request.QueryString["online"] == "true"
        && request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/snapshots/", StringComparison.Ordinal) == true;

    private async Task HandleProtectedAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        bool entered = false;
        IDisposable? storage = null;
        try
        {
            if (!_policy.Allows(context.Request.RemoteEndPoint?.Address,
                    context.Request.Headers.AllKeys.Contains("Origin", StringComparer.OrdinalIgnoreCase),
                    context.Request.Headers["Host"] ?? ""))
            {
                await WriteErrorAsync(context, 403, "forbidden", "Host command transport policy rejected the request.", cancellationToken);
                return;
            }
            if (!Authenticate(_tokenHash, context.Request.Headers["Authorization"]))
            {
                await WriteErrorAsync(context, 401, "unauthorized", "Host command credential is invalid.", cancellationToken);
                return;
            }
            // Candidate preparation writes only immutable directories and must not suspend executor heartbeats.
            bool preparing = context.Request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/conversion-inputs/", StringComparison.Ordinal) == true
                // SE-2631: exporting an installed seed only reads an immutable directory.
                || context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath.EndsWith("/archive", StringComparison.Ordinal) == true
                || context.Request.HttpMethod == "POST" &&
                context.Request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/deployment-preparations/", StringComparison.Ordinal) == true
                // Preparing a unit conversion takes minutes and only reads a stopped cluster's world.
                || context.Request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/unit-conversions/", StringComparison.Ordinal) == true;
            bool diagnostics = context.Request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/diagnostics/", StringComparison.Ordinal) == true;
            bool collecting = context.Request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/deployment-references/", StringComparison.Ordinal) == true
                || context.Request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/deleted-clusters/", StringComparison.Ordinal) == true;
            // An online snapshot copies for minutes; holding the gate would stop executor heartbeats of a live cluster.
            bool onlineCapture = OnlineCapture(context.Request)
                // SE-2095: verifying a candidate bundle hashes it for minutes; staging takes the gate only to apply.
                || context.Request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/roll-candidates/", StringComparison.Ordinal) == true
                // SE-2097: the promotion takes the gate itself.
                || context.Request.Url?.AbsolutePath.StartsWith(HostContract.HostProtocol.RoutePrefix + "/roll-promotions/", StringComparison.Ordinal) == true;
            if (!collecting && !diagnostics)
                storage = await Quasar.ClusterDeployment.ClusterStorageActivity.BeginAsync(cancellationToken);
            if (!preparing && !diagnostics && !collecting && !onlineCapture) { await _executionGate.WaitAsync(cancellationToken); entered = true; }
            await HandleAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) { context.Response.Abort(); }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException
            or JsonException or IOException or UnauthorizedAccessException)
        {
            await WriteErrorAsync(context, 400, "invalid_host_command", exception.Message, cancellationToken);
        }
        catch (UnitConversionRefusedException exception)
        {
            await WriteErrorAsync(context, 409, "unit_conversion_refused", exception.Message, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            await WriteErrorAsync(context, 409, "host_state_conflict", exception.Message, cancellationToken);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"host-command error={exception.GetType().Name}: {exception.Message}");
            await WriteErrorAsync(context, 500, "host_command_failed",
                "Host command failed.", cancellationToken);
        }
        finally
        {
            storage?.Dispose();
            if (entered) _executionGate.Release();
            context.Response.Close();
        }
    }

    /// <summary>A managed cluster's Gateway runs its active bundle, or the staged roll candidate onto which a Gateway
    /// swap moves it (SE-2104), or the bundle it already runs (<paramref name="current"/>): a confirmed roll promotes
    /// the active bundle from under a live Gateway, which keeps its own until it stops (SE-2097).</summary>
    internal static bool ManagedGatewaySpec(HostContract.HostAttachmentSpec attachment, HostContract.GatewaySpec? current,
        HostContract.GatewaySpec spec) =>
        spec.StartGeneration is { } generation && generation != Guid.Empty
        && (spec.BundleManifestSha256 == attachment.BundleManifestSha256
            || spec.BundleManifestSha256 == attachment.CandidateBundleManifestSha256
            || spec.BundleManifestSha256 == current?.BundleManifestSha256);

    /// <summary>A relay runs the active bundle, or the bundle it already runs (<paramref name="current"/>), which a
    /// confirmed roll replaced under it (SE-3036). It never runs a roll candidate: no swap moves a relay.</summary>
    internal static bool ManagedRelaySpec(HostContract.HostAttachmentSpec attachment, HostContract.GatewaySpec current,
        HostContract.GatewaySpec spec) =>
        ManagedGatewaySpec(attachment with { CandidateBundleManifestSha256 = null }, current, spec);

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        string path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
        string diagnosticsPrefix = HostContract.HostProtocol.RoutePrefix + "/diagnostics/";
        if (context.Request.HttpMethod == "PUT" && path == diagnosticsPrefix + "policy")
        {
            var policy = await ReadJsonAsync<HostContract.HostDiagnosticPolicy>(context.Request, cancellationToken);
            await _diagnostics.ApplyPolicyAsync(policy, cancellationToken);
            await WriteAsync(context, 200, policy, cancellationToken);
            return;
        }
        if (context.Request.HttpMethod == "GET" && path == diagnosticsPrefix + "reports")
        {
            await WriteAsync(context, 200, _diagnostics.GetReports(), cancellationToken);
            return;
        }
        if (path.StartsWith(diagnosticsPrefix + "reports/", StringComparison.Ordinal))
        {
            string id = path[(diagnosticsPrefix + "reports/").Length..];
            if (context.Request.HttpMethod == "DELETE")
            {
                _diagnostics.DeleteReport(id);
                await WriteAsync(context, 200, new { acknowledged = true }, cancellationToken);
                return;
            }
            if (context.Request.HttpMethod == "GET")
            {
                using var sharing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _diagnostics.SharingToken);
                using var input = _diagnostics.OpenReport(id);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/zip";
                context.Response.ContentLength64 = input.Length;
                await input.CopyToAsync(context.Response.OutputStream, sharing.Token);
                return;
            }
        }
        if (context.Request.HttpMethod == "PUT" && path == HostContract.HostProtocol.RoutePrefix + "/managed-credentials")
        {
            var credentials = await ReadJsonAsync<HostContract.HostManagedCredentials>(context.Request, cancellationToken);
            HostCredentials.Install(_config.StateDirectory, credentials);
            await WriteAsync(context, 200, new { installed = true }, cancellationToken);
            return;
        }
        string steamLoginPrefix = HostContract.HostProtocol.RoutePrefix + "/steam-login-tokens/";
        if (context.Request.HttpMethod is "PUT" or "DELETE" && path.StartsWith(steamLoginPrefix, StringComparison.Ordinal))
        {
            string clusterId = Uri.UnescapeDataString(path[steamLoginPrefix.Length..]);
            string? token = context.Request.HttpMethod == "DELETE" ? null
                : (await ReadJsonAsync<HostContract.HostSteamLoginToken>(context.Request, cancellationToken)).Token?.Trim();
            // The answer never echoes the token.
            HostCredentials.SetSteamLoginToken(_config.StateDirectory, clusterId, token);
            await WriteAsync(context, 200, new { set = token is not null }, cancellationToken);
            return;
        }
        if (context.Request.HttpMethod == "PUT" && path == HostContract.HostProtocol.SteamClientLibraryRoute)
        {
            await WriteAsync(
                context,
                200,
                await SteamClientLibrary.InstallAsync(
                    _config.StateDirectory,
                    context.Request.QueryString["sha256"] ?? "",
                    context.Request.InputStream,
                    cancellationToken
                ),
                cancellationToken
            );
            return;
        }
        if (context.Request.HttpMethod == "GET"
            && path.Equals(HostContract.HostProtocol.StatusRoute, StringComparison.OrdinalIgnoreCase))
        {
            HostContract.HostAttachmentStatus[] attachments = _attachments.GetAll().Select(ToStatus).ToArray();
            await WriteAsync(context, 200, new HostContract.HostStatus(
                _config.ExecutorId, _config.HostId, attachments, _gateways.GetStatuses(),
                GatewayStopFencing: true, SteamClientLibrary: true, StartedAt: Program.StartedAt,
                Warnings: HostShutdown.Warnings(_config.HostId), ClusterDetach: true,
                NodeFailures: NodeActualizer.ReadFailures(_config.StateDirectory), PlayerAccessFencing: true,
                Relays: _relays.GetStatuses(), Storages: _storages.GetStatuses(), SparseSnapshots: true, SteamLoginToken: true, IncrementalSnapshots: true,
                UnitConversion: true), cancellationToken);
            return;
        }

        string inputsPrefix = HostContract.HostProtocol.RoutePrefix + "/deployment-inputs/";
        if (context.Request.HttpMethod == "GET" && path.StartsWith(inputsPrefix, StringComparison.Ordinal))
        {
            try
            {
                var inputs = await Quasar.ClusterDeployment.ClusterDeploymentFiles.ReadInstalledInputsAsync(
                    Path.Combine(_config.StateDirectory, "conversions/installations"), path[inputsPrefix.Length..], cancellationToken);
                await WriteAsync(context, 200, inputs, cancellationToken);
            }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
            { await WriteErrorAsync(context, 404, "installation_missing", "Deployment inputs are not installed.", cancellationToken); }
            return;
        }
        string referencesPrefix = HostContract.HostProtocol.RoutePrefix + "/deployment-references/";
        if (context.Request.HttpMethod == "POST" && path.StartsWith(referencesPrefix, StringComparison.Ordinal))
        {
            string clusterId = Uri.UnescapeDataString(path[referencesPrefix.Length..]);
            var references = await ReadJsonAsync<HostContract.HostDeploymentReferences>(context.Request, cancellationToken);
            if (references.Installations is null || references.Mods is null || references.Worlds is null || references.Configurations is null
                || references.Installations.Length + references.Mods.Length + references.Worlds.Length + references.Configurations.Length > 30_000)
                throw new InvalidDataException("Invalid deployment references.");
            // SE-1405: Quasar gives up on this request after 30 s and lets preparations go ahead. A collection that
            // waited longer (an online backup holds storage for minutes) ran later with references from before
            // them and deleted a prepared update's configuration. Refuse instead; Quasar collects again later.
            using var collection = await Quasar.ClusterDeployment.ClusterStorageActivity.TryCollectAsync(CollectionWait, cancellationToken)
                ?? throw new InvalidOperationException("Cluster storage is in use (an online backup or a preparation); collection is deferred.");
            long retaining = System.Diagnostics.Stopwatch.GetTimestamp();
            // SE-3485: confirmed rolls leave the relay, the storage service and sometimes the Gateway on the bundle they
            // started from. Quasar names only the last two deployments, so the Host keeps what its own processes run.
            var used = _attachments.GetAll().Where(a => a.BundleManifestPath is not null)
                .Select(a => (Path: a.BundleManifestPath!, Sha256: a.BundleManifestSha256!))
                .Concat(new[] { _gateways, _relays, _storages }.SelectMany(store => store.GetAll())
                    .Where(spec => File.Exists(spec.BundleManifestPath))
                    .Select(spec => (Path: spec.BundleManifestPath, Sha256: spec.BundleManifestSha256)))
                .Distinct().ToArray();
            var activeRoots = used.Select(bundle => ExecutionBundle.ReadManifest(bundle.Path, bundle.Sha256).ArtifactRoot
                ?? Path.GetDirectoryName(bundle.Path)!).ToArray();
            using (var content = await Quasar.ClusterDeployment.ClusterContentStore.OpenAsync(Path.Combine(_config.StateDirectory, "conversions"), cancellationToken, prune: false))
                DeploymentConfigurationReferences.Retain(_config.StateDirectory, clusterId, references.Configurations,
                    used.Select(bundle => Path.GetDirectoryName(bundle.Path)!));
            int removed = await Quasar.ClusterDeployment.ClusterDeploymentFiles.CollectInstallationsAsync(
                Path.Combine(_config.StateDirectory, "conversions/installations"), clusterId,
                references.Installations.ToHashSet(StringComparer.Ordinal), activeRoots, cancellationToken, prune: false);
            await Quasar.ClusterDeployment.ClusterInputOwners.RetainAsync(Path.Combine(_config.StateDirectory, "conversions/mods"),
                clusterId, references.Mods.ToHashSet(StringComparer.Ordinal), cancellationToken, prune: false);
            await Quasar.ClusterDeployment.ClusterInputOwners.RetainAsync(Path.Combine(_config.StateDirectory, "conversions/worlds"),
                clusterId, references.Worlds.ToHashSet(StringComparer.Ordinal), cancellationToken, prune: false);
            using (await Quasar.ClusterDeployment.ClusterContentStore.OpenAsync(Path.Combine(_config.StateDirectory, "conversions"), cancellationToken)) { }
            _snapshots.CollectArchives(OrphanArchiveAge);
            ExecutionBundle.LogStep(clusterId, "storage collection", retaining);
            await WriteAsync(context, 200, removed, cancellationToken);
            return;
        }
        string deletedPrefix = HostContract.HostProtocol.RoutePrefix + "/deleted-clusters/";
        if (context.Request.HttpMethod == "POST" && path.StartsWith(deletedPrefix, StringComparison.Ordinal))
        {
            string clusterId = Uri.UnescapeDataString(path[deletedPrefix.Length..]);
            var data = await ReadJsonAsync<HostContract.HostDeletedClusterData>(context.Request, cancellationToken);
            if (data.Workspaces is null || data.Workspaces.Length > 30_000) throw new InvalidDataException("Invalid deleted cluster data.");
            using var collection = await Quasar.ClusterDeployment.ClusterStorageActivity.CollectAsync(cancellationToken);
            string[] removed = _deployments.ReleaseDeleted(clusterId, data.Workspaces);
            using (await Quasar.ClusterDeployment.ClusterContentStore.OpenAsync(Path.Combine(_config.StateDirectory, "conversions"), cancellationToken)) { }
            await WriteAsync(context, 200, removed, cancellationToken);
            return;
        }
        // SE-2631: an installed world seed or mod set as the archive its transfer took, so Quasar can give a host
        // machine added to a running cluster the seed every other host holds. Quasar keeps no copy of either.
        foreach (var (inputPrefix, kind) in new[] { ("/deployment-worlds/", "worlds"), ("/deployment-mods/", "mods") })
        {
            string archivePrefix = HostContract.HostProtocol.RoutePrefix + inputPrefix;
            if (context.Request.HttpMethod != "GET" || !path.StartsWith(archivePrefix, StringComparison.Ordinal)
                || !path.EndsWith("/archive", StringComparison.Ordinal)) continue;
            string hash = path[archivePrefix.Length..^"/archive".Length];
            string directory = Path.Combine(_config.StateDirectory, "conversions", kind, hash);
            if (!System.Text.RegularExpressions.Regex.IsMatch(hash, "^[a-f0-9]{64}$") || !Directory.Exists(directory))
            {
                await WriteErrorAsync(context, 404, kind + "_missing", "The input is not installed.", cancellationToken);
                return;
            }
            string exports = Path.Combine(_config.StateDirectory, "conversions", "exports");
            Directory.CreateDirectory(exports);
            Quasar.ClusterDeployment.ClusterWorldFiles.Private(exports);
            string archive = Path.Combine(exports, Guid.NewGuid().ToString("N") + ".tar");
            try
            {
                string packed = await Quasar.ClusterDeployment.ClusterWorldFiles.PackAsync(directory, archive, cancellationToken,
                    requireCheckpoint: kind == "worlds");
                if (packed != hash) throw new InvalidDataException("The installed input does not match its hash.");
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/x-tar";
                using var input = File.OpenRead(archive);
                context.Response.ContentLength64 = input.Length;
                await input.CopyToAsync(context.Response.OutputStream, cancellationToken);
            }
            finally { File.Delete(archive); }
            return;
        }
        string modsPrefix = HostContract.HostProtocol.RoutePrefix + "/deployment-mods/";
        if (context.Request.HttpMethod == "GET" && path.StartsWith(modsPrefix, StringComparison.Ordinal))
        {
            try
            {
                var pins = await Quasar.ClusterDeployment.ClusterWorldFiles.ReadPinsAsync(
                    Path.Combine(_config.StateDirectory, "conversions/mods"), path[modsPrefix.Length..], cancellationToken);
                await WriteAsync(context, 200, pins, cancellationToken);
            }
            catch (DirectoryNotFoundException)
            { await WriteErrorAsync(context, 404, "mods_missing", "Mod inputs are not installed.", cancellationToken); }
            return;
        }
        string worldsPrefix = HostContract.HostProtocol.RoutePrefix + "/deployment-worlds/";
        if (context.Request.HttpMethod == "GET" && path.StartsWith(worldsPrefix, StringComparison.Ordinal))
        {
            try
            {
                var pins = await Quasar.ClusterDeployment.ClusterWorldFiles.ReadPinsAsync(
                    Path.Combine(_config.StateDirectory, "conversions/worlds"), path[worldsPrefix.Length..], cancellationToken);
                await WriteAsync(context, 200, pins, cancellationToken);
            }
            catch (DirectoryNotFoundException)
            { await WriteErrorAsync(context, 404, "world_missing", "World inputs are not installed.", cancellationToken); }
            return;
        }
        string conversionPrefix = HostContract.HostProtocol.RoutePrefix + "/conversion-inputs/";
        if (context.Request.HttpMethod == "PUT" && path.StartsWith(conversionPrefix, StringComparison.Ordinal))
        {
            string[] parts = path[conversionPrefix.Length..].Split('/');
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var id) || id == Guid.Empty)
                throw new InvalidDataException("Invalid conversion identity.");
            string hash = context.Request.QueryString["sha256"] ?? "";
            string root = Path.Combine(_config.StateDirectory, "conversions");
            Directory.CreateDirectory(root);
            Quasar.ClusterDeployment.ClusterWorldFiles.Private(root);
            if (parts[1] is "mods" or "world" && context.Request.QueryString["clusterId"] is { Length: > 0 } owner)
                Quasar.ClusterDeployment.ClusterInputOwners.Track(Path.Combine(root, parts[1] == "world" ? "worlds" : "mods"), hash, owner);
            string directory = parts[1] switch
            {
                "installation" => (await Quasar.ClusterDeployment.ClusterDeploymentFiles.ImportAsync(
                    context.Request.InputStream, hash, Path.Combine(root, "installations"), cancellationToken,
                    context.Request.QueryString["baseInputsSha256"])).Directory,
                "world" => await Quasar.ClusterDeployment.ClusterWorldFiles.UnpackAsync(
                    context.Request.InputStream, hash, Path.Combine(root, "worlds"), cancellationToken,
                    baseHash: context.Request.QueryString["baseInputsSha256"]),
                "mods" => await Quasar.ClusterDeployment.ClusterWorldFiles.UnpackAsync(
                    context.Request.InputStream, hash, Path.Combine(root, "mods"), cancellationToken, requireCheckpoint: false,
                    baseHash: context.Request.QueryString["baseInputsSha256"]),
                _ => throw new InvalidDataException("Unknown conversion input."),
            };
            string workspace = Path.Combine(root, id.ToString("N"));
            await WriteAsync(context, 200, new HostContract.HostConversionPaths(_config.HostId, directory,
                Path.Combine(workspace, "configuration"), Path.Combine(workspace, "runtime")), cancellationToken);
            return;
        }
        // SE-2648: the World Authority's mod Storage, from its Host to the other Hosts of a stopped cluster. A node
        // there seeds its Storage from that copy (ModStorageSeed), as a node next to the World Authority does from it.
        string modStoragePrefix = HostContract.HostProtocol.RoutePrefix + "/mod-storages/";
        if (path.StartsWith(modStoragePrefix, StringComparison.Ordinal) && context.Request.HttpMethod is "GET" or "PUT")
        {
            string clusterId = Uri.UnescapeDataString(path[modStoragePrefix.Length..]);
            if (context.Request.HttpMethod == "GET")
            {
                string work = Path.Combine(_config.StateDirectory, "conversions", "exports", Guid.NewGuid().ToString("N"));
                string archive = work + ".tar";
                try
                {
                    if (!_deployments.ExportModStorage(clusterId, Path.Combine(work, "storage")))
                    {
                        await WriteErrorAsync(context, 404, "mod_storage_missing", "This Host holds no World Authority data.", cancellationToken);
                        return;
                    }
                    string hash = await Quasar.ClusterDeployment.ClusterWorldFiles.PackAsync(Path.Combine(work, "storage"), archive,
                        cancellationToken, requireCheckpoint: false);
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "application/x-tar";
                    context.Response.AddHeader(ModStorageHashHeader, hash);
                    using var input = File.OpenRead(archive);
                    context.Response.ContentLength64 = input.Length;
                    await input.CopyToAsync(context.Response.OutputStream, cancellationToken);
                }
                finally
                {
                    if (Directory.Exists(work)) Directory.Delete(work, true);
                    if (File.Exists(archive)) File.Delete(archive);
                }
                return;
            }
            if (_attachments.GetAll().All(a => a.ClusterId != clusterId))
                throw new KeyNotFoundException("The cluster is not attached here.");
            string root = ModStorageSeed.HostCopyRoot(_config.StateDirectory, clusterId);
            Directory.CreateDirectory(root);
            Quasar.ClusterDeployment.ClusterWorldFiles.Private(root);
            string sha256 = context.Request.QueryString["sha256"] ?? "";
            await Quasar.ClusterDeployment.ClusterWorldFiles.UnpackAsync(context.Request.InputStream, sha256, root, cancellationToken,
                requireCheckpoint: false);
            ModStorageSeed.SetHostCopy(_config.StateDirectory, clusterId, sha256);
            await WriteAsync(context, 200, new { hostId = _config.HostId, sha256 }, cancellationToken);
            return;
        }
        string recoveryPrefix = HostContract.HostProtocol.RoutePrefix + "/recovery-readiness/";
        if (context.Request.HttpMethod == "GET" && path.StartsWith(recoveryPrefix, StringComparison.Ordinal))
        {
            var readiness = _deployments.CheckRecovery(Uri.UnescapeDataString(path[recoveryPrefix.Length..]),
                context.Request.QueryString["sha256"] ?? "");
            await WriteAsync(context, 200, readiness, cancellationToken);
            return;
        }
        string artifactPrefix = HostContract.HostProtocol.RoutePrefix + "/artifacts/";
        if (context.Request.HttpMethod == "GET" && path.StartsWith(artifactPrefix, StringComparison.Ordinal))
        {
            string[] parts = path[artifactPrefix.Length..].Split('/');
            if (parts.Length != 2) throw new ArgumentException("Artifact route needs a cluster and artifact ID.");
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/x-tar";
            context.Response.SendChunked = true;
            _snapshots.ExportArtifact(Uri.UnescapeDataString(parts[0]), parts[1], context.Response.OutputStream);
            return;
        }
        string snapshotsPrefix = HostContract.HostProtocol.RoutePrefix + "/snapshots/";
        if (path.StartsWith(snapshotsPrefix, StringComparison.Ordinal))
        {
            string[] parts = path[snapshotsPrefix.Length..].Split('/');
            if (parts.Length != 2 || !Guid.TryParse(parts[1], out var id) || id == Guid.Empty)
                throw new ArgumentException("Snapshot route needs a cluster ID and UUID.");
            string clusterId = Uri.UnescapeDataString(parts[0]);
            // SE-2651: the archive without the files the caller already has. GET ?index=true lists the archive's
            // larger files; POST ?sparse=true takes one bit per listed file and streams the rest as frames.
            if (context.Request.HttpMethod == "GET" && context.Request.QueryString["index"] == "true")
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/octet-stream";
                context.Response.SendChunked = true;
                _snapshots.WriteSparseIndex(clusterId, id, context.Response.OutputStream);
                return;
            }
            if (context.Request.HttpMethod == "POST" && context.Request.QueryString["sparse"] == "true")
            {
                using var omit = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(omit, cancellationToken);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/octet-stream";
                context.Response.SendChunked = true;
                _snapshots.WriteSparse(clusterId, id, omit.ToArray(), context.Response.OutputStream);
                return;
            }
            if (context.Request.HttpMethod == "POST")
            {
                var request = await ReadJsonAsync<HostContract.HostSnapshotRequest>(context.Request, cancellationToken);
                if (request.ClusterId != clusterId || request.SnapshotId != id || request.Online != OnlineCapture(context.Request))
                    throw new ArgumentException("Snapshot route identity mismatch.");
                await WriteAsync(context, 200, _snapshots.Capture(request), cancellationToken);
                return;
            }
            if (context.Request.HttpMethod == "GET")
            {
                string archive = _snapshots.ArchivePath(clusterId, id);
                _snapshots.Describe(archive, clusterId, id);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/x-tar";
                using var input = File.OpenRead(archive);
                context.Response.ContentLength64 = input.Length;
                await input.CopyToAsync(context.Response.OutputStream, cancellationToken);
                return;
            }
            if (context.Request.HttpMethod == "DELETE")
            {
                _snapshots.Release(clusterId, id, context.Request.QueryString["sha256"] ?? "");
                await WriteAsync(context, 200, new { released = true }, cancellationToken);
                return;
            }
            if (context.Request.HttpMethod == "PUT")
            {
                await _snapshots.ReceiveAsync(clusterId, id, context.Request.QueryString["sha256"] ?? "", context.Request.InputStream, cancellationToken);
                await WriteAsync(context, 200, new { accepted = true }, cancellationToken);
                return;
            }
        }
        string restorePrefix = HostContract.HostProtocol.RoutePrefix + "/restores/";
        if (context.Request.HttpMethod is "POST" or "PUT" && path.StartsWith(restorePrefix, StringComparison.Ordinal))
        {
            var request = await ReadJsonAsync<HostContract.HostSnapshotRestore>(context.Request, cancellationToken);
            if (Uri.UnescapeDataString(path[restorePrefix.Length..]) != request.ClusterId) throw new ArgumentException("Restore route identity mismatch.");
            _snapshots.Restore(request, preview: context.Request.HttpMethod == "PUT");
            await WriteAsync(context, 200, new { request.RestoreId }, cancellationToken);
            return;
        }
        string preparationPrefix = HostContract.HostProtocol.RoutePrefix + "/deployment-preparations/";
        if (context.Request.HttpMethod == "POST" && path.StartsWith(preparationPrefix, StringComparison.Ordinal))
        {
            var request = await ReadJsonAsync<HostContract.HostDeploymentPreparation>(context.Request, cancellationToken);
            if (Uri.UnescapeDataString(path[preparationPrefix.Length..]) != request.ClusterId)
                throw new ArgumentException("Route cluster ID does not match deployment preparation.");
            var prepared = await ManagedPreparation.PrepareAsync(request, _config.HostId, cancellationToken);
            DeploymentConfigurationReferences.Track(_config.StateDirectory, request.ClusterId, request.ConfigurationDirectory);
            await WriteAsync(context, 200, prepared, cancellationToken);
            return;
        }
        string promotionPrefix = HostContract.HostProtocol.RoutePrefix + "/roll-promotions/";
        if (context.Request.HttpMethod == "PUT" && path.StartsWith(promotionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var request = await ReadJsonAsync<HostContract.HostRollPromotion>(context.Request, cancellationToken);
            if (Uri.UnescapeDataString(path[promotionPrefix.Length..]) != request.ClusterId)
                throw new ArgumentException("Route cluster ID does not match the roll promotion.");
            await WriteAsync(context, 200, await _deployments.PromoteCandidateAsync(request, _executionGate, cancellationToken),
                cancellationToken);
            return;
        }
        string rollPrefix = HostContract.HostProtocol.RoutePrefix + "/roll-candidates/";
        if (context.Request.HttpMethod is "PUT" or "POST" && path.StartsWith(rollPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var request = await ReadJsonAsync<HostContract.HostRollCandidate>(context.Request, cancellationToken);
            if (Uri.UnescapeDataString(path[rollPrefix.Length..]) != request.ClusterId)
                throw new ArgumentException("Route cluster ID does not match the roll candidate.");
            await WriteAsync(context, 200, await _deployments.StageCandidateAsync(request,
                preview: context.Request.HttpMethod == "POST", _executionGate, cancellationToken), cancellationToken);
            return;
        }
        string unitPrefix = HostContract.HostProtocol.RoutePrefix + "/unit-conversions/";
        if (context.Request.HttpMethod == "POST" && path.StartsWith(unitPrefix, StringComparison.Ordinal))
        {
            var request = await ReadJsonAsync<HostContract.HostDeploymentActivation>(context.Request, cancellationToken);
            if (Uri.UnescapeDataString(path[unitPrefix.Length..]) != request.ClusterId)
                throw new ArgumentException("Route cluster ID does not match the unit conversion.");
            await WriteAsync(context, 200, await _deployments.PrepareUnitConversionAsync(request, cancellationToken), cancellationToken);
            return;
        }
        string prefix = HostContract.HostProtocol.RoutePrefix + "/deployments/";
        if (context.Request.HttpMethod is "PUT" or "POST" && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var request = await ReadJsonAsync<HostContract.HostDeploymentActivation>(context.Request, cancellationToken);
            if (Uri.UnescapeDataString(path[prefix.Length..]) != request.ClusterId)
                throw new ArgumentException("Route cluster ID does not match deployment activation.");
            if (context.Request.HttpMethod == "PUT") _snapshots.RefuseDuringOnlineCapture(request.ClusterId);
            var deployment = _deployments.Apply(request, preview: context.Request.HttpMethod == "POST", online: context.Request.QueryString["online"] == "true");
            // Until the poll loop gets to it, the status doesn't name the new start generation, and Quasar refuses
            // to start a Gateway it can't match. Observe it here, so a finished activation can start at once.
            if (context.Request.HttpMethod == "PUT"
                && _gateways.GetAll().FirstOrDefault(spec => spec.ClusterId.Equals(request.ClusterId, StringComparison.OrdinalIgnoreCase))
                    is { Goal: HostContract.GatewayGoal.Off } activated)
                _gateways.SetStatus(await _gatewayActualizer.ReconcileAsync(activated, cancellationToken));
            if (context.Request.HttpMethod == "PUT")
                await StorageService.FollowGatewayAsync(request.ClusterId, _gateways, _storages, _storageActualizer, cancellationToken);
            await WriteAsync(context, 200, deployment, cancellationToken);
            return;
        }
        prefix = HostContract.HostProtocol.RoutePrefix + "/gateways/";
        if (context.Request.HttpMethod == "PUT" && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            const string accessSuffix = "/player-access";
            if (path.EndsWith(accessSuffix, StringComparison.Ordinal))
            {
                string accessCluster = Uri.UnescapeDataString(path[prefix.Length..^accessSuffix.Length]);
                var intent = await ReadJsonAsync<HostContract.GatewayPlayerAccessIntent>(context.Request, cancellationToken);
                await WriteAsync(context, 200, _gateways.ApplyPlayerAccessIntent(accessCluster, intent), cancellationToken);
                return;
            }
            string clusterId = Uri.UnescapeDataString(path[prefix.Length..]);
            HostContract.GatewaySpec spec = await ReadJsonAsync<HostContract.GatewaySpec>(
                context.Request, cancellationToken);
            if (!clusterId.Equals(spec.ClusterId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Route cluster ID does not match the Gateway spec body");
            if (_deployments.IsManaged(clusterId) && !ManagedGatewaySpec(
                    _attachments.GetAll().Single(item => item.ClusterId == clusterId),
                    _gateways.GetAll().FirstOrDefault(item => item.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase)),
                    spec))
                throw new InvalidOperationException("Gateway must use the active managed deployment or its staged candidate and a nonempty start generation.");
            _gatewayActualizer.RefuseOffOverLiveProcess(GatewaySpecStore.Validate(spec));
            spec = _gateways.Apply(spec);
            HostContract.GatewayStatus status = await _gatewayActualizer.ReconcileAsync(spec, cancellationToken);
            _gateways.SetStatus(status);
            // SE-2296: the shared storage service starts and stops with the Gateway's goal, so it is up before any node.
            await StorageService.FollowGatewayAsync(spec.ClusterId, _gateways, _storages, _storageActualizer, cancellationToken);
            await WriteAsync(context, 200, status, cancellationToken);
            return;
        }

        prefix = HostContract.HostProtocol.RoutePrefix + "/relays/";
        if (context.Request.HttpMethod == "PUT" && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string clusterId = Uri.UnescapeDataString(path[prefix.Length..]);
            HostContract.GatewaySpec spec = await ReadJsonAsync<HostContract.GatewaySpec>(context.Request, cancellationToken);
            if (!clusterId.Equals(spec.ClusterId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Route cluster ID does not match the relay spec body");
            if (spec.PlayerAccess is not null || spec.Recover || spec.RecoveryUpdate)
                throw new ArgumentException("A region relay takes no player access intent and no recovery start.");
            // Like the Gateway: only the managed deployment's bundle, and only a relay its activation recorded.
            if (!_deployments.IsManaged(clusterId)
                || _attachments.GetAll().SingleOrDefault(item => item.ClusterId == clusterId) is not { } attachment
                || _relays.GetAll().FirstOrDefault(item => item.ClusterId.Equals(clusterId, StringComparison.OrdinalIgnoreCase)) is not { } relay
                || !ManagedRelaySpec(attachment, relay, spec))
                throw new InvalidOperationException("A region relay must use the active managed deployment, which must have one, and a nonempty start generation.");
            _relayActualizer.RefuseOffOverLiveProcess(GatewaySpecStore.Validate(spec));
            spec = _relays.Apply(spec);
            HostContract.GatewayStatus status = await _relayActualizer.ReconcileAsync(spec, cancellationToken);
            _relays.SetStatus(status);
            await WriteAsync(context, 200, status, cancellationToken);
            return;
        }

        prefix = HostContract.HostProtocol.RoutePrefix + "/clusters/";
        if (context.Request.HttpMethod == "DELETE" && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string clusterId = Uri.UnescapeDataString(path[prefix.Length..]);
            _snapshots.RefuseDuringOnlineCapture(clusterId);
            _snapshots.RefuseDuringRestore(clusterId);
            var detached = _deployments.Detach(clusterId, context.Request.QueryString["sha256"] ?? "");
            // A cluster created later under the same ID must not log in with the deleted one's token.
            HostCredentials.SetSteamLoginToken(_config.StateDirectory, clusterId, null);
            await WriteAsync(context, 200, detached, cancellationToken);
            return;
        }

        prefix = HostContract.HostProtocol.RoutePrefix + "/attachments/";
        if (context.Request.HttpMethod == "PUT" && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string clusterId = Uri.UnescapeDataString(path[prefix.Length..]);
            HostContract.HostAttachmentSpec attachment = await ReadJsonAsync<HostContract.HostAttachmentSpec>(
                context.Request, cancellationToken);
            if (!clusterId.Equals(attachment.ClusterId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Route cluster ID does not match the attachment body");
            if (_deployments.IsManaged(clusterId))
                throw new InvalidOperationException("Managed attachments change through stopped deployment activation.");
            await WriteAsync(context, 200, ToStatus(_attachments.Apply(attachment)), cancellationToken);
            return;
        }

        await WriteErrorAsync(context, 404, "route_not_found", "Unknown Host command route.", cancellationToken);
    }

    internal static bool Authenticate(byte[] tokenHash, string? authorization)
    {
        if (!AuthenticationHeaderValue.TryParse(authorization, out AuthenticationHeaderValue? value)
            || !value.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(value.Parameter))
            return false;
        byte[] candidate = SHA256.HashData(Encoding.UTF8.GetBytes(value.Parameter));
        return CryptographicOperations.FixedTimeEquals(tokenHash, candidate);
    }

    private static HostContract.HostAttachmentStatus ToStatus(HostContract.HostAttachmentSpec attachment) =>
        new(attachment.ClusterId, attachment.GatewayUrl,
            !string.IsNullOrWhiteSpace(attachment.BundleManifestPath),
            attachment.BundleManifestSha256,
            attachment.RunRoot,
            attachment.CandidateBundleManifestSha256
        );

    private static async Task<T> ReadJsonAsync<T>(HttpListenerRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength64 > MaxRequestBytes)
            throw new InvalidDataException("Host command body exceeds 64 KiB");
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int read = await request.InputStream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            if (body.Length + read > MaxRequestBytes)
                throw new InvalidDataException("Host command body exceeds 64 KiB");
            body.Write(buffer, 0, read);
        }
        return JsonSerializer.Deserialize<T>(body.ToArray(), JsonOptions)
            ?? throw new InvalidDataException("Host command body is empty");
    }

    private static Task WriteAsync<T>(HttpListenerContext context, int status, T data,
        CancellationToken cancellationToken) => WriteJsonAsync(context, status,
        new HostContract.HostEnvelope<T>(HostContract.HostProtocol.Version, DateTimeOffset.UtcNow, data),
        cancellationToken);

    private static Task WriteErrorAsync(HttpListenerContext context, int status, string code,
        string message, CancellationToken cancellationToken) => WriteJsonAsync(context, status,
        new HostContract.HostErrorEnvelope(HostContract.HostProtocol.Version, DateTimeOffset.UtcNow,
            new HostContract.HostError(code, message)), cancellationToken);

    private static async Task WriteJsonAsync<T>(HttpListenerContext context, int status, T value,
        CancellationToken cancellationToken)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.Headers[HostContract.HostProtocol.HeaderName] = HostContract.HostProtocol.Version.ToString();
        await context.Response.OutputStream.WriteAsync(bytes, cancellationToken);
    }
}
