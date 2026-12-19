using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

/// <summary>
/// SE-2872: runs each prepared node's plugin configs through the node's own managed configuration check before the
/// preparation succeeds. Quasar records canonical.json in its own process. A plugin that reads a config default from
/// the node's environment (Performance 1.24.0 read <c>CLUSTER_NODE_ID</c>, SE-2866) records a different default from
/// the one the node computes, and every node then closes at Serving, after the cluster was stopped for the update.
/// For each node this Host starts itself (<c>deployment canonical-check</c>) with the environment that node is launched
/// with. The child loads the values the way the node does, with the bundle's PluginSdk and plugin DLLs, and compares
/// the SDK's SaveJson envelope with the recorded one through the SDK's own comparison.
/// </summary>
internal static class CanonicalConfigCheck
{
    private const string Configuration = "CLUSTER_PLUGIN_CONFIGURATION";
    private const string SdkPath = "Libraries/MagnetarInterim/PluginSdk.dll";
    private static readonly TimeSpan NodeTimeout = TimeSpan.FromMinutes(5);

    internal static async Task CheckAsync(ExecutionBundle bundle, string clusterId, string hostId, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        // The prefix lets a starting Host sweep a scratch folder this check left behind (ManagedPreparation.SweepTemporary).
        string scratch = Path.Combine(Path.GetTempPath(), "quasar-spec-" + Guid.NewGuid().ToString("N") + ".canonical");
        try
        {
            var checks = bundle.Manifest.Nodes
                .Select((node, i) => (node, start: StartInfo(bundle, clusterId, hostId, node, Path.Combine(scratch, i.ToString()))))
                .Where(check => check.start is not null).ToArray();
            if (checks.Length == 0) return;
            using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
            var results = await Task.WhenAll(checks.Select(async check =>
            {
                await gate.WaitAsync(token);
                try { return (check.node.NodeId, problems: await RunAsync(check.start!, token)); }
                finally { gate.Release(); }
            }));
            var failed = results.Where(result => result.problems.Count != 0).ToArray();
            ExecutionBundle.LogStep(clusterId, $"canonical config check ({checks.Length} nodes, {failed.Length} failed)", started);
            if (failed.Length == 0) return;
            throw new InvalidDataException(Message(failed));
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    /// <summary>The failure, with the nodes that found the same problems on one line: every node of a host usually
    /// finds the same ones.</summary>
    internal static string Message(IEnumerable<(string Node, List<string> Problems)> failed)
    {
        var message = new StringBuilder("Plugin configs fail the nodes' canonical config check, so every node would close at Serving.");
        foreach (var group in failed.GroupBy(result => string.Join("\n", result.Problems.Take(20))).Take(10))
        {
            string[] nodes = [.. group.Select(result => result.Node)];
            message.Append('\n').Append(string.Join(", ", nodes.Take(5)))
                .Append(nodes.Length > 5 ? $" and {nodes.Length - 5} more nodes:" : ":");
            foreach (string problem in group.Key.Split('\n'))
                message.Append("\n  ").Append(problem);
        }
        return message.ToString();
    }

    /// <summary>The check's command for <paramref name="node"/>, with the environment NodeActualizer launches it with,
    /// or null when the node has no managed plugin configuration.</summary>
    internal static ProcessStartInfo? StartInfo(ExecutionBundle bundle, string clusterId, string hostId, NodeSpawnSpec node,
        string runDirectory)
    {
        var plan = new Admin.NodePlan(node.SlotKey, hostId, node.Role, Admin.NodeGoal.Wanted, Admin.NodeObservation.Missing,
            null, Admin.IncumbentAction.None, null, 0, null, null, null, null, 0, false, true);
        string executable = NodeActualizer.ResolveBundlePath(bundle.Root, node.Executable);
        // Credentials can't change a config default, and a Host may not hold them yet when it prepares.
        var start = NodeActualizer.CreateStartInfo(new HostContract.HostAttachmentSpec(clusterId, "", ""), plan,
            node with { SecretEnvironment = null }, bundle.Root, Path.GetFullPath(runDirectory), "", "canonical-check",
            executable, bundle.Manifest.Revision);
        if (!start.Environment.TryGetValue(Configuration, out string? canonical) || string.IsNullOrWhiteSpace(canonical))
            return null;
        // With the canonical file set, the SDK would install it and wait for the loader instead of answering.
        foreach (string name in new[] { Configuration, Configuration + "_SHA256", "CLUSTER_PROCESS_IDENTITY_PATH",
                     "CLUSTER_GATEWAY_REGISTRY", HostContract.AgentSocketToken.EnvironmentVariable })
            start.Environment.Remove(name);
        var arguments = start.ArgumentList.ToArray();
        int ds64 = Array.IndexOf(arguments, "-ds64");
        string seed = Path.Combine(bundle.ConfigRoot ?? throw new InvalidDataException("A prepared bundle has a configuration root."),
            node.ConfigurationSeed ?? "config/" + node.SlotKey);
        start.ArgumentList.Clear();
        foreach (string argument in SelfCommand(start))
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add("deployment");
        start.ArgumentList.Add("canonical-check");
        start.ArgumentList.Add(canonical);
        start.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(executable)!, SdkPath));
        start.ArgumentList.Add(Path.Combine(seed, "Local"));
        if (ds64 >= 0 && ds64 + 1 < arguments.Length) start.ArgumentList.Add(arguments[ds64 + 1]);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        Directory.CreateDirectory(start.WorkingDirectory);
        return start;
    }

    // A published Host is one file; from a build (tests) it runs through dotnet.
    private static IEnumerable<string> SelfCommand(ProcessStartInfo start)
    {
#pragma warning disable IL3000 // Empty in a single-file app, which is what this tells apart.
        string assembly = typeof(CanonicalConfigCheck).Assembly.Location;
#pragma warning restore IL3000
        if (assembly.Length == 0)
        {
            start.FileName = Environment.ProcessPath!;
            return [];
        }
        start.FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } dotnet ? dotnet : "dotnet";
        return [assembly];
    }

    /// <summary>What the check of one node found wrong: its FAIL and ERROR lines with their differences, or why it
    /// gave no verdict. Empty when every config passes.</summary>
    private static async Task<List<string>> RunAsync(ProcessStartInfo start, CancellationToken token)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the canonical config check.");
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(NodeTimeout);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            token.ThrowIfCancellationRequested();
            return [$"the canonical config check did not finish in {NodeTimeout.TotalMinutes:0} minutes"];
        }
        if (process.ExitCode == 0) return [];
        string[] lines = (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var problems = lines.Where(line => !line.StartsWith("PASS ", StringComparison.Ordinal) && !line.StartsWith("RESULT", StringComparison.Ordinal))
            .Select(line => line.StartsWith('/') ? "   " + line : line).ToList();
        if (problems.Count == 0)
            problems.Add($"the canonical config check exited with {process.ExitCode}: "
                + string.Join(" ", (await error).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(5)));
        return problems;
    }

    /// <summary>
    /// The child: <c>deployment canonical-check CANONICAL PLUGINSDK LOCAL [PROBE...]</c>. For every plugin config in
    /// the canonical file it loads the values with PluginSdk's ConfigStorage.LoadJson, as a node does, and compares the
    /// SaveJson envelope with the canonical one through ManagedPluginConfiguration.Equivalent, the node's own
    /// comparison. Prints PASS, FAIL (with the differing paths) or ERROR per config type and a RESULT line; exits 0
    /// only when every config passes. Plugin assemblies resolve from the plugin folders, the PluginSdk folder and the
    /// probe folders (the Dedicated Server's), as the node's loader finds them.
    /// </summary>
    internal static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: Quasar.Host deployment canonical-check CANONICAL PLUGINSDK LOCAL [PROBE...]");
            return 2;
        }
        try { return Check(args); }
        catch (Exception exception)
        {
            Console.WriteLine($"ERROR {exception.GetBaseException().Message}");
            return 1;
        }
    }

    private static int Check(string[] args)
    {
        string local = Path.GetFullPath(args[2]);
        string[] dlls = Directory.Exists(local) ? Directory.GetFiles(local, "*.dll", SearchOption.AllDirectories) : [];
        var probe = new List<string> { Path.GetDirectoryName(Path.GetFullPath(args[1]))! };
        probe.AddRange(dlls.Select(dll => Path.GetDirectoryName(dll)!).Distinct());
        probe.AddRange(args.Skip(3));
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            foreach (string directory in probe)
            {
                string file = Path.Combine(directory, name.Name + ".dll");
                if (File.Exists(file)) return context.LoadFromAssemblyPath(file);
            }
            return null;
        };
        var sdk = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
        var storage = sdk.GetType("PluginSdk.Config.ConfigStorage", true)!;
        // A PluginSdk without the managed configuration check has nodes that don't check either.
        if (sdk.GetType("PluginSdk.Config.ManagedPluginConfiguration")?
                .GetMethod("Equivalent", BindingFlags.NonPublic | BindingFlags.Static) is not { } equivalent)
        {
            Console.WriteLine("RESULT PASS (this PluginSdk has no managed configuration check)");
            return 0;
        }
        var load = storage.GetMethod("LoadJson")!;
        var save = storage.GetMethod("SaveJson")!;
        var byHash = dlls.GroupBy(Hash).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        int failures = 0, passes = 0;
        using var document = JsonDocument.Parse(File.ReadAllText(args[0]));
        foreach (var plugin in document.RootElement.GetProperty("plugins").EnumerateArray())
        {
            List<JsonElement> configs = plugin.TryGetProperty("configurations", out var many) ? [.. many.EnumerateArray()]
                : plugin.TryGetProperty("configType", out _) ? [plugin] : [];
            if (configs.Count == 0) continue;
            string? id = plugin.GetProperty("id").GetString();
            if (!byHash.TryGetValue(plugin.GetProperty("assemblySha256").GetString() ?? "", out string? dll))
            {
                Console.WriteLine($"ERROR {id}: no DLL in {local} has the canonical assembly hash");
                failures++;
                continue;
            }
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
            foreach (var config in configs)
            {
                string? typeName = config.GetProperty("configType").GetString();
                string expected = config.GetProperty("configuration").GetRawText();
                string actual;
                try
                {
                    var type = assembly.GetType(typeName!, true)!;
                    object? value = load.MakeGenericMethod(type).Invoke(null, [expected]);
                    actual = (string)save.MakeGenericMethod(type).Invoke(null, [value])!;
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"ERROR {typeName}: {exception.GetBaseException().Message}");
                    failures++;
                    continue;
                }
                if ((bool)equivalent.Invoke(null, [expected, actual])!)
                {
                    Console.WriteLine($"PASS {typeName}");
                    passes++;
                    continue;
                }
                Console.WriteLine($"FAIL {typeName}");
                foreach (string difference in Differences("", JsonNode.Parse(expected), JsonNode.Parse(actual)).Take(20))
                    Console.WriteLine(difference);
                failures++;
            }
        }
        Console.WriteLine(failures == 0 ? $"RESULT PASS ({passes} configs)" : $"RESULT FAIL ({failures} of {failures + passes} configs)");
        return failures == 0 ? 0 : 1;
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>Where two envelopes differ, as JSON paths. Object member order doesn't matter, array order does.</summary>
    internal static IEnumerable<string> Differences(string path, JsonNode? canonical, JsonNode? plugin)
    {
        if (canonical is JsonObject a && plugin is JsonObject b)
        {
            foreach (string key in a.Select(pair => pair.Key).Union(b.Select(pair => pair.Key)))
            {
                if (!b.ContainsKey(key)) yield return $"{path}/{key}: only in the canonical";
                else if (!a.ContainsKey(key)) yield return $"{path}/{key}: only in the plugin";
                else
                    foreach (string difference in Differences(path + "/" + key, a[key], b[key]))
                        yield return difference;
            }
        }
        else if (canonical is JsonArray x && plugin is JsonArray y && x.Count == y.Count)
        {
            for (int i = 0; i < x.Count; i++)
                foreach (string difference in Differences($"{path}[{i}]", x[i], y[i]))
                    yield return difference;
        }
        else if (!JsonNode.DeepEquals(canonical, plugin))
            yield return $"{path}: canonical {canonical?.ToJsonString() ?? "null"}, plugin {plugin?.ToJsonString() ?? "null"}";
    }
}
