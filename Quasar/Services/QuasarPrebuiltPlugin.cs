using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Magnetar.Protocol.Runtime;

namespace Quasar.Services;

/// <summary>
/// A plugin the operator supplies already built, listed in prebuilt-plugins.json. Its folder is named
/// after the plugin id and holds <c>&lt;id&gt;.dll</c>, its dependencies, and the <c>&lt;id&gt;.xml</c>
/// manifest, which pins the DLL's SHA-256 in <c>AssemblySha256</c>. Servers that select it get a copy
/// in Magnetar's <c>Local/&lt;id&gt;/</c>.
/// </summary>
public sealed record QuasarPrebuiltPlugin(string Id, string Folder)
{
    public const string FileName = "prebuilt-plugins.json";

    private static readonly Regex IdPattern = new("^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex PinPattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly XName XsiType = XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    // Magnetar's core plugins and the Agent bundle that cluster preparation writes into Local/.
    private static readonly string[] ReservedIds = [.. QuasarPluginCatalogService.CorePluginIds,
        QuasarPluginCatalogService.LegacyDotNetCompatPluginId, QuasarPluginCatalogService.LegacyLinuxCompatPluginId,
        "quasar-agent", "Quasar.Agent"];

    public string Manifest => Path.Combine(Folder, Id + ".xml");

    /// <summary>
    /// Reads prebuilt-plugins.json in the Quasar directory: <c>[{ "folder": "/absolute/path/example" }]</c>.
    /// An entry that is not an absolute folder named after a usable id, repeats an id or uses a core or
    /// Quasar plugin id is logged and skipped.
    /// </summary>
    public static IReadOnlyList<QuasarPrebuiltPlugin> Load(ILogger logger)
    {
        string path = Path.Combine(MagnetarPaths.GetQuasarDirectory(), FileName);
        List<Entry?> entries;
        try
        {
            if (!File.Exists(path))
                return [];
            entries = JsonSerializer.Deserialize<List<Entry?>>(File.ReadAllText(path), JsonOptions) ?? [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(exception, "Failed to load prebuilt plugins from {Path}.", path);
            return [];
        }

        var plugins = new List<QuasarPrebuiltPlugin>();
        foreach (var entry in entries)
        {
            string folder = entry?.Folder?.Trim() ?? string.Empty;
            if (folder.Length > 1)
                folder = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string id = Path.GetFileName(folder);
            if (!Path.IsPathFullyQualified(folder) || !IdPattern.IsMatch(id) || id is "." or ".."
                || ReservedIds.Contains(id, StringComparer.OrdinalIgnoreCase)
                || plugins.Any(plugin => string.Equals(plugin.Id, id, StringComparison.OrdinalIgnoreCase)))
                logger.LogWarning("Skipping prebuilt plugin folder '{Folder}' in {Path}: it must be an absolute path whose "
                    + "folder name, the plugin id, is unique, is not a core or Quasar plugin id, and uses only letters, "
                    + "digits, '_', '.' and '-'.", folder, path);
            else
                plugins.Add(new(id, folder));
        }
        return plugins;
    }

    /// <summary>
    /// Stages the listed plugins a profile selects into <paramref name="localDirectory"/> and returns their
    /// ids for the profile's <c>Local</c> list. A dev folder with the same id overrides a prebuilt plugin, as
    /// it overrides a hub plugin. Copies of listed plugins the profile doesn't select are removed.
    /// </summary>
    public static async Task<IReadOnlyList<string>> StageSelectedAsync(IReadOnlyList<QuasarPrebuiltPlugin> plugins,
        IReadOnlySet<string> selectedPluginIds, IReadOnlySet<string> devFolderIds, string localDirectory,
        CancellationToken cancellationToken)
    {
        var staged = new List<string>();
        foreach (var plugin in plugins)
        {
            if (selectedPluginIds.Contains(plugin.Id) && !devFolderIds.Contains(plugin.Id))
            {
                await plugin.StageAsync(localDirectory, cancellationToken);
                staged.Add(plugin.Id);
            }
            else if (Directory.Exists(Path.Combine(localDirectory, plugin.Id)))
                Directory.Delete(Path.Combine(localDirectory, plugin.Id), true);
        }
        return staged;
    }

    /// <summary>
    /// Copies the plugin into <c>&lt;localDirectory&gt;/&lt;id&gt;/</c>, replacing an earlier copy, and
    /// refuses it unless the copied DLL has the SHA-256 its manifest pins.
    /// </summary>
    public async Task StageAsync(string localDirectory, CancellationToken cancellationToken)
    {
        string pinned = ReadPin();
        string target = Path.Combine(localDirectory, Id);
        if (Directory.Exists(target))
            Directory.Delete(target, true);
        try
        {
            foreach (string file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
            {
                string copy = Path.Combine(target, Path.GetRelativePath(Folder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }

            string actual;
            await using (var dll = File.OpenRead(Path.Combine(target, Id + ".dll")))
                actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(dll, cancellationToken));
            if (actual != pinned)
                throw new InvalidOperationException(
                    $"Prebuilt plugin {Id} does not match its manifest: {Id}.dll has SHA-256 {actual}, but {Manifest} pins {pinned}.");
        }
        catch
        {
            // Magnetar would still find a partial or unpinned copy in Local/.
            try
            {
                if (Directory.Exists(target))
                    Directory.Delete(target, true);
            }
            catch (IOException) { } // keep the original error
            throw;
        }
    }

    // The checks match Magnetar's loader: it reads only a GitHubPlugin manifest, keeps its Id as written,
    // and loads Local/<id>/plugin.dll in place of <id>.dll when both exist.
    private string ReadPin()
    {
        if (!File.Exists(Path.Combine(Folder, Id + ".dll")) || !File.Exists(Manifest) || File.Exists(Path.Combine(Folder, "plugin.dll")))
            throw Refuse($"needs {Id}.dll and its manifest {Id}.xml, and no plugin.dll, in {Folder}");

        XElement? root;
        try
        {
            using var reader = XmlReader.Create(Manifest, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            root = XDocument.Load(reader).Root;
        }
        catch (XmlException exception)
        {
            throw Refuse($"has a manifest that can't be read: {Manifest} ({exception.Message})");
        }

        if (root?.Name.LocalName != "PluginData" || root.Attribute(XsiType)?.Value != "GitHubPlugin" || root.Element("Id")?.Value != Id)
            throw Refuse($"needs a GitHubPlugin manifest with the Id {Id} in {Manifest}");
        var pins = root.Elements("AssemblySha256").Select(pin => pin.Value.Trim().ToLowerInvariant()).ToArray();
        if (pins.Length != 1 || !PinPattern.IsMatch(pins[0]))
            throw Refuse($"needs one AssemblySha256 in {Manifest}: the SHA-256 of {Id}.dll as 64 hexadecimal characters");
        return pins[0];
    }

    private InvalidOperationException Refuse(string problem) => new($"Prebuilt plugin {Id} {problem}.");

    private sealed class Entry
    {
        public string? Folder { get; set; }
    }
}
