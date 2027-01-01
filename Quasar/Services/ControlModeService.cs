using System.Text.Json;
using System.Text.Json.Serialization;
using Magnetar.Protocol.Runtime;
using Quasar.Client.Fleet;

namespace Quasar.Services;

/// <summary>The stored choice. No target means "the only one there is".</summary>
public sealed record ControlModeSettings(string Mode, string? TargetKind = null, string? TargetId = null);

/// <summary>
/// Installation-wide Simple or Advanced dashboard choice, stored in <c>control-mode.json</c>. It only selects what the
/// dashboard shows: supervision, the API and permissions never read it.
/// </summary>
public sealed class ControlModeService : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly string _path = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "control-mode.json");
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ILogger<ControlModeService> _logger;
    private readonly DebouncedFileWatcher? _watcher;
    private volatile ControlModeSettings? _settings;

    public ControlModeService(ILogger<ControlModeService> logger)
    {
        _logger = logger;
        _settings = Load();
        _watcher = DebouncedFileWatcher.WatchFile(_path, () => _settings = Load());
    }

    /// <summary>Null when nobody chose a mode, or the file cannot be read.</summary>
    public ControlModeSettings? Settings => _settings;
    public bool IsSimple => _settings?.Mode == ControlModes.Simple;

    public async Task SaveAsync(ControlModeSettings settings, CancellationToken token = default)
    {
        await _writeGate.WaitAsync(token);
        try { await WriteAsync(settings, token); }
        finally { _writeGate.Release(); }
    }

    /// <summary>Keeps Simple mode on its server when that server gets a new ID.</summary>
    internal async Task RenameServerAsync(string previous, string current)
    {
        await _writeGate.WaitAsync();
        try
        {
            if (_settings is { TargetKind: ControlModes.Server } settings
                && string.Equals(settings.TargetId, previous, StringComparison.OrdinalIgnoreCase))
                await WriteAsync(settings with { TargetId = current }, CancellationToken.None);
        }
        // The rename itself is already saved. Simple mode then asks which server to manage.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _logger.LogWarning(error, "Could not update the Simple mode server after renaming {Previous} to {Current}.", previous, current); }
        finally { _writeGate.Release(); }
    }

    private async Task WriteAsync(ControlModeSettings settings, CancellationToken token)
    {
        await AtomicFileWriter.WriteTextAsync(_path, JsonSerializer.Serialize(settings, Json), token);
        _settings = settings;
    }

    private ControlModeSettings? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var settings = JsonSerializer.Deserialize<ControlModeSettings>(File.ReadAllText(_path), Json);
            if (settings?.Mode is ControlModes.Simple or ControlModes.Advanced) return settings;
            _logger.LogWarning("Ignoring {Path}: the mode must be \"simple\" or \"advanced\".", _path);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        { _logger.LogWarning(error, "Could not read the dashboard mode from {Path}. The dashboard uses Advanced mode.", _path); }
        return null;
    }

    public void Dispose() => _watcher?.Dispose();
}
