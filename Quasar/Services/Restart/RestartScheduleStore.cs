using System.Text.Json;
using System.Text.Json.Serialization;
using Magnetar.Protocol.Runtime;
using Quasar.Models;

namespace Quasar.Services.Restart;

/// <summary>
/// The restart schedules of all clusters with the runs in progress and the measured start, stop and whole
/// restart times, in <c>restart-schedules.json</c> in the Quasar directory. Every change is written at once, so a Quasar
/// restart resumes a run where it was.
/// </summary>
public sealed class RestartScheduleStore
{
    internal const int KeptMeasurements = 5;

    /// <summary>Whole scheduled restarts kept: a week of nights.</summary>
    internal const int KeptRestarts = 7;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _sync = new();
    private readonly string _path;
    private readonly ILogger? _logger;
    private List<RestartScheduleEntry> _entries;

    public RestartScheduleStore(ILogger<RestartScheduleStore> logger)
        : this(Path.Combine(MagnetarPaths.GetQuasarDirectory(), "restart-schedules.json"), logger)
    { }

    internal RestartScheduleStore(string path, ILogger? logger = null)
    {
        _path = path;
        _logger = logger;
        _entries = Load();
    }

    public event Action? Changed;

    public string FilePath => _path;

    public IReadOnlyList<RestartScheduleEntry> GetAll()
    {
        lock (_sync)
            return _entries.Select(Copy).ToArray();
    }

    public RestartScheduleEntry? Get(RestartTargetKind kind, string uniqueName)
    {
        lock (_sync)
            return Find(kind, uniqueName) is { } entry ? Copy(entry) : null;
    }

    /// <summary>Changes one target's entry, creating it when missing, and writes the file.</summary>
    public RestartScheduleEntry Update(
        RestartTargetKind kind,
        string uniqueName,
        Action<RestartScheduleEntry> change
    )
    {
        RestartScheduleEntry result;
        lock (_sync)
        {
            var entry = Find(kind, uniqueName);
            if (entry is null)
            {
                entry = new RestartScheduleEntry { Kind = kind, UniqueName = uniqueName.Trim() };
                _entries.Add(entry);
            }
            change(entry);
            Trim(entry.StartSeconds, KeptMeasurements);
            Trim(entry.StopSeconds, KeptMeasurements);
            Trim(entry.RestartSeconds, KeptRestarts);
            Save();
            result = Copy(entry);
        }
        Changed?.Invoke();
        return result;
    }

    private RestartScheduleEntry? Find(RestartTargetKind kind, string uniqueName) =>
        _entries.FirstOrDefault(entry =>
            entry.Kind == kind
            && string.Equals(
                entry.UniqueName,
                uniqueName.Trim(),
                StringComparison.OrdinalIgnoreCase
            )
        );

    private static void Trim(List<double> measurements, int kept)
    {
        if (measurements.Count > kept)
            measurements.RemoveRange(0, measurements.Count - kept);
    }

    private static RestartScheduleEntry Copy(RestartScheduleEntry entry) =>
        JsonSerializer.Deserialize<RestartScheduleEntry>(
            JsonSerializer.Serialize(entry, JsonOptions),
            JsonOptions
        )!;

    private List<RestartScheduleEntry> Load()
    {
        try
        {
            if (!File.Exists(_path))
                return [];
            return JsonSerializer.Deserialize<List<RestartScheduleEntry>>(
                    File.ReadAllText(_path),
                    JsonOptions
                ) ?? [];
        }
        catch (Exception error)
            when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger?.LogError(
                error,
                "Restart schedules could not be read from {Path}; none are active until it is fixed.",
                _path
            );
            return [];
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_entries, JsonOptions));
        File.Move(temporary, _path, overwrite: true);
    }
}
