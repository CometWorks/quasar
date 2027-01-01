using System.Text.Json;
using Quasar.Models;
using Quasar.Services.Backup;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Analytics;
using Quasar.Services.Auth;

namespace Quasar.Services.Plugins;

/// <summary>Built-in consumers use the same operation boundary as plugins.</summary>
public static class QuasarCoreOperations
{
    public const string PluginId = "quasar.core";
    public sealed record AnalyticsRequest(long From, long To, string[] Servers, string[] Metrics, int MaxPoints = 1000);
    public sealed record BackupRequest(string? Name = null);
    public sealed record LogRequest(string UniqueName = "", string? Name = null);
    public sealed record EmptyRequest;
    public sealed record DashboardPermissionRequest(string Policy);
    public sealed record ServerRequest(string UniqueName = "");
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly QuasarOperationMetadata Read = new() { Effect = QuasarOperationEffect.Read };
    // Backup archives hold secrets and the Discord log is for admins only.
    private static readonly QuasarOperationMetadata ReadDeniedToAgents = Read with { AgentAccess = QuasarAgentAccess.Denied };

    public static void AddQuasarCoreOperations(this IServiceCollection services)
    {
        services.AddQuasarOperation<DashboardPermissionRequest, bool>(PluginId, "dashboard.permission", [QuasarPolicyNames.CanView],
            async (caller, input, _) =>
            {
                if (string.IsNullOrWhiteSpace(input.Policy) || input.Policy.Length > 128) return false;
                var policies = caller.Services.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider>();
                var policy = await policies.GetPolicyAsync(input.Policy);
                if (policy is null) return false;
                var authorization = caller.Services.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
                return (await authorization.AuthorizeAsync(caller.User, null, policy.Requirements)).Succeeded;
            }, ReadDeniedToAgents with { RequireDefaultPolicies = true, Description = "Checks the calling dashboard user's current permission." });
        services.AddQuasarPowerOperations();
        services.AddQuasarUiPluginDashboardOperations();
        services.AddQuasarLivePluginDashboardOperations();
        services.AddQuasarWorldDashboardOperations();
        services.AddQuasarFleetConsoleOperations();
        services.AddQuasarLogOperations();
        services.AddQuasarFleetDashboardOperations();
        services.AddQuasarServerImportOperations();
        services.AddQuasarServerOperations();
        services.AddQuasarHostDashboardOperations();
        services.AddQuasarConversionDashboardOperations();
        services.AddQuasarClusterSetupDashboardOperations();
        services.AddQuasarConfigOperations();
        services.AddQuasarPlayerOperations();
        services.AddQuasarBackupOperations();
        services.AddQuasarRestartScheduleOperations();
        services.AddQuasarAuditDashboard();
        services.AddQuasarNotificationDashboard();
        services.AddQuasarSetupDashboard();
        services.AddQuasarListingDashboard();
        services.AddQuasarAppearance();
        services.AddQuasarControlMode();
        services.AddQuasarSecurityDashboard();
        services.AddQuasarUpdatesDashboard();
        services.AddQuasarClusterDetail();
        services.AddQuasarClusterMaintenance();
        services.AddQuasarClusterOperations();
        services.AddQuasarEntityOperations();
        services.AddQuasarChatOperations();
        services.AddDiscordDashboardOperations();
        services.AddAccessDashboardOperations();
        services.AddPlayerDashboardOperations();
        services.AddAnalyticsDashboardOperations();
        services.AddQuasarActivityOperations();
        services.AddQuasarClusterControlOperations();
        services.AddQuasarRead<BackupRequest>(PluginId, "backup.read", [QuasarPolicyNames.CanManageSecurity],
            (caller, input, token) =>
            {
                var service = caller.Services.GetRequiredService<QuasarBackupService>();
                if (string.IsNullOrWhiteSpace(input.Name))
                {
                    var archive = service.CreateBackup(DateTimeOffset.Now);
                    return Task.FromResult(new QuasarRead(_ => Task.FromResult<Stream>(new MemoryStream(archive.Content, writable: false)),
                        "application/zip", archive.FileName, archive.Content.LongLength));
                }
                var path = service.ResolveBackupPath(input.Name) ?? throw new QuasarOperationException(404, "Backup not found.");
                return Task.FromResult(new QuasarRead(cancellation =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    try { return Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, QuasarSdkLimits.TransferBufferBytes, FileOptions.Asynchronous)); }
                    catch (IOException) { throw new QuasarOperationException(404, "Backup not found."); }
                }, "application/zip", Path.GetFileName(path), EnableRanges: true));
            }, ReadDeniedToAgents with { RequireDefaultPolicies = true, Description = "Downloads a Quasar backup archive by name, or a fresh configuration backup when no name is given." });
        services.AddQuasarOperation<AnalyticsRequest, AnalyticsSeriesResponse>(PluginId, "analytics.series.read", [QuasarPolicyNames.CanView],
            async (caller, input, token) =>
            {
                token.ThrowIfCancellationRequested();
                string[] sources = await QuasarFleetDashboardOperations.VisibleChartSources(caller, input.Servers);
                return caller.Services.GetRequiredService<AnalyticsSeriesService>().Build(
                    input.From, input.To, sources, input.Metrics ?? [], input.MaxPoints);
            }, Read with { Description = "Returns analytics time series of the given servers and metrics between two Unix times in milliseconds, at most maxPoints per series." });
        services.AddQuasarRead<LogRequest>(PluginId, "logs.server.read", [QuasarPolicyNames.CanView],
            (caller, input, token) => Task.FromResult(ReadLog(ResolveDedicatedServerLogPath(input.UniqueName,
                caller.Services.GetRequiredService<DedicatedServerCatalog>(), input.Name))), Read with { Description = "Downloads a server's Dedicated Server log file, the newest one unless a file name is given." });
        services.AddQuasarRead<LogRequest>(PluginId, "logs.magnetar.read", [QuasarPolicyNames.CanView],
            (caller, input, token) => Task.FromResult(ReadLog(ResolveMagnetarInfoLogPath(input.UniqueName,
                caller.Services.GetRequiredService<DedicatedServerCatalog>(), input.Name))), Read with { Description = "Downloads a server's Magnetar log file, the newest one unless a file name is given." });
        services.AddQuasarRead<LogRequest>(PluginId, "logs.discord.read", [QuasarPolicyNames.CanManageDiscord],
            (caller, input, token) => Task.FromResult(ReadLog(QuasarLoggingConfigurator.ResolveDiscordLogPath(
                caller.Services.GetRequiredService<WebServiceOptions>()))), ReadDeniedToAgents with { Description = "Downloads Quasar's Discord bot log." });
    }

    public static void MapQuasarCoreOperations(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapQuasarOperationRead("/api/backup/download", PluginId, "backup.read");
        endpoints.MapQuasarOperation("/api/backup/download/{name}", ["GET"], PluginId, "backup.read", http =>
            ValueTask.FromResult(JsonSerializer.SerializeToElement(new BackupRequest(http.Request.RouteValues["name"]?.ToString()))));
        endpoints.MapQuasarOperation("/api/analytics/series", ["GET"], PluginId, "analytics.series.read", http =>
        {
            var query = http.Request.Query;
            _ = long.TryParse(query["from"], out var from);
            _ = long.TryParse(query["to"], out var to);
            _ = int.TryParse(query["maxPoints"], out var maxPoints);
            return ValueTask.FromResult(JsonSerializer.SerializeToElement(new AnalyticsRequest(from, to,
                query["servers"].Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToArray(),
                query["metrics"].Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToArray(), maxPoints)));
        });
        foreach (var kind in new[] { "server", "magnetar" })
            endpoints.MapQuasarOperation("/api/servers/{uniqueName}/logs/" + kind + "/download", ["GET"], PluginId, "logs." + kind + ".read", http =>
                ValueTask.FromResult(JsonSerializer.SerializeToElement(new LogRequest(http.Request.RouteValues["uniqueName"]!.ToString()!, http.Request.Query["name"].FirstOrDefault()))));
        endpoints.MapQuasarOperationRead("/api/discord/log/download", PluginId, "logs.discord.read");
    }

    internal static DedicatedServerDefinition RequireServer(IServiceProvider services, string uniqueName) =>
        services.GetRequiredService<DedicatedServerCatalog>().GetServer(uniqueName?.Trim() ?? string.Empty)
        ?? throw NotFound(services, uniqueName?.Trim() ?? string.Empty);

    internal static bool JsonEquals(JsonElement left, object? right) =>
        System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(left.GetRawText()),
            JsonSerializer.SerializeToNode(right, Json));

    private static QuasarRead ReadLog(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new QuasarOperationException(404, "Log file not found.");
        return new(token =>
        {
            token.ThrowIfCancellationRequested();
            try { return Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { throw new QuasarOperationException(404, "Log file not found."); }
        }, "text/plain; charset=utf-8", Path.GetFileName(path));
    }

    internal const string ClusterHint =
        "use the cluster operations instead, such as cluster.status, cluster.start, cluster.stop, cluster.save, cluster.players, cluster.players.kick, cluster.players.ban and cluster.logs.tail";

    /// <summary>A standalone server operation's 404, saying so when the name is a cluster's.</summary>
    internal static QuasarOperationException NotFound(IServiceProvider services, string name, string clusterHint = ClusterHint) =>
        new(404, services.GetService<ClusterCatalog>()?.GetCluster(name) is null
            ? $"Server '{name}' not found."
            : $"'{name}' is a cluster, and this operation works only on standalone servers; {clusterHint}.");

    internal static string? ResolveDedicatedServerLogPath(string uniqueName, DedicatedServerCatalog catalog, string? fileName)
    {
        var server = catalog.GetServer(uniqueName);
        if (server is null)
            return null;

        var appDataPath = DedicatedServerPathResolver.Resolve(server).DedicatedServerAppDataPath;

        if (!Directory.Exists(appDataPath))
            return null;

        return ResolveLogPath(appDataPath, "SpaceEngineersDedicated*.log", fileName);
    }

    internal static string? ResolveMagnetarInfoLogPath(string uniqueName, DedicatedServerCatalog catalog, string? fileName)
    {
        var server = catalog.GetServer(uniqueName);
        if (server is null)
            return null;

        var appDataPath = DedicatedServerPathResolver.Resolve(server).MagnetarAppDataPath;

        if (!Directory.Exists(appDataPath))
            return null;

        return ResolveLogPath(appDataPath, "info*.log", fileName);
    }

    private static string? ResolveLogPath(string directory, string searchPattern, string? fileName)
    {
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var trimmedFileName = fileName.Trim();
            if (!string.Equals(trimmedFileName, Path.GetFileName(trimmedFileName), StringComparison.Ordinal) ||
                trimmedFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }

            return Directory.EnumerateFiles(directory, searchPattern, SearchOption.TopDirectoryOnly)
                .FirstOrDefault(path => string.Equals(
                    Path.GetFileName(path),
                    trimmedFileName,
                    StringComparison.OrdinalIgnoreCase));
        }

        return Directory.EnumerateFiles(directory, searchPattern, SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

}
