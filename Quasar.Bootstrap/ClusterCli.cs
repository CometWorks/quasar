using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CometWorks.ClusterGateway.AdminContract.V1;
using Magnetar.Protocol.Discovery;
using Magnetar.Protocol.Runtime;
using Quasar.Shared.Lobby;

namespace Quasar.Bootstrap;

internal static class ClusterCli
{
    private const string DefaultTokenVariable = "QUASAR_API_TOKEN";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task<int> RunAsync(string[] args, HttpMessageHandler? handler = null,
        TextWriter? stdout = null, TextWriter? stderr = null, CancellationToken cancellationToken = default)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        if (args.Skip(1).Any(static arg => arg is "--help" or "-h"))
        {
            WriteUsage(stdout);
            return 0;
        }

        if (!TryParse(args, stderr, out Options? options))
            return 2;

        string? baseUrl = options.BaseUrl ?? Environment.GetEnvironmentVariable("QUASAR_URL")
            ?? ReadDiscoveredBaseUrl();
        if (!TryNormalizeBaseUrl(baseUrl, out string? normalizedBaseUrl))
        {
            await stderr.WriteLineAsync("Quasar URL is required (--url, QUASAR_URL, or local discovery).");
            return 3;
        }

        if (string.IsNullOrWhiteSpace(options.TokenEnvironmentVariable))
        {
            await stderr.WriteLineAsync("Token environment variable name cannot be empty.");
            return 3;
        }
        if (!TryCreateRequest(options, normalizedBaseUrl!, stderr, out HttpRequestMessage? request,
                out bool mutation))
            return 2;

        string? token = Environment.GetEnvironmentVariable(options.TokenEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (mutation)
            request.Headers.TryAddWithoutValidation("Idempotency-Key", options.IdempotencyKey);

        using var client = handler == null ? new HttpClient() : new HttpClient(handler);
        client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        try
        {
            Guid? requestedUpdate = null;
            if (options.Wait && options.Positionals[0] == "update")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                requestedUpdate = body.RootElement.GetProperty("id").GetGuid();
            }
            Response response = await SendAsync(client, request, cancellationToken);
            if (response.ExitCode != 0)
            {
                await stdout.WriteLineAsync(response.Json);
                await stderr.WriteLineAsync($"HTTP {(int)response.StatusCode} ({response.StatusCode}).");
                return response.ExitCode;
            }

            if (options.Wait && response.OperationState == "Running")
            {
                if (response.OperationRoute == null)
                {
                    await stderr.WriteLineAsync("Mutation response did not identify an operation route.");
                    return 8;
                }
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(TimeSpan.FromSeconds(options.WaitTimeoutSeconds));
                try
                {
                    do
                    {
                        await Task.Delay(500, wait.Token);
                        using var poll = new HttpRequestMessage(HttpMethod.Get,
                            new Uri(new Uri(normalizedBaseUrl!), response.OperationRoute));
                        if (!string.IsNullOrWhiteSpace(token))
                            poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        response = await SendAsync(client, poll, wait.Token);
                        if (response.ExitCode != 0) break;
                    } while (response.OperationState == "Running");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await stderr.WriteLineAsync("Operation wait timed out.");
                    return 4;
                }
            }

            if (options.Wait && options.Positionals[0] == "update" && response.OperationState != "Failed")
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(TimeSpan.FromSeconds(options.WaitTimeoutSeconds));
                while (true)
                {
                    using var poll = new HttpRequestMessage(HttpMethod.Get, normalizedBaseUrl!.TrimEnd('/')
                        + "/api/v1/clusters/" + Uri.EscapeDataString(options.Positionals[1]) + "/update");
                    if (!string.IsNullOrWhiteSpace(token)) poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    response = await SendAsync(client, poll, wait.Token);
                    if (response.ExitCode != 0) break;
                    using var state = JsonDocument.Parse(response.Json);
                    var workflow = state.RootElement.GetProperty("data");
                    if (workflow.ValueKind != JsonValueKind.Object || workflow.GetProperty("id").GetGuid() != requestedUpdate)
                    {
                        await stderr.WriteLineAsync("The recorded update no longer matches the submitted workflow.");
                        return 8;
                    }
                    if (workflow.GetProperty("phase").GetString() == "Complete") break;
                    await Task.Delay(500, wait.Token);
                }
            }

            await stdout.WriteLineAsync(response.Json);
            if (response.ExitCode != 0)
            {
                await stderr.WriteLineAsync($"HTTP {(int)response.StatusCode} ({response.StatusCode}).");
                return response.ExitCode;
            }
            return response.OperationState == "Failed" ? 7 : 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await stderr.WriteLineAsync("Quasar request timed out.");
            return 4;
        }
        catch (HttpRequestException exception)
        {
            await stderr.WriteLineAsync("Quasar request failed: " + exception.Message);
            return 4;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            await stderr.WriteLineAsync(exception.Message);
            return 8;
        }
        finally
        {
            request.Dispose();
        }
    }

    private static async Task<Response> SendAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.SendAsync(request,
            HttpCompletionOption.ResponseContentRead, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.Headers.TryGetValues("X-Cluster-Gateway-Protocol", out IEnumerable<string>? versions)
            || !versions.SequenceEqual([AdminProtocol.Version.ToString()]))
            throw new InvalidDataException("Quasar returned an incompatible cluster protocol.");
        using JsonDocument document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("protocolVersion", out JsonElement protocol)
            || protocol.GetInt32() != AdminProtocol.Version)
            throw new InvalidDataException("Quasar returned an incompatible cluster envelope.");
        string json = JsonSerializer.Serialize(document.RootElement, JsonOptions);
        bool hasData = document.RootElement.TryGetProperty("data", out JsonElement data);
        string? state = hasData && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("state", out JsonElement stateElement)
            ? stateElement.GetString() : null;
        string? operationRoute = response.Headers.Location?.ToString();
        if (operationRoute == null && hasData && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("operationId", out JsonElement operationId))
        {
            string path = request.RequestUri!.AbsolutePath;
            int clusterEnd = path.IndexOf('/', "/api/v1/clusters/".Length);
            if (clusterEnd > 0)
                operationRoute = path[..clusterEnd] + "/operations/"
                    + Uri.EscapeDataString(operationId.GetString() ?? string.Empty);
        }
        int exitCode = response.IsSuccessStatusCode ? 0
            : response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? 5 : 6;
        return new Response(response.StatusCode, json, state, operationRoute, exitCode);
    }

    private static bool TryCreateRequest(Options options, string baseUrl, TextWriter stderr,
        out HttpRequestMessage request, out bool mutation)
    {
        request = null!;
        mutation = false;
        string[] values = options.Positionals;
        string command = values.ElementAtOrDefault(0)?.ToLowerInvariant() ?? string.Empty;
        string? cluster = values.ElementAtOrDefault(1);
        string ClusterRoute(string suffix) => $"/api/v1/clusters/{Uri.EscapeDataString(cluster!)}/{suffix}";
        string? route = command switch
        {
            "list" when values.Length == 1 => "/api/v1/clusters",
            "create" when values.Length == 2 => "/api/v1/clusters/",
            "deployment-prepare" when values.Length == 3 => ClusterRoute("deployment-preparation"),
            "release-update-prepare" when values.Length == 2 => ClusterRoute("release-update-preparation"),
            "world-files" when values.Length == 2 => ClusterRoute("world-files"),
            "world-files-prepare" when values.Length == 3 => ClusterRoute("world-files-preparation"),
            "regular-nodes-prepare" when values.Length is 3 or 4 => ClusterRoute("regular-nodes-preparation"),
            "backups" when values.Length == 2 => ClusterRoute("backups"),
            "backup" when values.Length == 3 => ClusterRoute("backups"),
            // A backup's snapshot ID prepares and restores it in one background operation; a JSON file is a prepared restore.
            "restore" when values.Length == 3 && IsSnapshotId(values[2]) => ClusterRoute("restore/run"),
            "restore" when values.Length == 3 => ClusterRoute("restore"),
            "recover" when values.Length == 3 => ClusterRoute("recover"),
            "conversion-review" when values.Length == 3 => ClusterRoute("convert/review/" + Uri.EscapeDataString(values[2])),
            "conversion-plugins" when values.Length == 2 => ClusterRoute("convert/plugins"),
            "convert-to-cluster" when values.Length == 3 => ClusterRoute("convert/from-server"),
            "convert-to-server" when values.Length == 3 => ClusterRoute("convert/to-server"),
            "conversion-status" when values.Length == 3 => ClusterRoute("conversions/" + Uri.EscapeDataString(values[2])),
            "update" when values.Length == 3 => ClusterRoute("update"),
            "update-status" when values.Length == 2 => ClusterRoute("update"),
            "update-abandon" when values.Length == 2 => ClusterRoute("update/abandon"),
            "roll" when values.Length == 2 => ClusterRoute("roll"),
            "roll-start" when values.Length == 2 => ClusterRoute("roll"),
            "roll-abort" when values.Length == 3 => ClusterRoute("roll/abort"),
            "gateway-swap" or "gateway-swap-back" or "gateway-swap-status" when values.Length == 2 => ClusterRoute("gateway/swap"),
            "roll-rollback" when values.Length == 3 => ClusterRoute("roll/rollback"),
            "roll-confirm" when values.Length == 2 => ClusterRoute("roll/confirm"),
            "diagnostics" when values.Length == 2 => ClusterRoute("diagnostics"),
            "handover-config" when values.Length == 2 => ClusterRoute("handover-config"),
            "artifacts" when values.Length == 2 => ClusterRoute("artifacts"),
            "artifact-backup" when values.Length == 3 => ClusterRoute("artifacts/" + Uri.EscapeDataString(values[2]) + "/backup"),
            "artifact" when values.Length == 3 => ClusterRoute("artifacts/" + Uri.EscapeDataString(values[2])),
            "health" when values.Length == 2 => ClusterRoute("health"),
            "status" when values.Length == 2 => ClusterRoute("status"),
            "lifecycle" when values.Length == 2 => ClusterRoute("lifecycle"),
            "plan" when values.Length == 2 => ClusterRoute("plan"),
            "recovery-readiness" when values.Length == 2 => ClusterRoute("recovery-readiness"),
            "config" when values.Length == 2 => ClusterRoute("config"),
            "rotation" when values.Length == 2 => ClusterRoute("rotation"),
            "lobby-set" when options.Move && values.Length is >= 6 and <= 8 => ClusterRoute("lobby"),
            "lobby-set" when options.Grid && values.Length is >= 4 and <= 7 => ClusterRoute("lobby"),
            "lobby-set" when !options.Move && !options.Grid && values.Length == 3 => ClusterRoute("lobby"),
            "rotation-set" when values.Length == 3 => ClusterRoute("rotation"),
            "client-diagnostics" when values.Length == 3 => ClusterRoute("client-diagnostics?node=" + Uri.EscapeDataString(values[2])),
            "package-release" when values.Length == 2 => ClusterRoute("package-release"),
            "package-stage" when values.Length == 4 => ClusterRoute("package"),
            "package-selection" when values.Length == 2 => ClusterRoute("package-selection"),
            "package-select" when values.Length == 5 => ClusterRoute("package-selection"),
            "dependency-candidate" or "dependencies" or "deployment-inputs" or "deployment" when values.Length == 2 => ClusterRoute(command),
            "dependencies-stage" when values.Length == 3 => ClusterRoute("dependencies"),
            "deployment-activate" when values.Length == 3 => ClusterRoute("deployment"),
            "capabilities" or "fleet" or "nodes" or "world-authority" or "snapshots" or "partitions" or "lobby" or "clients" or "gateway-operations" when values.Length == 2 => ClusterRoute(command),
            "lobby-site" when values.Length == 2 => ClusterRoute("lobby/site"),
            "units" when values.Length == 2 => ClusterRoute("units"),
            "unit" when values.Length == 3 && long.TryParse(values[2], System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out long unit) => ClusterRoute("units/" + unit.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            "unit-at" when values.Length == 5 && values[2..].All(v => double.TryParse(v, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _)) => ClusterRoute($"units/at?x={Uri.EscapeDataString(values[2])}&y={Uri.EscapeDataString(values[3])}&z={Uri.EscapeDataString(values[4])}"),
            "bans" when values.Length == 2 => ClusterRoute("admission/bans"),
            "events" when values.Length == 2 => ClusterRoute($"events?cursor={options.Cursor}&limit={options.Limit}"),
            "chat-history" when values.Length == 2 => ClusterRoute($"chat/history?cursor={options.Cursor}&limit={options.Limit}"),
            "command" when values.Length == 3 => ClusterRoute("commands"),
            "operation" when values.Length == 3 => ClusterRoute(
                "operations/" + Uri.EscapeDataString(values[2])),
            "goal" when values.Length == 3 => ClusterRoute("goal"),
            "purge" when values.Length == 2 => ClusterRoute("retained-data?confirmation=" + Uri.EscapeDataString(cluster!)),
            "gateway-restart" when values.Length == 2 => ClusterRoute("gateway/restart"),
            "gateway-recover" when values.Length == 2 => ClusterRoute("gateway/recover"),
            _ => null,
        };
        if (route == null)
        {
            WriteUsage(stderr);
            return false;
        }

        object? body = null;
        if (command == "package-stage")
        {
            body = new { version = values[2], sha256 = values[3] };
            mutation = true;
        }
        else if (command == "package-select")
        {
            if (!long.TryParse(values[4], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long revision)
                || revision < 0 || revision == long.MaxValue)
            {
                stderr.WriteLine("Package selection requires a non-negative expected revision.");
                return false;
            }
            body = new { version = values[2], sha256 = values[3], expectedRevision = revision };
            mutation = true;
        }
        else if (command == "goal")
        {
            string goal = values[2].ToLowerInvariant() switch
            {
                "on" => "On",
                "off" => "Off",
                _ => string.Empty,
            };
            if (goal.Length == 0)
            {
                stderr.WriteLine("Cluster goal must be on or off.");
                return false;
            }
            body = new { goal };
            mutation = true;
        }
        else if (command == "regular-nodes-prepare")
        {
            if (!int.TryParse(values[2], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int count) || count < 1)
            {
                stderr.WriteLine("Regular nodes must be a positive number.");
                return false;
            }
            body = new { regularNodes = count, hostId = values.Length == 4 ? values[3] : null };
            mutation = true;
        }
        else if (command == "world-files-prepare")
        {
            try { body = new { files = WorldFiles(values[2]) }; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                stderr.WriteLine("Cannot read world files: " + error.Message);
                return false;
            }
            mutation = true;
        }
        else if (command == "restore" && IsSnapshotId(values[2]))
        {
            body = new { snapshotId = Guid.Parse(values[2]), dependencies = options.Dependencies ?? "current" };
            mutation = true;
        }
        else if (command == "roll-start")
        {
            // SE-2095: the operation ID is the idempotency key's GUID when it is one, so a retry resumes the same roll.
            body = new { id = Guid.TryParse(options.IdempotencyKey, out Guid id) ? id : Guid.NewGuid() };
            mutation = true;
        }
        else if (command is "gateway-swap" or "gateway-swap-back")
        {
            // SE-2104: as roll-start, a GUID idempotency key is the operation ID, so a retry follows the same swap.
            body = new
            {
                id = Guid.TryParse(options.IdempotencyKey, out Guid id) ? id : Guid.NewGuid(),
                back = command == "gateway-swap-back",
            };
            mutation = true;
        }
        else if (command is "roll-abort" or "roll-rollback")
        {
            body = new { reason = values[2] };
            mutation = true;
        }
        else if (command is "gateway-restart" or "gateway-recover" or "artifact-backup" or "update-abandon" or "release-update-prepare" or "roll-confirm")
        {
            body = new { };
            mutation = true;
        }
        else if (command == "lobby-set" && options.Grid)
        {
            LobbyPosition? site = values.Length > 4 ? LobbyPositionText.Parse(string.Join(' ', values[4..])) : null;
            if (!long.TryParse(values[2], out var revision) || revision < 0 || !long.TryParse(values[3], out var grid) || grid <= 0
                || values.Length > 4 && site is null)
            {
                stderr.WriteLine("Use lobby-set NAME --grid REVISION GRID [POSITION]. POSITION is a GPS marker copied in game, or X Y Z in metres.");
                return false;
            }
            body = new LobbyUpdate(revision, grid, Position: site);
            mutation = true;
        }
        else if (command == "lobby-set" && options.Move)
        {
            var site = LobbyPositionText.Parse(string.Join(' ', values[5..]));
            if (!long.TryParse(values[2], out var revision) || revision < 0
                || !ulong.TryParse(values[3], out var partition) || partition == 0
                || !long.TryParse(values[4], out var grid) || grid <= 0 || site is null)
            {
                stderr.WriteLine("Use lobby-set NAME --move REVISION PARTITION GRID POSITION. POSITION is a GPS marker copied in game, or X Y Z in metres.");
                return false;
            }
            body = new LobbyUpdate(revision, grid, partition, Position: site);
            mutation = true;
        }
        else if (command is "rotation-set" or "lobby-set" or "command" or "dependencies-stage" or "deployment-activate" or "deployment-prepare" or "create" or "backup" or "restore" or "update" or "recover" or "convert-to-cluster" or "convert-to-server")
        {
            try
            {
                string file = values[command == "create" ? 1 : 2];
                string json = file == "-" ? Console.In.ReadToEnd() : File.ReadAllText(file);
                body = JsonSerializer.Deserialize<JsonElement>(json);
                mutation = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                stderr.WriteLine("Cannot read command JSON: " + error.Message);
                return false;
            }
        }
        if (mutation && string.IsNullOrWhiteSpace(options.IdempotencyKey))
        {
            stderr.WriteLine("Mutations require --idempotency-key <key>.");
            return false;
        }
        if (options.Dependencies is not null && !(command == "restore" && IsSnapshotId(values[2])))
        {
            stderr.WriteLine("--dependencies is valid only for restore with a backup's snapshot ID.");
            return false;
        }
        if (!mutation && command != "operation" && options.Wait)
        {
            stderr.WriteLine("--wait is valid only for mutations or operation polling.");
            return false;
        }

        request = new HttpRequestMessage(mutation ? HttpMethod.Put : HttpMethod.Get, baseUrl + route);
        if (command is "roll-start" or "roll-abort" or "roll-rollback" or "roll-confirm" or "gateway-swap" or "gateway-swap-back" or "gateway-restart" or "gateway-recover" or "artifact-backup" or "update-abandon" or "release-update-prepare" or "world-files-prepare" or "regular-nodes-prepare" or "command" or "create" or "deployment-prepare" or "backup" or "restore" or "update" or "recover" or "convert-to-cluster" or "convert-to-server") request.Method = HttpMethod.Post;
        // Not an operation: it ends the deleted cluster's operation history itself, so it takes no idempotency key.
        if (command == "purge") request.Method = HttpMethod.Delete;
        if (body != null) request.Content = JsonContent.Create(body, options: JsonOptions);
        return true;
    }

    private static bool IsSnapshotId(string value) => Guid.TryParse(value, out _) && !File.Exists(value);

    /// <summary>The files under <paramref name="folder"/> as world Storage files: folder/MOD/FILE is Storage/MOD/FILE.</summary>
    internal static object[] WorldFiles(string folder)
    {
        string root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("World files folder not found: " + folder);
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => (object)new { path = "Storage/" + Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'),
                content = File.ReadAllBytes(file) }).ToArray();
    }

    private static bool TryParse(string[] args, TextWriter stderr, out Options options)
    {
        string? baseUrl = null, tokenVariable = DefaultTokenVariable, idempotencyKey = null, dependencies = null;
        Guid? requestId = null;
        int timeout = 30, limit = 100;
        int? waitTimeout = null;
        long cursor = 0;
        bool wait = false, move = false, grid = false;
        var positionals = new List<string>();
        for (int index = 1; index < args.Length; index++)
        {
            string argument = args[index];
            if (argument == "--move") { move = true; continue; }
            if (argument == "--grid") { grid = true; continue; }
            if (argument == "--wait") { wait = true; continue; }
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                positionals.Add(argument);
                continue;
            }
            if (index + 1 >= args.Length)
            {
                stderr.WriteLine($"Option {argument} requires a value.");
                options = null!;
                return false;
            }
            string value = args[++index];
            switch (argument)
            {
                case "--cursor" when long.TryParse(value, out long parsedCursor) && parsedCursor >= 0: cursor = parsedCursor; break;
                case "--limit" when int.TryParse(value, out int parsedLimit) && parsedLimit is >= 1 and <= 500: limit = parsedLimit; break;
                case "--url": baseUrl = value; break;
                case "--token-env": tokenVariable = value; break;
                case "--idempotency-key": idempotencyKey = value; break;
                case "--dependencies" when value is "current" or "backup": dependencies = value; break;
                case "--request-id" when Guid.TryParse(value, out Guid parsed): requestId = parsed; break;
                case "--timeout" when int.TryParse(value, out int seconds) && seconds is >= 1 and <= 3600:
                    timeout = seconds; break;
                case "--wait-timeout" when int.TryParse(value, out int seconds) && seconds is >= 1 and <= 86400:
                    waitTimeout = seconds; break;
                default:
                    stderr.WriteLine($"Invalid option or value: {argument}");
                    options = null!;
                    return false;
            }
        }
        if ((move || grid) && (move && grid || !string.Equals(positionals.FirstOrDefault(), "lobby-set", StringComparison.OrdinalIgnoreCase)))
        {
            stderr.WriteLine("Use either --move or --grid, and only with lobby-set.");
            options = null!;
            return false;
        }
        // A restore copies whole worlds: following one takes hours, not the default 15 minutes (SE-1988).
        bool restore = positionals.Count == 3 && positionals[0].Equals("restore", StringComparison.OrdinalIgnoreCase);
        options = new Options(baseUrl, tokenVariable, idempotencyKey, requestId,
            timeout, wait, waitTimeout ?? (restore ? 4 * 3600 : 900), positionals.ToArray(), cursor, limit, dependencies, move, grid);
        return true;
    }

    private static bool TryNormalizeBaseUrl(string? value, out string? normalized)
    {
        normalized = null;
        if (!Uri.TryCreate(value?.Trim().TrimEnd('/'), UriKind.Absolute, out Uri? uri)
            || uri.Scheme is not ("http" or "https")) return false;
        normalized = uri.ToString().TrimEnd('/');
        return true;
    }

    private static string? ReadDiscoveredBaseUrl()
    {
        try
        {
            string path = MagnetarPaths.GetWebServiceManifestPath();
            return File.Exists(path)
                ? JsonSerializer.Deserialize<WebServiceDiscoveryManifest>(File.ReadAllText(path), JsonOptions)?.BaseUrl
                : null;
        }
        catch { return null; }
    }

    private static void WriteUsage(TextWriter writer) => writer.WriteLine(
        "Usage: Quasar cluster <list|create|conversion-review|conversion-plugins|convert-to-cluster|convert-to-server|conversion-status|deployment-prepare|release-update-prepare|world-files|world-files-prepare|regular-nodes-prepare|backups|backup|restore|update|update-status|update-abandon|roll|roll-start|roll-abort|roll-rollback|roll-confirm|gateway-swap|gateway-swap-back|gateway-swap-status|diagnostics|handover-config|artifacts|artifact|artifact-backup|health|status|lifecycle|plan|recovery-readiness|config|rotation|rotation-set|client-diagnostics|package-release|package-stage|package-selection|package-select|dependency-candidate|dependencies|dependencies-stage|deployment-inputs|deployment|deployment-activate|capabilities|fleet|nodes|world-authority|snapshots|partitions|units|unit|unit-at|lobby|lobby-site|lobby-set|clients|events|chat-history|bans|gateway-operations|operation|goal|purge|gateway-restart|gateway-recover|recover|command> [cluster] [value] [--url URL] [--token-env NAME] [--idempotency-key KEY] [--cursor N] [--limit N] [--wait] [--wait-timeout SECONDS] (roll-start rolls the running cluster onto its prepared deployment, one component, node by node; roll-abort takes a reason; roll-rollback REASON rolls the recorded roll back, and once it is rolled back the same command drops the candidate; roll-confirm makes the rolled candidate the active deployment once the World Authority runs it; gateway-swap moves the Gateway alone onto the prepared deployment by a quick reconnect, gateway-swap-back back onto the active one; restore takes a backup's snapshot ID and runs prepare and restore as one background operation that --wait follows, onto the cluster's current dependency freeze unless --dependencies backup asks for the backup's own, or a prepared restore's JSON file; command, lobby-set, rotation-set, dependencies-stage, deployment-activate, convert-to-cluster and convert-to-server take a JSON file or - for stdin; lobby-set NAME --grid REVISION GRID [POSITION] places any grid in a new lobby partition, at an automatic site unless a position is given; lobby-set NAME --move REVISION PARTITION GRID POSITION relocates an existing station on older Gateways; POSITION is a quoted GPS marker copied in game, or X Y Z in metres; world-files-prepare takes a folder holding the world's Storage/ files; regular-nodes-prepare takes COUNT [HOST]; unit takes a unit ID and unit-at X Y Z in meters (units=v1 Gateways); package-stage takes VERSION SHA256; package-select takes VERSION SHA256 EXPECTED_REVISION; purge deletes what a deleted cluster left behind so its ID can be set up again)");

    private sealed record Options(string? BaseUrl, string TokenEnvironmentVariable,
        string? IdempotencyKey, Guid? RequestId, int TimeoutSeconds, bool Wait,
        int WaitTimeoutSeconds, string[] Positionals, long Cursor, int Limit, string? Dependencies, bool Move, bool Grid);
    private sealed record Response(HttpStatusCode StatusCode, string Json, string? OperationState,
        string? OperationRoute, int ExitCode);
}
