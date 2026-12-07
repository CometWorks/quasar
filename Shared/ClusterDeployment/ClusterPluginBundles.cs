using System.Xml;
using System.Xml.Linq;

namespace Quasar.ClusterDeployment;

internal static class ClusterPluginBundles
{
    public static void Validate(string root)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var dependencies = new List<string>();
        foreach (string folder in Directory.EnumerateDirectories(root))
        {
            string name = Path.GetFileName(folder);
            string assembly = Path.Combine(folder, name + ".dll");
            string metadata = Path.Combine(folder, name + ".xml");
            if (!File.Exists(assembly) || new FileInfo(assembly).Length == 0)
                throw new InvalidDataException($"Missing compiled plugin: {assembly}");
            using var reader = XmlReader.Create(metadata, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
            var data = XDocument.Load(reader).Root;
            string? id = data?.Element("Id")?.Value;
            if (data?.Name != "PluginData"
                || data.Attribute(XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance"))?.Value != "GitHubPlugin"
                || string.IsNullOrWhiteSpace(id) || !ids.Add(id)
                || id is "direct-transport" or "cluster-node" or "cluster-wa"
                || !IsPinned(data, () => ClusterDeploymentFiles.Hash(File.ReadAllBytes(assembly))))
                throw new InvalidDataException("Common plugins require unique non-infrastructure IDs and exact source commits or prebuilt pins.");
            if (data.Element("Runtimes")?.Value != "CoreCLR"
                || (data.Element("Platforms") is { } platform && platform.Value != "Linux"))
                throw new InvalidDataException("Common plugin bundles must support the selected CoreCLR/Linux runtime.");
            foreach (var dependency in data.Element("DependencyIds")?.Elements("Id") ?? [])
                dependencies.Add(dependency.Value);
            foreach (var asset in data.Elements("Asset"))
            {
                string? path = asset.Attribute("Path")?.Value;
                if (asset.Attribute("Url") is not null || string.IsNullOrWhiteSpace(path)
                    || Path.IsPathRooted(path) || path.Contains('\\') || path.Split('/').Contains("..")
                    || (!File.Exists(Path.Combine(folder, path)) && !Directory.Exists(Path.Combine(folder, path))))
                    throw new InvalidDataException("Plugin assets must already exist inside their local bundle.");
            }
            if (id == "linux-compat")
                foreach (string native in new[] { "libHavok.so", "libRecastDetour.so", "libVRageNative.so",
                             "libEOSSDK-Linux-Shipping.so" })
                    if (!File.Exists(Path.Combine(folder, native)) || new FileInfo(Path.Combine(folder, native)).Length == 0)
                        throw new InvalidDataException($"Linux compatibility bundle is missing {native}.");
        }
        if (!ids.Contains("dotnet-compat") || !ids.Contains("linux-compat") || Directory.EnumerateFiles(root).Any())
            throw new InvalidDataException("CommonPlugins must contain named dotnet-compat and linux-compat bundles.");
        if (dependencies.Any(id => !ids.Contains(id) && id != "direct-transport"))
            throw new InvalidDataException("A common plugin dependency is absent from the pinned deployment.");
    }

    // Exactly one of two pins. A plugin built from source names its repository and the 40-hex commit it was built
    // from. A prebuilt plugin names neither and pins the SHA-256 of <id>.dll, as 64 lowercase hex, instead.
    internal static bool IsPinned(XElement metadata, Func<string> assemblySha256)
    {
        string? repository = metadata.Element("RepoId")?.Value, commit = metadata.Element("Commit")?.Value;
        var pins = metadata.Elements(AssemblySha256).ToArray();
        if (pins.Length == 0)
            return !string.IsNullOrWhiteSpace(repository) && commit is { Length: 40 } && commit.All(Uri.IsHexDigit);
        return pins.Length == 1 && repository is null && commit is null && IsSha256(pins[0].Value)
            && pins[0].Value == assemblySha256();
    }

    internal const string AssemblySha256 = "AssemblySha256";

    internal static bool IsSha256(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
