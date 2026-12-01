using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Quasar.ClusterDeployment;

/// <summary>
/// The Space Engineers version of a DedicatedServer64 directory, read from the <c>SE_VERSION</c> and
/// <c>SERVER_BUILD_NUMBER</c> constants of SpaceEngineers.Game.dll without loading the assembly.
/// </summary>
internal static class SpaceEngineersGameVersion
{
    /// <summary>"1.211.019", followed by " b&lt;build&gt;" when the server build is known; empty when unreadable.</summary>
    internal static string Read(string dedicatedServer64Path)
    {
        string assembly = Path.Combine(dedicatedServer64Path, "SpaceEngineers.Game.dll");
        if (!TryReadInt32Constant(assembly, "SE_VERSION", out int gameVersion)) return string.Empty;
        string version = Format(gameVersion);
        if (version.Length == 0) return string.Empty;
        return TryReadInt32Constant(assembly, "SERVER_BUILD_NUMBER", out int build) && build > 0
            ? $"{version} b{build}" : version;
    }

    private static bool TryReadInt32Constant(string assemblyPath, string fieldName, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath)) return false;
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata) return false;
            var metadata = peReader.GetMetadataReader();
            foreach (var typeHandle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(typeHandle);
                if (metadata.GetString(type.Namespace) != "SpaceEngineers.Game"
                    || metadata.GetString(type.Name) != "SpaceEngineersGame")
                    continue;
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = metadata.GetFieldDefinition(fieldHandle);
                    if (metadata.GetString(field.Name) != fieldName || (field.Attributes & FieldAttributes.Literal) == 0)
                        continue;
                    var constantHandle = field.GetDefaultValue();
                    if (constantHandle.IsNil) return false;
                    var constant = metadata.GetConstant(constantHandle);
                    if (constant.TypeCode != ConstantTypeCode.Int32) return false;
                    value = metadata.GetBlobReader(constant.Value).ReadInt32();
                    return true;
                }
                return false;
            }
        }
        catch
        {
            // An unreadable assembly has an unknown version.
        }
        return false;
    }

    private static string Format(int version)
    {
        if (version <= 0) return string.Empty;
        string text = version.ToString(CultureInfo.InvariantCulture).PadLeft(7, '0');
        return $"{text[..1]}.{text.Substring(1, 3)}.{text.Substring(4, 3)}";
    }
}
