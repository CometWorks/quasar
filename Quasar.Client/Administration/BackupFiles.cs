using Quasar.Models;

namespace Quasar.Services.Backup;

public enum WorldBackupAction
{
    LatestSave,
    SaveAndBackUp,
    StopAndBackUp,
}

/// <summary>A backup ZIP found in the configured backup directory.</summary>
public sealed record QuasarBackupFileInfo(
    string Name,
    long SizeBytes,
    DateTimeOffset CreatedAtUtc,
    QuasarBackupKind Kind,
    bool Automatic,
    string? ServerUniqueName,
    string? ServerDisplayName,
    bool HasWorld = false,
    DateTimeOffset? WorldSavedAtUtc = null)
{
    internal static QuasarBackupFileInfo FromArchive(string name, long size, DateTimeOffset modified,
        QuasarBackupManifest? manifest, bool hasWorld) =>
        new(name, size, manifest?.CreatedAtUtc is { } created && created != default ? created : modified,
            manifest?.BackupKind ?? QuasarBackupKind.Configuration,
            Path.GetFileNameWithoutExtension(name).EndsWith("-auto", StringComparison.OrdinalIgnoreCase),
            manifest?.ServerUniqueName, manifest?.ServerDisplayName, hasWorld, manifest?.WorldSavedAtUtc);
}

public enum ServerRestoreWorld
{
    Keep,
    Included,
    Stored,
}

// Latest is pinned to the exact archive shown at confirmation, even if a schedule runs meanwhile.
public sealed record ServerRestoreChoice(ServerRestoreWorld World, string? WorldBackupName = null);
