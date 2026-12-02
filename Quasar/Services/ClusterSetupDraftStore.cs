using System.Text.Json;
using Magnetar.Protocol.Runtime;
using Quasar.Client.Fleet;

namespace Quasar.Services;

/// <summary>The one cluster setup being prepared before deployment, kept on the server so every admin sees and edits
/// the same settings. Each save raises the revision; a save based on an older revision is not applied.</summary>
public sealed class ClusterSetupDraftStore(ILogger<ClusterSetupDraftStore>? logger = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();

    private static string FilePath => Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterSetup", "draft.json");

    public SetupDraft? Get()
    {
        lock (_gate) return Read();
    }

    public SetupDraftResult Save(SetupDraft draft, int baseRevision, string actor)
    {
        Validate(draft);
        lock (_gate)
        {
            var current = Read();
            if ((current?.Revision ?? 0) != baseRevision) return new(current, false);
            var saved = draft with
            {
                Revision = baseRevision + 1, UpdatedBy = actor, UpdatedAt = DateTimeOffset.UtcNow,
                Machines = draft.Machines.DistinctBy(m => m.HostId, StringComparer.Ordinal).ToArray(),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(saved, Json));
            File.Move(FilePath + ".tmp", FilePath, overwrite: true);
            return new(saved, true);
        }
    }

    public void Clear()
    {
        lock (_gate) File.Delete(FilePath);
    }

    private SetupDraft? Read()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<SetupDraft>(File.ReadAllBytes(FilePath), Json) : null; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            logger?.LogWarning(error, "Could not read the shared cluster setup draft; starting a new one.");
            return null;
        }
    }

    private static void Validate(SetupDraft draft)
    {
        static bool TooLong(string? value, int max) => value is not null && value.Length > max;
        if (draft.Machines is null || draft.Machines.Length > 256 || TooLong(draft.Id, 64) || TooLong(draft.Name, 256)
            || TooLong(draft.World, 256) || TooLong(draft.Profile, 256) || TooLong(draft.Gateway, 256)
            || draft.Machines.Any(m => m is null || string.IsNullOrEmpty(m.HostId) || m.HostId.Length > 256))
            throw new ArgumentException("The setup draft is not valid.");
    }
}
