using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quasar.Host;

/// <summary>
/// SE-3346: tells a rebuild of the same plugin code from a change of the plugin. Another .NET SDK or build machine gives
/// the same IL and metadata, but other IDs of the build: the time stamp in the PE header, the module version ID and the
/// ID and checksum of the PDB. Two assemblies are the same code only when every other byte is equal.
/// </summary>
internal static class PluginRebuild
{
    /// <summary>Whether <paramref name="after"/> is a rebuild of <paramref name="before"/>, two files of a plugin's folder:
    /// an assembly with the same code, or the build's provenance, which names the assembly's hash.</summary>
    internal static bool Same(string before, string after)
    {
        if (!File.Exists(before) || !File.Exists(after))
            return false;
        try
        {
            if (Path.GetFileName(after) == "provenance.json")
                return JsonNode.DeepEquals(Provenance(before), Provenance(after));
            return Path.GetExtension(after) == ".dll"
                && WithoutBuildIds(File.ReadAllBytes(before))
                    .AsSpan()
                    .SequenceEqual(WithoutBuildIds(File.ReadAllBytes(after)));
        }
        catch (Exception error) when (error is BadImageFormatException or JsonException or InvalidOperationException)
        {
            return false; // Not a managed assembly or not the build's provenance: nothing proves it harmless.
        }
    }

    private static JsonObject Provenance(string path)
    {
        JsonObject provenance = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        provenance.Remove("dllSha256"); // The assembly itself is compared.
        return provenance;
    }

    private static byte[] WithoutBuildIds(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image));
        if (!pe.HasMetadata)
            throw new BadImageFormatException("no managed assembly");
        byte[] masked = [.. image];
        masked.AsSpan(pe.PEHeaders.CoffHeaderStartOffset + 4, 4).Clear();

        MetadataReader metadata = pe.GetMetadataReader();
        int mvid = metadata.GetHeapOffset(metadata.GetModuleDefinition().Mvid);
        masked
            .AsSpan(
                pe.PEHeaders.MetadataStartOffset + metadata.GetHeapMetadataOffset(HeapIndex.Guid) + (mvid - 1) * 16,
                16
            )
            .Clear();

        if (pe.PEHeaders.PEHeader?.DebugTableDirectory is not { Size: > 0 } debug
            || !pe.PEHeaders.TryGetDirectoryOffset(debug, out int directory))
            return masked;
        const int entrySize = 28;
        foreach ((int index, DebugDirectoryEntry entry) in pe.ReadDebugDirectory().Index())
        {
            if (entry.Type == DebugDirectoryEntryType.CodeView)
            {
                masked.AsSpan(directory + index * entrySize + 4, 4).Clear();
                masked.AsSpan(entry.DataPointer + 4, 16).Clear(); // After "RSDS"; the PDB's path stays.
            }
            else if (entry.Type == DebugDirectoryEntryType.PdbChecksum)
            {
                int name = pe.ReadPdbChecksumDebugDirectoryData(entry).AlgorithmName.Length + 1;
                masked.AsSpan(entry.DataPointer + name, entry.DataSize - name).Clear();
            }
        }
        return masked;
    }
}
