using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Quasar.ClusterDeployment;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Host;

/// <summary>The world cannot be converted as it stands. Nothing was changed; retrying will not help.</summary>
internal sealed class UnitConversionRefusedException(string message) : InvalidOperationException(message);

internal sealed record ConverterRun(string Dll, string[] Arguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>
/// The one-time conversion of a partition world into world units on the Gateway Host, with the new release's own tools
/// (cluster Docs/GhostGrids.md, "Converting a world"): <c>--convert-units plan</c>, <c>MagnetarWorld to-units</c>, then
/// <c>--convert-units apply</c>. <see cref="PrepareAsync"/> runs everything that only reads the world, outside the execution
/// gate and before any Host switches; <see cref="CheckActivation"/> returns the apply step, which activation runs inside
/// its transaction.
/// </summary>
internal sealed class UnitConversion(string stateDirectory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromHours(1);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Runs one packaged .NET tool; returns its exit code and the end of its output.</summary>
    internal Func<ConverterRun, CancellationToken, Task<(int Exit, string Output)>> RunTool { get; init; } = RunProcessAsync;

    private sealed record Prepared(string BundleSha256, string RegistrySha256, string Output, string Summary);
    private sealed record PlanSave(string Id, string[]? Locations);
    private sealed record PlanFile(bool Converted = false, PlanSave[]? Saves = null, string[]? Problems = null);
    private sealed record Counts(int Units = 0, int Grids = 0, int SavesWithUnnamedSubtypes = 0,
        Dictionary<string, long>? Dropped = null);
    private sealed record ResultFile(string[]? Problems = null, Counts? Counts = null);

    private string Root(string clusterId) => Path.Combine(stateDirectory, "unit-conversions",
        ExecutionBundle.Hash(Encoding.UTF8.GetBytes(clusterId)));

    // Exists from the registry's copy until its conversion is done.
    private string Applying(string clusterId) => Path.Combine(Root(clusterId), "applying");
    private string RegistryCopy(string clusterId) => Path.Combine(Root(clusterId), "registry-before");

    internal static string RegistryDirectory(BundleManifest manifest) =>
        Path.Combine(manifest.RuntimeRoot!, "gateway", "registry");

    internal static bool UnitsBundle(BundleManifest manifest) =>
        manifest.ArtifactRoot is { } root && UnitsRelease.Is(Path.Combine(root, "Package"));

    /// <summary>The bundle runs units only and its Gateway already has a registry, which may still hold partitions.</summary>
    internal static bool Applies(BundleManifest candidate) => candidate.Gateway is not null && candidate.RuntimeRoot is not null
        && UnitsBundle(candidate) && File.Exists(Path.Combine(RegistryDirectory(candidate), "registry.db"));

    /// <summary>Whether activating <paramref name="candidate"/> over <paramref name="installed"/> is expected to convert.</summary>
    internal static bool Expected(BundleManifest candidate, BundleManifest? installed) =>
        Applies(candidate) && (installed is null || !UnitsBundle(installed));

    /// <summary>What can be checked while the old cluster still runs.</summary>
    internal static void Preflight(BundleManifest candidate)
    {
        string root = candidate.ArtifactRoot!;
        foreach (string required in new[] { RegistryTool(root), WorldTool(root) })
            if (!File.Exists(required))
                throw new UnitConversionRefusedException($"The new cluster release cannot convert the world: {required} is missing on this host.");
        if (!Directory.Exists(GameBinaries(root)))
            throw new UnitConversionRefusedException($"The new cluster release cannot convert the world: {GameBinaries(root)} is missing on this host.");
        RequireSpace(candidate.RuntimeRoot!);
    }

    // The registry is copied before apply, grows with the units and to-units writes every grid once more.
    private static void RequireSpace(string runtime)
    {
        long registry = Size(Path.Combine(runtime, "gateway", "registry"), "*");
        long saves = Size(Path.Combine(runtime, "nodes"), "*.mps");
        long needed = registry * 3 + saves * 2 + 512L * 1024 * 1024;
        if (OperatingSystem.IsWindows()) return;
        long free = new DriveInfo(runtime).AvailableFreeSpace;
        if (free < needed)
            throw new UnitConversionRefusedException($"Converting the world needs about {needed / (1024 * 1024)} MiB free "
                + $"on the Gateway host; {runtime} has {free / (1024 * 1024)} MiB.");
    }

    private static long Size(string directory, string pattern) => !Directory.Exists(directory) ? 0
        : new DirectoryInfo(directory).EnumerateFiles(pattern,
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Sum(file => file.Length);

    /// <summary>Plans and converts into a work directory. Reads the registry and the saves; changes neither.</summary>
    internal async Task<HostContract.HostUnitConversion> PrepareAsync(string clusterId, ExecutionBundle candidate,
        string bundleSha256, BundleManifest? installed, string? installedConfigRoot, CancellationToken token)
    {
        var manifest = candidate.Manifest;
        if (!Applies(manifest)) return new(clusterId, false, null);
        await _gate.WaitAsync(token);
        try
        {
            string root = Root(clusterId);
            Directory.CreateDirectory(root);
            // An earlier attempt's output describes a world that may have moved on.
            foreach (string old in Directory.GetDirectories(root, "attempt-*")) Directory.Delete(old, true);
            File.Delete(Applying(clusterId));
            File.Delete(Path.Combine(root, "prepared.json"));
            string work = Path.Combine(root, "attempt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var plan = await PlanAsync(manifest, work, installed, token);
            if (plan is null)
            {
                Directory.Delete(work, true);
                return new(clusterId, false, null);
            }
            Preflight(manifest);
            var missing = (plan.Saves ?? []).Where(save => save.Locations?.Any(File.Exists) != true).ToArray();
            if (missing.Length != 0)
                throw new UnitConversionRefusedException($"{missing.Length} of {plan.Saves!.Length} partition saves are not on the Gateway host "
                    + $"(first: {missing[0].Id}). A cluster on several hosts needs every host's saves readable there; convert it by hand.");

            var environment = WorldEnvironment(manifest, candidate.ConfigRoot, installedConfigRoot, work);
            string planPath = Path.Combine(work, "plan.json");
            await ConvertAsync(manifest, planPath, Path.Combine(work, "dry"), environment, ["--dry-run"], token);
            string output = Path.Combine(work, "out");
            var counts = await ConvertAsync(manifest, planPath, output, environment, [], token);

            string summary = $"World converted to units: {counts.Units} units, {counts.Grids} grids"
                + (counts.Dropped is not { Count: > 0 } dropped ? "."
                    : "; dropped by design: " + string.Join(", ", dropped.Select(d => $"{d.Value} {d.Key.Replace("MyObjectBuilder_", "")}")) + ".");
            Write(Path.Combine(root, "prepared.json"),
                new Prepared(bundleSha256, RegistryHash(manifest), output, summary));
            return new(clusterId, true, summary);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Activation's check, before it writes anything. Returns the step that converts, to run while the Gateway
    /// is stopped and before the new bundle is attached, or null when there is nothing to convert.</summary>
    internal Action? CheckActivation(string clusterId, ExecutionBundle candidate, string bundleSha256, BundleManifest? installed)
    {
        var manifest = candidate.Manifest;
        string root = Root(clusterId);
        string record = Path.Combine(root, "prepared.json");
        var prepared = File.Exists(record) ? JsonSerializer.Deserialize<Prepared>(File.ReadAllBytes(record), Json) : null;
        if (prepared?.BundleSha256 != bundleSha256) prepared = null;
        // The Host died while it converted: the activation it replays starts over from the copied registry. Checked
        // before Applies, because a restore that was itself interrupted leaves no registry.db.
        if (prepared is not null && File.Exists(Applying(clusterId))) RestoreRegistry(clusterId, manifest);
        if (!Applies(manifest)) return null;
        if (prepared is not null && prepared.RegistrySha256 == RegistryHash(manifest))
            return () => Apply(clusterId, manifest, prepared);
        if (!Expected(manifest, installed)) return null;
        string work = Path.Combine(root, "attempt-check");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        try
        {
            if (PlanAsync(manifest, work, installed, CancellationToken.None).GetAwaiter().GetResult() is null) return null;
        }
        finally { Directory.Delete(work, true); }
        throw new UnitConversionRefusedException("This cluster release runs world units only, and the world has not been converted. "
            + "Apply it with a managed update, which converts the world with a backup.");
    }

    // Null when there is nothing to convert.
    private async Task<PlanFile?> PlanAsync(BundleManifest manifest, string work, BundleManifest? installed, CancellationToken token)
    {
        string planPath = Path.Combine(work, "plan.json");
        var (exit, output) = await RunTool(new(RegistryTool(manifest.ArtifactRoot!),
            ["--convert-units", "plan", RegistryDirectory(manifest), planPath], new Dictionary<string, string>()), token);
        var plan = File.Exists(planPath) ? JsonSerializer.Deserialize<PlanFile>(File.ReadAllBytes(planPath), Json) : null;
        if (exit == 0 && plan is { Converted: true }) return null;
        string problems = plan?.Problems is { Length: > 0 } listed ? string.Join("; ", listed.Take(10)) : output.Trim();
        // The converter checks for a clean shutdown before it looks at the format. A units release only ever
        // runs a converted registry, so an unclean stop of one is its Gateway's recovery, not ours.
        if (exit != 0 && installed is not null && UnitsBundle(installed)
            && problems.Contains("no clean shutdown", StringComparison.Ordinal)) return null;
        if (exit != 0 || plan?.Saves is null || plan.Problems is { Length: > 0 })
            throw new UnitConversionRefusedException("The unit converter refused the registry: " + problems);
        return plan;
    }

    private async Task<Counts> ConvertAsync(BundleManifest manifest, string plan, string output,
        IReadOnlyDictionary<string, string> environment, string[] extra, CancellationToken token)
    {
        var (exit, text) = await RunTool(new(WorldTool(manifest.ArtifactRoot!), ["to-units", plan, output, .. extra], environment), token);
        string path = Path.Combine(output, "result.json");
        var result = File.Exists(path) ? JsonSerializer.Deserialize<ResultFile>(File.ReadAllBytes(path), Json) : null;
        // Checked first: a dry run counts unnamed subtypes without listing them as problems.
        if (result?.Counts is { SavesWithUnnamedSubtypes: > 0 } unnamed)
            throw new UnitConversionRefusedException($"{unnamed.SavesWithUnnamedSubtypes} partition saves hold blocks or items of mods that "
                + "the new deployment does not include; converting would lose them. Prepare the deployment with every mod the world uses.");
        if (result?.Problems is { Length: > 0 } problems)
            throw new UnitConversionRefusedException($"The world cannot be converted without loss ({problems.Length} problems): "
                + string.Join("; ", problems.Take(10)));
        if (exit != 0 || result?.Counts is not { } counts)
            throw new UnitConversionRefusedException("The unit converter failed: " + text.Trim());
        return counts;
    }

    private void Apply(string clusterId, BundleManifest manifest, Prepared prepared)
    {
        string registry = RegistryDirectory(manifest);
        string backup = RegistryCopy(clusterId);
        if (Directory.Exists(backup)) Directory.Delete(backup, true);
        CopyFiles(registry, backup);
        Write(Applying(clusterId), prepared.BundleSha256);
        long started = Stopwatch.GetTimestamp();
        try
        {
            var (exit, output) = RunTool(new(RegistryTool(manifest.ArtifactRoot!),
                ["--convert-units", "apply", registry, prepared.Output], new Dictionary<string, string>()), CancellationToken.None)
                .GetAwaiter().GetResult();
            if (exit != 0) throw new UnitConversionRefusedException(output.Trim());
        }
        catch (Exception error)
        {
            RestoreRegistry(clusterId, manifest);
            throw new UnitConversionRefusedException("The unit converter could not apply the conversion, and the registry was restored: "
                + error.Message);
        }
        ExecutionBundle.LogStep(clusterId, "activation: world unit conversion", started);
        Console.Error.WriteLine($"cluster={clusterId} {prepared.Summary} The registry from before it is in {backup}.");
        File.Delete(Path.Combine(Root(clusterId), "prepared.json"));
        File.Delete(Applying(clusterId));
        Directory.Delete(Path.GetDirectoryName(prepared.Output)!, true);
    }

    // The Gateway is stopped: put back the files the converter opened.
    private void RestoreRegistry(string clusterId, BundleManifest manifest)
    {
        string registry = RegistryDirectory(manifest);
        foreach (string file in Directory.GetFiles(registry, "registry.db*")) File.Delete(file);
        CopyFiles(RegistryCopy(clusterId), registry);
        File.Delete(Applying(clusterId));
    }

    internal void Delete(string clusterId)
    {
        if (Directory.Exists(Root(clusterId))) ClusterStagingSweep.DeleteTree(Root(clusterId));
    }

    private static void CopyFiles(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string RegistryHash(BundleManifest manifest)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 20];
        foreach (string name in new[] { "registry.db", "registry.db-wal" })
        {
            string path = Path.Combine(RegistryDirectory(manifest), name);
            if (!File.Exists(path)) continue;
            using var stream = File.OpenRead(path);
            for (int read; (read = stream.Read(buffer)) > 0;) hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string RegistryTool(string root) => Path.Combine(root, "Package/registry/ClusterRegistry.dll");
    private static string WorldTool(string root) => Path.Combine(root, "Package/tools/MagnetarWorld/MagnetarWorld.dll");
    private static string GameBinaries(string root) => Path.Combine(root, "Dependencies/payload/DedicatedServer/DedicatedServer64");

    // A modded world's subtypes resolve only from its mods; without them to-units would write modded blocks away.
    // Every copy of the mods this Host has, so a mod the new deployment drops is still named.
    private static IReadOnlyDictionary<string, string> WorldEnvironment(BundleManifest manifest, string configRoot,
        string? installedConfigRoot, string work)
    {
        var mods = new List<string>();
        foreach (string? root in new[] { configRoot, installedConfigRoot })
            if (root is not null)
                mods.Add(Path.Combine(root, "seed/world-authority/Mods"));
        string nodes = Path.Combine(manifest.RuntimeRoot!, "nodes");
        if (Directory.Exists(nodes))
            mods.AddRange(Directory.GetDirectories(nodes).Select(node => Path.Combine(node, "data/Mods")));
        string ds = GameBinaries(manifest.ArtifactRoot!);
        return new Dictionary<string, string>
        {
            ["SPACE_ENGINEERS_BIN64"] = ds,
            ["SPACE_ENGINEERS_ROOT"] = Path.GetDirectoryName(ds)!,
            ["MAGNETAR_WORLD_LOG"] = Path.Combine(work, "magnetar-world.log"),
            ["MAGNETAR_WORLD_MODS"] = string.Join(Path.PathSeparator, mods.Where(Directory.Exists).Distinct()),
        };
    }

    private static void Write<T>(string path, T value)
    {
        using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        { stream.Write(JsonSerializer.SerializeToUtf8Bytes(value, Json)); stream.Flush(true); }
        File.Move(path + ".tmp", path, true);
    }

    private static async Task<(int Exit, string Output)> RunProcessAsync(ConverterRun run, CancellationToken token)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(run.Dll);
        foreach (string argument in run.Arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in run.Environment) start.Environment[name] = value;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ToolTimeout);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the packaged unit converter.");
        var output = TailAsync(process.StandardOutput, deadline.Token);
        var error = TailAsync(process.StandardError, deadline.Token);
        try { await process.WaitForExitAsync(deadline.Token); }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (!token.IsCancellationRequested)
                throw new UnitConversionRefusedException($"The unit converter ran longer than {ToolTimeout.TotalMinutes:0} minutes.");
            throw;
        }
        string failure = await error, text = await output;
        return (process.ExitCode, failure.Trim().Length != 0 ? failure : text);
    }

    private static async Task<string> TailAsync(StreamReader reader, CancellationToken token)
    {
        char[] buffer = new char[8192];
        string tail = "";
        for (int read; (read = await reader.ReadAsync(buffer, token)) != 0;)
        {
            tail += new string(buffer, 0, read);
            if (tail.Length > 4096) tail = tail[^4096..];
        }
        return tail;
    }
}
