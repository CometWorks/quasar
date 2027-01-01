using System.Text.Json;
using Quasar.Client.Fleet;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;
using Quasar.Services.CentralLogs;

namespace Quasar.Services.Plugins;

/// <summary>The Logs page: one feed over the logs of servers and cluster nodes. Agents have the narrower tail operations.</summary>
internal static class QuasarLogOperations
{
    private static readonly QuasarOperationMetadata Read = new() { Effect = QuasarOperationEffect.Read, AgentAccess = QuasarAgentAccess.Denied, RequireDefaultPolicies = true };
    private static readonly string[] View = [QuasarPolicyNames.CanView];

    internal static void AddQuasarLogOperations(this IServiceCollection services)
    {
        services.AddQuasarRead<QuasarCoreOperations.EmptyRequest>(QuasarCoreOperations.PluginId, "logs.sources", View, async (caller, _, _) =>
        {
            var sources = await CentralLogSources.ListAsync(caller);
            return Json(new LogSources([.. sources.Select(source => source.Info)], CentralLogSources.RemoteNodes(sources)));
        }, Read with { Description = "Lists the server and cluster logs the caller may read, with their files." });
        services.AddQuasarRead<LogQuery>(QuasarCoreOperations.PluginId, "logs.query", View, async (caller, input, token) =>
            Json(await new CentralLogReader(caller.Services, await CentralLogSources.ListAsync(caller), Checked(input)).ReadPageAsync(token)),
            Read with { Description = "Reads a page of entries from the selected logs in time order: the newest ones, those logged since a page, or those before it." });
        services.AddQuasarRead<LogQuery>(QuasarCoreOperations.PluginId, "logs.export", View, async (caller, input, token) =>
        {
            input = Checked(input) with { After = null, Before = null };
            var sources = await CentralLogSources.ListAsync(caller);
            var reader = new CentralLogReader(caller.Services, sources, input);
            var owner = sources.FirstOrDefault(source => string.Equals(source.Info.Owner, input.Owner, StringComparison.OrdinalIgnoreCase))?.Info.OwnerName;
            return new QuasarRead(async cancellation => await reader.ExportAsync(Describe(owner, input), cancellation), "text/plain; charset=utf-8", FileName(owner));
        }, Read with { Description = "Downloads the newest entries of the selected logs that match the filters as a text file." });
    }

    private static LogQuery Checked(LogQuery input) =>
        input.After is { Positions: null } or { Epoch: null } || input.Before is { Positions: null } or { Epoch: null }
            || (input.After ?? input.Before)?.Positions.Any(position => position?.Source is null) == true
            ? throw new QuasarOperationException(400, "The log position is invalid.") : input;

    private static string Describe(string? owner, LogQuery query) => string.Join(", ", new[]
    {
        owner ?? "All servers and clusters",
        string.IsNullOrEmpty(query.Node) ? null : "node " + query.Node,
        string.IsNullOrEmpty(query.Kind) ? null : LogKinds.Name(query.Kind),
        string.IsNullOrEmpty(query.File) ? null : query.File,
        string.IsNullOrEmpty(query.Level) ? null : query.Level + " and above",
        string.IsNullOrWhiteSpace(query.Text) ? null : $"containing \"{query.Text.Trim().ReplaceLineEndings(" ")}\"",
        query.Until is { } until ? $"until {until.UtcDateTime:yyyy-MM-dd HH:mm:ss}Z" : null,
    }.Where(part => part is not null));

    private static string FileName(string? owner)
    {
        var name = new string([.. (owner ?? "all").Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').Take(40)]).Trim('-');
        return $"quasar-logs-{(name.Length == 0 ? "selection" : name)}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.txt";
    }

    private static QuasarRead Json<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, QuasarCoreOperations.Json);
        return new(_ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)), "application/json", Length: bytes.Length);
    }
}
