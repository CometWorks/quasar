using System.Text.Json;
using Magnetar.Protocol.Runtime;

namespace Quasar.Services.Discord;

/// <summary>
/// The Discord message each status embed lives in, so a restarted Quasar edits it instead of posting another. Kept out
/// of discord.json: every change there restarts the bot, and a save from the Discord page would write old IDs back.
/// </summary>
public sealed class DiscordStatusMessageStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly ILogger<DiscordStatusMessageStore> _logger;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private Task _saving = Task.CompletedTask;
    private bool _loaded;

    public DiscordStatusMessageStore(ILogger<DiscordStatusMessageStore> logger)
        : this(Path.Combine(MagnetarPaths.GetQuasarDirectory(), "discord-status-messages.json"), logger)
    {
    }

    internal DiscordStatusMessageStore(string path, ILogger<DiscordStatusMessageStore> logger)
    {
        _path = path;
        _logger = logger;
    }

    /// <summary>Reads the saved messages the first time. It must succeed before anything else is called here: a save
    /// writes only what is known by then. Throws when the file is there but can't be read.</summary>
    internal async Task LoadAsync(CancellationToken token)
    {
        if (_loaded) return;
        try
        {
            if (File.Exists(_path))
            {
                var saved = JsonSerializer.Deserialize<Entry?[]>(await File.ReadAllTextAsync(_path, token), Json) ?? [];
                lock (_entries)
                    foreach (var entry in saved)
                        if (entry is { Target.Length: > 0, ChannelId: > 0, MessageId: > 0 })
                            _entries[entry.Target] = entry;
            }
        }
        catch (JsonException error)
        {
            _logger.LogWarning(error, "{Path} is damaged. The Discord status embeds are posted again.", _path);
        }
        _loaded = true;
    }

    /// <param name="Target">The server's or cluster's <see cref="DiscordServerOptions.TargetKey"/>.</param>
    internal sealed record Entry(string Target, ulong ChannelId, ulong MessageId);

    internal Entry? Get(string target)
    {
        lock (_entries) return _entries.GetValueOrDefault(target);
    }

    internal Entry[] GetAll()
    {
        lock (_entries) return _entries.Values.ToArray();
    }

    internal Task SetAsync(Entry entry)
    {
        lock (_entries) _entries[entry.Target] = entry;
        return SaveAsync();
    }

    internal Task RemoveAsync(string target)
    {
        lock (_entries)
            if (!_entries.Remove(target)) return Task.CompletedTask;
        return SaveAsync();
    }

    // One write after another, each with the entries of its own moment. Not cancellable: a message that was posted but
    // not recorded would be posted again after a restart.
    private Task SaveAsync()
    {
        lock (_entries)
        {
            var saving = _saving.ContinueWith(_ => WriteAsync(), CancellationToken.None, TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
            _saving = saving;
            return saving;
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            var entries = GetAll().OrderBy(entry => entry.Target, StringComparer.OrdinalIgnoreCase);
            await AtomicFileWriter.WriteTextAsync(_path, JsonSerializer.Serialize(entries, Json));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(error, "Could not save {Path}. After a restart, Quasar may post the Discord status embeds again.", _path);
        }
    }
}
