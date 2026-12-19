using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Quasar.Hosting;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

internal static class Program
{
    internal static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    private const string Usage =
        "Usage: Quasar.Host run --config FILE [--once] | stop-clusters --config FILE | status ..."
        + " | attachment apply ... | gateway apply ... | cluster detach ... | deployment prepare --file FILE --sha256 SHA256 --directory DIR | --self-test";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.SequenceEqual(["--self-test"]))
            return await SelfTestAsync();
        if (args.Length >= 2 && args[0] == "deployment" && args[1] is "export" or "import")
            return await DeploymentTransfer.RunAsync(args[1], args[2..]);
        if (args.Length >= 2 && args[0] == "deployment" && args[1] == "prepare")
            return await DeploymentPreparation.RunAsync(args[2..]);
        if (args.Length >= 2 && args[0] == "deployment" && args[1] == "configure")
            return await ManagedPreparation.RunAsync(args[2..]);
        if (args.Length >= 2 && args[0] == "deployment" && args[1] == "canonical-check")
            return CanonicalConfigCheck.Run(args[2..]);
        if (args.SequenceEqual(["--self-test-child"]))
        {
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 0;
        }
        if (args.SequenceEqual(["--self-test-exiting-child"]))
        {
            for (int line = 1; line <= 25; line++)
                Console.WriteLine("line " + line);
            // stdout and stderr are read separately; the pause keeps the last line last.
            await Task.Delay(300);
            Console.Error.WriteLine("fatal " + new string('x', 400));
            return 3;
        }
        if (args is ["stop-clusters", "--config", var stopConfig])
            return await HostShutdown.StopClustersAsync(stopConfig);
        int? hostCommand = await HostCommandCli.TryRunAsync(args);
        if (hostCommand.HasValue)
            return hostCommand.Value;
        if (!TryParse(args, out string? path, out bool once))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        HostExecutorConfig config;
        try
        {
            config = Load(path!);
            HostCredentials.Load(config.StateDirectory);
            Environment.SetEnvironmentVariable(
                HostContract.AgentSocketToken.EnvironmentVariable,
                null
            );
            if (config.Connection is not null)
            {
                // Agent discovery uses the same reachable origin as the enrolled Host.
                Environment.SetEnvironmentVariable("QUASAR_BASE_URL", config.Connection.QuasarUrl);
                Environment.SetEnvironmentVariable("MAGNETAR_HOST_ID", config.HostId);
                // Cluster nodes inherit it; their agents present it on Quasar's /ws/agent.
                if (
                    Environment.GetEnvironmentVariable(
                        config.Connection.TokenEnvironmentVariable
                    ) is
                    { Length: > 0 } credential
                )
                    Environment.SetEnvironmentVariable(
                        global::Quasar.Host.Contract.V1.AgentSocketToken.EnvironmentVariable,
                        global::Quasar.Host.Contract.V1.AgentSocketToken.ForHost(credential)
                    );
            }
        }
        catch (Exception exception)
            when (exception is IOException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine(exception.Message);
            return 2;
        }

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var diagnostics = Quasar.Diagnostics.DiagnosticStorage.Create(
            Path.Combine(config.StateDirectory, "diagnostics"),
            config.HostId,
            config.DiagnosticsDirectory
        );
        string? selfRun = diagnostics.Configure(
            new ProcessStartInfo(Environment.ProcessPath!),
            new() { ["role"] = "host" }
        );
        using (var self = Process.GetCurrentProcess())
            diagnostics.Started(selfRun, self);
        bool fatal = false;
        AppDomain.CurrentDomain.UnhandledException += (_, error) =>
        {
            fatal = true;
            Quasar.Diagnostics.DiagnosticCollector.ReportFailure(
                selfRun,
                "unhandled_exception",
                "Unhandled Host process exception",
                error.ExceptionObject as Exception
            );
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (!fatal && selfRun is not null)
                Quasar.Diagnostics.DiagnosticCollector.ExpectExit(selfRun);
        };
        var actualizer = new NodeActualizer(config.StateDirectory, config.HostId, diagnostics);
        var gatewayActualizer = new GatewayActualizer(
            config.StateDirectory,
            config.HostId,
            diagnostics
        );
        var relayActualizer = new GatewayActualizer(
            config.StateDirectory,
            config.HostId,
            diagnostics,
            GatewayProcessRole.Relay
        );
        var storageActualizer = new GatewayActualizer(
            config.StateDirectory,
            config.HostId,
            diagnostics,
            GatewayProcessRole.Storage
        );
        Directory.CreateDirectory(config.StateDirectory);
        Quasar.ClusterDeployment.ClusterContentStore.RootDirectory = Path.Combine(
            config.StateDirectory,
            "conversions"
        );
        using var executionLock = HostExecutionLock.TryAcquire(config.StateDirectory);
        if (executionLock is null)
        {
            Console.Error.WriteLine(
                $"Another process holds the Host executor lock in '{config.StateDirectory}'."
            );
            return 5;
        }
        using var executionGate = new SemaphoreSlim(1, 1);
        var executorSessions = new Dictionary<string, ExecutorSession>(
            StringComparer.OrdinalIgnoreCase
        );
        AttachmentStore attachments;
        GatewaySpecStore gateways;
        GatewaySpecStore relays;
        GatewaySpecStore storages;
        HostCommandServer? commandServer = null;
        try
        {
            attachments = new AttachmentStore(config.StateDirectory, config.Attachments);
            gateways = new GatewaySpecStore(config.StateDirectory);
            relays = new GatewaySpecStore(config.StateDirectory, "relays");
            storages = new GatewaySpecStore(config.StateDirectory, "storages");
            var deployments = new DeploymentActivation(
                config.StateDirectory,
                config.HostId,
                attachments,
                gateways,
                actualizer,
                gatewayActualizer,
                relays,
                relayActualizer,
                storages,
                storageActualizer
            );
            if (config.MaxSnapshotFiles is int maxSnapshotFiles)
                DeploymentSnapshots.MaxManifestFiles = maxSnapshotFiles;
            var snapshots = new DeploymentSnapshots(
                config.StateDirectory,
                config.HostId,
                attachments,
                actualizer,
                gatewayActualizer
            );
            snapshots.Recover();
            deployments.Recover();
            DeploymentActivation.SweepStaging(config.StateDirectory);
            ManagedPreparation.SweepTemporary(Path.GetTempPath(), DateTime.UtcNow);
            snapshots.CollectArchives(HostCommandServer.OrphanArchiveAge);
            if (config.Command is not null)
            {
                commandServer = new HostCommandServer(
                    config.Command,
                    config,
                    attachments,
                    gateways,
                    gatewayActualizer,
                    executionGate,
                    deployments,
                    diagnostics,
                    relays,
                    relayActualizer,
                    storages,
                    storageActualizer
                );
                commandServer.Start(shutdown.Token);
            }
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or InvalidDataException
                        or InvalidOperationException
                        or UnauthorizedAccessException
                        or HttpListenerException
                        or JsonException
                        or ArgumentException
            )
        {
            Console.Error.WriteLine(exception.Message);
            commandServer?.Dispose();
            return 2;
        }
        using (commandServer)
        {
            Task? connection = config.Connection is null
                ? null
                : HostConnection.RunAsync(config, shutdown.Token);
            Task collection = CollectDiagnosticsAsync(diagnostics, shutdown.Token);
            Task rotation = RotateOutputAsync(shutdown.Token);
            try
            {
                var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                do
                {
                    // A broken Quasar tunnel must not end local supervision of the Gateway and nodes.
                    if (connection is { IsCompleted: true } && !shutdown.IsCancellationRequested)
                    {
                        Exception? fault = connection.Exception?.GetBaseException();
                        Console.Error.WriteLine(
                            $"Quasar connection stopped ({fault?.GetType().Name ?? "completed"}): {fault?.Message}"
                        );
                        // Invalid enrollment configuration cannot heal by retrying.
                        connection =
                            fault is InvalidDataException
                                ? null
                                : HostConnection.RunAsync(config, shutdown.Token);
                    }
                    await executionGate.WaitAsync(shutdown.Token);
                    try
                    {
                        // The Gateways, then the region relays (SE-2198): both are reconciled the same way. The
                        // shared storage services (SE-2296) come after their Gateways, whose goal they take.
                        foreach (
                            var (store, supervisor, kind) in new[]
                            {
                                (gateways, gatewayActualizer, "gateway"),
                                (relays, relayActualizer, "relay"),
                                (storages, storageActualizer, "storage"),
                            }
                        )
                        foreach (HostContract.GatewaySpec gateway in store.GetAll())
                        {
                            if (PausedClusters.IsPaused(gateway.ClusterId))
                                continue;
                            try
                            {
                                HostContract.GatewayStatus status =
                                    store == storages
                                        ? (
                                            await StorageService.FollowGatewayAsync(
                                                gateway.ClusterId,
                                                gateways,
                                                storages,
                                                storageActualizer,
                                                shutdown.Token
                                            )
                                        )!
                                        : await supervisor.ReconcileAsync(gateway, shutdown.Token);
                                store.SetStatus(status);
                                if (once)
                                    Console.WriteLine(
                                        $"cluster={gateway.ClusterId} {kind}={status.Observed.ToString().ToLowerInvariant()}"
                                    );
                            }
                            catch (OperationCanceledException)
                                when (shutdown.IsCancellationRequested)
                            {
                                return 0;
                            }
                            // One cluster's failure (disk full, a process that cannot be signalled) must not stop the others.
                            catch (Exception exception)
                            {
                                Console.Error.WriteLine(
                                    $"cluster={gateway.ClusterId} {kind} error={exception.GetType().Name}: {exception.Message}"
                                );
                                if (once)
                                    return 4;
                            }
                        }
                        foreach (HostContract.HostAttachmentSpec attachment in attachments.GetAll())
                        {
                            if (PausedClusters.IsPaused(attachment.ClusterId))
                                continue;
                            try
                            {
                                if (
                                    !executorSessions.TryGetValue(
                                        attachment.ClusterId,
                                        out var session
                                    )
                                )
                                    executorSessions.Add(attachment.ClusterId, session = new());
                                await PollAsync(
                                    client,
                                    actualizer,
                                    config,
                                    attachment,
                                    session,
                                    shutdown.Token
                                );
                                if (once || connected.Add(attachment.ClusterId))
                                    Console.WriteLine(
                                        $"cluster={attachment.ClusterId} executor={config.ExecutorId} heartbeat=accepted"
                                    );
                            }
                            catch (OperationCanceledException)
                                when (shutdown.IsCancellationRequested)
                            {
                                return 0;
                            }
                            // Includes the HttpClient timeout (TaskCanceledException without shutdown): an
                            // unreachable Gateway is retried on the next poll, never fatal to the Host.
                            catch (Exception exception)
                            {
                                connected.Remove(attachment.ClusterId);
                                Console.Error.WriteLine(
                                    exception is OperationCanceledException
                                        ? $"cluster={attachment.ClusterId} error=Gateway request timed out"
                                        : $"cluster={attachment.ClusterId} error={exception.Message}"
                                );
                                if (once)
                                    return 4;
                            }
                        }
                    }
                    finally
                    {
                        executionGate.Release();
                    }
                    if (!once)
                    {
                        try
                        {
                            await Task.Delay(
                                TimeSpan.FromSeconds(config.PollIntervalSeconds),
                                shutdown.Token
                            );
                        }
                        catch (OperationCanceledException)
                        {
                            return 0;
                        }
                    }
                } while (!once);
            }
            finally
            {
                await shutdown.CancelAsync();
                await collection;
                await rotation;
                if (connection is not null)
                    try
                    {
                        await connection;
                    }
                    catch (Exception exception)
                    {
                        Console.Error.WriteLine(
                            $"Quasar connection stopped ({exception.GetType().Name}): {exception.Message}"
                        );
                    }
            }
        }
        return 0;
    }

    private static async Task CollectDiagnosticsAsync(
        Quasar.Diagnostics.DiagnosticCollector collector,
        CancellationToken token
    )
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await collector.CollectAsync(token);
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Diagnostic collection deferred ({e.GetType().Name}).");
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // The local Host's host.log takes the Host's, Gateway's and nodes' output for as long as the Host runs.
    private static async Task RotateOutputAsync(CancellationToken token)
    {
        var files = Quasar.Hosting.OutputLogRotation.StandardStreamFiles();
        while (files.Count > 0 && !token.IsCancellationRequested)
        {
            foreach ((string log, string live) in files)
            {
                try
                {
                    Quasar.Hosting.OutputLogRotation.RotateIfOver(
                        log,
                        Quasar.Hosting.OutputLogRotation.MaxBytes,
                        Quasar.Hosting.OutputLogRotation.Files,
                        live
                    );
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine(
                        $"Output log rotation deferred ({e.GetType().Name}: {e.Message})."
                    );
                }
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task PollAsync(
        HttpClient client,
        NodeActualizer actualizer,
        HostExecutorConfig config,
        HostContract.HostAttachmentSpec attachment,
        ExecutorSession session,
        CancellationToken cancellationToken
    )
    {
        string? token = Environment.GetEnvironmentVariable(attachment.TokenEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException(
                $"credential environment variable '{attachment.TokenEnvironmentVariable}' is not set"
            );

        await session.PollAsync(
            config,
            attachment,
            actualizer,
            async (request, ct) =>
                (
                    await SendAsync<Admin.ExecutorPollResult>(
                        client,
                        attachment,
                        token,
                        HttpMethod.Post,
                        Admin.ExecutorProtocol.HeartbeatRoute,
                        request,
                        ct
                    )
                ).Data,
            cancellationToken
        );
    }

    internal static async Task<Admin.AdminEnvelope<T>> SendAsync<T>(
        HttpClient client,
        HostContract.HostAttachmentSpec attachment,
        string token,
        HttpMethod method,
        string route,
        object? body,
        CancellationToken cancellationToken,
        string? idempotencyKey = null
    )
    {
        using var request = new HttpRequestMessage(
            method,
            attachment.GatewayUrl.TrimEnd('/') + route
        );
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body != null)
            request.Content = JsonContent.Create(body, options: JsonOptions);
        using HttpResponseMessage response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken
        );
        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        ValidateProtocol(response, json);
        if (!response.IsSuccessStatusCode)
        {
            Admin.AdminErrorEnvelope? error = JsonSerializer.Deserialize<Admin.AdminErrorEnvelope>(
                json,
                JsonOptions
            );
            throw new InvalidOperationException(
                error?.Error.Code ?? $"gateway_http_{(int)response.StatusCode}"
            );
        }
        Admin.AdminEnvelope<T>? envelope = JsonSerializer.Deserialize<Admin.AdminEnvelope<T>>(
            json,
            JsonOptions
        );
        return envelope
            ?? throw new InvalidOperationException("Gateway returned an empty contract envelope");
    }

    private static void ValidateProtocol(HttpResponseMessage response, string json)
    {
        if (
            !response.Headers.TryGetValues(
                "X-Cluster-Gateway-Protocol",
                out IEnumerable<string>? values
            ) || !values.SequenceEqual([Admin.AdminProtocol.Version.ToString()])
        )
            throw new InvalidOperationException("Gateway protocol header is incompatible");
        using JsonDocument document = JsonDocument.Parse(json);
        if (
            !document.RootElement.TryGetProperty("protocolVersion", out JsonElement version)
            || version.GetInt32() != Admin.AdminProtocol.Version
        )
            throw new InvalidOperationException("Gateway protocol envelope is incompatible");
    }

    internal static HostExecutorConfig Load(string path)
    {
        HostExecutorConfig config =
            JsonSerializer.Deserialize<HostExecutorConfig>(File.ReadAllText(path), JsonOptions)
            ?? throw new ArgumentException("Host executor config is empty");
        return Normalize(config, Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    private static HostExecutorConfig Normalize(HostExecutorConfig config, string configDirectory)
    {
        string executorId = config.ExecutorId?.Trim() ?? string.Empty;
        string hostId = config.HostId?.Trim() ?? string.Empty;
        if (executorId.Length == 0 || hostId.Length == 0)
            throw new ArgumentException("ExecutorId and HostId are required");
        if (config.PollIntervalSeconds is < 1 or > 15)
            throw new ArgumentException(
                "PollIntervalSeconds must be between 1 and 15 (executor leases last 60 seconds)"
            );
        if (config.MaxSnapshotFiles is < 1 or > DeploymentSnapshots.MaxManifestFilesLimit)
            throw new ArgumentException(
                $"MaxSnapshotFiles must be between 1 and {DeploymentSnapshots.MaxManifestFilesLimit}"
            );
        HostContract.HostAttachmentSpec[] attachments = config.Attachments ?? [];
        if (attachments.Length == 0 && config.Command is null)
            throw new ArgumentException("At least one cluster attachment is required");
        foreach (HostContract.HostAttachmentSpec attachment in attachments)
        {
            if (
                string.IsNullOrWhiteSpace(attachment.ClusterId)
                || string.IsNullOrWhiteSpace(attachment.TokenEnvironmentVariable)
                || !Uri.TryCreate(attachment.GatewayUrl, UriKind.Absolute, out Uri? gateway)
                || gateway.Scheme is not ("http" or "https")
            )
                throw new ArgumentException(
                    "Each attachment requires a cluster ID, HTTP(S) Gateway URL, and credential variable"
                );
            bool hasManifest = !string.IsNullOrWhiteSpace(attachment.BundleManifestPath);
            if (
                hasManifest != !string.IsNullOrWhiteSpace(attachment.BundleManifestSha256)
                || hasManifest != !string.IsNullOrWhiteSpace(attachment.RunRoot)
            )
                throw new ArgumentException(
                    "BundleManifestPath, BundleManifestSha256, and RunRoot must be configured together"
                );
        }
        if (
            attachments
                .Select(attachment => attachment.ClusterId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() != attachments.Length
        )
            throw new ArgumentException("Cluster attachment IDs must be unique");
        attachments = attachments
            .Select(attachment =>
                attachment with
                {
                    BundleManifestPath = ResolveOptionalPath(
                        configDirectory,
                        attachment.BundleManifestPath
                    ),
                    RunRoot = ResolveOptionalPath(configDirectory, attachment.RunRoot),
                }
            )
            .ToArray();
        string stateDirectory = string.IsNullOrWhiteSpace(config.StateDirectory)
            ? Path.Combine(configDirectory, "host-state")
            : ResolvePath(configDirectory, config.StateDirectory);
        HostCommandConfig? command = config.Command;
        if (command is not null)
        {
            string url = command.Url?.Trim().TrimEnd('/') ?? string.Empty;
            if (
                !Uri.TryCreate(url, UriKind.Absolute, out Uri? commandUri)
                || commandUri.Scheme != "http"
                || commandUri.AbsolutePath != "/"
                || commandUri.UserInfo.Length != 0
                || commandUri.Query.Length != 0
                || commandUri.Fragment.Length != 0
                || !IsLoopbackHost(commandUri.Host)
            )
                throw new ArgumentException("Host command URL must be an HTTP loopback origin");
            string tokenVariable = command.TokenEnvironmentVariable?.Trim() ?? string.Empty;
            if (tokenVariable.Length == 0)
                throw new ArgumentException(
                    "Host command credential environment variable is required"
                );
            _ = new Quasar.Networking.MachineEndpointPolicy(
                command.AllowedSources ?? Quasar.Networking.MachineEndpointPolicy.LoopbackSources,
                command.AllowedHosts ?? [commandUri.Authority]
            );
            command = command with { Url = url, TokenEnvironmentVariable = tokenVariable };
        }
        return config with
        {
            ExecutorId = executorId,
            HostId = hostId,
            StateDirectory = stateDirectory,
            DiagnosticsDirectory =
                ResolveOptionalPath(
                    configDirectory,
                    Environment.GetEnvironmentVariable("QUASAR_HOST_DIAGNOSTICS_DIRECTORY")
                        ?? config.DiagnosticsDirectory
                ) ?? "",
            Attachments = attachments,
            Command = command,
        };
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out IPAddress? address) && IPAddress.IsLoopback(address);

    private static string? ResolveOptionalPath(string directory, string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : ResolvePath(directory, path);

    private static string ResolvePath(string directory, string path) =>
        Path.GetFullPath(Path.IsPathFullyQualified(path) ? path : Path.Combine(directory, path));

    private static bool TryParse(string[] args, out string? path, out bool once)
    {
        path = null;
        once = false;
        if (args.Length < 3 || args[0] != "run")
            return false;
        for (int index = 1; index < args.Length; index++)
        {
            if (args[index] == "--config" && index + 1 < args.Length)
                path = args[++index];
            else if (args[index] == "--once")
                once = true;
            else
                return false;
        }
        return !string.IsNullOrWhiteSpace(path);
    }

    private static async Task<int> SelfTestAsync()
    {
        DeploymentSelfTest.Run();
        HostExecutorConfig config = Normalize(
            new HostExecutorConfig(
                "executor-a",
                "host-a",
                2,
                [
                    new HostContract.HostAttachmentSpec(
                        "demo",
                        "http://127.0.0.1:28016",
                        "DEMO_EXECUTOR_TOKEN"
                    ),
                ]
            ),
            Path.GetTempPath()
        );
        if (
            config.Attachments.Single().ClusterId != "demo"
            || !TryParse(
                ["run", "--config", "host.json", "--once"],
                out string? path,
                out bool once
            )
            || path != "host.json"
            || !once
        )
            throw new InvalidOperationException("self-test failed");

        var relocated = Normalize(
            config with
            {
                DiagnosticsDirectory = "large disk/logs",
            },
            Path.GetTempPath()
        );
        if (
            relocated.DiagnosticsDirectory
                != Path.GetFullPath(Path.Combine(Path.GetTempPath(), "large disk/logs"))
            || relocated.StateDirectory != config.StateDirectory
        )
            throw new InvalidOperationException(
                "diagnostic storage configuration self-test failed"
            );

        // SE-2035: the snapshot file cap is a setting within 1..2,000,000; unset keeps the default
        // (1,000,000 until SE-2054 is fixed).
        if (
            DeploymentSnapshots.MaxManifestFiles != 1_000_000
            || Normalize(
                config with
                {
                    MaxSnapshotFiles = 2_000_000,
                },
                Path.GetTempPath()
            ).MaxSnapshotFiles != 2_000_000
            || !Throws(() => Normalize(config with { MaxSnapshotFiles = 0 }, Path.GetTempPath()))
            || !Throws(() =>
                Normalize(config with { MaxSnapshotFiles = 2_000_001 }, Path.GetTempPath())
            )
        )
            throw new InvalidOperationException("snapshot file cap configuration self-test failed");

        string root = Path.Combine(
            Path.GetTempPath(),
            "quasar-host-selftest-" + Guid.NewGuid().ToString("N")
        );
        const string commandTokenVariable = "QUASAR_HOST_SELF_TEST_TOKEN";
        string? previousCommandToken = Environment.GetEnvironmentVariable(commandTokenVariable);
        int? childProcessId = null;
        int? gatewayProcessId = null;
        try
        {
            int commandPort;
            var commandProbe = new TcpListener(IPAddress.Loopback, 0);
            commandProbe.Start();
            commandPort = ((IPEndPoint)commandProbe.LocalEndpoint).Port;
            commandProbe.Stop();
            string commandToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Environment.SetEnvironmentVariable(commandTokenVariable, commandToken);
            string commandUrl = $"http://127.0.0.1:{commandPort}";
            HostExecutorConfig commandConfig = config with
            {
                StateDirectory = Path.Combine(root, "command-state"),
                Command = new HostCommandConfig(commandUrl, commandTokenVariable),
            };
            var attachmentStore = new AttachmentStore(
                commandConfig.StateDirectory,
                commandConfig.Attachments
            );
            var gatewayStore = new GatewaySpecStore(commandConfig.StateDirectory);
            var commandGatewayActualizer = new GatewayActualizer(
                commandConfig.StateDirectory,
                commandConfig.HostId
            );
            using (var commandShutdown = new CancellationTokenSource())
            using (
                var commandServer = new HostCommandServer(
                    commandConfig.Command,
                    commandConfig,
                    attachmentStore,
                    gatewayStore,
                    commandGatewayActualizer
                )
            )
            {
                commandServer.Start(commandShutdown.Token);
                using var commandClient = new HttpClient();
                commandClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                    "Bearer",
                    commandToken
                );
                using HttpResponseMessage status = await commandClient.GetAsync(
                    commandUrl + HostContract.HostProtocol.StatusRoute
                );
                if (
                    !status.IsSuccessStatusCode
                    || status.Headers.GetValues(HostContract.HostProtocol.HeaderName).Single()
                        != "1"
                )
                    throw new InvalidOperationException("self-test host command status failed");
                var updatedAttachment = new HostContract.HostAttachmentSpec(
                    "demo",
                    "http://127.0.0.1:29000",
                    "DEMO_EXECUTOR_TOKEN"
                );
                using HttpResponseMessage applied = await commandClient.PutAsJsonAsync(
                    commandUrl + HostContract.HostProtocol.AttachmentRoute("demo"),
                    updatedAttachment,
                    JsonOptions
                );
                if (
                    !applied.IsSuccessStatusCode
                    || attachmentStore.GetAll().Single().GatewayUrl != "http://127.0.0.1:29000"
                )
                    throw new InvalidOperationException("self-test host attachment apply failed");
                using HttpResponseMessage other = await commandClient.PutAsJsonAsync(
                    commandUrl + HostContract.HostProtocol.AttachmentRoute("deleted"),
                    updatedAttachment with
                    {
                        ClusterId = "deleted",
                    },
                    JsonOptions
                );
                string[] detach =
                [
                    "cluster",
                    "detach",
                    "--url",
                    commandUrl,
                    "--token-env",
                    commandTokenVariable,
                    "--cluster",
                ];
                if (
                    !other.IsSuccessStatusCode
                    || await HostCommandCli.TryRunAsync([.. detach, "demo"]) != 3
                    || await HostCommandCli.TryRunAsync([
                        .. detach,
                        "deleted",
                        "--sha256",
                        new string('0', 64),
                    ]) != 3
                    || await HostCommandCli.TryRunAsync([.. detach, "deleted"]) != 0
                    || !attachmentStore.GetAll().Select(a => a.ClusterId).SequenceEqual(["demo"])
                )
                    throw new InvalidOperationException("self-test host cluster detach failed");
                commandShutdown.Cancel();
            }

            string bundleRoot = Path.Combine(root, "bundle");
            string runRoot = Path.Combine(root, "runs");
            string stateRoot = Path.Combine(root, "state");
            Directory.CreateDirectory(bundleRoot);
            var files = new List<BundleFile>();
            foreach (string source in Directory.GetFiles(AppContext.BaseDirectory))
            {
                string name = Path.GetFileName(source);
                string target = Path.Combine(bundleRoot, name);
                File.Copy(source, target);
                files.Add(new BundleFile(name, ComputeSha256(target)));
            }
            string executable = OperatingSystem.IsWindows() ? "Quasar.Host.exe" : "Quasar.Host";
            string copiedExecutable = Path.Combine(bundleRoot, executable);
            if (!File.Exists(copiedExecutable))
                throw new InvalidOperationException("self-test app host is unavailable");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    copiedExecutable,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );

            int reservedPort;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            reservedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var manifest = new BundleManifest(
                1,
                "self-test",
                files.ToArray(),
                [
                    new NodeSpawnSpec(
                        "slot-a",
                        Admin.NodeRole.Regular,
                        "node-a",
                        executable,
                        string.Empty,
                        ["--self-test-child"],
                        [],
                        [reservedPort],
                        30
                    ),
                ],
                new GatewaySpawnSpec(executable, string.Empty, ["--self-test-child"], [])
            );
            string manifestPath = Path.Combine(bundleRoot, "manifest.json");
            File.WriteAllBytes(
                manifestPath,
                JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions)
            );
            var gatewaySpec = new HostContract.GatewaySpec(
                "demo",
                HostContract.GatewayGoal.On,
                manifestPath,
                ComputeSha256(manifestPath),
                "config-self-test",
                [reservedPort],
                Path.Combine(root, "gateway-run")
            );
            // A Gateway that cannot start is not respawned on every pass; a new start generation retries at once.
            var failingGateway = new GatewayActualizer(
                Path.Combine(root, "backoff-state"),
                "host-a"
            );
            var brokenSpec = gatewaySpec with
            {
                BundleManifestSha256 = new string('0', 64),
                RunRoot = Path.Combine(root, "backoff-run"),
                StartGeneration = Guid.NewGuid(),
            };
            HostContract.GatewayStatus firstFailure = await failingGateway.ReconcileAsync(
                brokenSpec,
                CancellationToken.None
            );
            HostContract.GatewayStatus delayed = await failingGateway.ReconcileAsync(
                brokenSpec,
                CancellationToken.None
            );
            HostContract.GatewayStatus retried = await failingGateway.ReconcileAsync(
                brokenSpec with
                {
                    StartGeneration = Guid.NewGuid(),
                },
                CancellationToken.None
            );
            if (
                firstFailure.Observed != HostContract.GatewayObservedState.Failed
                || firstFailure.Failure!.Contains("respawn_in_seconds")
                || !delayed.Failure!.Contains("respawn_in_seconds")
                || retried.Failure!.Contains("respawn_in_seconds")
                || GatewayActualizer.RespawnDelay(1) != 5000
                || GatewayActualizer.RespawnDelay(2) != 10000
                || GatewayActualizer.RespawnDelay(40) != 300000
            )
                throw new InvalidOperationException("self-test Gateway respawn backoff failed");
            var persistedGateways = new GatewaySpecStore(stateRoot);
            gatewaySpec = persistedGateways.Apply(gatewaySpec);
            HostContract.GatewayStatus gatewayRunning = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(gatewaySpec, CancellationToken.None);
            gatewayProcessId = gatewayRunning.ProcessId;
            HostContract.GatewayStatus gatewayReadopted = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(gatewaySpec, CancellationToken.None);
            HostContract.GatewayStatus gatewayMismatch = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(
                gatewaySpec with
                {
                    ConfigRevision = "config-other",
                },
                CancellationToken.None
            );
            if (
                gatewayRunning.Observed != HostContract.GatewayObservedState.Running
                || gatewayProcessId is null
                || gatewayReadopted.ProcessId != gatewayProcessId
                || gatewayMismatch.Observed != HostContract.GatewayObservedState.Failed
                || Process.GetProcessById(gatewayProcessId.Value).HasExited
                || new GatewaySpecStore(stateRoot).GetAll().Single().ConfigRevision
                    != "config-self-test"
            )
                throw new InvalidOperationException("self-test Gateway start/re-adoption failed");
            var stopFence = new HostContract.GatewayStopFence(
                gatewayRunning.ProcessId!.Value,
                gatewayRunning.LaunchedAt!.Value
            );
            var offGuard = new GatewayActualizer(stateRoot, "host-a");
            offGuard.RefuseOffOverLiveProcess(gatewaySpec);
            offGuard.RefuseOffOverLiveProcess(
                gatewaySpec with
                {
                    Goal = HostContract.GatewayGoal.Off,
                    StopFence = stopFence,
                }
            );
            foreach (
                HostContract.GatewayStopFence? refused in new HostContract.GatewayStopFence?[]
                {
                    null,
                    stopFence with
                    {
                        ProcessId = stopFence.ProcessId + 1,
                    },
                }
            )
            {
                bool refusedOff = false;
                try
                {
                    offGuard.RefuseOffOverLiveProcess(
                        gatewaySpec with
                        {
                            Goal = HostContract.GatewayGoal.Off,
                            StopFence = refused,
                        }
                    );
                }
                catch (InvalidOperationException)
                {
                    refusedOff = true;
                }
                if (!refusedOff)
                    throw new InvalidOperationException(
                        "self-test Off goal over a live Gateway was not refused"
                    );
            }
            HostContract.GatewayStatus wrongStop = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(
                gatewaySpec with
                {
                    Goal = HostContract.GatewayGoal.Off,
                    StopFence = stopFence,
                    ConfigRevision = "other",
                },
                CancellationToken.None
            );
            HostContract.GatewayStatus staleStop = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(
                gatewaySpec with
                {
                    Goal = HostContract.GatewayGoal.Off,
                    StopFence = stopFence with { LaunchedAt = stopFence.LaunchedAt.AddSeconds(-1) },
                },
                CancellationToken.None
            );
            HostContract.GatewayStatus unfencedStop = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(
                gatewaySpec with
                {
                    Goal = HostContract.GatewayGoal.Off,
                },
                CancellationToken.None
            );
            string gatewayRecordPath = Directory
                .GetFiles(Path.Combine(stateRoot, "gateway-launch-records"), "*.json")
                .Single();
            byte[] gatewayRecordBytes = File.ReadAllBytes(gatewayRecordPath);
            var gatewayRecord = JsonSerializer.Deserialize<GatewayLaunchRecord>(
                gatewayRecordBytes,
                JsonOptions
            )!;
            File.WriteAllBytes(
                gatewayRecordPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    gatewayRecord with
                    {
                        ExecutableSha256 = new string('0', 64),
                    },
                    JsonOptions
                )
            );
            HostContract.GatewayStatus tamperedStop = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(
                gatewaySpec with
                {
                    Goal = HostContract.GatewayGoal.Off,
                    StopFence = stopFence,
                },
                CancellationToken.None
            );
            File.WriteAllBytes(gatewayRecordPath, gatewayRecordBytes);
            if (
                wrongStop.Failure != "running_spec_mismatch"
                || staleStop.Failure != "gateway_stop_fence_mismatch"
                || unfencedStop.Failure != "gateway_stop_fence_mismatch"
                || tamperedStop.Observed != HostContract.GatewayObservedState.UnmanagedConflict
                || Process.GetProcessById(gatewayProcessId!.Value).HasExited
            )
                throw new InvalidOperationException(
                    "self-test Gateway stop identity fencing failed"
                );
            HostContract.GatewayStatus gatewayStopped = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(
                gatewaySpec with
                {
                    Goal = HostContract.GatewayGoal.Off,
                    StopFence = stopFence,
                },
                CancellationToken.None
            );
            if (
                gatewayStopped.Observed != HostContract.GatewayObservedState.Missing
                || gatewayStopped.ProcessId is not null
                || gatewayStopped.LaunchedAt is not null
                || gatewayStopped.CompletedStopFence != stopFence
            )
                throw new InvalidOperationException("self-test exact Gateway stop failed");
            gatewayProcessId = null;
            File.WriteAllBytes(
                gatewayRecordPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    gatewayRecord with
                    {
                        ProcessId = null,
                        ProcessStartedAt = null,
                        Status = GatewayLaunchStatus.Launching,
                    },
                    JsonOptions
                )
            );
            HostContract.GatewayStatus uncertainStop = await new GatewayActualizer(
                stateRoot,
                "host-a"
            ).ReconcileAsync(
                gatewaySpec with
                {
                    Goal = HostContract.GatewayGoal.Off,
                    StopFence = stopFence,
                },
                CancellationToken.None
            );
            if (uncertainStop.Observed != HostContract.GatewayObservedState.UnmanagedConflict)
                throw new InvalidOperationException(
                    "self-test uncommitted Gateway launch was treated as stopped"
                );

            // A Gateway that exits reports its exit code and last output lines, also while its respawn waits.
            string exitingManifestPath = Path.Combine(bundleRoot, "exiting-manifest.json");
            File.WriteAllBytes(
                exitingManifestPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    manifest with
                    {
                        Gateway = manifest.Gateway! with
                        {
                            Arguments = ["--self-test-exiting-child"],
                        },
                    },
                    JsonOptions
                )
            );
            var exitingSpec = gatewaySpec with
            {
                ClusterId = "exiting",
                BundleManifestPath = exitingManifestPath,
                BundleManifestSha256 = ComputeSha256(exitingManifestPath),
                Ports = [],
                RunRoot = Path.Combine(root, "exiting-run"),
                StartGeneration = Guid.NewGuid(),
            };
            var exitingGateway = new GatewayActualizer(
                Path.Combine(root, "exiting-state"),
                "host-a"
            );
            // Under load the bundle preparation can outlast its wait (Missing) and the child its start (Running),
            // so wait for the exit itself rather than a fixed window.
            HostContract.GatewayStatus exited = await exitingGateway.ReconcileAsync(
                exitingSpec,
                CancellationToken.None
            );
            var exitDeadline = Stopwatch.StartNew();
            while (
                exited.Observed != HostContract.GatewayObservedState.Failed
                && exitDeadline.Elapsed < TimeSpan.FromSeconds(60)
            )
            {
                await Task.Delay(100);
                exited = await exitingGateway.ReconcileAsync(exitingSpec, CancellationToken.None);
            }
            HostContract.GatewayStatus respawnWait = await exitingGateway.ReconcileAsync(
                exitingSpec,
                CancellationToken.None
            );
            if (exited.LaunchAttempts != 1 || respawnWait.LaunchAttempts != 1)
                throw new InvalidOperationException(
                    "self-test Gateway launch attempts were not reported: "
                        + $"{exited.Observed} {exited.LaunchAttempts?.ToString() ?? "-"}, "
                        + $"{respawnWait.Observed} {respawnWait.LaunchAttempts?.ToString() ?? "-"} ({respawnWait.Failure})"
                );
            string[] lastLines = exited.Output ?? [];
            if (
                exited.Observed != HostContract.GatewayObservedState.Failed
                || exited.Failure != "process_exited:exit_code=3"
                || lastLines.Length != ProcessOutputTail.MaxLines
                || lastLines[0] != "line 7"
                || lastLines[^2] != "line 25"
                || lastLines[^1]
                    != "fatal "
                        + new string('x', ProcessOutputTail.MaxLineLength - "fatal ".Length)
                        + "…"
                || respawnWait.Output?.SequenceEqual(lastLines) != true
            )
                throw new InvalidOperationException(
                    "self-test Gateway exit output was not reported: "
                        + exited.Failure
                        + " | "
                        + string.Join(" | ", lastLines)
                );

            var attachment = new HostContract.HostAttachmentSpec(
                "demo",
                "http://127.0.0.1:28016",
                "DEMO_EXECUTOR_TOKEN",
                manifestPath,
                ComputeSha256(manifestPath),
                runRoot
            );
            var wanted = new Admin.NodePlan(
                "slot-a",
                "host-a",
                Admin.NodeRole.Regular,
                Admin.NodeGoal.Wanted,
                Admin.NodeObservation.Missing,
                null,
                Admin.IncumbentAction.None,
                null,
                0,
                null,
                null,
                null,
                null,
                0,
                false,
                true
            );

            // The first reconcile of a kill that keeps evidence only starts the capture; the kill follows when it ends.
            static async Task<NodeExecutionObservation> AfterCapture(
                NodeActualizer actualizer,
                HostContract.HostAttachmentSpec attachment,
                Admin.NodePlan plan
            )
            {
                NodeExecutionObservation observation = (
                    await actualizer.ReconcileAsync(attachment, [plan], CancellationToken.None)
                ).Single();
                for (
                    int poll = 0;
                    poll < 300 && observation.State == Admin.NodeObservation.Spawning;
                    poll++
                )
                {
                    await Task.Delay(100);
                    observation = (
                        await actualizer.ReconcileAsync(attachment, [plan], CancellationToken.None)
                    ).Single();
                }
                return observation;
            }

            var actualizer = new NodeActualizer(stateRoot, "host-a");
            NodeExecutionObservation spawning = (
                await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
            ).Single();
            if (spawning.State != Admin.NodeObservation.Spawning)
                throw new InvalidOperationException("self-test spawn failed: " + spawning.Failure);

            string recordPath = Directory
                .GetFiles(Path.Combine(stateRoot, "launch-records"), "*.json")
                .Single();
            LaunchRecord record =
                JsonSerializer.Deserialize<LaunchRecord>(File.ReadAllText(recordPath), JsonOptions)
                ?? throw new InvalidOperationException("self-test launch record is empty");
            childProcessId = record.ProcessId;

            // The ready timeout runs on the uptime clock: a wall-clock step does not kill a loading node,
            // and the startup deadline still holds when the wall clock is stepped back.
            if (record.LaunchedAtUptimeMs is null)
                throw new InvalidOperationException("self-test launch record has no uptime stamp");
            File.WriteAllBytes(
                recordPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    record with
                    {
                        LaunchedAt = record.LaunchedAt.AddDays(-1),
                    },
                    JsonOptions
                )
            );
            NodeExecutionObservation stillLoading = (
                await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
            ).Single();
            // SE-2155: a parked standby World Authority (its receipt has no incarnation) is kept past its startup
            // deadline, and once promoted its deadline counts from the promotion, not from its launch.
            string receiptPath = Path.Combine(
                Directory.GetDirectories(runRoot).Single(),
                ".quasar-node-ready.json"
            );
            var parked = new ReadyReceipt(
                1,
                "demo",
                "slot-a",
                record.AttemptKey,
                "node-a",
                0,
                "127.0.0.1:30000",
                record.ProcessId!.Value,
                record.BundleRevision,
                Ready: false,
                Standby: true
            );
            File.WriteAllBytes(
                recordPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    record with
                    {
                        LaunchedAtUptimeMs = record.LaunchedAtUptimeMs - 31_000,
                    },
                    JsonOptions
                )
            );
            foreach (ReadyReceipt published in new[] { parked, parked with { Standby = false, Epoch = 7 } })
            {
                File.WriteAllBytes(receiptPath, JsonSerializer.SerializeToUtf8Bytes(published, JsonOptions));
                NodeExecutionObservation standbyObservation = (
                    await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
                ).Single();
                if (
                    standbyObservation.State != Admin.NodeObservation.Spawning
                    || !Process.GetProcesses().Any(process => process.Id == record.ProcessId)
                )
                    throw new InvalidOperationException(
                        $"self-test standby was not kept ({(published.Standby ? "parked" : "promoted")}): "
                            + $"{standbyObservation.State} {standbyObservation.Failure}"
                    );
            }
            File.Delete(receiptPath);
            // A missed deadline starts the hang evidence capture first, which writes its file after a CPU sample.
            await Task.Delay(HungNodeEvidence.CpuSample + TimeSpan.FromSeconds(1));
            if (HungNodeEvidence.Captured(record.DiagnosticDirectory!))
                throw new InvalidOperationException("self-test standby was taken for a node past its startup deadline");
            File.WriteAllBytes(
                recordPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    record with
                    {
                        LaunchedAt = record.LaunchedAt.AddDays(1),
                        LaunchedAtUptimeMs = record.LaunchedAtUptimeMs - 31_000,
                    },
                    JsonOptions
                )
            );
            NodeExecutionObservation timedOut = await AfterCapture(actualizer, attachment, wanted);
            if (
                stillLoading.State != Admin.NodeObservation.Spawning
                || timedOut.State != Admin.NodeObservation.Failed
                || timedOut.Failure != "ready_timeout"
                || !HungNodeEvidence.Captured(record.DiagnosticDirectory!)
                || Process.GetProcesses().Any(process => process.Id == record.ProcessId)
            )
                throw new InvalidOperationException(
                    $"self-test ready timeout failed: {stillLoading.State}, {timedOut.State} {timedOut.Failure}"
                );
            childProcessId = null;
            spawning = (
                await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
            ).Single();
            if (spawning.State != Admin.NodeObservation.Spawning)
                throw new InvalidOperationException(
                    "self-test respawn after ready timeout failed: " + spawning.Failure
                );
            record = JsonSerializer.Deserialize<LaunchRecord>(
                File.ReadAllText(recordPath),
                JsonOptions
            )!;
            childProcessId = record.ProcessId;
            string slotDirectory = Directory.GetDirectories(runRoot).Single();
            var receipt = new ReadyReceipt(
                1,
                "demo",
                "slot-a",
                record.AttemptKey,
                "node-a",
                7,
                "127.0.0.1:30000",
                record.ProcessId!.Value,
                record.BundleRevision
            );
            File.WriteAllBytes(
                Path.Combine(slotDirectory, ".quasar-node-ready.json"),
                JsonSerializer.SerializeToUtf8Bytes(receipt, JsonOptions)
            );

            actualizer = new NodeActualizer(stateRoot, "host-a");
            NodeExecutionObservation ready = (
                await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
            ).Single();
            if (ready.State != Admin.NodeObservation.Ready || ready.Node != "node-a")
                throw new InvalidOperationException("self-test re-adoption failed");

            Admin.NodePlan kill = wanted with
            {
                Observed = Admin.NodeObservation.Ready,
                ObservedNode = "node-a",
                IncumbentAction = Admin.IncumbentAction.Kill,
                IncumbentNode = "node-a",
                IncumbentEpoch = 7,
                SpawnAllowed = false,
            };
            NodeExecutionObservation gone = (
                await actualizer.ReconcileAsync(attachment, [kill], CancellationToken.None)
            ).Single();
            if (gone.State != Admin.NodeObservation.Gone)
                throw new InvalidOperationException("self-test exact kill failed");
            if (HungNodeEvidence.Captured(record.DiagnosticDirectory!))
                throw new InvalidOperationException(
                    "self-test kill of a healthy node collected evidence"
                );
            childProcessId = null;

            // A node that exits 0 after a drain or dies with a reboot is Gone; any other exit is a failure.
            DateTimeOffset bootedAt =
                DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            foreach (
                (int? exitCode, bool rebooted, string? failure) in new (int?, bool, string?)[]
                {
                    (0, false, null),
                    (3, false, "process_exited:3"),
                    (null, false, "process_exited"),
                    (null, true, null),
                }
            )
            {
                NodeExecutionObservation respawned = (
                    await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
                ).Single();
                record = JsonSerializer.Deserialize<LaunchRecord>(
                    File.ReadAllText(recordPath),
                    JsonOptions
                )!;
                childProcessId = record.ProcessId;
                if (respawned.State != Admin.NodeObservation.Spawning)
                    throw new InvalidOperationException(
                        "self-test respawn failed: " + respawned.Failure
                    );
                File.WriteAllBytes(
                    Path.Combine(slotDirectory, ".quasar-node-ready.json"),
                    JsonSerializer.SerializeToUtf8Bytes(
                        receipt with
                        {
                            AttemptKey = record.AttemptKey,
                            ProcessId = record.ProcessId!.Value,
                            ExitCode = exitCode,
                        },
                        JsonOptions
                    )
                );
                if (rebooted)
                    File.WriteAllBytes(
                        recordPath,
                        JsonSerializer.SerializeToUtf8Bytes(
                            record with
                            {
                                ProcessIdentity = "another-boot/1",
                                LaunchedAt = bootedAt.AddMinutes(-1),
                            },
                            JsonOptions
                        )
                    );
                using (Process child = Process.GetProcessById(record.ProcessId!.Value))
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
                childProcessId = null;
                NodeExecutionObservation observed = (
                    await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
                ).Single();
                if (
                    observed.State
                        != (
                            failure is null
                                ? Admin.NodeObservation.Gone
                                : Admin.NodeObservation.Failed
                        )
                    || observed.Failure != failure
                    || observed.Node != "node-a"
                )
                    throw new InvalidOperationException(
                        $"self-test exit {exitCode} (rebooted: {rebooted}) reported {observed.State} {observed.Failure}"
                    );
            }

            // An unfenced slot Kill (emergency shutdown) stops a Ready node; an incumbent Kill naming
            // another incarnation still does not.
            NodeExecutionObservation emergencySpawn = (
                await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
            ).Single();
            record = JsonSerializer.Deserialize<LaunchRecord>(
                File.ReadAllText(recordPath),
                JsonOptions
            )!;
            childProcessId = record.ProcessId;
            File.WriteAllBytes(
                Path.Combine(slotDirectory, ".quasar-node-ready.json"),
                JsonSerializer.SerializeToUtf8Bytes(
                    receipt with
                    {
                        AttemptKey = record.AttemptKey,
                        ProcessId = record.ProcessId!.Value,
                    },
                    JsonOptions
                )
            );
            NodeExecutionObservation emergencyReady = (
                await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
            ).Single();
            NodeExecutionObservation staleKill = (
                await actualizer.ReconcileAsync(
                    attachment,
                    [kill with { Goal = Admin.NodeGoal.Kill, IncumbentEpoch = 6 }],
                    CancellationToken.None
                )
            ).Single();
            NodeExecutionObservation emergencyKill = (
                await actualizer.ReconcileAsync(
                    attachment,
                    [wanted with { Goal = Admin.NodeGoal.Kill, SpawnAllowed = false }],
                    CancellationToken.None
                )
            ).Single();
            if (
                emergencySpawn.State != Admin.NodeObservation.Spawning
                || emergencyReady.State != Admin.NodeObservation.Ready
                || staleKill.Failure != "kill_authority_mismatch"
                || emergencyKill.State != Admin.NodeObservation.Gone
                || emergencyKill.Node != "node-a"
                || Process.GetProcesses().Any(process => process.Id == record.ProcessId)
            )
                throw new InvalidOperationException(
                    $"self-test slot kill failed: {emergencySpawn.State}, {emergencyReady.State}, "
                        + $"{staleKill.Failure}, {emergencyKill.State} {emergencyKill.Failure}"
                );
            childProcessId = null;

            // The Registry's kill of a node it declared dead lets the running process be looked at first.
            await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None);
            record = JsonSerializer.Deserialize<LaunchRecord>(
                File.ReadAllText(recordPath),
                JsonOptions
            )!;
            childProcessId = record.ProcessId;
            File.WriteAllBytes(
                Path.Combine(slotDirectory, ".quasar-node-ready.json"),
                JsonSerializer.SerializeToUtf8Bytes(
                    receipt with
                    {
                        AttemptKey = record.AttemptKey,
                        ProcessId = record.ProcessId!.Value,
                    },
                    JsonOptions
                )
            );
            await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None);
            Admin.NodePlan deadNodeKill = kill with { LastFailure = "node_dead:node-a" };
            NodeExecutionObservation capturing = (
                await actualizer.ReconcileAsync(attachment, [deadNodeKill], CancellationToken.None)
            ).Single();
            bool aliveWhileCapturing = Process
                .GetProcesses()
                .Any(process => process.Id == record.ProcessId);
            NodeExecutionObservation deadNodeGone = await AfterCapture(
                actualizer,
                attachment,
                deadNodeKill
            );
            if (
                capturing.State != Admin.NodeObservation.Spawning
                || !aliveWhileCapturing
                || deadNodeGone.State != Admin.NodeObservation.Gone
                || deadNodeGone.Node != "node-a"
                || !HungNodeEvidence.Captured(record.DiagnosticDirectory!)
                || OperatingSystem.IsLinux()
                    && !File.ReadAllText(
                            Path.Combine(
                                record.DiagnosticDirectory!,
                                Quasar.Diagnostics.DiagnosticCollector.HangEvidenceFile
                            )
                        )
                        .Contains("state=", StringComparison.Ordinal)
                || Process.GetProcesses().Any(process => process.Id == record.ProcessId)
            )
                throw new InvalidOperationException(
                    $"self-test kill of a hung node failed: {capturing.State}, {aliveWhileCapturing}, {deadNodeGone.State} {deadNodeGone.Failure}"
                );
            childProcessId = null;

            // SE-2095: a roll candidate staged next to the active bundle. A slot whose plan names the candidate's
            // revision spawns from it; its live process is not a mismatch while the plan names the active revision
            // (an incumbent the roll drains); a revision staged nowhere fails the spawn.
            string candidatePath = Path.Combine(bundleRoot, "candidate.json");
            File.WriteAllBytes(
                candidatePath,
                JsonSerializer.SerializeToUtf8Bytes(manifest with { Revision = "self-test-candidate" }, JsonOptions)
            );
            HostContract.HostAttachmentSpec rolling = AttachmentStore.Validate(attachment with
            {
                CandidateBundleManifestPath = candidatePath,
                CandidateBundleManifestSha256 = ComputeSha256(candidatePath),
            });
            Admin.NodePlan onCandidate = wanted with { Revision = "self-test-candidate" };
            NodeExecutionObservation candidateSpawn = (
                await actualizer.ReconcileAsync(rolling, [onCandidate], CancellationToken.None)
            ).Single();
            record = JsonSerializer.Deserialize<LaunchRecord>(File.ReadAllText(recordPath), JsonOptions)!;
            childProcessId = record.ProcessId;
            NodeExecutionObservation incumbent = (
                await actualizer.ReconcileAsync(rolling, [wanted], CancellationToken.None)
            ).Single();
            if (
                candidateSpawn.State != Admin.NodeObservation.Spawning
                || record.BundleRevision != "self-test-candidate"
                || record.BundleManifestSha256 != rolling.CandidateBundleManifestSha256
                || incumbent.State != Admin.NodeObservation.Spawning
                || !actualizer.RunsBundle("demo", rolling.CandidateBundleManifestSha256!)
                || actualizer.RunsBundle("demo", attachment.BundleManifestSha256!)
            )
                throw new InvalidOperationException(
                    $"self-test roll candidate spawn failed: {candidateSpawn.State} {candidateSpawn.Failure}, "
                        + $"{record.BundleRevision}, incumbent {incumbent.State} {incumbent.Failure}"
                );
            NodeExecutionObservation candidateGone = (
                await actualizer.ReconcileAsync(
                    rolling,
                    [wanted with { Goal = Admin.NodeGoal.Kill, SpawnAllowed = false }],
                    CancellationToken.None
                )
            ).Single();
            childProcessId = null;
            NodeExecutionObservation unstaged = (
                await actualizer.ReconcileAsync(
                    rolling,
                    [wanted with { Revision = "self-test-elsewhere" }],
                    CancellationToken.None
                )
            ).Single();
            if (
                candidateGone.State != Admin.NodeObservation.Gone
                || unstaged.State != Admin.NodeObservation.Failed
                || unstaged.Failure != "unstaged_revision:self-test-elsewhere"
            )
                throw new InvalidOperationException(
                    $"self-test roll candidate kill or unstaged revision failed: {candidateGone.State} "
                        + $"{candidateGone.Failure}, {unstaged.State} {unstaged.Failure}"
                );

            using var conflict = new TcpListener(IPAddress.Loopback, reservedPort);
            conflict.Start();
            NodeExecutionObservation blocked = (
                await actualizer.ReconcileAsync(attachment, [wanted], CancellationToken.None)
            ).Single();
            if (
                blocked.State != Admin.NodeObservation.Failed
                || !blocked.Failure!.StartsWith("unmanaged_conflict:", StringComparison.Ordinal)
            )
                throw new InvalidOperationException("self-test port conflict was not fail-closed");

            if (!OperatingSystem.IsWindows())
            {
                const string linkedExecutable = "linked-host";
                File.CreateSymbolicLink(Path.Combine(bundleRoot, linkedExecutable), executable);
                var linkedManifest = manifest with
                {
                    Revision = "self-test-linked",
                    Files =
                    [
                        .. files,
                        new BundleFile(linkedExecutable, ComputeSha256(copiedExecutable)),
                    ],
                    Nodes =
                    [
                        new NodeSpawnSpec(
                            "slot-a",
                            Admin.NodeRole.Regular,
                            "node-a",
                            linkedExecutable,
                            string.Empty,
                            ["--self-test-child"],
                            [],
                            [reservedPort],
                            30
                        ),
                    ],
                };
                File.WriteAllBytes(
                    manifestPath,
                    JsonSerializer.SerializeToUtf8Bytes(linkedManifest, JsonOptions)
                );
                HostContract.HostAttachmentSpec linkedAttachment = attachment with
                {
                    BundleManifestSha256 = ComputeSha256(manifestPath),
                };
                NodeExecutionObservation linked = (
                    await actualizer.ReconcileAsync(
                        linkedAttachment,
                        [wanted],
                        CancellationToken.None
                    )
                ).Single();
                if (
                    linked.State != Admin.NodeObservation.Failed
                    || !linked.Failure!.Contains("symbolic links", StringComparison.Ordinal)
                )
                    throw new InvalidOperationException(
                        "self-test bundle symlink was not rejected"
                    );
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(commandTokenVariable, previousCommandToken);
            if (childProcessId is int pid)
            {
                try
                {
                    using Process process = Process.GetProcessById(pid);
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
                catch (ArgumentException) { }
            }
            if (gatewayProcessId is int gatewayPid)
            {
                try
                {
                    using Process process = Process.GetProcessById(gatewayPid);
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
                catch (ArgumentException) { }
            }
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        Console.Error.WriteLine("self-test ok");
        return 0;
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static string ComputeSha256(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }
}

internal sealed record HostExecutorConfig(
    string ExecutorId,
    string HostId,
    int PollIntervalSeconds,
    HostContract.HostAttachmentSpec[] Attachments,
    string StateDirectory = "",
    HostCommandConfig? Command = null,
    HostConnectionConfig? Connection = null,
    string DiagnosticsDirectory = "",
    int? MaxSnapshotFiles = null
);

internal sealed record HostCommandConfig(
    string Url,
    string TokenEnvironmentVariable,
    string[]? AllowedSources = null,
    string[]? AllowedHosts = null
);
