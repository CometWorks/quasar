using System.Text.Json;
using Quasar.Client.Fleet;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;

namespace Quasar.Services.Plugins;

public static class QuasarFleetConsoleOperations
{
    private static readonly QuasarOperationMetadata Read = new() { Effect = QuasarOperationEffect.Read, AgentAccess = QuasarAgentAccess.Denied, RequireDefaultPolicies = true };
    public static void AddQuasarFleetConsoleOperations(this IServiceCollection services)
    {
        services.AddQuasarOperation<ConsoleLogRequest, ConsoleFiles>(QuasarCoreOperations.PluginId, "fleet.console.files", [QuasarPolicyNames.CanView],
            (caller, input, _) => Task.FromResult(List(caller, input)), Read with { Description = "Lists available Dedicated Server or Magnetar log files for a configured standalone server." });
        services.AddQuasarRead<ConsoleLogRequest>(QuasarCoreOperations.PluginId, "fleet.console.read", [QuasarPolicyNames.CanView],
            (caller, input, _) =>
            {
                var selected = List(caller, input).Files.FirstOrDefault(f => f.FileName == input.Name);
                if (selected is null) throw new QuasarOperationException(404, "The selected log file no longer exists.");
                return Task.FromResult(new QuasarRead(async token =>
                {
                    object result = input.Mode switch
                    {
                        "latest" => await ConsoleLogReader.ReadWindowAsync(selected.Path, null, token),
                        "window" => await ConsoleLogReader.ReadWindowAsync(selected.Path, Math.Max(0, input.Start), token),
                        "lines" => await ConsoleLogReader.ReadAppendedLinesAsync(selected.Path, input.Offset, token),
                        "pick" => await ConsoleLogReader.ReadLinesAtAsync(selected.Path,
                            (input.Lines ?? []).Distinct().Order().Take(ConsoleLogReader.WindowLines).ToArray(), token),
                        "errors" => await ConsoleLogReader.ReadErrorsAsync(selected.Path, token),
                        "time" => await ConsoleLogReader.FindTimeAsync(selected.Path, input.Query ?? "", token),
                        "search" => string.IsNullOrEmpty(input.Query)
                            ? new LogSearchResult([], false)
                            : LogMatcher.TryCreate(input.Query, input.Regex, input.CaseSensitive, out var matcher, out var error)
                                ? await ConsoleLogReader.SearchAsync(selected.Path, matcher, token)
                                : new LogSearchResult([], false, error),
                        _ => throw new QuasarOperationException(400, "Unknown console read mode."),
                    };
                    return new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result, JsonSerializerOptions.Web), writable: false);
                }, "application/json"));
            }, Read with { Description = "Streams a selected log window or its appended lines, and finds text, times and errors in the whole log." });
    }

    private static ConsoleFiles List(QuasarOperationContext caller, ConsoleLogRequest input)
    {
        var def = caller.Services.GetRequiredService<DedicatedServerCatalog>().GetServer(input.Server) ?? throw new QuasarOperationException(404, "Server not found.");
        var paths = DedicatedServerPathResolver.Resolve(def);
        var (directory, pattern) = input.Kind switch
        {
            "server" => (paths.DedicatedServerAppDataPath, "SpaceEngineersDedicated*.log"),
            "magnetar" => (paths.MagnetarAppDataPath, "info*.log"),
            _ => throw new QuasarOperationException(400, "Choose the server or Magnetar log."),
        };
        if (!Directory.Exists(directory)) return new(directory, []);
        var files = new DirectoryInfo(directory).EnumerateFiles(pattern).Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new LogFileInfo(f.FullName, f.Name, f.Length, f.LastWriteTimeUtc)).ToArray();
        return new(directory, files);
    }
}
