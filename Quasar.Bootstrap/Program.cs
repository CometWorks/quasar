using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Magnetar.Protocol.Discovery;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quasar.Networking;
using Quasar.Updates;

namespace Quasar.Bootstrap;

internal static class Program
{
    private const string EnsureRunningCommand = "ensure-running";
    private const string ServeCommand = "serve";
    private const string ActivateReleaseCommand = "activate-release";
    private const string RollbackCommand = "rollback";
    private const string ClusterCommand = "cluster";
    private const string SpawnMutexName = "Quasar.Bootstrap";
    // Local worker discovery must bypass outbound proxy settings.
    private static readonly HttpClient HealthHttpClient = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(2),
    };

    public static async Task<int> Main(string[] args)
    {
        BootstrapInstallDirectoryDefaults.ApplyInstallRootDefault();

        var quiet = args.Any(static arg => string.Equals(arg, "--quiet", StringComparison.OrdinalIgnoreCase));
        var openBrowser = args.Any(static arg => string.Equals(arg, "--open-browser", StringComparison.OrdinalIgnoreCase));
        var force = args.Any(static arg => string.Equals(arg, "--force", StringComparison.OrdinalIgnoreCase));
        var service = args.Any(static arg => string.Equals(arg, "--service", StringComparison.OrdinalIgnoreCase));
        var headless = args.Any(static arg => string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase))
                       || bool.TryParse(Environment.GetEnvironmentVariable("QUASAR_HEADLESS"), out var environmentHeadless)
                       && environmentHeadless;
        var explicitForeground = args.Any(static arg =>
            string.Equals(arg, "--foreground", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--console", StringComparison.OrdinalIgnoreCase));
        var command = (args.FirstOrDefault(arg => !arg.StartsWith("-", StringComparison.Ordinal)) ?? EnsureRunningCommand).ToLowerInvariant();
        if (args.Any(static arg => string.Equals(arg, "--rollback", StringComparison.OrdinalIgnoreCase)))
        {
            if (command is not (EnsureRunningCommand or RollbackCommand))
                return InvalidUsage(quiet, "--rollback");
            command = RollbackCommand;
        }
        if (IsHelpRequest(command, args))
        {
            WriteUsage(Console.Out);
            return 0;
        }

        // When started from a real terminal we keep the bootstrap and worker in the
        // foreground so the user sees live logs in the console they invoked us from.
        // Detached spawn is still used for non-interactive launches (services, scripts).
        var foreground = !quiet && (explicitForeground || IsAttachedToInteractiveConsole());

        return command.ToLowerInvariant() switch
        {
            EnsureRunningCommand or ServeCommand or RollbackCommand when FindInvalidLauncherArgument(args) is { } invalid =>
                InvalidUsage(quiet, invalid),
            EnsureRunningCommand => await EnsureRunningAsync(quiet, openBrowser, force, foreground, headless),
            ServeCommand => await ServeAsync(quiet, foreground, service, headless),
            ActivateReleaseCommand => await ActivateReleaseAsync(args, quiet, headless),
            RollbackCommand => await RollbackAsync(quiet, openBrowser, foreground, headless),
            ClusterCommand => await ClusterCli.RunAsync(args),
            "update" => await UpdateCli.RunAsync(args),
            _ => InvalidUsage(quiet),
        };
    }

    private static bool IsAttachedToInteractiveConsole()
    {
        try
        {
            return !Console.IsOutputRedirected && Environment.UserInteractive;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<int> EnsureRunningAsync(bool quiet, bool openBrowser = false, bool force = false,
        bool foreground = false, bool headless = false)
    {
        var existing = await TryGetHealthyServiceUriAsync().ConfigureAwait(false);
        if (existing is not null)
        {
            if (!force)
                return Complete(existing, quiet, openBrowser, headless);

            if (!quiet)
            {
                Console.Error.WriteLine("Warning: a Quasar server is already running.");
                Console.Error.WriteLine("Terminating existing server before relaunch (--force).");
            }

            await KillExistingServerAsync().ConfigureAwait(false);
        }

        using var spawnMutex = new Mutex(false, SpawnMutexName);
        try
        {
            spawnMutex.WaitOne(TimeSpan.FromSeconds(10));
        }
        catch
        {
            //
        }

        existing = await TryGetHealthyServiceUriAsync().ConfigureAwait(false);
        if (existing is not null)
        {
            if (!force)
                return Complete(existing, quiet, openBrowser, headless);

            // Another server surfaced during the mutex wait; kill it too.
            await KillExistingServerAsync().ConfigureAwait(false);
        }

        // If the port is already bound but no healthy Quasar responded, something else owns it.
        // Fail fast rather than spawning a process that will silently exit due to EADDRINUSE.
        if (!force)
        {
            var bootstrapOptions = BootstrapOptions.Create();
            if (IsPortInUse(bootstrapOptions.Port, bootstrapOptions.AdvertisedHost))
            {
                if (!quiet)
                    Console.Error.WriteLine($"Error: port {bootstrapOptions.Port} is already bound by another process and no healthy Quasar server was detected. Use --force to terminate the existing process and restart.");
                return 5;
            }
        }

        if (foreground)
        {
            if (openBrowser && !headless && HasGraphicalSession())
            {
                _ = Task.Run(async () =>
                {
                    var baseUrl = $"http://127.0.0.1:{BootstrapOptions.Create().Port}";
                    for (var attempt = 0; attempt < 60; attempt++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        if (await TryGetHealthyServiceUriAsync().ConfigureAwait(false) is { } ready)
                        {
                            TryOpenBrowser(ready);
                            return;
                        }
                    }
                    TryOpenBrowser(new Uri(baseUrl));
                });
            }

            return await ServeAsync(quiet, foreground: true, headless: headless).ConfigureAwait(false);
        }

        if (!TryBuildBootstrapLaunchSpec(headless, out var fileName, out var arguments, out var workingDirectory))
        {
            if (!quiet)
                Console.Error.WriteLine("Quasar.Bootstrap could not locate its launcher entrypoint.");

            return 3;
        }

        // The launcher retries a failed first web UI download until it works and says so
        // on stderr. Pass that on and keep waiting while it does, instead of timing out.
        var waitingForDownload = false;
        var launcher = StartDetachedProcess(fileName, arguments, workingDirectory, line =>
        {
            if (line.Contains(LauncherCoordinator.InitialDownloadRetryText, StringComparison.Ordinal))
                Volatile.Write(ref waitingForDownload, true);
            if (!quiet)
                Console.Error.WriteLine(line);
        });

        for (var attempt = 0;
             attempt < 60 || Volatile.Read(ref waitingForDownload) && launcher is { HasExited: false };
             attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            existing = await TryGetHealthyServiceUriAsync().ConfigureAwait(false);
            if (existing is not null)
                return Complete(existing, quiet, openBrowser, headless);
        }

        if (!quiet)
            Console.Error.WriteLine("Quasar launcher did not become healthy before timeout.");

        return 4;
    }

    private static async Task KillExistingServerAsync()
    {
        var manifest = ReadManifest();
        if (manifest is not null && manifest.ProcessId > 0 &&
            Uri.TryCreate(manifest.BaseUrl, UriKind.Absolute, out var baseUri))
        {
            try
            {
                // A stale manifest can contain a PID now owned by another process.
                using var response = await HealthHttpClient.GetAsync(new Uri(baseUri, "/api/discovery"));
                var serving = response.IsSuccessStatusCode
                    ? await response.Content.ReadFromJsonAsync<WebServiceDiscoveryManifest>()
                    : null;
                if (IsSameWorker(manifest, serving))
                {
                    using var process = Process.GetProcessById(manifest.ProcessId);
                    process.Kill(entireProcessTree: false);
                }
            }
            catch
            {
                // Process already gone, unreachable, or access denied.
            }
        }

        // Wait up to 15 s for the health endpoint to stop responding.
        for (var attempt = 0; attempt < 15; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            if (await TryGetHealthyServiceUriAsync().ConfigureAwait(false) is null)
                return;
        }
    }

    internal static bool IsSameWorker(WebServiceDiscoveryManifest expected, WebServiceDiscoveryManifest? serving) =>
        expected.ProcessId > 0 && !string.IsNullOrWhiteSpace(expected.WorkerId) &&
        serving?.ProcessId == expected.ProcessId &&
        string.Equals(serving.WorkerId, expected.WorkerId, StringComparison.Ordinal);

    private static async Task<int> ServeAsync(bool quiet = false, bool foreground = false, bool service = false,
        bool headless = false)
    {
        var serviceMode = service || string.Equals(Environment.GetEnvironmentVariable("QUASAR_MODE"), "service", StringComparison.OrdinalIgnoreCase);
        var existing = await TryGetHealthyServiceUriAsync().ConfigureAwait(false);
        if (existing is not null)
        {
            if (!serviceMode)
                return 0;

            // A launcher crash may leave its worker running. Retire that worker so this
            // service instance can own the port and resume release activation.
            await KillExistingServerAsync().ConfigureAwait(false);
        }

        var options = BootstrapOptions.Create();
        if (LauncherReplacement.Phase(AppContext.BaseDirectory) == "ready")
            LauncherReplacement.SetPhase(AppContext.BaseDirectory, "attempted");

        if (IsPortInUse(options.Port, options.AdvertisedHost))
        {
            existing = await TryGetHealthyServiceUriAsync().ConfigureAwait(false);
            if (existing is not null && !serviceMode)
                return 0;

            if (!quiet || serviceMode)
                Console.Error.WriteLine(existing is not null
                    ? $"Error: could not retire the existing Quasar worker on port {options.Port}; launcher supervision was not restored."
                    : $"Error: port {options.Port} is already bound by another process and is not a healthy Quasar server.");
            return 1;
        }

        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            if (foreground)
            {
                logging.AddSimpleConsole(formatterOptions =>
                {
                    formatterOptions.SingleLine = true;
                    formatterOptions.TimestampFormat = "HH:mm:ss ";
                });
            }
        });

        var coordinator = new LauncherCoordinator(
            options,
            new LauncherForegroundOptions(foreground, service, headless),
            loggerFactory.CreateLogger<LauncherCoordinator>());

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdown.Cancel();
        };
        using var terminateSignal = RegisterTerminateSignal(shutdown);

        try
        {
            await coordinator.StartAsync(shutdown.Token).ConfigureAwait(false);
            await using var hostedConnector = new HostedPanelConnector(options.Port, loggerFactory.CreateLogger("HostedPanelConnector"));
            hostedConnector.Start();

            if (!quiet)
            {
                Console.WriteLine(coordinator.IsReady
                    ? $"{BootstrapOptions.SupervisorName} worker launching on {options.BaseUrl}"
                    : $"{BootstrapOptions.SupervisorName} has no running worker, so the web UI is not available. See the log above for the reason.");
            }

            await coordinator.ShutdownRequested.WaitAsync(shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None).ConfigureAwait(false);
            coordinator.Dispose();
        }

        return 0;
    }

    // kill, process managers and supervisors send SIGTERM. Without a handler the runtime ends the launcher at
    // once and leaves the worker running unsupervised, so SIGTERM stops the worker like Ctrl+C does. Signal
    // handling is Linux and macOS only, the same as in the worker.
    internal static IDisposable? RegisterTerminateSignal(CancellationTokenSource shutdown) =>
        OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
            ? PosixSignalRegistration.Create(
                PosixSignal.SIGTERM,
                context => CancelOnSignal(context, shutdown)
            )
            : null;

    internal static void CancelOnSignal(
        PosixSignalContext context,
        CancellationTokenSource shutdown
    )
    {
        context.Cancel = true;
        shutdown.Cancel();
    }

    private static bool IsPortInUse(int port, string host)
    {
        if (!IPAddress.TryParse(host, out var address) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any))
        {
            address = IPAddress.Loopback;
        }

        try
        {
            using var tcp = new TcpClient();
            tcp.Connect(address, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<int> ActivateReleaseAsync(string[] args, bool quiet, bool headless)
    {
        var fileName = GetOptionValue(args, "--file");
        if (string.IsNullOrWhiteSpace(fileName))
        {
            if (!quiet)
                Console.Error.WriteLine("Usage: Quasar.Bootstrap activate-release --file <worker exe|dll> [--working-dir <dir>] [--args <worker args>] [--version <version>] [--quiet] [--headless]");

            return 2;
        }

        var workingDirectory = GetOptionValue(args, "--working-dir");
        if (string.IsNullOrWhiteSpace(workingDirectory))
            workingDirectory = Path.GetDirectoryName(fileName) ?? AppContext.BaseDirectory;

        var version = GetOptionValue(args, "--version") ?? string.Empty;
        var workerArguments = GetOptionValue(args, "--args") ?? BuildDefaultWorkerArguments(fileName);
        var resolvedFileName = ResolveWorkerFileName(fileName);

        var pointer = new QuasarActiveReleasePointer
        {
            Version = version,
            FileName = resolvedFileName,
            Arguments = workerArguments,
            WorkingDirectory = workingDirectory,
            ActivatedAtUtc = DateTimeOffset.UtcNow,
        };

        WriteActiveReleasePointer(pointer);
        var ensureResult = await EnsureRunningAsync(true, headless: headless).ConfigureAwait(false);
        if (ensureResult != 0)
        {
            if (!quiet)
                Console.Error.WriteLine("Failed ensuring the Quasar launcher is running after release activation.");

            return ensureResult;
        }

        if (!quiet)
            Console.WriteLine("Quasar active release pointer updated.");

        return 0;
    }

    private static async Task<int> RollbackAsync(bool quiet, bool openBrowser, bool foreground, bool headless)
    {
        try
        {
            using (await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(CancellationToken.None))
                LauncherCoordinator.RequestRollback();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            if (!quiet) Console.Error.WriteLine($"Cannot roll back Quasar: {exception.Message}");
            return 1;
        }

        if (!quiet) Console.WriteLine("Quasar UI rollback requested. Bootstrap and application data are unchanged.");
        return await EnsureRunningAsync(quiet, openBrowser, foreground: foreground, headless: headless);
    }

    private static int Complete(Uri uri, bool quiet, bool openBrowser = false, bool headless = false)
    {
        if (!quiet)
        {
            Console.WriteLine(BootstrapOptions.SupervisorName);
            Console.WriteLine(uri.AbsoluteUri.TrimEnd('/'));
        }

        if (openBrowser && !headless && HasGraphicalSession())
            TryOpenBrowser(uri);

        return 0;
    }

    private static bool HasGraphicalSession()
    {
        if (OperatingSystem.IsWindows())
            return true;

        return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
               || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
    }

    private static void TryOpenBrowser(Uri uri)
    {
        var url = uri.AbsoluteUri;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                if (TryStartBrowserCommand("xdg-open", url) ||
                    TryStartBrowserCommand("gio", $"open \"{url}\"") ||
                    TryStartBrowserCommand("sensible-browser", url))
                {
                    return;
                }
            }

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Best-effort: failure to open browser is not fatal.
        }
    }

    private static bool TryStartBrowserCommand(string fileName, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static readonly string[] LauncherFlags =
        ["--quiet", "--open-browser", "--force", "--service", "--headless", "--foreground", "--console", "--rollback"];

    internal static bool IsHelpRequest(string command, string[] args) =>
        command.Equals("help", StringComparison.OrdinalIgnoreCase)
        || command is EnsureRunningCommand or ServeCommand or RollbackCommand
        && args.Any(static arg => arg is "--help" or "-h");

    // Returns the first argument that ensure-running and serve don't accept, or null.
    internal static string? FindInvalidLauncherArgument(string[] args)
    {
        var commandSeen = false;
        foreach (var arg in args)
        {
            if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                if (!LauncherFlags.Contains(arg, StringComparer.OrdinalIgnoreCase))
                    return arg;
            }
            else if (commandSeen)
            {
                return arg;
            }
            else
            {
                commandSeen = true;
            }
        }

        return null;
    }

    internal static void WriteUsage(TextWriter writer) => writer.WriteLine("""
        Usage: Quasar [command] [options]

        Commands:
          ensure-running    Reuse a healthy Quasar or start one (default). Runs in the
                            foreground from a terminal, detached from a script.
          serve             Run the launcher and supervise the web worker in this process.
          rollback          Restore the previous healthy UI release and ensure Quasar is running.
          cluster ...       Cluster command line tools. See "Quasar cluster --help".
          update            --version <release>, --status, or --retry (local installation).
          activate-release  Internal, used during recovery.
          help              Print this help.

        Options for ensure-running and serve:
          --quiet           No console output; never run in the foreground.
          --foreground      Stay in the foreground even without a terminal (alias --console).
          --headless        API-only mode without the web UI.
          --force           ensure-running: stop the running Quasar worker first.
          --rollback        ensure-running: restore the previous healthy UI release (alias: rollback).
          --open-browser    ensure-running: open the UI in a browser.
          --service         serve: running as the Windows Scheduled Task.
          -h, --help        Print this help.
        """);

    private static int InvalidUsage(bool quiet, string? invalidArgument = null)
    {
        if (!quiet)
        {
            if (invalidArgument is not null)
                Console.Error.WriteLine($"Unknown argument: {invalidArgument}");
            Console.Error.WriteLine("Usage: Quasar [ensure-running|serve|rollback|activate-release|cluster|help] [options]. Run \"Quasar --help\" for details.");
        }

        return 2;
    }

    private static async Task<Uri?> TryGetHealthyServiceUriAsync()
    {
        var manifest = ReadManifest();
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.BaseUrl))
            return null;

        if (!Uri.TryCreate(manifest.BaseUrl, UriKind.Absolute, out var baseUri))
            return null;

        try
        {
            using var response = await HealthHttpClient.GetAsync(new Uri(baseUri, "/api/health")).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? baseUri : null;
        }
        catch
        {
            return null;
        }
    }

    internal static WebServiceDiscoveryManifest? ReadManifest(string? path = null)
    {
        try
        {
            path ??= MagnetarPaths.GetWebServiceManifestPath();
            if (!File.Exists(path))
                return null;

            return JsonSerializer.Deserialize<WebServiceDiscoveryManifest>(File.ReadAllText(path), LauncherCoordinator.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryBuildBootstrapLaunchSpec(bool headless, out string fileName, out string arguments,
        out string workingDirectory)
    {
        var entryAssemblyName = Assembly.GetEntryAssembly()?.GetName().Name;
        var entryAssemblyPath = string.IsNullOrWhiteSpace(entryAssemblyName)
            ? string.Empty
            : Path.Combine(AppContext.BaseDirectory, $"{entryAssemblyName}.dll");
        if (!File.Exists(entryAssemblyPath))
            entryAssemblyPath = string.Empty;

        // Reject DLL paths that lack a sibling runtimeconfig.json — this happens when the
        // bootstrap is invoked from the obj/ intermediate directory after a RID-targeted build
        // moved runtimeconfig.json into the bin/<rid>/ output.  Using such a path causes the
        // dotnet host to attempt self-contained execution and fail with libhostpolicy errors.
        if (!string.IsNullOrWhiteSpace(entryAssemblyPath))
        {
            var runtimeConfigPath = Path.ChangeExtension(entryAssemblyPath, ".runtimeconfig.json");
            if (!File.Exists(runtimeConfigPath))
                entryAssemblyPath = string.Empty;
        }

        var processPath = Environment.ProcessPath;

        if (!string.IsNullOrWhiteSpace(entryAssemblyPath) &&
            entryAssemblyPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(processPath) || IsDotNetHost(processPath)))
        {
            fileName = string.IsNullOrWhiteSpace(processPath) ? "dotnet" : processPath;
            arguments = $"\"{entryAssemblyPath}\" {ServeCommand} --quiet{HeadlessArgument(headless)}";
            workingDirectory = Path.GetDirectoryName(entryAssemblyPath) ?? AppContext.BaseDirectory;
            return true;
        }

        // Only use processPath as a direct binary if it is NOT the dotnet host.
        // When processPath is the dotnet host and entryAssemblyPath is unavailable (e.g. no
        // runtimeconfig.json in the DLL's directory), spawning "dotnet serve --quiet" is wrong.
        if (!string.IsNullOrWhiteSpace(processPath) && !IsDotNetHost(processPath))
        {
            fileName = processPath;
            arguments = $"{ServeCommand} --quiet{HeadlessArgument(headless)}";
            workingDirectory = Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(entryAssemblyPath))
        {
            fileName = entryAssemblyPath;
            arguments = $"{ServeCommand} --quiet{HeadlessArgument(headless)}";
            workingDirectory = Path.GetDirectoryName(entryAssemblyPath) ?? AppContext.BaseDirectory;
            return true;
        }

        fileName = string.Empty;
        arguments = string.Empty;
        workingDirectory = string.Empty;
        return false;
    }

    private static string HeadlessArgument(bool headless) => headless ? " --headless" : string.Empty;

    private static string? GetOptionValue(IReadOnlyList<string> args, string optionName)
    {
        for (var index = 0; index < args.Count - 1; index++)
        {
            if (string.Equals(args[index], optionName, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        }

        return null;
    }

    private static string BuildDefaultWorkerArguments(string fileName)
    {
        return fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? $"\"{fileName}\""
            : string.Empty;
    }

    private static string ResolveWorkerFileName(string fileName)
    {
        return fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? "dotnet"
            : fileName;
    }

    private static void WriteActiveReleasePointer(QuasarActiveReleasePointer pointer, string? destination = null)
    {
        var path = destination ?? MagnetarPaths.GetQuasarActiveReleasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(pointer, LauncherCoordinator.JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static Process? StartDetachedProcess(string fileName, string arguments, string workingDirectory,
        Action<string>? onErrorLine = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Redirect so the detached process's output does not bleed into the parent terminal.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        try
        {
            var process = Process.Start(startInfo);
            if (process is null)
                return null;

            // Drain output asynchronously so the child never blocks on a full pipe buffer.
            _ = process.StandardOutput.ReadToEndAsync();
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                    onErrorLine?.Invoke(e.Data);
            };
            process.BeginErrorReadLine();
            return process;
        }
        catch
        {
            // Spawn failure is handled by the health-check polling loop in EnsureRunningAsync timing out.
            return null;
        }
    }

    private static bool IsDotNetHost(string processPath)
    {
        var fileName = Path.GetFileNameWithoutExtension(processPath);
        return string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase);
    }
}

internal static class BootstrapInstallDirectoryDefaults
{
    private const string InstallDirectoryEnvironmentVariable = "QUASAR_INSTALL_DIR";

    public static void ApplyInstallRootDefault()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(InstallDirectoryEnvironmentVariable)))
            return;

        var installRoot = AppContext.BaseDirectory;
        if (string.IsNullOrWhiteSpace(installRoot))
            return;

        Environment.SetEnvironmentVariable(InstallDirectoryEnvironmentVariable, Path.GetFullPath(installRoot));
    }
}

internal sealed class BootstrapOptions
{
    public const string SupervisorName = "Quasar";

    public string Host { get; init; } = "127.0.0.1";

    public string AdvertisedHost { get; init; } = "127.0.0.1";

    public int Port { get; init; } = 8080;

    public string? DiagnosticsDirectory { get; init; }

    // When true (the default), Quasar leaves managed Magnetar servers running on its
    // own shutdown — they are detached (Magnetar -daemon / setsid) and re-adopted on
    // restart. Set QUASAR_PRESERVE_SERVERS_ON_SHUTDOWN=false to stop them on exit.
    public bool PreserveServersOnShutdown { get; init; } = true;

    public string BaseUrl => $"http://{AdvertisedHost}:{Port}";

    public string ListenUrl => $"http://{Host}:{Port}";

    public bool UpdatesEnabled { get; init; } = true;

    public string UpdatesOwner { get; init; } = "CometWorks";

    public string UpdatesRepository { get; init; } = "quasar";

    public bool UpdatesIncludePrerelease { get; init; }

    public string LinuxWebAssetName { get; init; } = "quasar-web-linux-x64.tar.gz";

    public string LinuxBootstrapAssetName { get; init; } = "quasar-installer-linux.tar.gz";

    public string WindowsWebAssetName { get; init; } = "quasar-web-win-x64.zip";

    public string WindowsBootstrapAssetName { get; init; } = "quasar-installer-windows.zip";

    // Asset names resolved for the current operating system. Windows uses the .zip
    // assets; every other platform keeps the Linux .tar.gz assets.
    public string WebAssetName => OperatingSystem.IsWindows() ? WindowsWebAssetName : LinuxWebAssetName;

    public string BootstrapAssetName => OperatingSystem.IsWindows() ? WindowsBootstrapAssetName : LinuxBootstrapAssetName;

    public TimeSpan UpdatesCheckInterval { get; init; } = TimeSpan.FromMinutes(15);

    public string Version { get; init; } = QuasarReleaseVersion.GetEntryAssemblyVersion();

    public static BootstrapOptions Create()
    {
        var configuration = BuildConfiguration();
        var section = configuration.GetSection("Quasar");
        if (!section.Exists())
            section = configuration.GetSection("MagnetarWeb");

        var host = section["Host"];
        if (string.IsNullOrWhiteSpace(host))
            host = "127.0.0.1";

        var portValue = section["Port"] ?? "8080";

        if (!int.TryParse(portValue, out var port) || port <= 0)
            port = 8080;

        var advertisedHost = host switch
        {
            "0.0.0.0" => "127.0.0.1",
            "*" => "127.0.0.1",
            "+" => "127.0.0.1",
            _ => host,
        };

        // Mirror the worker's WebServiceOptions key/env so the launcher and worker
        // agree on the policy and the launcher can propagate it to the worker.
        var preserveValue = Environment.GetEnvironmentVariable("QUASAR_PRESERVE_SERVERS_ON_SHUTDOWN")
                            ?? section["PreserveManagedServersOnShutdown"]
                            ?? "true";
        if (!bool.TryParse(preserveValue, out var preserveServersOnShutdown))
            preserveServersOnShutdown = true;

        var updatesSection = section.GetSection("Updates");
        var updatesEnabledValue = Environment.GetEnvironmentVariable("QUASAR_UPDATES_ENABLED")
                                  ?? updatesSection["Enabled"]
                                  ?? "true";
        if (!bool.TryParse(updatesEnabledValue, out var updatesEnabled))
            updatesEnabled = true;

        var includePrereleaseValue = Environment.GetEnvironmentVariable("QUASAR_UPDATES_INCLUDE_PRERELEASE")
                                     ?? updatesSection["IncludePrerelease"]
                                     ?? "false";
        if (!bool.TryParse(includePrereleaseValue, out var includePrerelease))
            includePrerelease = false;

        var intervalValue = Environment.GetEnvironmentVariable("QUASAR_UPDATES_CHECK_INTERVAL_SECONDS")
                            ?? updatesSection["CheckIntervalSeconds"];
        if (!int.TryParse(intervalValue, out var intervalSeconds) || intervalSeconds < 60)
            intervalSeconds = 900;

        return new BootstrapOptions
        {
            Host = host,
            AdvertisedHost = advertisedHost,
            Port = port,
            DiagnosticsDirectory = Environment.GetEnvironmentVariable("QUASAR_DIAGNOSTICS_DIRECTORY")
                ?? Environment.GetEnvironmentVariable("Quasar__Diagnostics__StorageDirectory")
                ?? section["Diagnostics:StorageDirectory"],
            PreserveServersOnShutdown = preserveServersOnShutdown,
            UpdatesEnabled = updatesEnabled,
            UpdatesOwner = Environment.GetEnvironmentVariable("QUASAR_UPDATES_OWNER")
                           ?? updatesSection["Owner"]
                           ?? "CometWorks",
            UpdatesRepository = Environment.GetEnvironmentVariable("QUASAR_UPDATES_REPOSITORY")
                                ?? updatesSection["Repository"]
                                ?? "quasar",
            UpdatesIncludePrerelease = includePrerelease,
            UpdatesCheckInterval = TimeSpan.FromSeconds(intervalSeconds),
            LinuxWebAssetName = Environment.GetEnvironmentVariable("QUASAR_UPDATES_LINUX_WEB_ASSET")
                                ?? updatesSection["LinuxWebAssetName"]
                                ?? "quasar-web-linux-x64.tar.gz",
            LinuxBootstrapAssetName = Environment.GetEnvironmentVariable("QUASAR_UPDATES_LINUX_BOOTSTRAP_ASSET")
                                       ?? updatesSection["LinuxBootstrapAssetName"]
                                       ?? "quasar-installer-linux.tar.gz",
            WindowsWebAssetName = Environment.GetEnvironmentVariable("QUASAR_UPDATES_WINDOWS_WEB_ASSET")
                                  ?? updatesSection["WindowsWebAssetName"]
                                  ?? "quasar-web-win-x64.zip",
            WindowsBootstrapAssetName = Environment.GetEnvironmentVariable("QUASAR_UPDATES_WINDOWS_BOOTSTRAP_ASSET")
                                        ?? updatesSection["WindowsBootstrapAssetName"]
                                        ?? "quasar-installer-windows.zip",
        };
    }

    private static IConfigurationRoot BuildConfiguration()
    {
        var environmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                              ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                              ?? "Production";
        var builder = new ConfigurationBuilder();

        foreach (var directory in EnumerateConfigurationDirectories())
        {
            builder.AddJsonFile(Path.Combine(directory, "appsettings.json"), optional: true, reloadOnChange: false);
            builder.AddJsonFile(Path.Combine(directory, $"appsettings.{environmentName}.json"), optional: true, reloadOnChange: false);
        }

        return builder.Build();
    }

    private static IEnumerable<string> EnumerateConfigurationDirectories()
    {
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(AppContext.BaseDirectory, "WebService");

        // A development run inside the source tree also reads the Quasar project's settings. Another
        // install above this one, such as ~/Quasar, must not leak in.
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            var sourceQuasar = Path.Combine(directory.FullName, "Quasar");
            if (File.Exists(Path.Combine(sourceQuasar, "Quasar.csproj")))
            {
                yield return sourceQuasar;
                break;
            }
        }

        yield return MagnetarPaths.GetQuasarDirectory();
    }
}

internal static class GitHubUpdateTokenReader
{
    internal const string QuasarTokenVariableName = Quasar.Updates.GitHubUpdateTokenReader.QuasarTokenVariableName;
    internal const string GenericTokenVariableName = Quasar.Updates.GitHubUpdateTokenReader.GenericTokenVariableName;
    public static string ReadToken(ILogger logger) => Quasar.Updates.GitHubUpdateTokenReader.ReadToken(logger);
}

internal sealed class LauncherCoordinator : IHostedService, IDisposable
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private readonly BootstrapOptions _options;
    private readonly LauncherForegroundOptions _foregroundOptions;
    private readonly ILogger<LauncherCoordinator> _logger;
    private readonly HttpClient _healthClient;
    private readonly HttpClient _downloadClient;
    private readonly SemaphoreSlim _activationLock = new(1, 1);
    private readonly object _sync = new();
    private readonly TaskCompletionSource _shutdownRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan WorkerCrashLoopWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WorkerQuickFailureWindow = TimeSpan.FromMinutes(2);
    private const int WorkerCrashLoopSafeModeThreshold = 3;
    private readonly string _workerId = Guid.NewGuid().ToString("N");
    private readonly string _launcherToken = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly Queue<DateTimeOffset> _workerStartupFailures = new();
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _reloadDebounce;
    private FileSystemWatcher? _bootstrapUpdateRequestWatcher;
    private CancellationTokenSource? _bootstrapUpdateRequestDebounce;
    private FileSystemWatcher? _workerRestartRequestWatcher;
    private CancellationTokenSource? _workerRestartRequestDebounce;
    private readonly SemaphoreSlim _bootstrapUpdateLock = new(1, 1);
    private WorkerProcessHandle? _currentWorker;
    private bool _isStopping;
    private bool _isRestartingForBootstrapUpdate;
    private bool _isDrained;
    private bool _sentGitHubToken;

    // Complete only for intentional shutdown. ServeAsync then cleans up and exits
    // successfully, so systemd/Task Scheduler restart-on-failure stays inactive.
    public Task ShutdownRequested => _shutdownRequested.Task;

    // Tests replace these to fake GitHub and skip the real retry waits.
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    internal Func<bool> HasFallbackWorker { get; init; }

    public LauncherCoordinator(
        BootstrapOptions options,
        LauncherForegroundOptions foregroundOptions,
        ILogger<LauncherCoordinator> logger,
        HttpMessageHandler? gitHubHandler = null)
    {
        HasFallbackWorker = () => TryBuildInitialReleasePointer(out _);
        _options = options;
        _foregroundOptions = foregroundOptions;
        _logger = logger;
        // Health checks and drain requests go directly to the local worker.
        _healthClient = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(2),
        };
        var githubRetryHandler = new GitHubRetryHandler((message, exception) =>
            _logger.LogWarning(exception, "{Message}", message))
        {
            InnerHandler = gitHubHandler ?? new HttpClientHandler(),
        };
        _downloadClient = new HttpClient(githubRetryHandler)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        _downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("Quasar.Bootstrap");
    }

    public bool IsReady
    {
        get
        {
            lock (_sync)
            {
                return !_isDrained && _currentWorker is not null && !_currentWorker.Process.HasExited;
            }
        }
    }

    public object GetHealthPayload()
    {
        var workerVersion = string.Empty;
        var workerBaseUrl = string.Empty;
        var isDrained = false;
        var isReady = false;

        lock (_sync)
        {
            isDrained = _isDrained;
            if (_currentWorker is not null)
            {
                workerVersion = _currentWorker.Release.Version;
                workerBaseUrl = _currentWorker.BaseUri.AbsoluteUri.TrimEnd('/');
                isReady = !_isDrained && !_currentWorker.Process.HasExited;
            }
        }

        return new
        {
            status = isDrained ? "drained" : isReady ? "ok" : "starting",
            workerId = _workerId,
            hostId = Environment.MachineName.ToLowerInvariant(),
            hostName = Environment.MachineName,
            baseUrl = _options.BaseUrl,
            activeWorkerVersion = workerVersion,
            activeWorkerBaseUrl = workerBaseUrl,
        };
    }

    public WebServiceDiscoveryManifest GetManifest()
    {
        return new WebServiceDiscoveryManifest
        {
            WorkerId = _workerId,
            HostId = Environment.MachineName.ToLowerInvariant(),
            MachineName = Environment.MachineName,
            ProcessId = Environment.ProcessId,
            BaseUrl = _options.BaseUrl,
            StartedAtUtc = _startedAtUtc,
        };
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting Quasar...");
        Directory.CreateDirectory(MagnetarPaths.GetWebServiceDirectory());
        Directory.CreateDirectory(MagnetarPaths.GetQuasarUpdatesDirectory());
        if (TryConsumeLauncherShutdownRequest())
            _logger.LogInformation("Cleared stale Quasar launcher shutdown request on startup.");
        if (TryConsumeWorkerRestartRequest())
            _logger.LogInformation("Cleared stale Quasar worker restart request on startup.");

        var capability = await BootstrapUpdateSupport.DetectAsync(AppContext.BaseDirectory, cancellationToken);
        QuasarUpdateJournal.WriteJson(BootstrapUpdateSupport.CapabilityPath, capability);
        using (await QuasarMaintenanceLease.AcquireAsync(cancellationToken))
        {
            if (LauncherReplacement.Phase(AppContext.BaseDirectory) == "rolled-back")
                QuasarUpdateJournal.Fail("Launcher replacement failed or was interrupted. The complete previous installation was restored. Fix the launch error, then use update --retry.");
            else if (QuasarUpdateJournal.Read() is { Stage: UpdateStage.Downloading or UpdateStage.Verified } interrupted)
                QuasarUpdateJournal.Write(interrupted with { Stage = UpdateStage.Failed, Message = "Update preparation was interrupted. Use update --retry to download and verify again." });
        }

        await WaitForInitialWebReleaseAsync(cancellationToken).ConfigureAwait(false);
        EnsureActiveReleasePointerExists();
        await ActivateCurrentReleaseAsync(force: false, cancellationToken).ConfigureAwait(false);
        using (await QuasarMaintenanceLease.AcquireAsync(cancellationToken))
        {
            var operation = QuasarUpdateJournal.Read();
            if (LauncherReplacement.Phase(AppContext.BaseDirectory) == "attempted" &&
                (operation?.Stage != UpdateStage.Restarting || _currentWorker is null ||
                 !string.Equals(operation.Version, _options.Version, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(operation.WebRelease?.Version ?? (string.IsNullOrWhiteSpace(operation.WorkerVersion) ? operation.Version : operation.WorkerVersion), _currentWorker.Release.Version, StringComparison.OrdinalIgnoreCase)))
            {
                QuasarUpdateJournal.Fail("The replacement Bootstrap/UI pair failed health verification. Restoring the previous complete installation on supervisor restart.");
                if (_currentWorker is { } failedWorker)
                    await DrainAndRetireWorkerAsync(failedWorker, TimeSpan.FromSeconds(2), stopManagedServers: false, cancellationToken);
                Environment.Exit(75);
            }
            ConfirmUpdateHealth();
        }
        var previousPath = MagnetarPaths.GetQuasarActiveReleasePath() + ".previous";
        if (_currentWorker is null && File.Exists(previousPath))
        {
            var previous = JsonSerializer.Deserialize<QuasarActiveReleasePointer>(await File.ReadAllTextAsync(previousPath, cancellationToken), JsonOptions);
            if (previous is not null && IsReleasePointerUsable(previous, allowExternalPointer: false))
            {
                _logger.LogWarning("Coordinated UI update failed health checks; restoring {Version}.", previous.Version);
                WriteActiveReleasePointer(previous);
                await ActivateCurrentReleaseAsync(force: false, cancellationToken);
            }
        }
        if (_currentWorker is not null)
        {
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            RetainPreviousRelease(_currentWorker.Release, ReadActiveReleasePointer(previousPath));
            TryDeleteFile(previousPath);
            CleanupInactiveManagedWebReleases(_currentWorker.Release.WorkingDirectory);
        }
        StartWatchingReleasePointer();
        // Catch pointer requests published between the first activation and watcher startup.
        await ActivateCurrentReleaseAsync(force: false, cancellationToken);
        StartWatchingWorkerRestartRequests();
        StartWatchingBootstrapUpdateRequests();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _isStopping = true;
        _watcher?.Dispose();
        _reloadDebounce?.Cancel();
        _reloadDebounce?.Dispose();
        _bootstrapUpdateRequestWatcher?.Dispose();
        _bootstrapUpdateRequestDebounce?.Cancel();
        _bootstrapUpdateRequestDebounce?.Dispose();
        _workerRestartRequestWatcher?.Dispose();
        _workerRestartRequestDebounce?.Cancel();
        _workerRestartRequestDebounce?.Dispose();

        WorkerProcessHandle? worker;
        lock (_sync)
        {
            worker = _currentWorker;
            _currentWorker = null;
        }

        if (worker is not null)
            await DrainAndRetireWorkerAsync(worker, TimeSpan.Zero, stopManagedServers: !_options.PreserveServersOnShutdown, cancellationToken);

    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _reloadDebounce?.Cancel();
        _reloadDebounce?.Dispose();
        _bootstrapUpdateRequestWatcher?.Dispose();
        _bootstrapUpdateRequestDebounce?.Cancel();
        _bootstrapUpdateRequestDebounce?.Dispose();
        _workerRestartRequestWatcher?.Dispose();
        _workerRestartRequestDebounce?.Cancel();
        _workerRestartRequestDebounce?.Dispose();
        _activationLock.Dispose();
        _bootstrapUpdateLock.Dispose();
        _healthClient.Dispose();
        _downloadClient.Dispose();
    }

    private void StartWatchingWorkerRestartRequests()
    {
        var path = MagnetarPaths.GetQuasarWorkerRestartRequestPath();
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        _workerRestartRequestWatcher = new FileSystemWatcher(directory)
        {
            Filter = Path.GetFileName(path),
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
        };

        _workerRestartRequestWatcher.Changed += HandleWorkerRestartRequestChanged;
        _workerRestartRequestWatcher.Created += HandleWorkerRestartRequestChanged;
        _workerRestartRequestWatcher.Renamed += HandleWorkerRestartRequestChanged;
        _workerRestartRequestWatcher.EnableRaisingEvents = true;

        if (File.Exists(path))
            QueueWorkerRestartRequest();
    }

    private void HandleWorkerRestartRequestChanged(object sender, FileSystemEventArgs args)
    {
        QueueWorkerRestartRequest();
    }

    private void QueueWorkerRestartRequest()
    {
        CancellationTokenSource debounce;
        lock (_sync)
        {
            _workerRestartRequestDebounce?.Cancel();
            _workerRestartRequestDebounce?.Dispose();
            _workerRestartRequestDebounce = new CancellationTokenSource();
            debounce = _workerRestartRequestDebounce;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), debounce.Token);
                if (!TryConsumeWorkerRestartRequest())
                    return;

                _logger.LogInformation("Quasar worker restart requested by current worker.");
                await RestartCurrentWorkerAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (debounce.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Requested Quasar worker restart failed.");
            }
        }, CancellationToken.None);
    }

    private void StartWatchingBootstrapUpdateRequests()
    {
        if (!_options.UpdatesEnabled || (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()))
            return;

        var path = MagnetarPaths.GetQuasarBootstrapUpdateRequestPath();
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);

        _bootstrapUpdateRequestWatcher = new FileSystemWatcher(directory)
        {
            Filter = Path.GetFileName(path),
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
        };

        _bootstrapUpdateRequestWatcher.Changed += HandleBootstrapUpdateRequestChanged;
        _bootstrapUpdateRequestWatcher.Created += HandleBootstrapUpdateRequestChanged;
        _bootstrapUpdateRequestWatcher.Renamed += HandleBootstrapUpdateRequestChanged;
        _bootstrapUpdateRequestWatcher.EnableRaisingEvents = true;

        if (File.Exists(path))
            QueueBootstrapUpdateRequest();
    }

    private void HandleBootstrapUpdateRequestChanged(object sender, FileSystemEventArgs args)
    {
        QueueBootstrapUpdateRequest();
    }

    private void QueueBootstrapUpdateRequest()
    {
        CancellationTokenSource debounce;
        lock (_sync)
        {
            _bootstrapUpdateRequestDebounce?.Cancel();
            _bootstrapUpdateRequestDebounce?.Dispose();
            _bootstrapUpdateRequestDebounce = new CancellationTokenSource();
            debounce = _bootstrapUpdateRequestDebounce;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), debounce.Token);
                BootstrapUpdateRequest request;
                using (await QuasarMaintenanceLease.AcquireAsync(CancellationToken.None))
                {
                    if (!TryConsumeBootstrapUpdateRequest(out request)) return;
                }

                if (string.IsNullOrWhiteSpace(request.Version))
                {
                    _logger.LogInformation("Bootstrap update activation requested by Quasar worker.");
                }
                else
                {
                    _logger.LogInformation(
                        "Bootstrap update activation requested by Quasar worker for {Version}.",
                        request.Version);
                }

                await TryUpgradeBootstrapAsync(CancellationToken.None, request).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (debounce.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                using (await QuasarMaintenanceLease.AcquireAsync(CancellationToken.None))
                {
                    QuasarUpdateJournal.Fail(exception.Message + " Use update --retry after correcting the problem.");
                    if (LauncherReplacement.Phase(AppContext.BaseDirectory) is "ready" or "installing")
                        LauncherReplacement.Restore(AppContext.BaseDirectory);
                    QuarantineBootstrapRequest();
                }
                await ActivateCurrentReleaseAsync(force: false, CancellationToken.None);
                _logger.LogWarning(exception, "Requested Bootstrap update activation failed.");
            }
        }, CancellationToken.None);
    }

    private async Task TryUpgradeBootstrapAsync(CancellationToken cancellationToken, BootstrapUpdateRequest request)
    {
        if (_isStopping || _isRestartingForBootstrapUpdate || IsDrained())
            return;

        await _bootstrapUpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isStopping || _isRestartingForBootstrapUpdate || IsDrained())
                return;

            var capability = await BootstrapUpdateSupport.DetectAsync(AppContext.BaseDirectory, cancellationToken);
            QuasarUpdateJournal.WriteJson(BootstrapUpdateSupport.CapabilityPath, capability);
            if (!capability.CanRestart) throw new InvalidOperationException(capability.Detail + " " + capability.Repair);
            using (await QuasarMaintenanceLease.AcquireAsync(cancellationToken))
            {
                var operation = QuasarUpdateJournal.Read();
                if (request.OperationId != Guid.Empty && (operation?.Id != request.OperationId || operation.Stage != UpdateStage.Ready))
                { QuarantineBootstrapRequest(); return; }
                if (request.OperationId == Guid.Empty)
                {
                    if (operation?.Stage is UpdateStage.Downloading or UpdateStage.Verified or UpdateStage.Restarting)
                        throw new InvalidOperationException("Another coordinated update is in progress.");
                    operation = new QuasarUpdateOperation { Version = request.Version, Stage = UpdateStage.Downloading, WebRelease = request.WebRelease, WorkerVersion = request.WorkerVersion };
                    QuasarUpdateJournal.Write(operation);
                    request.OperationId = operation.Id;
                    QuasarUpdateJournal.WriteJson(MagnetarPaths.GetQuasarBootstrapUpdateRequestPath(), request);
                }
            }

            if (request.WebRelease is { } prepared)
            {
                if (!string.Equals(prepared.Version, QuasarReleaseVersion.Normalize(request.Version), StringComparison.OrdinalIgnoreCase)
                    || !IsReleasePointerUsable(prepared, allowExternalPointer: false))
                    throw new InvalidDataException("Coordinated update has an invalid or mismatched UI release.");
                QuasarWebReleaseLayout.ValidateDirectory(prepared.WorkingDirectory);
            }
            var requestedVersion = QuasarReleaseVersion.Normalize(request.Version);
            var assetName = string.IsNullOrWhiteSpace(request.AssetName)
                ? _options.BootstrapAssetName
                : request.AssetName.Trim();
            var version = requestedVersion;
            string payloadDirectory;
            if (!string.IsNullOrWhiteSpace(request.PackageDirectory))
            {
                var operation = QuasarUpdateJournal.Read()!;
                if (!IsSamePath(operation.PackageDirectory, request.PackageDirectory) || operation.Id != request.OperationId)
                    throw new InvalidDataException("Prepared package does not match the durable update operation.");
                payloadDirectory = request.PackageDirectory;
                await VerifiedUpdatePackage.VerifyAsync(payloadDirectory, cancellationToken);
                QuasarWebReleaseLayout.ValidateDirectory(Path.Combine(payloadDirectory, "WebService"));
            }
            else
            {
                var release = string.IsNullOrWhiteSpace(requestedVersion)
                    ? await GetLatestReleaseWithAssetAsync(assetName, cancellationToken).ConfigureAwait(false)
                    : await GetReleaseWithAssetAsync(
                        assetName,
                        requestedVersion,
                        includePrerelease: true,
                        cancellationToken).ConfigureAwait(false);
                if (release is null)
                {
                    if (!string.IsNullOrWhiteSpace(requestedVersion))
                    {
                        _logger.LogWarning(
                            "Requested Bootstrap release {Version} with asset {AssetName} was not found.",
                            requestedVersion,
                            assetName);
                    }

                    throw new InvalidOperationException($"Release {requestedVersion} has no matching Bootstrap package.");
                }

                version = QuasarReleaseVersion.Normalize(release.TagName);
                if (!CanActivateBootstrapVersion(version, _options.Version, request.AllowRollback, request.WebRelease))
                {
                    if (!string.IsNullOrWhiteSpace(requestedVersion))
                    {
                        _logger.LogInformation(
                            "Requested Bootstrap release {Version} is not newer than running Bootstrap {CurrentVersion}.",
                            version,
                            _options.Version);
                    }

                    throw new InvalidOperationException("The Bootstrap recovery target is not newer; use coordinated rollback for an older release.");
                }

                var asset = release.Assets.FirstOrDefault(asset =>
                    string.Equals(asset.Name, assetName, StringComparison.OrdinalIgnoreCase));
                if (asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
                    throw new InvalidDataException("The release has no Bootstrap download asset.");

                var checksums = await GetChecksumsAsync(release, cancellationToken).ConfigureAwait(false);
                var cacheDirectory = MagnetarPaths.GetQuasarManagedRuntimeCacheDirectory();
                Directory.CreateDirectory(cacheDirectory);
                var archivePath = Path.Combine(cacheDirectory, asset.Name);
                var extractDirectory = Path.Combine(MagnetarPaths.GetQuasarStagingDirectory(), $"Bootstrap-{version}");

                if (Directory.Exists(extractDirectory))
                    Directory.Delete(extractDirectory, recursive: true);
                Directory.CreateDirectory(extractDirectory);

                using (var response = await _downloadClient.GetAsync(asset.BrowserDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using var archiveFile = File.Create(archivePath);
                    await response.Content.CopyToAsync(archiveFile, cancellationToken).ConfigureAwait(false);
                }

                await VerifySha256Async(archivePath, GetChecksum(checksums, asset.Name), cancellationToken).ConfigureAwait(false);
                ExtractArchive(archivePath, extractDirectory);
                TryDeleteFile(archivePath);

                payloadDirectory = ResolveBootstrapPayloadDirectory(extractDirectory);
                if (!File.Exists(Path.Combine(payloadDirectory, LauncherExecutableFileName)))
                    throw new InvalidOperationException("Bootstrap update archive did not contain the executable.");

            }
            if (string.IsNullOrWhiteSpace(request.PackageDirectory))
            {
                using var lease = await QuasarMaintenanceLease.AcquireAsync(cancellationToken);
                var operation = QuasarUpdateJournal.Read()!;
                QuasarUpdateJournal.Write(operation with { Stage = UpdateStage.Ready });
            }
            var replacement = Path.Combine(payloadDirectory, LauncherExecutableFileName);
            var installedLauncher = Path.Combine(AppContext.BaseDirectory, LauncherExecutableFileName);
            if (await FilesHaveSameSha256Async(replacement, installedLauncher, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogInformation(
                    "Bootstrap release {Version} is already installed at {Path}; skipping worker drain and launcher restart.",
                    version,
                    installedLauncher);
                if (request.WebRelease is null) throw new InvalidOperationException("The requested launcher is already installed. No activation performed.");
            }
            await _activationLock.WaitAsync(cancellationToken);
            try
            {
                using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
                if (IsDrained() || _isStopping) return;
                if (request.WebRelease is { } ready) QuasarWebReleaseLayout.ValidateDirectory(ready.WorkingDirectory);
                capability = await BootstrapUpdateSupport.DetectAsync(AppContext.BaseDirectory, cancellationToken);
                if (!capability.CanRestart) throw new InvalidOperationException(capability.Detail + " " + capability.Repair);
                var operation = QuasarUpdateJournal.Read()!;
                if (operation.Id != request.OperationId || operation.Stage != UpdateStage.Ready) return;
                QuasarUpdateJournal.Write(operation with { Stage = UpdateStage.Restarting, Message = "Replacing Bootstrap and selecting its matching UI. Waiting for supervisor restart and health checks." });
                ApplyBootstrapUpdate(payloadDirectory, AppContext.BaseDirectory);
                _logger.LogInformation("Installed Bootstrap update {Version}; restarting Bootstrap.", version);
                _isRestartingForBootstrapUpdate = true;
                // Publish only once both artifacts are prepared. The pointer watcher is
                // suppressed during this cutover; the replacement launcher starts this UI.
                if (request.WebRelease is { } web)
                {
                    var previous = ReadActiveReleasePointer();
                    if (previous is not null)
                        WriteActiveReleasePointer(previous, MagnetarPaths.GetQuasarActiveReleasePath() + ".previous");
                    WriteActiveReleasePointer(web);
                    UpdateCli.SyncMergedSettings(web);
                }
                WorkerProcessHandle? worker;
                lock (_sync) { worker = _currentWorker; _currentWorker = null; }
                if (worker is not null)
                    await DrainAndRetireWorkerAsync(worker, TimeSpan.FromSeconds(20), stopManagedServers: false, cancellationToken);
                if (!IsDrained()) RestartBootstrap();
            }
            catch
            {
                _isRestartingForBootstrapUpdate = false;
                throw;
            }
            finally { _activationLock.Release(); }

        }
        finally
        {
            _bootstrapUpdateLock.Release();
        }
    }

    // Downgrades require an explicit manual request bound to the same prepared UI.
    internal static bool CanActivateBootstrapVersion(string target, string current, bool allowRollback, QuasarActiveReleasePointer? webRelease)
    {
        if (allowRollback && (webRelease is null || string.IsNullOrWhiteSpace(target) ||
            !string.Equals(QuasarReleaseVersion.Normalize(webRelease.Version), QuasarReleaseVersion.Normalize(target), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Bootstrap rollback requires a matching prepared UI release.");

        return allowRollback || IsNewerVersion(target, current);
    }

    // Worker and launcher are both named Quasar (Linux/macOS) or Quasar.exe (Windows).
    private static string LauncherExecutableFileName =>
        OperatingSystem.IsWindows() ? "Quasar.exe" : "Quasar";

    private static string ResolveBootstrapPayloadDirectory(string extractDirectory)
    {
        if (File.Exists(Path.Combine(extractDirectory, LauncherExecutableFileName)))
            return extractDirectory;

        var childDirectories = Directory.EnumerateDirectories(extractDirectory).Take(2).ToArray();
        if (childDirectories.Length == 1 &&
            File.Exists(Path.Combine(childDirectories[0], LauncherExecutableFileName)))
        {
            return childDirectories[0];
        }

        return extractDirectory;
    }

    // Verified native supervisors restart on failure. Success remains reserved for
    // intentional shutdown; never spawn into a terminating Scheduled Task job.
    private void RestartBootstrap() => Environment.Exit(75);

    // This process keeps running, logging and writing the journal until it restarts.
    private static void ApplyBootstrapUpdate(string sourceDirectory, string installDirectory)
    {
        SingleFileAssemblies.LoadBeforeReplacement();
        LauncherReplacement.Apply(sourceDirectory, installDirectory);
    }

    private static async Task<bool> FilesHaveSameSha256Async(string leftPath, string rightPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(leftPath) || !File.Exists(rightPath))
            return false;

        var leftInfo = new FileInfo(leftPath);
        var rightInfo = new FileInfo(rightPath);
        if (leftInfo.Length != rightInfo.Length)
            return false;

        var leftHash = await ComputeSha256Async(leftPath, cancellationToken).ConfigureAwait(false);
        var rightHash = await ComputeSha256Async(rightPath, cancellationToken).ConfigureAwait(false);
        return leftHash.SequenceEqual(rightHash);
    }

    private static async Task<byte[]> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    // Both initial download wait lines contain it. A detached ensure-running spots it in
    // the launcher's stderr and keeps waiting instead of timing out.
    internal const string InitialDownloadRetryText = "; retrying at ";

    // Without a worker there is no web UI, so a failed first download is retried until
    // it works, unless another worker (QUASAR_WEB_EXE, a source build) can take over.
    internal async Task WaitForInitialWebReleaseAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var failure = await EnsureInitialWebReleaseAvailableAsync(cancellationToken).ConfigureAwait(false);
            if (failure is null)
                return;

            if (HasFallbackWorker())
            {
                _logger.LogWarning(failure, "Failed downloading initial Quasar web release; using a local worker instead.");
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var delay = InitialWebReleaseRetry.GetDelay(failure, attempt, now);
            var retryAt = (now + delay).ToLocalTime();
            if (failure is GitHubRateLimitException)
            {
                ReportInitialDownloadWait(null,
                    "GitHub's API rate limit is used up, so Quasar can't download its web UI yet. " +
                    $"Waiting for GitHub to reset the limit{InitialDownloadRetryText}{retryAt:HH:mm:ss} " +
                    $"(in {Math.Ceiling(delay.TotalMinutes):0} min). " +
                    (_sentGitHubToken
                        ? "The GitHub token Quasar uses has run out of requests too."
                        : "GitHub allows 60 anonymous requests an hour per public IP address, shared by every " +
                          $"machine behind it. To skip the wait, set {GitHubUpdateTokenReader.QuasarTokenVariableName} " +
                          "to a GitHub token and restart Quasar."));
            }
            else
            {
                ReportInitialDownloadWait(failure,
                    $"Failed downloading the Quasar web UI{InitialDownloadRetryText}{retryAt:HH:mm:ss} " +
                    $"(in {delay.TotalSeconds:0} s). {failure.Message}");
            }

            await Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    // The launcher logs to the console only in the foreground; a service writes the
    // wait to stderr so it reaches the journal.
    private void ReportInitialDownloadWait(Exception? exception, string message)
    {
        _logger.LogWarning(exception, "{Message}", message);
        if (!_foregroundOptions.IsForeground)
            Console.Error.WriteLine(message);
    }

    // Returns the failure when the download was tried and failed, null otherwise.
    private async Task<Exception?> EnsureInitialWebReleaseAvailableAsync(CancellationToken cancellationToken)
    {
        var existing = ReadActiveReleasePointer();
        if (existing is not null && IsReleasePointerUsable(existing, allowExternalPointer: !IsServiceMode()))
            return null;

        if (FindPackagedWorkerCandidate() is not null)
            return null;

        if (!_options.UpdatesEnabled)
            return null;

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            _logger.LogWarning("Quasar web auto-download is not supported on this platform.");
            return null;
        }

        try
        {
            var release = await GetLatestReleaseWithAssetAsync(_options.WebAssetName, cancellationToken).ConfigureAwait(false);
            var asset = release?.Assets.FirstOrDefault(asset =>
                string.Equals(asset.Name, _options.WebAssetName, StringComparison.OrdinalIgnoreCase));
            var checksums = release is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : await GetChecksumsAsync(release, cancellationToken).ConfigureAwait(false);
            if (release is null || asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
            {
                _logger.LogWarning("No Quasar web release asset named {AssetName} was found.", _options.WebAssetName);
                return null;
            }

            var version = QuasarReleaseVersion.Normalize(release.TagName);
            var releaseDirectory = MagnetarPaths.GetQuasarManagedWebReleaseDirectory(version);
            var workerPath = Path.Combine(releaseDirectory, QuasarWebReleaseLayout.WorkerExecutableFileName);
            if (!File.Exists(workerPath))
            {
                if (Directory.Exists(releaseDirectory))
                    Directory.Delete(releaseDirectory, recursive: true);

                Directory.CreateDirectory(releaseDirectory);
                var archivePath = Path.Combine(MagnetarPaths.GetQuasarManagedRuntimeCacheDirectory(), asset.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);

                _logger.LogInformation("Downloading Quasar web release {Version}...", version);
                using (var response = await _downloadClient.GetAsync(asset.BrowserDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using var archiveFile = File.Create(archivePath);
                    await response.Content.CopyToAsync(archiveFile, cancellationToken).ConfigureAwait(false);
                }

                await VerifySha256Async(archivePath, GetChecksum(checksums, asset.Name), cancellationToken).ConfigureAwait(false);
                ExtractArchive(archivePath, releaseDirectory);
                TryDeleteFile(archivePath);
            }

            QuasarWebReleaseLayout.ValidateDirectory(releaseDirectory);

            EnsureExecutableBit(workerPath);
            WriteActiveReleasePointer(new QuasarActiveReleasePointer
            {
                Version = version,
                FileName = workerPath,
                Arguments = string.Empty,
                WorkingDirectory = releaseDirectory,
                ActivatedAtUtc = DateTimeOffset.UtcNow,
            });
            _logger.LogInformation("Downloaded initial Quasar web release {Version}.", version);
            return null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return exception;
        }
    }

    private Task<GitHubRelease?> GetLatestReleaseWithAssetAsync(string assetName, CancellationToken cancellationToken) =>
        GetReleaseWithAssetAsync(
            assetName,
            requestedVersion: string.Empty,
            includePrerelease: _options.UpdatesIncludePrerelease,
            cancellationToken);

    private async Task<GitHubRelease?> GetReleaseWithAssetAsync(
        string assetName,
        string requestedVersion,
        bool includePrerelease,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{_options.UpdatesOwner}/{_options.UpdatesRepository}/releases?per_page=100";
        ApplyGitHubAuthorization();
        using var response = await _downloadClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        InitialWebReleaseRetry.EnsureSuccess(response, DateTimeOffset.UtcNow);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        var releases = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
        var matchingReleases = releases?
            .Where(release => !release.Draft)
            .Where(release => includePrerelease || !release.Prerelease)
            .Where(release => release.Assets.Any(asset =>
                string.Equals(asset.Name, assetName, StringComparison.OrdinalIgnoreCase)));

        if (matchingReleases is null)
            return null;

        if (string.IsNullOrWhiteSpace(requestedVersion))
            return matchingReleases.FirstOrDefault();

        requestedVersion = QuasarReleaseVersion.Normalize(requestedVersion);
        return matchingReleases.FirstOrDefault(release =>
            string.Equals(
                QuasarReleaseVersion.Normalize(release.TagName),
                requestedVersion,
                StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyDictionary<string, string>> GetChecksumsAsync(GitHubRelease release, CancellationToken cancellationToken)
    {
        var asset = release.Assets.FirstOrDefault(asset => string.Equals(asset.Name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase));
        if (asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ApplyGitHubAuthorization();
        var text = await _downloadClient.GetStringAsync(asset.BrowserDownloadUrl, cancellationToken).ConfigureAwait(false);
        return ParseSha256Sums(text);
    }

    private void ApplyGitHubAuthorization()
    {
        var token = GitHubUpdateTokenReader.ReadToken(_logger);
        _sentGitHubToken = token.Length > 0;
        _downloadClient.DefaultRequestHeaders.Authorization = string.IsNullOrWhiteSpace(token)
            ? null
            : new AuthenticationHeaderValue("Bearer", token);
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

    private static bool IsNewerVersion(string candidate, string current) =>
        QuasarReleaseVersion.IsNewer(candidate, current);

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

        throw new InvalidOperationException($"Unsupported Quasar web archive format: {archivePath}");
    }

    private static void EnsureExecutableBit(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch
        {
        }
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

    private void EnsureActiveReleasePointerExists()
    {
        var existing = ReadActiveReleasePointer();
        if (existing is not null && IsReleasePointerUsable(existing, allowExternalPointer: !IsServiceMode()))
            return;

        if (existing is not null)
        {
            _logger.LogWarning(
                "Ignoring stale or unusable Quasar worker release pointer at {Path}.",
                MagnetarPaths.GetQuasarActiveReleasePath());
        }

        if (!TryBuildInitialReleasePointer(out var pointer))
        {
            _logger.LogWarning("Quasar launcher could not determine an initial worker release pointer.");
            return;
        }

        WriteActiveReleasePointer(pointer);
    }

    private void StartWatchingReleasePointer()
    {
        var directory = Path.GetDirectoryName(MagnetarPaths.GetQuasarActiveReleasePath())!;
        Directory.CreateDirectory(directory);

        _watcher = new FileSystemWatcher(directory)
        {
            Filter = Path.GetFileName(MagnetarPaths.GetQuasarActiveReleasePath()),
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
        };

        _watcher.Changed += HandleReleasePointerChanged;
        _watcher.Created += HandleReleasePointerChanged;
        _watcher.Renamed += HandleReleasePointerChanged;
        _watcher.EnableRaisingEvents = true;
    }

    private void HandleReleasePointerChanged(object sender, FileSystemEventArgs args)
    {
        CancellationTokenSource debounce;
        lock (_sync)
        {
            _reloadDebounce?.Cancel();
            _reloadDebounce?.Dispose();
            _reloadDebounce = new CancellationTokenSource();
            debounce = _reloadDebounce;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), debounce.Token);
                await ActivateCurrentReleaseAsync(force: false, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private async Task ActivateCurrentReleaseAsync(bool force, CancellationToken cancellationToken)
    {
        if (IsDrained())
            return;

        await _activationLock.WaitAsync(cancellationToken);
        try
        {
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            var pointer = ReadActiveReleasePointer();
            if (pointer is null)
                return;
            pointer = Normalize(pointer);
            WorkerProcessHandle? current;
            lock (_sync)
            {
                if (_isDrained || _isRestartingForBootstrapUpdate)
                    return;

                current = _currentWorker;
                if (!force &&
                    current is not null &&
                    !current.Process.HasExited &&
                    IsSameRelease(current.Release, pointer))
                {
                    ConfirmUpdateHealth();
                    return;
                }
            }

            if (current is not null && !IsSameRelease(current.Release, pointer))
                WriteActiveReleasePointer(current.Release, MagnetarPaths.GetQuasarActiveReleasePath() + ".previous");

            if (current is not null && !current.Process.HasExited)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_currentWorker, current))
                        _currentWorker = null;
                }

                await DrainAndRetireWorkerAsync(
                    current,
                    TimeSpan.FromSeconds(2),
                    stopManagedServers: false,
                    cancellationToken).ConfigureAwait(false);
            }

            if (IsDrained())
                return;

            var nextWorker = await StartWorkerAsync(pointer, cancellationToken).ConfigureAwait(false);
            if (nextWorker is null)
            {
                QuasarUpdateJournal.Fail("The requested UI failed health checks. Restoring the previous worker. Use update --retry.");
                if (current is not null && !IsSameRelease(current.Release, pointer))
                    _ = Task.Run(() => ActivateSpecificReleaseAsync(current.Release, CancellationToken.None), CancellationToken.None);

                return;
            }

            lock (_sync)
            {
                _currentWorker = nextWorker;
            }

            ConfirmUpdateHealth();
            RetainPreviousRelease(pointer, current?.Release);
            if (current is not null) TryDeleteFile(MagnetarPaths.GetQuasarActiveReleasePath() + ".previous");
            CleanupCompletedStagedUpdates(pointer);
            CleanupInactiveManagedWebReleases(pointer.WorkingDirectory);
            _logger.LogInformation("Activated Quasar worker version {Version} at {BaseUri}.", pointer.Version, nextWorker.BaseUri);
        }
        finally
        {
            _activationLock.Release();
        }
    }

    private async Task RestartCurrentWorkerAsync(CancellationToken cancellationToken)
    {
        if (IsDrained() || _isRestartingForBootstrapUpdate)
            return;

        await _activationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            var pointer = ReadActiveReleasePointer();
            if (pointer is null)
                return;

            pointer = Normalize(pointer);

            WorkerProcessHandle? current;
            lock (_sync)
            {
                if (_isDrained || _isRestartingForBootstrapUpdate)
                    return;

                current = _currentWorker;
                if (current is not null && ReferenceEquals(_currentWorker, current))
                    _currentWorker = null;
            }

            if (current is not null && !current.Process.HasExited)
            {
                await DrainAndRetireWorkerAsync(
                    current,
                    TimeSpan.FromSeconds(2),
                    stopManagedServers: false,
                    cancellationToken).ConfigureAwait(false);
            }

            if (IsDrained() || _isRestartingForBootstrapUpdate)
                return;

            var nextWorker = await StartWorkerAsync(pointer, cancellationToken).ConfigureAwait(false);
            if (nextWorker is null)
            {
                _logger.LogWarning("Quasar worker restart request could not start active release {Version}.", pointer.Version);
                return;
            }

            lock (_sync)
            {
                _currentWorker = nextWorker;
            }

            CleanupCompletedStagedUpdates(pointer);
            CleanupInactiveManagedWebReleases(pointer.WorkingDirectory);
            _logger.LogInformation("Restarted Quasar worker version {Version} at {BaseUri}.", pointer.Version, nextWorker.BaseUri);
        }
        finally
        {
            _activationLock.Release();
        }
    }

    private async Task ActivateSpecificReleaseAsync(QuasarActiveReleasePointer pointer, CancellationToken cancellationToken)
    {
        if (IsDrained())
            return;

        await _activationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var maintenance = await Quasar.Updates.QuasarMaintenanceLease.AcquireAsync(cancellationToken);
            if (IsDrained())
                return;

            var worker = await StartWorkerAsync(pointer, cancellationToken).ConfigureAwait(false);
            if (worker is null)
                return;

            lock (_sync)
            {
                _currentWorker = worker;
            }

            WriteActiveReleasePointer(pointer);
            TryDeleteFile(MagnetarPaths.GetQuasarActiveReleasePath() + ".previous");
            CleanupCompletedStagedUpdates(pointer);
            CleanupInactiveManagedWebReleases(pointer.WorkingDirectory);
            _logger.LogInformation("Rolled Quasar worker back to version {Version}.", pointer.Version);
        }
        finally
        {
            _activationLock.Release();
        }
    }

    private async Task<WorkerProcessHandle?> StartWorkerAsync(
        QuasarActiveReleasePointer pointer,
        CancellationToken cancellationToken,
        bool allowSafeModeRetry = true)
    {
        if (IsDrained())
            return null;

        if (string.IsNullOrWhiteSpace(pointer.FileName))
            return null;

        var resolvedFileName = pointer.FileName.Trim();
        var isDotNetHost = string.Equals(Path.GetFileNameWithoutExtension(resolvedFileName), "dotnet", StringComparison.OrdinalIgnoreCase);
        if (!isDotNetHost && !File.Exists(resolvedFileName))
        {
            _logger.LogWarning("Quasar worker binary does not exist at {Path}.", resolvedFileName);
            return null;
        }

        var workerBaseUri = new Uri(_options.BaseUrl);
        var workerWorkingDirectory = string.IsNullOrWhiteSpace(pointer.WorkingDirectory)
            ? Path.GetDirectoryName(resolvedFileName) ?? AppContext.BaseDirectory
            : pointer.WorkingDirectory;
        SyncInstallAppSettingsToWorker(workerWorkingDirectory);

        var startInfo = new ProcessStartInfo
        {
            FileName = resolvedFileName,
            Arguments = pointer.Arguments,
            WorkingDirectory = workerWorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        startInfo.Environment["QUASAR_OPEN_BROWSER_ON_START"] = "false";
        startInfo.Environment["QUASAR_HEADLESS"] = _foregroundOptions.Headless ? "true" : "false";
        startInfo.Environment["QUASAR_MODE"] = "service";
        startInfo.Environment["QUASAR_LAUNCHER_TOKEN"] = _launcherToken;
        startInfo.Environment["QUASAR_BOOTSTRAP_VERSION"] = _options.Version;
        startInfo.Environment["QUASAR_UNIFIED_UPDATES"] = "true";
        startInfo.Environment["QUASAR_COORDINATED_UPDATES"] = "true";
        startInfo.Environment["QUASAR_COORDINATED_ROLLBACKS"] = "true";
        startInfo.Environment["QUASAR_INSTALL_DIR"] = ResolveInstallDirectoryForWorker();
        startInfo.Environment["QUASAR_PRESERVE_SERVERS_ON_SHUTDOWN"] = _options.PreserveServersOnShutdown ? "true" : "false";
        startInfo.Environment["QUASAR_CONSOLE_LOGGING"] = "true";

        var diagnostics = Quasar.Diagnostics.DiagnosticStorage.Create(
            Path.Combine(MagnetarPaths.GetQuasarDirectory(), "Diagnostics"), Environment.MachineName.ToLowerInvariant(),
            _options.DiagnosticsDirectory);
        // Worker and Bootstrap must use the same resolved root to adopt launch-time crash evidence.
        startInfo.Environment["QUASAR_DIAGNOSTICS_DIRECTORY"] = diagnostics.RootDirectory;
        string? diagnosticDirectory = diagnostics.Configure(startInfo, new()
        {
            ["role"] = "quasar", ["deploymentRevision"] = pointer.Version,
            ["launchAttempt"] = Guid.NewGuid().ToString("N"),
        });
        Process process;
        try
        {
            process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException("Process.Start returned null for the Quasar worker.");
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed starting Quasar worker from {Path}.", resolvedFileName);
            return null;
        }

        diagnostics.Started(diagnosticDirectory, process);
        var worker = new WorkerProcessHandle(process, workerBaseUri, pointer, DateTimeOffset.UtcNow, diagnosticDirectory);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => HandleWorkerExited(worker);

        _ = PumpWorkerStreamAsync(process.StandardOutput, Console.Out, diagnosticDirectory);
        _ = PumpWorkerStreamAsync(process.StandardError, Console.Error, diagnosticDirectory);

        var healthy = await WaitForWorkerHealthyAsync(worker, cancellationToken);
        if (healthy)
        {
            ClearWorkerStartupFailures();
            return worker;
        }

        var safeModeMarkerCreated = RegisterWorkerStartupFailure("worker failed to become healthy");

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: false);
        }
        catch
        {
            //
        }

        process.Dispose();
        if (allowSafeModeRetry && safeModeMarkerCreated)
            return await StartWorkerAsync(pointer, cancellationToken, allowSafeModeRetry: false).ConfigureAwait(false);

        return null;
    }

    private static void SyncInstallAppSettingsToWorker(string workerDirectory)
    {
        if (string.IsNullOrWhiteSpace(workerDirectory))
            return;

        var sourcePath = ResolveInstallAppSettingsPath();
        if (string.IsNullOrWhiteSpace(sourcePath))
            return;

        var destinationPath = Path.Combine(workerDirectory, "appsettings.json");
        if (!File.Exists(sourcePath) || IsSamePath(sourcePath, destinationPath))
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(sourcePath, destinationPath, overwrite: true);
        }
        catch
        {
        }
    }

    private async Task<bool> WaitForWorkerHealthyAsync(WorkerProcessHandle worker, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            if (worker.Process.HasExited)
            {
                _logger.LogWarning("Quasar worker exited with code {ExitCode} before becoming healthy.", SafeGetExitCode(worker.Process));
                return false;
            }

            try
            {
                using var response = await _healthClient.GetAsync(new Uri(worker.BaseUri, "/api/health"), cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    var manifest = await _healthClient.GetFromJsonAsync<WebServiceDiscoveryManifest>(new Uri(worker.BaseUri, "/api/discovery"), cancellationToken);
                    if (manifest?.ProcessId == worker.Process.Id && !worker.Process.HasExited) return true;
                }
            }
            catch
            {
                //
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        _logger.LogWarning("Timed out waiting for Quasar worker at {BaseUri} to become healthy.", worker.BaseUri);
        return false;
    }

    private async Task DrainAndRetireWorkerAsync(
        WorkerProcessHandle worker,
        TimeSpan graceDelay,
        bool stopManagedServers,
        CancellationToken cancellationToken)
    {
        if (worker.DiagnosticDirectory is { } directory) Quasar.Diagnostics.DiagnosticCollector.ExpectExit(directory);
        try
        {
            var drainUri = new Uri(worker.BaseUri, $"/api/internal/drain?delaySeconds={(int)Math.Round(graceDelay.TotalSeconds)}&stopServers={stopManagedServers.ToString().ToLowerInvariant()}");
            using var request = new HttpRequestMessage(HttpMethod.Post, drainUri);
            request.Headers.Add("X-Quasar-Launcher-Token", _launcherToken);
            using var response = await _healthClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("Quasar worker drain request returned {StatusCode}.", response.StatusCode);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed requesting graceful drain for Quasar worker at {BaseUri}.", worker.BaseUri);
        }

        try
        {
            if (stopManagedServers)
            {
                await worker.Process.WaitForExitAsync(cancellationToken);
            }
            else
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(graceDelay + TimeSpan.FromSeconds(30));
                await worker.Process.WaitForExitAsync(timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!stopManagedServers && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!worker.Process.HasExited)
                    worker.Process.Kill(entireProcessTree: false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed force-retiring Quasar worker at {BaseUri}.", worker.BaseUri);
            }
        }
        finally
        {
            worker.Process.Dispose();
        }
    }

    private void HandleWorkerExited(WorkerProcessHandle worker)
    {
        var exitCode = SafeGetExitCode(worker.Process);
        if (worker.DiagnosticDirectory is { } directory)
            Quasar.Diagnostics.DiagnosticCollector.Exited(directory, exitCode, _isStopping || _isDrained || exitCode == 0);
        var shouldRestart = false;

        if (TryConsumeLauncherShutdownRequest())
        {
            lock (_sync)
            {
                if (ReferenceEquals(_currentWorker, worker))
                    _currentWorker = null;

                _isDrained = true;
            }

            _logger.LogInformation("Quasar worker requested shutdown; Bootstrap is exiting successfully without restarting the worker.");
            TryDisposeProcess(worker.Process);
            _shutdownRequested.TrySetResult();
            return;
        }

        lock (_sync)
        {
            if (!_isStopping && !_isDrained && ReferenceEquals(_currentWorker, worker))
            {
                _currentWorker = null;
                shouldRestart = true;
            }
        }

        if (shouldRestart)
        {
            if (exitCode != 0 &&
                DateTimeOffset.UtcNow - worker.StartedAtUtc <= WorkerQuickFailureWindow)
            {
                RegisterWorkerStartupFailure($"worker exited with code {exitCode} soon after startup");
            }

            _logger.LogWarning("Quasar worker at {BaseUri} exited with code {ExitCode}. Restarting active release.", worker.BaseUri, exitCode);
        }
        else
        {
            _logger.LogInformation("Quasar worker at {BaseUri} exited with code {ExitCode}.", worker.BaseUri, exitCode);
        }

        if (shouldRestart)
            _ = Task.Run(() => ActivateCurrentReleaseAsync(force: true, CancellationToken.None), CancellationToken.None);
    }

    private bool IsDrained()
    {
        lock (_sync)
        {
            return _isDrained;
        }
    }

    private bool RegisterWorkerStartupFailure(string reason)
    {
        var now = DateTimeOffset.UtcNow;
        int failureCount;
        lock (_sync)
        {
            _workerStartupFailures.Enqueue(now);
            while (_workerStartupFailures.Count > 0 &&
                   now - _workerStartupFailures.Peek() > WorkerCrashLoopWindow)
            {
                _workerStartupFailures.Dequeue();
            }

            failureCount = _workerStartupFailures.Count;
        }

        if (failureCount < WorkerCrashLoopSafeModeThreshold)
            return false;

        var markerPath = GetUiPluginSafeModeMarkerPath();
        if (File.Exists(markerPath))
            return false;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
            File.WriteAllText(
                markerPath,
                $"Bootstrap enabled Quasar UI plugin safe boot at {now:u} after {failureCount} worker startup failures in {WorkerCrashLoopWindow.TotalMinutes:0} minutes. Last failure: {reason}.{Environment.NewLine}");
            _logger.LogWarning(
                "Created Quasar UI plugin safe-mode marker at {MarkerPath} after {FailureCount} worker startup failures. LastFailure={Reason}",
                markerPath,
                failureCount,
                reason);
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed creating Quasar UI plugin safe-mode marker at {MarkerPath}.", markerPath);
            return false;
        }
    }

    private void ClearWorkerStartupFailures()
    {
        lock (_sync)
            _workerStartupFailures.Clear();
    }

    private static string GetUiPluginSafeModeMarkerPath() =>
        Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ui-plugins.safe-mode");

    private static int SafeGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static bool TryConsumeLauncherShutdownRequest()
    {
        var path = GetLauncherShutdownRequestPath();
        if (!File.Exists(path))
            return false;

        try
        {
            File.Delete(path);
        }
        catch
        {
        }

        return true;
    }

    private static bool TryConsumeWorkerRestartRequest()
    {
        var path = MagnetarPaths.GetQuasarWorkerRestartRequestPath();
        if (!File.Exists(path))
            return false;

        try
        {
            File.Delete(path);
        }
        catch
        {
        }

        return true;
    }

    private static void TryDisposeProcess(Process process)
    {
        try
        {
            process.Dispose();
        }
        catch
        {
        }
    }

    private static bool TryConsumeBootstrapUpdateRequest(out BootstrapUpdateRequest request)
    {
        request = new BootstrapUpdateRequest();
        var path = MagnetarPaths.GetQuasarBootstrapUpdateRequestPath();
        if (!File.Exists(path)) return false;
        try
        {
            request = JsonSerializer.Deserialize<BootstrapUpdateRequest>(File.ReadAllText(path), JsonOptions)
                ?? throw new InvalidDataException("Empty Bootstrap update request.");
            if (string.IsNullOrWhiteSpace(request.Version)) throw new InvalidDataException("Bootstrap request has no target version.");
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            // Persist malformed legacy requests too; do not silently consume them.
            var operation = QuasarUpdateJournal.Read() ?? new QuasarUpdateOperation();
            QuasarUpdateJournal.Write(operation with { Stage = UpdateStage.Failed, Message = "Invalid Bootstrap recovery request: " + exception.Message });
            QuarantineBootstrapRequest();
            return false;
        }
    }

    private static void QuarantineBootstrapRequest()
    {
        var path = MagnetarPaths.GetQuasarBootstrapUpdateRequestPath();
        if (File.Exists(path)) File.Move(path, path + ".completed", overwrite: true);
    }

    private void ConfirmUpdateHealth()
    {
        var operation = QuasarUpdateJournal.Read();
        if (operation?.Stage is not (UpdateStage.Restarting or UpdateStage.Healthy) || _currentWorker is not { } worker) return;
        var expectedWorker = operation.WebRelease?.Version ?? (string.IsNullOrWhiteSpace(operation.WorkerVersion) ? operation.Version : operation.WorkerVersion);
        if (!string.Equals(worker.Release.Version, expectedWorker, StringComparison.OrdinalIgnoreCase) ||
            operation.NeedsBootstrap && !string.Equals(_options.Version, operation.Version, StringComparison.OrdinalIgnoreCase)) return;
        if (LauncherReplacement.Phase(AppContext.BaseDirectory) == "attempted") LauncherReplacement.SetPhase(AppContext.BaseDirectory, "committed");
        QuasarUpdateJournal.Write(operation with { Stage = UpdateStage.Healthy, Message = $"Quasar {operation.Version} passed Bootstrap and worker health checks.",
            HealthyBootstrapPid = Environment.ProcessId, HealthyWorkerPid = worker.Process.Id,
            HealthyBootstrapStartedAtUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime(),
            HealthyWorkerStartedAtUtc = worker.Process.StartTime.ToUniversalTime() });
        QuarantineBootstrapRequest();
    }

    private static string GetLauncherShutdownRequestPath() =>
        Path.Combine(MagnetarPaths.GetQuasarDirectory(), "launcher-shutdown-request");

    private static QuasarActiveReleasePointer Normalize(QuasarActiveReleasePointer pointer)
    {
        return new QuasarActiveReleasePointer
        {
            Version = pointer.Version.Trim(),
            FileName = pointer.FileName.Trim(),
            Arguments = pointer.Arguments,
            WorkingDirectory = pointer.WorkingDirectory.Trim(),
            ActivatedAtUtc = pointer.ActivatedAtUtc == default ? DateTimeOffset.UtcNow : pointer.ActivatedAtUtc,
        };
    }

    private static bool IsSameRelease(QuasarActiveReleasePointer left, QuasarActiveReleasePointer right)
    {
        return string.Equals(left.Version, right.Version, StringComparison.OrdinalIgnoreCase)
               && string.Equals(left.FileName, right.FileName, StringComparison.OrdinalIgnoreCase)
               && string.Equals(left.Arguments, right.Arguments, StringComparison.Ordinal)
               && string.Equals(left.WorkingDirectory, right.WorkingDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private static QuasarActiveReleasePointer? ReadActiveReleasePointer(string? source = null)
    {
        try
        {
            var path = source ?? MagnetarPaths.GetQuasarActiveReleasePath();
            if (!File.Exists(path))
                return null;

            return JsonSerializer.Deserialize<QuasarActiveReleasePointer>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteActiveReleasePointer(QuasarActiveReleasePointer pointer, string? destination = null)
    {
        var path = destination ?? MagnetarPaths.GetQuasarActiveReleasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(pointer, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // All callers hold the cross-process maintenance lease. The previous pointer
    // remains available until its replacement has passed startup health checks.
    internal static void RequestRollback()
    {
        var path = MagnetarPaths.GetQuasarActiveReleasePath();
        var previous = ReadActiveReleasePointer(path + ".previous") ?? ReadActiveReleasePointer(path + ".rollback")
            ?? throw new InvalidOperationException("No previous healthy UI release is retained. Stage an older version from Updates instead.");
        if (string.IsNullOrWhiteSpace(previous.FileName) || string.IsNullOrWhiteSpace(previous.WorkingDirectory) ||
            previous.Version is null || previous.Arguments is null ||
            !IsReleasePointerUsable(previous, allowExternalPointer: false) || !Directory.Exists(previous.WorkingDirectory))
            throw new InvalidOperationException("The previous UI release is missing or unusable. Stage an older version from Updates instead.");
        var current = ReadActiveReleasePointer();
        if (current is not null && IsSameRelease(current, previous))
            throw new InvalidOperationException("The retained UI release is already selected.");
        WriteActiveReleasePointer(previous);
    }

    internal static void RetainPreviousRelease(QuasarActiveReleasePointer active, QuasarActiveReleasePointer? previous)
    {
        if (previous is not null && !IsSameRelease(active, previous))
            WriteActiveReleasePointer(previous, MagnetarPaths.GetQuasarActiveReleasePath() + ".rollback");
    }

    private static bool IsRetainedReleaseDirectory(string directory)
    {
        var path = MagnetarPaths.GetQuasarActiveReleasePath();
        return new[] { path + ".rollback", path + ".previous" }
            .Select(ReadActiveReleasePointer)
            .Any(release => release is not null && IsDirectoryWithin(release.WorkingDirectory, directory));
    }

    private static bool IsDirectoryWithin(string directory, string parent)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return IsSamePath(directory, parent) || Path.GetFullPath(directory).StartsWith(
            Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison);
    }

    // Called only after worker health succeeds, while holding the maintenance lease.
    internal void CleanupCompletedStagedUpdates(QuasarActiveReleasePointer activeRelease)
    {
        var stagingDirectory = MagnetarPaths.GetQuasarStagingDirectory();
        if (!Directory.Exists(stagingDirectory))
            return;

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(stagingDirectory))
            {
                var name = Path.GetFileName(directory);
                var isBootstrap = name.StartsWith("Bootstrap-", StringComparison.OrdinalIgnoreCase);
                var version = isBootstrap ? name["Bootstrap-".Length..] : name;
                var installedVersion = isBootstrap ? _options.Version : activeRelease.Version;
                // Ignore unrelated directories and releases still waiting to be applied.
                if (!Version.TryParse(version.Split('-')[0], out _) ||
                    !(string.Equals(QuasarReleaseVersion.Normalize(version), QuasarReleaseVersion.Normalize(installedVersion), StringComparison.OrdinalIgnoreCase) ||
                      QuasarReleaseVersion.IsNewer(installedVersion, version)))
                    continue;

                if (IsDirectoryWithin(activeRelease.WorkingDirectory, directory) ||
                    IsRetainedReleaseDirectory(directory))
                    continue;

                try
                {
                    Directory.Delete(directory, recursive: true);
                    _logger.LogInformation("Removed completed Quasar update payload {Path}.", directory);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(exception, "Could not remove completed Quasar update payload {Path}; cleanup will retry after the next worker start.", directory);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Could not enumerate staged Quasar update payloads at {Path}.", stagingDirectory);
        }
    }

    internal static void CleanupInactiveManagedWebReleases(string activeWorkingDirectory)
    {
        var releasesDirectory = MagnetarPaths.GetQuasarManagedWebServiceDirectory();
        if (!Directory.Exists(releasesDirectory))
            return;

        foreach (var directory in Directory.EnumerateDirectories(releasesDirectory))
        {
            if (IsDirectoryWithin(activeWorkingDirectory, directory) || IsRetainedReleaseDirectory(directory))
                continue;

            TryDeleteDirectory(directory);
        }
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

    private bool TryBuildInitialReleasePointer(out QuasarActiveReleasePointer pointer)
    {
        var envExe = FirstExistingFile("QUASAR_WEB_EXE", "MAGNETAR_WEB_EXE");
        if (!string.IsNullOrWhiteSpace(envExe))
        {
            pointer = new QuasarActiveReleasePointer
            {
                FileName = envExe,
                Arguments = string.Empty,
                WorkingDirectory = Path.GetDirectoryName(envExe) ?? AppContext.BaseDirectory,
                ActivatedAtUtc = DateTimeOffset.UtcNow,
            };
            return true;
        }

        var envDll = FirstExistingFile("QUASAR_WEB_DLL", "MAGNETAR_WEB_DLL");
        if (!string.IsNullOrWhiteSpace(envDll))
        {
            pointer = new QuasarActiveReleasePointer
            {
                FileName = "dotnet",
                Arguments = $"\"{envDll}\"",
                WorkingDirectory = Path.GetDirectoryName(envDll) ?? AppContext.BaseDirectory,
                ActivatedAtUtc = DateTimeOffset.UtcNow,
            };
            return true;
        }

        var packagedWorker = FindPackagedWorkerCandidate();
        if (!string.IsNullOrWhiteSpace(packagedWorker))
        {
            pointer = new QuasarActiveReleasePointer
            {
                FileName = packagedWorker,
                Arguments = string.Empty,
                WorkingDirectory = Path.GetDirectoryName(packagedWorker) ?? AppContext.BaseDirectory,
                ActivatedAtUtc = DateTimeOffset.UtcNow,
            };
            return true;
        }

        var candidateDll = FindWorkerCandidate("Quasar.dll");
        if (!string.IsNullOrWhiteSpace(candidateDll))
        {
            pointer = new QuasarActiveReleasePointer
            {
                FileName = "dotnet",
                Arguments = $"\"{candidateDll}\"",
                WorkingDirectory = Path.GetDirectoryName(candidateDll) ?? AppContext.BaseDirectory,
                ActivatedAtUtc = DateTimeOffset.UtcNow,
            };
            return true;
        }

        var candidateExe = FindWorkerCandidate("Quasar.exe");
        if (!string.IsNullOrWhiteSpace(candidateExe))
        {
            pointer = new QuasarActiveReleasePointer
            {
                FileName = candidateExe,
                Arguments = string.Empty,
                WorkingDirectory = Path.GetDirectoryName(candidateExe) ?? AppContext.BaseDirectory,
                ActivatedAtUtc = DateTimeOffset.UtcNow,
            };
            return true;
        }

        pointer = new QuasarActiveReleasePointer();
        return false;
    }

    private static string? FirstExistingFile(params string[] variableNames)
    {
        foreach (var variableName in variableNames)
        {
            var value = Environment.GetEnvironmentVariable(variableName);
            if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
                return value;
        }

        return null;
    }

    private static bool IsReleasePointerUsable(QuasarActiveReleasePointer pointer, bool allowExternalPointer)
    {
        pointer = Normalize(pointer);
        if (string.IsNullOrWhiteSpace(pointer.FileName))
            return false;

        var isDotNetHost = string.Equals(Path.GetFileNameWithoutExtension(pointer.FileName), "dotnet", StringComparison.OrdinalIgnoreCase);
        string workerPath;
        if (isDotNetHost)
        {
            if (!TryGetDotNetAssemblyArgument(pointer.Arguments, out var assemblyPath) ||
                !File.Exists(assemblyPath) ||
                IsCurrentBootstrapAssembly(assemblyPath))
            {
                return false;
            }

            workerPath = assemblyPath;
        }
        else
        {
            if (!File.Exists(pointer.FileName) || IsCurrentBootstrapExecutable(pointer.FileName))
                return false;

            workerPath = pointer.FileName;
        }

        return allowExternalPointer ||
               IsKnownReleasePath(workerPath) ||
               IsKnownReleasePath(pointer.WorkingDirectory) ||
               IsExplicitEnvironmentWorker(workerPath);
    }

    private static bool TryGetDotNetAssemblyArgument(string arguments, out string assemblyPath)
    {
        assemblyPath = string.Empty;
        var trimmed = arguments.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return false;

        if (trimmed[0] == '"')
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote <= 1)
                return false;

            assemblyPath = trimmed[1..endQuote];
            return true;
        }

        var separator = trimmed.IndexOf(' ', StringComparison.Ordinal);
        assemblyPath = separator < 0 ? trimmed : trimmed[..separator];
        return true;
    }

    private static bool IsCurrentBootstrapExecutable(string path)
    {
        var processPath = Environment.ProcessPath;
        return !string.IsNullOrWhiteSpace(processPath) &&
               string.Equals(Path.GetFullPath(path), Path.GetFullPath(processPath), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCurrentBootstrapAssembly(string path)
    {
        var entryAssemblyName = Assembly.GetEntryAssembly()?.GetName().Name;
        if (string.IsNullOrWhiteSpace(entryAssemblyName))
            return false;

        var entryAssemblyPath = Path.Combine(AppContext.BaseDirectory, $"{entryAssemblyName}.dll");
        return File.Exists(entryAssemblyPath) &&
               string.Equals(Path.GetFullPath(path), Path.GetFullPath(entryAssemblyPath), StringComparison.OrdinalIgnoreCase);
    }

    private bool IsServiceMode() =>
        _foregroundOptions.IsService ||
        string.Equals(Environment.GetEnvironmentVariable("QUASAR_MODE"), "service", StringComparison.OrdinalIgnoreCase);

    private static bool IsExplicitEnvironmentWorker(string workerPath)
    {
        var envExe = FirstExistingFile("QUASAR_WEB_EXE", "MAGNETAR_WEB_EXE");
        if (!string.IsNullOrWhiteSpace(envExe) &&
            string.Equals(Path.GetFullPath(workerPath), Path.GetFullPath(envExe), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var envDll = FirstExistingFile("QUASAR_WEB_DLL", "MAGNETAR_WEB_DLL");
        return !string.IsNullOrWhiteSpace(envDll) &&
               string.Equals(Path.GetFullPath(workerPath), Path.GetFullPath(envDll), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKnownReleasePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        foreach (var directory in EnumerateInstallCandidateDirectories())
        {
            if (IsPathUnder(path, Path.Combine(directory, "WebService")))
                return true;
        }

        return IsPathUnder(path, MagnetarPaths.GetQuasarManagedWebServiceDirectory());
    }

    private static bool IsPathUnder(string path, string root)
    {
        var fullPath = Path.GetFullPath(path);
        var fullRoot = Path.GetFullPath(root);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
            fullRoot += Path.DirectorySeparatorChar;

        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindPackagedWorkerCandidate()
    {
        foreach (var directory in EnumerateInstallCandidateDirectories())
        {
            foreach (var fileName in GetQuasarExecutableFileNames())
            {
                var candidate = Path.Combine(directory, "WebService", fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static string? ResolveInstallAppSettingsPath()
    {
        foreach (var directory in EnumerateInstallCandidateDirectories())
        {
            var candidate = Path.Combine(directory, "appsettings.json");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static string ResolveInstallDirectoryForWorker()
    {
        var explicitInstallDirectory = Environment.GetEnvironmentVariable("QUASAR_INSTALL_DIR");
        if (!string.IsNullOrWhiteSpace(explicitInstallDirectory))
            return Path.GetFullPath(explicitInstallDirectory.Trim());

        foreach (var directory in EnumerateInstallCandidateDirectories())
        {
            if (ContainsInstallAsset(directory))
                return directory;
        }

        return Path.GetFullPath(AppContext.BaseDirectory);
    }

    private static bool ContainsInstallAsset(string directory) =>
        File.Exists(Path.Combine(directory, LauncherExecutableFileName)) ||
        File.Exists(Path.Combine(directory, "install.sh")) ||
        File.Exists(Path.Combine(directory, "install.ps1")) ||
        Directory.Exists(Path.Combine(directory, "WebService"));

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

    private static IEnumerable<string> GetQuasarExecutableFileNames()
    {
        yield return OperatingSystem.IsWindows() ? "Quasar.exe" : "Quasar";
        yield return OperatingSystem.IsWindows() ? "Quasar" : "Quasar.exe";
    }

    private static string? FindWorkerCandidate(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            var direct = Path.Combine(directory.FullName, fileName);
            if (File.Exists(direct) &&
                !IsCurrentBootstrapExecutable(direct) &&
                !IsCurrentBootstrapAssembly(direct))
            {
                return direct;
            }

            var projectBin = Path.Combine(directory.FullName, "Quasar", "bin");
            if (Directory.Exists(projectBin))
            {
                var files = Directory.GetFiles(projectBin, fileName, SearchOption.AllDirectories);
                if (files.Length > 0)
                    return files[0];
            }
        }

        return null;
    }

    private static async Task PumpWorkerStreamAsync(StreamReader reader, TextWriter writer, string? diagnosticDirectory)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (line is null)
                    return;

                Quasar.Diagnostics.DiagnosticCollector.RecordOutput(diagnosticDirectory, line);
                await writer.WriteLineAsync(line);
            }
        }
        catch
        {
            // Worker exit closes the pipe; stop pumping silently.
        }
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        public bool Draft { get; set; }

        public bool Prerelease { get; set; }

        public IReadOnlyList<GitHubAsset> Assets { get; set; } = [];
    }

    private sealed class GitHubAsset
    {
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = string.Empty;
    }

    private sealed class BootstrapUpdateRequest
    {
        public Guid OperationId { get; set; }

        public string PackageDirectory { get; set; } = string.Empty;

        public string Version { get; set; } = string.Empty;

        public string AssetName { get; set; } = string.Empty;

        public string WorkerVersion { get; set; } = string.Empty;

        public QuasarActiveReleasePointer? WebRelease { get; set; }

        public bool AllowRollback { get; set; }

        public DateTimeOffset? RequestedAtUtc { get; set; }
    }

    private sealed record WorkerProcessHandle(Process Process, Uri BaseUri, QuasarActiveReleasePointer Release, DateTimeOffset StartedAtUtc, string? DiagnosticDirectory = null);
}

internal sealed record LauncherForegroundOptions(bool IsForeground, bool IsService = false, bool Headless = false);
