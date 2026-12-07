using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;
using Quasar.ClusterDeployment;

namespace Quasar.Services;

/// <summary>
/// A plugin the operator supplies already built, listed in prebuilt-plugins.json with the SHA-256 of every
/// file in its folder. The folder is named after the plugin id and holds <c>&lt;id&gt;.dll</c>, its
/// dependencies, and the <c>&lt;id&gt;.xml</c> manifest, which pins the DLL's SHA-256 in <c>AssemblySha256</c>
/// for Magnetar. Servers that select it get a verified copy in Magnetar's <c>Local/&lt;id&gt;/</c>.
/// </summary>
public sealed record QuasarPrebuiltPlugin(string Id, string Folder, IReadOnlyDictionary<string, string> Files)
{
    public const string FileName = "prebuilt-plugins.json";

    /// <summary>
    /// In a server's Magnetar folder: the ids Quasar staged into its <c>Local</c> folder, each with the file list it
    /// verified. Staging removes the copies of ids it no longer stages, server backups leave them out, and a cluster
    /// export must ship the same files.
    /// </summary>
    public const string StagedFileName = "prebuilt-plugins-staged.json";

    private const string ListHelp = "Each entry is { \"folder\": \"/absolute/path/<id>\", \"files\": { \"<relative path>\": \"<sha256>\" } }, "
        + "and files lists every file in the folder with its SHA-256 as 64 lowercase hexadecimal characters.";
    private static readonly Regex IdPattern = new("^[A-Za-z0-9](?:[A-Za-z0-9_.-]*[A-Za-z0-9])?$", RegexOptions.CultureInvariant);
    private static readonly string[] DeviceNames = ["CON", "PRN", "AUX", "NUL",
        .. Enumerable.Range(0, 10).SelectMany(digit => new[] { "COM" + digit, "LPT" + digit })];
    private static readonly XName XsiType = XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    // Magnetar's core plugins and the Agent bundle that cluster preparation writes into Local/.
    private static readonly string[] ReservedIds = [.. QuasarPluginCatalogService.CorePluginIds,
        QuasarPluginCatalogService.LegacyDotNetCompatPluginId, QuasarPluginCatalogService.LegacyLinuxCompatPluginId,
        "quasar-agent", "Quasar.Agent"];

    public string Manifest => Path.Combine(Folder, Id + ".xml");
    public string AssemblySha256 => Files[Id + ".dll"];

    /// <summary>
    /// Reads prebuilt-plugins.json in the Quasar directory; no file lists nothing. Throws
    /// <see cref="InvalidDataException"/> when the file can't be read or any entry is unusable, so that
    /// staging never runs on part of the list.
    /// </summary>
    public static IReadOnlyList<QuasarPrebuiltPlugin> Load()
    {
        string path = Path.Combine(MagnetarPaths.GetQuasarDirectory(), FileName);
        List<Entry?>? entries;
        try
        {
            if (!File.Exists(path))
                return [];
            entries = JsonSerializer.Deserialize<List<Entry?>>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException($"Prebuilt plugin list {path} can't be read: {exception.Message} {ListHelp}", exception);
        }

        var plugins = new List<QuasarPrebuiltPlugin>();
        foreach (var (entry, index) in (entries ?? []).Select((entry, index) => (entry, index)))
        {
            string folder = Path.TrimEndingDirectorySeparator(entry?.Folder?.Trim() ?? string.Empty);
            string id = Path.GetFileName(folder);
            string problem = !Path.IsPathFullyQualified(folder) ? "needs an absolute folder path"
                : !IsUsableId(id) ? $"is named '{id}', which is no usable plugin id: it must start and end with a letter or digit, "
                    + "use only letters, digits, '_', '.' and '-', not end in .dll, and not be a device name or a core, Quasar or cluster plugin id"
                : plugins.Any(plugin => string.Equals(plugin.Id, id, StringComparison.OrdinalIgnoreCase)) ? "repeats a plugin id"
                : InventoryProblem(id, entry!.Files) ?? string.Empty;
            if (problem.Length != 0)
                throw new InvalidDataException($"Prebuilt plugin entry {index + 1} in {path} ('{folder}') {problem}. {ListHelp}");
            plugins.Add(new(id, folder, new SortedDictionary<string, string>(entry!.Files!, StringComparer.Ordinal)));
        }
        return plugins;
    }

    /// <summary>
    /// Stages the listed plugins a profile selects into the <c>Local</c> folder of <paramref name="magnetarAppDataPath"/>
    /// and returns their ids for the profile's <c>Local</c> list. A dev folder with the same id overrides a prebuilt
    /// plugin, as it overrides a hub plugin. Removes the copies of every other listed id and of every id staged
    /// before, so a plugin that is delisted or deselected leaves no copy for Magnetar to load in place of a hub build.
    /// </summary>
    public static async Task<IReadOnlyList<string>> StageSelectedAsync(IReadOnlyList<QuasarPrebuiltPlugin> plugins,
        IReadOnlySet<string> selectedPluginIds, IReadOnlySet<string> devFolderIds, string magnetarAppDataPath,
        ILogger logger, CancellationToken cancellationToken)
    {
        string local = Path.Combine(magnetarAppDataPath, "Local");
        var previous = ReadStaged(magnetarAppDataPath);
        var staging = plugins.Where(plugin => selectedPluginIds.Contains(plugin.Id) && !devFolderIds.Contains(plugin.Id)).ToList();
        var stagingIds = staging.Select(plugin => plugin.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Record before copying, so that an interrupted staging still names every copy it may leave behind.
        await WriteStagedAsync(magnetarAppDataPath, previous.Where(pair => !stagingIds.Contains(pair.Key))
            .Concat(staging.Select(plugin => KeyValuePair.Create(plugin.Id, plugin.Files))), cancellationToken);
        foreach (string id in previous.Keys.Concat(plugins.Select(plugin => plugin.Id))
                     .Where(id => !stagingIds.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase))
            DeleteCopy(local, id);
        foreach (var plugin in staging)
            await plugin.StageAsync(local, logger, cancellationToken);
        await WriteStagedAsync(magnetarAppDataPath,
            staging.Select(plugin => KeyValuePair.Create(plugin.Id, plugin.Files)), cancellationToken);
        return [.. stagingIds];
    }

    /// <summary>
    /// The prebuilt plugins staged into <paramref name="magnetarAppDataPath"/>'s <c>Local</c> folder, by id, with
    /// the files and SHA-256 hashes staging verified. Throws <see cref="InvalidDataException"/> when the record is malformed.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ReadStaged(string magnetarAppDataPath)
    {
        string path = Path.Combine(magnetarAppDataPath, StagedFileName);
        try
        {
            if (!File.Exists(path))
                return new Dictionary<string, IReadOnlyDictionary<string, string>>();
            var staged = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(path), JsonOptions);
            if (staged is not null && staged.All(pair => IsSafeFolderName(pair.Key) && InventoryProblem(pair.Key, pair.Value) is null))
                return staged.ToDictionary(pair => pair.Key, IReadOnlyDictionary<string, string> (pair) =>
                    new SortedDictionary<string, string>(pair.Value, StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new InvalidDataException($"Staged prebuilt plugin record {path} can't be read: {exception.Message}", exception);
        }
        throw new InvalidDataException($"Staged prebuilt plugin record {path} is malformed. It names the folders in Local "
            + "that Quasar staged; remove those folders and the record, then prepare the server again.");
    }

    // Lists and verifies every file before the copy replaces the old one. The copies are hashed again, as
    // they are what Magnetar loads; a failure removes the copy.
    private async Task StageAsync(string local, ILogger logger, CancellationToken cancellationToken)
    {
        var found = ListFolder();
        var missing = Files.Keys.Except(found, StringComparer.Ordinal).ToArray();
        var extra = found.Except(Files.Keys, StringComparer.Ordinal).ToArray();
        if (missing.Length != 0 || extra.Length != 0)
            throw Refuse($"doesn't match its file list in {FileName}. "
                + (missing.Length != 0 ? $"Missing from {Folder}: {string.Join(", ", missing)}. " : "")
                + (extra.Length != 0 ? $"Not listed: {string.Join(", ", extra)}. " : "")
                + "List every file the folder ships with its SHA-256");

        string target = DeleteCopy(local, Id);
        try
        {
            foreach (var (relative, pinned) in Files)
            {
                string copy = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(Path.Combine(Folder, relative), copy);
                string actual;
                await using (var stream = File.OpenRead(copy))
                    actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
                if (actual != pinned)
                    throw Refuse($"has a file {relative} with SHA-256 {actual}, but {FileName} pins {pinned}");
            }
            CheckManifest(Path.Combine(target, Id + ".xml"));
        }
        catch
        {
            // Magnetar would still find a partial or unverified copy in Local/.
            try
            {
                DeleteCopy(local, Id);
            }
            catch (IOException) { } // keep the original error
            throw;
        }
        logger.LogInformation("Staged prebuilt plugin {Id} from {Folder}: {Files} files, {Assembly} SHA-256 {Sha256}.",
            Id, Folder, Files.Count, Id + ".dll", AssemblySha256);
    }

    // Every file under the folder as a '/'-separated relative path. A symbolic link anywhere is refused:
    // the copy would carry whatever it points at to every server and host.
    private List<string> ListFolder()
    {
        var root = new DirectoryInfo(Folder);
        if (!root.Exists || root.LinkTarget is not null)
            throw Refuse($"needs its folder {Folder}, a folder and not a link");
        var files = new List<string>();
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        var pending = new Stack<DirectoryInfo>([root]);
        while (pending.TryPop(out var directory))
            foreach (var entry in directory.EnumerateFileSystemInfos("*", options))
            {
                if (entry.LinkTarget is not null)
                    throw Refuse($"has a symbolic link, {entry.FullName}. Ship the files themselves");
                if (entry is DirectoryInfo subdirectory)
                    pending.Push(subdirectory);
                else
                    files.Add(Path.GetRelativePath(Folder, entry.FullName).Replace(Path.DirectorySeparatorChar, '/'));
            }
        return files;
    }

    // The checks match Magnetar's: a GitHubPlugin manifest with the folder's id, which pins its assembly and
    // names no source, and no misspelt pin that Magnetar would refuse.
    private void CheckManifest(string manifest)
    {
        XElement? root;
        try
        {
            using var reader = XmlReader.Create(manifest, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
            root = XDocument.Load(reader).Root;
        }
        catch (XmlException exception)
        {
            throw Refuse($"has a manifest that can't be read: {Manifest} ({exception.Message})");
        }

        if (root?.Name.LocalName != "PluginData" || root.Attribute(XsiType)?.Value != "GitHubPlugin" || root.Element("Id")?.Value != Id)
            throw Refuse($"needs a GitHubPlugin manifest with the Id {Id} in {Manifest}");
        // The pin rule of cluster bundles, plus no misspelt pin, which Magnetar refuses.
        if (root.Element(ClusterPluginBundles.AssemblySha256) is null || !ClusterPluginBundles.IsPinned(root, () => AssemblySha256)
            || root.Elements().Count(element => element.Name.LocalName.Contains("sha256", StringComparison.OrdinalIgnoreCase)) != 1)
            throw Refuse($"needs a manifest that pins its assembly in one {ClusterPluginBundles.AssemblySha256}, the SHA-256 of {Id}.dll "
                + $"that {FileName} lists ({AssemblySha256}), and names no RepoId or Commit: {Manifest}");
    }

    private InvalidOperationException Refuse(string problem) => new($"Prebuilt plugin {Id} {problem}.");

    // What Magnetar's loader would also pick up must not be in the folder: plugin.dll, which it loads in place
    // of <id>.dll, a nested <dir>/<dir>.dll, which it loads as a plugin of its own, and source-metadata.xml,
    // which its export keeps in place of the provenance it writes.
    private static string? InventoryProblem(string id, Dictionary<string, string>? files)
    {
        if (files is null || files.Count == 0)
            return "has no file list";
        foreach (var (path, hash) in files)
        {
            string[] segments = path.Split('/');
            if (!segments.All(IsSafePathSegment))
                return $"lists '{path}', which is no relative path inside the folder";
            if (hash is null || !ClusterPluginBundles.IsSha256(hash))
                return $"lists '{path}' without a SHA-256 of 64 lowercase hexadecimal characters";
            string name = segments[^1];
            if (name.Equals("plugin.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("source-metadata.xml", StringComparison.OrdinalIgnoreCase)
                || (segments.Length > 1 && name.Equals(segments[^2] + ".dll", StringComparison.OrdinalIgnoreCase)))
                return $"lists '{path}', which Magnetar would load or export in place of {id}.dll and its manifest";
        }
        if (files.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            return "lists a path twice in different case";
        return files.ContainsKey(id + ".dll") && files.ContainsKey(id + ".xml") ? null : $"must list {id}.dll and {id}.xml";
    }

    private static bool IsSafePathSegment(string segment) => segment.Length != 0 && segment is not "." and not ".."
        && segment.Trim() == segment && !segment.EndsWith('.') && !segment.Any(c => c is '\\' or ':' || char.IsControl(c));

    // A name that is one folder in Local/ on every platform: Windows strips trailing dots and maps device names.
    private static bool IsSafeFolderName(string id) =>
        IdPattern.IsMatch(id) && !DeviceNames.Contains(id.Split('.')[0], StringComparer.OrdinalIgnoreCase);

    // A Local list entry ending in .dll names a DLL directly in Local/, not a plugin folder.
    private static bool IsUsableId(string id) => IsSafeFolderName(id) && !id.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
        && !ReservedIds.Contains(id, StringComparer.OrdinalIgnoreCase) && !QuasarClusterProfileRules.IsProvidedPlugin(id);

    // Removes Local/<id> and returns its path, refusing anything but a plain folder directly in Local/.
    private static string DeleteCopy(string local, string id)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(local));
        string target = Path.GetFullPath(Path.Combine(root, id));
        if (!IsSafeFolderName(id) || Path.GetDirectoryName(target) != root || Path.GetFileName(target) != id)
            throw new InvalidOperationException($"Refusing to remove {target}: a prebuilt plugin's copy is a folder directly in {root}.");
        var copy = new DirectoryInfo(target);
        if (copy.LinkTarget is not null)
            throw new InvalidOperationException($"{target} is a link, not a copy Quasar staged. Remove it and prepare the server again.");
        if (copy.Exists)
            copy.Delete(true);
        return target;
    }

    private static Task WriteStagedAsync(string magnetarAppDataPath, IEnumerable<KeyValuePair<string, IReadOnlyDictionary<string, string>>> staged,
        CancellationToken cancellationToken) =>
        AtomicFileWriter.WriteTextAsync(Path.Combine(magnetarAppDataPath, StagedFileName), JsonSerializer.Serialize(
            new SortedDictionary<string, IReadOnlyDictionary<string, string>>(staged.ToDictionary(StringComparer.OrdinalIgnoreCase), StringComparer.Ordinal),
            JsonOptions), cancellationToken);

    private sealed class Entry
    {
        public string? Folder { get; set; }
        public Dictionary<string, string>? Files { get; set; }
    }
}
