using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Microsoft.AspNetCore.Authorization;
using Quasar.Client.Fleet;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;
using Quasar.Services.PluginSdk;
using static Quasar.Services.Plugins.QuasarCoreOperations;

namespace Quasar.Services.Plugins;

public static class QuasarLivePluginDashboardOperations
{
    private static readonly QuasarOperationMetadata Read = new() { AgentAccess = QuasarAgentAccess.Denied, RequireDefaultPolicies = true, Effect = QuasarOperationEffect.Read };
    private static readonly string[] Edit = [QuasarPolicyNames.CanEditConfigs];
    private static readonly string[] View = [QuasarPolicyNames.CanView];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void AddQuasarLivePluginDashboardOperations(this IServiceCollection services)
    {
        services.AddQuasarOperation<EmptyRequest, LivePlugins>(PluginId, "liveplugins.list", View, async (caller, _, _) =>
        {
            var configs = caller.Services.GetRequiredService<PluginConfigService>();
            var servers = caller.Services.GetRequiredService<DedicatedServerCatalog>();
            var connected = caller.Services.GetRequiredService<AgentRegistry>().GetAgents().Where(a => a.IsConnected).ToArray();
            // Cluster nodes share one staged configuration, so the cluster is listed once instead of once per node.
            var agents = connected.Where(a => !a.IsCluster && configs.HasConfigs(a.AgentId))
                .Select(a => new ConfigAgent(a.AgentId, a.ConnectionId, AgentName(servers, a), a.HostDisplayName,
                    configs.GetConfigsForAgent(a.AgentId).Select(p => new AgentPlugin(p.PluginId, p.DisplayName)).ToArray(), a.UniqueNameKey)).ToArray();
            var auth = caller.Services.GetRequiredService<IAuthorizationService>();
            bool canEdit = (await auth.AuthorizeAsync(caller.User, null, QuasarPolicyNames.CanEditConfigs)).Succeeded;
            bool canManageClusters = (await auth.AuthorizeAsync(caller.User, null, QuasarPolicyNames.ClusterQuery)).Succeeded
                && (await auth.AuthorizeAsync(caller.User, null, QuasarPolicyNames.ClusterManage)).Succeeded;
            var profiles = caller.Services.GetRequiredService<QuasarConfigProfileCatalog>();
            var clusters = caller.Services.GetRequiredService<ClusterCatalog>().GetClusters()
                .Where(c => c.ActiveDeployment is not null && caller.User.CanQueryCluster(c.UniqueName))
                .Select(c => new ConfigCluster(c.UniqueName, string.IsNullOrWhiteSpace(c.DisplayName) ? c.UniqueName : c.DisplayName,
                    connected.Count(a => a.IsCluster && string.Equals(a.ClusterId, c.UniqueName, StringComparison.OrdinalIgnoreCase)), canManageClusters,
                    c.Preparation is { } prepared ? c.PreparedDeployment?.Revision ?? c.StagedRevision ?? ClusterDependencyService.DeploymentRevision(prepared) : null,
                    QuasarClusterDetailOperations.PreparedPlugins(c, profiles).Select(p => new ClusterPlugin(p.PluginId, p.ConfigType, p.DisplayName)).ToArray()))
                .ToArray();
            var supervisor = caller.Services.GetRequiredService<DedicatedServerSupervisor>();
            var standalone = servers.GetServers();
            var stopped = standalone.Where(s => !connected.Any(a => !a.IsCluster && string.Equals(a.UniqueNameKey, s.UniqueName, StringComparison.OrdinalIgnoreCase)))
                .Select(s =>
                {
                    var (captured, plugins) = configs.GetStored(s.UniqueName);
                    return new StoppedConfigServer(s.UniqueName, string.IsNullOrWhiteSpace(s.DisplayName) ? s.UniqueName : s.DisplayName,
                        supervisor.IsServerProcessActive(s.UniqueName), captured, plugins.Select(p => new AgentPlugin(p.PluginId, p.DisplayName)).ToArray());
                }).ToArray();
            return new(agents, clusters, canEdit, configs.Revision, caller.Services.GetRequiredService<PluginLogStream>().Revision, stopped,
                standalone.SelectMany(s => EditStatus(configs.GetEdits(s.UniqueName), s.UniqueName, canEdit)).ToArray());
        }, Read with { Description = "Lists connected and stopped standalone configuration providers, settings saved for stopped servers, and deployed clusters with their plugin names for the dashboard." });
        services.AddQuasarRead<PluginSelection>(PluginId, "liveplugins.schema", Edit, (caller, input, _) =>
        {
            var config = FindPlugin(caller, input);
            byte[] bytes = Encoding.UTF8.GetBytes(config.ConfigJson);
            return Task.FromResult(new QuasarRead(_ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)), "application/json",
                Length: bytes.Length));
        }, Read with { Description = "Reads the schema and current configuration of a selected standalone plugin." });
        services.AddQuasarUpload<PluginSelection, bool>(PluginId, "liveplugins.apply", Edit, AgentMessageLimits.MessageBytes, (caller, input, staged, _) =>
        {
            FindPlugin(caller, input);
            return Task.FromResult(new QuasarUpload<bool>(async token =>
            {
                using var reader = new StreamReader(staged, Encoding.UTF8, leaveOpen: true);
                var values = await reader.ReadToEndAsync(token);
                using var document = JsonDocument.Parse(values);
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw new QuasarOperationException(400, "Plugin values must be a JSON object.");
                await caller.EnsureAuthorizedAsync(token);
                FindPlugin(caller, input);
                try { await caller.Services.GetRequiredService<PluginConfigService>().UpdatePluginConfigAsync(input.AgentId, input.PluginId, values, input.ConnectionId, token); }
                catch (TimeoutException) { throw new QuasarOperationException(504, "The server has not confirmed the settings yet. It applies them once it is less busy; reload the page to check."); }
                catch (InvalidOperationException error) { throw new QuasarOperationException(409, error.Message); }
                return true;
            }));
        }, Read with { Effect = QuasarOperationEffect.Change, Description = "Applies new values to the selected standalone plugin on its original live connection." });
        services.AddQuasarRead<StoppedPluginSelection>(PluginId, "liveplugins.stopped.schema", Edit, (caller, input, _) =>
        {
            var (revision, config) = Stopped(() => caller.Services.GetRequiredService<PluginConfigService>()
                .GetStoppedConfig(StoppedServer(caller, input.UniqueName), input.PluginId));
            using var document = JsonDocument.Parse(config);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new StoppedPluginConfig(revision, document.RootElement), Json);
            return Task.FromResult(new QuasarRead(_ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)), "application/json",
                Length: bytes.Length));
        }, Read with { Description = "Reads the schema, last known configuration and pending changes of a plugin on a stopped standalone server." });
        services.AddQuasarUpload<StoppedPluginSave, bool>(PluginId, "liveplugins.stopped.save", Edit, AgentMessageLimits.MessageBytes, (caller, input, staged, _) =>
            Task.FromResult(new QuasarUpload<bool>(async token =>
            {
                JsonNode? values;
                try { values = await JsonNode.ParseAsync(staged, cancellationToken: token); }
                catch (JsonException) { throw new QuasarOperationException(400, "Plugin values must be a JSON object."); }
                if (values is not JsonObject document) throw new QuasarOperationException(400, "Plugin values must be a JSON object.");
                await caller.EnsureAuthorizedAsync(token);
                string server = StoppedServer(caller, input.UniqueName), user = caller.User.Identity?.Name ?? "web-ui";
                var configs = caller.Services.GetRequiredService<PluginConfigService>();
                if (!Stopped(() => caller.Services.GetRequiredService<DedicatedServerSupervisor>().TryWhileInactive(server,
                        () => configs.SavePending(server, input.PluginId, input.Revision, document, user))))
                    throw new QuasarOperationException(409, "The server is starting or running. Edit its live settings once it is connected.");
                return true;
            })), Read with { Effect = QuasarOperationEffect.Change, Description = "Saves plugin settings of a stopped standalone server for its next start." });
        services.AddQuasarOperation<StoppedPluginSelection, bool>(PluginId, "liveplugins.stopped.discard", Edit, (caller, input, _) =>
        {
            Stopped(() => { caller.Services.GetRequiredService<PluginConfigService>().Discard(StoppedServer(caller, input.UniqueName), input.PluginId); return true; });
            return Task.FromResult(true);
        }, Read with { Effect = QuasarOperationEffect.Change, Description = "Discards plugin settings saved for a server's next start, or dismisses their result." });
        services.AddQuasarOperation<PluginLookupRequest, PluginLookupResult>(PluginId, "liveplugins.lookup", Edit, async (caller, input, token) =>
        {
            var config = FindPlugin(caller, new PluginSelection(input.AgentId, input.ConnectionId, input.PluginId));
            var registry = caller.Services.GetRequiredService<AgentRegistry>();
            var agent = registry.GetAgents().First(a => a.IsConnected && a.AgentId == input.AgentId && a.ConnectionId == input.ConnectionId);
            return await LookupAsync(registry, agent, config.PluginId, config.ConfigType, input.Source, input.Query, input.Limit, token);
        }, Read with { Description = "Searches the live values a running plugin offers for a configuration field marked as a lookup." });
        services.AddQuasarRead<PluginLogRequest>(PluginId, "liveplugins.logs", View, (caller, input, _) =>
        {
            var logs = caller.Services.GetRequiredService<PluginLogStream>();
            var registry = caller.Services.GetRequiredService<AgentRegistry>();
            var servers = caller.Services.GetRequiredService<DedicatedServerCatalog>();
            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var agents = registry.GetAgents().ToLookup(a => a.TelemetryKey, StringComparer.OrdinalIgnoreCase);
            string? cluster = input.Server.StartsWith("cluster:", StringComparison.Ordinal) ? input.Server["cluster:".Length..] : null;
            foreach (var key in logs.GetUniqueNames())
            {
                var agent = agents[key].FirstOrDefault();
                if (cluster is not null && !string.Equals(agent?.ClusterId, cluster, StringComparison.OrdinalIgnoreCase)) continue;
                if (agent?.IsCluster == true && !caller.User.CanQueryCluster(agent.ClusterId)) continue;
                labels[key] = agent is null ? servers.GetServer(key)?.DisplayName ?? key : AgentName(servers, agent);
            }
            DateTimeOffset? from = input.Range switch
            {
                "all" => null, "7d" => DateTimeOffset.UtcNow.AddDays(-7), "1h" => DateTimeOffset.UtcNow.AddHours(-1), _ => DateTimeOffset.UtcNow.AddDays(-1),
            };
            var entries = logs.Query(new() { UniqueName = cluster is null ? input.Server : "", Plugin = input.Plugin, Level = input.Level, Text = input.Text, FromUtc = from, Limit = input.Limit })
                .Where(e => labels.ContainsKey(e.UniqueName)).ToArray();
            Func<PluginLogEntry, object> by = input.Sort switch
            { "server" => e => labels[e.UniqueName], "plugin" => e => e.Plugin, "level" => e => e.Level, _ => e => e.TimestampUtc };
            int size = Math.Clamp(input.PageSize, 1, 100);
            var sorted = input.Descending ? entries.OrderByDescending(by) : entries.OrderBy(by);
            var page = sorted.Skip(Math.Clamp(input.Page, 0, entries.Length / size) * size).Take(size)
                .Select(e => new PluginLogLine(e.TimestampUtc, labels[e.UniqueName], e.Level, e.Plugin, e.Message, e.Exception)).ToArray();
            var result = new PluginLogResult(page, entries.Length, labels.Select(p => new ConversionDestination(p.Key, p.Value)).ToArray(), logs.GetPlugins().ToArray());
            return Task.FromResult(new QuasarRead(_ => Task.FromResult<Stream>(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result, Json), writable: false)), "application/json"));
        }, Read with { Description = "Reads a filtered page of structured plugin logs from the worker." });
    }

    private static string StoppedServer(QuasarOperationContext caller, string uniqueName) =>
        caller.Services.GetRequiredService<DedicatedServerCatalog>().GetServer(uniqueName)?.UniqueName
            ?? throw new QuasarOperationException(404, "The server was not found.");

    private static T Stopped<T>(Func<T> action)
    {
        try { return action(); }
        catch (KeyNotFoundException error) { throw new QuasarOperationException(404, error.Message); }
        catch (ArgumentException error) { throw new QuasarOperationException(400, error.Message); }
        catch (InvalidOperationException error) { throw new QuasarOperationException(409, error.Message); }
    }

    private static IEnumerable<PluginConfigEditStatus> EditStatus(ServerPluginConfigEdits edits, string server, bool canEdit) =>
        edits.Pending.Select(p => new PluginConfigEditStatus(server, p.PluginId, p.DisplayName, true,
                canEdit ? [.. p.Options.Keys] : [], p.Error, [], [], []))
            .Concat(edits.Results.Select(r => new PluginConfigEditStatus(server, r.PluginId, r.DisplayName, false,
                canEdit ? r.Applied : [], null,
                canEdit ? [.. r.Replaced.Select(v => new PluginConfigReplacedValue(v.Key, v.Value?.ToJsonString() ?? "null"))] : [],
                canEdit ? r.Kept : [], canEdit ? r.Skipped : [])));

    private const int MaxLookupItems = 200;
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs one search on a <c>[Lookup]</c> config field of a plugin on a connected agent. The agent
    /// answers the reserved companion operation itself from the plugin's PluginSdk registry.
    /// </summary>
    internal static async Task<PluginLookupResult> LookupAsync(AgentRegistry registry, AgentRuntimeState agent, string pluginId, string? configType,
        string? source, string? query, int limit, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new QuasarOperationException(400, "A lookup source is required.");
        var request = new CompanionPluginRequest
        {
            PluginId = pluginId,
            Operation = ConfigLookupRequest.Operation,
            CorrelationId = Guid.NewGuid().ToString("N"),
            PayloadJson = JsonSerializer.Serialize(new ConfigLookupRequest
            {
                ConfigType = configType ?? string.Empty,
                Source = source,
                Query = (query ?? string.Empty).Trim(),
                Limit = Math.Clamp(limit, 1, MaxLookupItems),
            }, Json),
        };
        var command = new ServerCommandEnvelope
        {
            UniqueName = agent.UniqueNameKey,
            AgentId = agent.AgentId,
            ServerId = agent.ServerKey,
            CommandType = ServerCommandType.PluginRequest,
            Payload = JsonSerializer.Serialize(request, Json),
        };
        ServerCommandResult result;
        try { result = await registry.SendCommandAndWaitAsync(command, LookupTimeout, token); }
        catch (TimeoutException) { throw new QuasarOperationException(504, "The server did not answer the search in time."); }
        catch (InvalidOperationException error) { throw new QuasarOperationException(409, error.Message); }
        var response = string.IsNullOrWhiteSpace(result.Payload) ? null : JsonSerializer.Deserialize<CompanionPluginResponse>(result.Payload, Json);
        if (response is null || !result.Success || !response.Success)
            throw new QuasarOperationException(502, FirstNonEmpty(response?.Error, result.Message, "The search failed on the server."));
        var items = string.IsNullOrWhiteSpace(response.PayloadJson) ? null : JsonSerializer.Deserialize<PluginLookupResult>(response.PayloadJson, Json);
        return new PluginLookupResult((items?.Items ?? []).Where(i => !string.IsNullOrEmpty(i.Value)).Take(MaxLookupItems).ToArray());
    }

    private static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

    private static string AgentName(DedicatedServerCatalog servers, AgentRuntimeState agent)
    {
        if (agent.IsCluster) return $"{agent.ClusterId} / {agent.ClusterSlot} / {agent.ClusterNodeId} / epoch {agent.ClusterEpoch}";
        var name = servers.GetServer(agent.UniqueNameKey)?.DisplayName;
        return string.IsNullOrWhiteSpace(name) ? agent.ServerDisplayName : name;
    }

    private static PluginConfigData FindPlugin(QuasarOperationContext caller, PluginSelection input)
    {
        var registry = caller.Services.GetRequiredService<AgentRegistry>();
        var agent = registry.GetAgents().FirstOrDefault(a => a.IsConnected && a.AgentId == input.AgentId && a.ConnectionId == input.ConnectionId);
        if (agent is null) throw new QuasarOperationException(409, "The original agent connection is no longer available.");
        if (agent.IsCluster) throw new QuasarOperationException(403, "Manage plugin settings through the cluster.");
        return caller.Services.GetRequiredService<PluginConfigService>().GetConfigsForAgent(input.AgentId).FirstOrDefault(p => p.PluginId == input.PluginId)
            ?? throw new QuasarOperationException(404, "The plugin is no longer present.");
    }
}
