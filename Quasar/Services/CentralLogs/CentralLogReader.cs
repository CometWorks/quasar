using System.Text;
using System.Text.Json;
using Quasar.Client.Fleet;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.PluginSdk;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Services.CentralLogs;

/// <summary>
/// Reads the selected sources as one feed in time order: the newest entries, the ones before them and,
/// for the live view, the ones logged since. A page says where each source stopped, so nothing is kept
/// between requests. Every read is bounded in bytes read, entries and text.
/// </summary>
internal sealed class CentralLogReader
{
    internal const int PageEntries = 500;
    internal const int LiveEntries = 2000;
    internal const int ExportEntries = 50_000;
    internal const int MaxSources = 200;
    private const int PageCharacters = 2 * 1024 * 1024;
    private const int ExportCharacters = 16 * 1024 * 1024;
    private const int EntryCharacters = 8 * 1024;
    private const int FilterCharacters = 200;
    private const long PageScanBytes = 32 * 1024 * 1024;
    private const long ExportScanBytes = 256 * 1024 * 1024;
    private const long LiveBytesPerSource = 4 * 1024 * 1024;
    private static readonly TimeSpan GatewayTimeout = TimeSpan.FromSeconds(3);
    private static readonly string[] Levels = ["Debug", "Info", "Warning", "Error", "Critical"];
    // Entry numbers in memory start again with the process, so a cursor of an earlier one is void.
    private static readonly string Epoch = Guid.NewGuid().ToString("N");
    private static readonly SemaphoreSlim Pages = new(8), Exports = new(1);

    private readonly PluginLogStream _plugins;
    private readonly ClusterGatewayClient? _gateway;
    private readonly CentralLogSource[] _sources;
    private readonly LogQuery _query;
    private readonly int _level;
    private readonly string _text;
    private readonly List<string> _notices = [];
    // The Registry numbers its events from the start again, so a cursor into the earlier ones is void.
    private volatile bool _eventsRestarted;

    internal CentralLogReader(IServiceProvider services, CentralLogSource[] sources, LogQuery query)
    {
        _plugins = services.GetRequiredService<PluginLogStream>();
        _gateway = services.GetService<ClusterGatewayClient>();
        _query = query;
        _text = query.Text?.Trim() ?? "";
        if (_text.Length > FilterCharacters) throw new QuasarOperationException(400, $"Search for at most {FilterCharacters} characters.");
        _level = string.IsNullOrEmpty(query.Level) ? 0 : Array.IndexOf(Levels, query.Level);
        if (_level < 0) throw new QuasarOperationException(400, "Level must be one of " + string.Join(", ", Levels) + ".");
        _sources = CentralLogSources.Select(sources, query);
        if (_sources.Length > MaxSources)
        {
            _notices.Add($"Only the first {MaxSources} of {_sources.Length} logs are read. Choose a server or cluster.");
            _sources = _sources[..MaxSources];
        }
    }

    public async Task<LogPage> ReadPageAsync(CancellationToken token)
    {
        await Pages.WaitAsync(token);
        try
        {
            if (_query.After is { } after)
                return await ReadLiveAsync(after, token) ?? await ReadBackAsync(null, PageEntries, PageCharacters, PageScanBytes, EntryCharacters, token) with { Reset = true };
            var before = _query.Before is { } cursor && cursor.Epoch == Epoch ? cursor : null;
            if (_query.Before is not null && before is null)
                throw new QuasarOperationException(409, "Quasar restarted since these entries were read. Refresh the page.");
            return await ReadBackAsync(before, PageEntries, PageCharacters, PageScanBytes, EntryCharacters, token);
        }
        finally { Pages.Release(); }
    }

    /// <summary>The newest matching entries as text, oldest first, with a heading that says what is in it.</summary>
    public async Task<MemoryStream> ExportAsync(string selection, CancellationToken token)
    {
        await Exports.WaitAsync(token);
        try
        {
            var page = await ReadBackAsync(null, ExportEntries, ExportCharacters, ExportScanBytes, int.MaxValue, token);
            var output = new MemoryStream();
            await using (var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" })
            {
                writer.WriteLine($"# Quasar log export, {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z, times in UTC");
                writer.WriteLine("# " + selection);
                writer.WriteLine($"# {page.Entries.Length} entries{(page.More ? "; older entries were left out" : "")}");
                foreach (var notice in page.Notices) writer.WriteLine("# " + notice);
                foreach (var entry in page.Entries)
                    writer.WriteLine($"{entry.Time.UtcDateTime:yyyy-MM-dd HH:mm:ss.fff}Z {entry.Level,-8} [{entry.Source}] [{LogKinds.Name(entry.Kind)}] {entry.Text}");
            }
            output.Position = 0;
            return output;
        }
        finally { Exports.Release(); }
    }

    private bool Matches(LogRecord record) => Array.IndexOf(Levels, record.Level) >= _level
        && (_query.Until is not { } until || record.Time <= until)
        && (_text.Length == 0 || record.Text.Contains(_text, StringComparison.OrdinalIgnoreCase));

    private static LogEntry Entry(CentralLogSource source, LogRecord record, int characters) => new(record.Time, record.Level, source.Label, source.Kind,
        record.Text.Length <= characters ? record.Text : record.Text[..characters] + " … (cut; the download has the rest)");

    // Merges the sources from their newest entry, or from the cursor, back in time.
    private async Task<LogPage> ReadBackAsync(LogCursor? before, int entries, int characters, long scanBytes, int entryCharacters, CancellationToken token)
    {
        var resume = before?.Positions.ToLookup(position => position.Source);
        // A source that started since the cursor was given has nothing older.
        var sources = resume is null ? _sources : [.. _sources.Where(source => resume.Contains(source.Id))];
        var share = Math.Max(256 * 1024, scanBytes / Math.Max(1, sources.Length));
        var events = (await Task.WhenAll(sources.Where(source => source.Kind == LogKinds.Events).Select(async source =>
            (source.Id, Records: await ReadEventsAsync(source, 0, token))))).ToDictionary(item => item.Id, item => item.Records);
        var feeds = sources.Select(source => new Feed(this, source, resume?[source.Id].First(), new(share),
            source.Kind == LogKinds.Events ? events[source.Id] ?? [] : source.HasFiles ? [] : PluginRecords(source.TelemetryKey!, 0))).ToArray();
        try
        {
            var queue = new PriorityQueue<Feed, (long Time, int Order)>();
            for (var i = 0; i < feeds.Length; i++) await QueueAsync(i);
            var found = new List<LogEntry>();
            while (found.Count < entries && characters > 0 && queue.TryDequeue(out var feed, out var priority))
            {
                var entry = Entry(feed.Source, feed.Take(), entryCharacters);
                found.Add(entry);
                characters -= entry.Text.Length;
                await QueueAsync(priority.Order);
            }
            found.Reverse();
            if (found.Count < entries && characters > 0 && feeds.Any(feed => feed.OutOfBudget))
                _notices.Add("The search stopped at its size limit. Load older entries to go on, or narrow the selection.");
            return new(found.ToArray(), before is null && _query.Until is null ? new(Epoch, [.. feeds.Select(feed => feed.Newest!)]) : null,
                new(Epoch, [.. feeds.Select(feed => feed.Position)]), feeds.Any(feed => !feed.Position.Ended), false, [.. _notices]);

            async Task QueueAsync(int index)
            {
                if (await feeds[index].PeekAsync(token) is { } head) queue.Enqueue(feeds[index], (-head.Time.UtcTicks, index));
            }
        }
        finally { foreach (var feed in feeds) await feed.DisposeAsync(); }
    }

    // What was logged since the cursor; null when it can't be followed, and the viewer starts again at the end.
    private async Task<LogPage?> ReadLiveAsync(LogCursor after, CancellationToken token)
    {
        if (after.Epoch != Epoch) return null;
        var positions = after.Positions.ToLookup(position => position.Source);
        if (_sources.Any(source => !positions.Contains(source.Id))) return null;
        var events = (await Task.WhenAll(_sources.Where(source => source.Kind == LogKinds.Events).Select(async source =>
            (source.Id, Records: await ReadEventsAsync(source, positions[source.Id].First().Offset, token))))).ToDictionary(item => item.Id, item => item.Records);
        if (_eventsRestarted) return null;
        var found = new List<LogEntry>();
        var newest = new List<LogPosition>(_sources.Length);
        foreach (var source in _sources)
        {
            var position = positions[source.Id].First();
            List<LogRecord>? records = [];
            if (source.Kind == LogKinds.Events)
            {
                records = events[source.Id] ?? [];
                if (records.Count > 0) position = position with { Offset = records.Max(record => record.Offset) };
            }
            else if (!source.HasFiles)
            {
                records = PluginRecords(source.TelemetryKey!, position.Offset);
                if (records.Count > 0) position = position with { Offset = records[0].Offset };
            }
            else if (await ReadAppendedAsync(source, position, records, token) is { } moved) position = moved;
            else return null;
            newest.Add(position);
            found.AddRange(records.Where(Matches).Select(record => Entry(source, record, EntryCharacters)).Reverse());
            if (found.Count > LiveEntries || found.Sum(entry => (long)entry.Text.Length) > PageCharacters) return null;
        }
        return new([.. found.OrderBy(entry => entry.Time)], new(Epoch, [.. newest]), new(Epoch, []), false, false, [.. _notices]);
    }

    private async Task<LogPosition?> ReadAppendedAsync(CentralLogSource source, LogPosition position, List<LogRecord> records, CancellationToken token)
    {
        var known = Array.FindIndex(source.Files, file => file.Name == position.File);
        if (known < 0) return null;
        var budget = new LogBudget(LiveBytesPerSource);
        LogPosition? newest = null;
        try
        {
            for (var i = 0; i <= known; i++)
            {
                var floor = i == known ? position.Offset : 0;
                await using var reader = await LogFileReader.OpenAsync(source.Files[i].FullName, null, floor, null, token);
                if (i == known && reader.Length < floor) return null; // Rotated in place.
                newest ??= new(source.Id, source.Files[i].Name, Math.Max(floor, reader.Position));
                while (await reader.NextAsync(budget, token) is { } record) records.Add(record);
                if (!reader.AtFloor) return null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        return newest;
    }

    private List<LogRecord> PluginRecords(string telemetryKey, long after)
    {
        var (entries, last) = _plugins.GetNumberedEntries(telemetryKey);
        var records = new List<LogRecord>();
        for (var i = entries.Count - 1; i >= 0 && last - (entries.Count - 1 - i) > after; i--)
        {
            var entry = entries[i];
            var text = $"[{entry.Plugin}] {entry.Message}" + (string.IsNullOrWhiteSpace(entry.Data) ? "" : " " + entry.Data)
                + (string.IsNullOrWhiteSpace(entry.Exception) ? "" : "\n" + entry.Exception);
            records.Add(new(entry.TimestampUtc, LogFileReader.Level(entry.Level) ?? "Info", DedicatedServerSupervisor.RedactLogText(text), last - (entries.Count - 1 - i)));
        }
        return records;
    }

    // Newest first. Null, with a notice, when the Registry doesn't answer; the other logs are still shown.
    private async Task<List<LogRecord>?> ReadEventsAsync(CentralLogSource source, long after, CancellationToken token)
    {
        if (_gateway is null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(GatewayTimeout);
        var events = new List<Admin.AdminEvent>();
        var cursor = after;
        try
        {
            while (events.Count < 10_000)
            {
                var page = (await _gateway.GetEventsAsync(source.Cluster!, cursor, 500, timeout.Token)).Data;
                if (page.NextCursor < after) _eventsRestarted = true;
                events.AddRange(page.Events.Where(entry => entry.Seq > after));
                if (page.Events.Length < 500 || page.NextCursor <= cursor) break;
                cursor = page.NextCursor;
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            lock (_notices) _notices.Add($"{source.Info.OwnerName}: the Cluster Registry is unavailable, so its events are missing.");
            return null;
        }
        return [.. events.DistinctBy(entry => entry.Seq).OrderByDescending(entry => entry.Seq).Select(entry => new LogRecord(entry.At, "Info",
            string.Join(" · ", new[] { entry.Type, entry.Actor, entry.Target }.Where(value => !string.IsNullOrWhiteSpace(value)))
            + (entry.Data is { Count: > 0 } data ? " · " + JsonSerializer.Serialize(data) : ""), entry.Seq))];
    }

    /// <summary>One source, read back from its newest entry or a cursor, showing the next entry that matches.</summary>
    private sealed class Feed(CentralLogReader owner, CentralLogSource source, LogPosition? resume, LogBudget budget, List<LogRecord> memory) : IAsyncDisposable
    {
        private LogFileReader? _reader;
        private LogRecord? _head;
        private LogPosition? _beforeHead;
        private LogPosition _scanned = resume ?? new(source.Id, null, 0);
        private bool _started;
        private int _next;

        public CentralLogSource Source => source;
        /// <summary>The end of the source when reading started, from which the live view goes on.</summary>
        public LogPosition? Newest { get; private set; }
        public bool OutOfBudget { get; private set; }

        /// <summary>Where the next page goes on: after the entries taken and the ones known not to match.</summary>
        public LogPosition Position => _beforeHead ?? _scanned;

        public LogRecord Take()
        {
            var record = _head!;
            (_head, _beforeHead) = (null, null);
            return record;
        }

        public async Task<LogRecord?> PeekAsync(CancellationToken token)
        {
            if (!_started)
            {
                _started = true;
                if (source.HasFiles) await StartFilesAsync(token);
                else StartMemory();
                Newest = _scanned;
            }
            while (_head is null && !_scanned.Ended)
            {
                var before = _scanned;
                var record = source.HasFiles ? await NextInFilesAsync(token) : NextInMemory();
                if (record is null) break;
                if (owner.Matches(record)) (_head, _beforeHead) = (record, before);
            }
            return _head;
        }

        private async Task StartFilesAsync(CancellationToken token)
        {
            if (resume is not null)
            {
                _next = Array.FindIndex(source.Files, file => file.Name == resume.File);
                // A file deleted since was older than all that was read, and the ones before it are gone too.
                if (_next < 0) _scanned = _scanned with { Ended = true };
            }
            if (!_scanned.Ended) await OpenAsync(token);
        }

        // Opens the next file that can be read; without one the source has ended.
        private async Task OpenAsync(CancellationToken token)
        {
            for (; _next < source.Files.Length; _next++)
            {
                var file = source.Files[_next];
                try
                {
                    var resumed = resume?.File == file.Name;
                    long? end = resumed ? Math.Max(0, resume!.Offset)
                        : owner._query.Until is { } until ? await LogFileReader.FindEndAsync(file.FullName, until, token) : null;
                    _reader = await LogFileReader.OpenAsync(file.FullName, end, 0, resumed ? resume!.Time : null, token);
                    _scanned = new(source.Id, file.Name, _reader.Position, resumed ? resume!.Time : null);
                    return;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Unreadable(file); }
            }
            _scanned = _scanned with { Ended = true };
        }

        private async Task<LogRecord?> NextInFilesAsync(CancellationToken token)
        {
            while (_reader is not null)
            {
                var file = source.Files[_next];
                try
                {
                    if (await _reader.NextAsync(budget, token) is { } record)
                    {
                        _scanned = new(source.Id, file.Name, record.Offset, record.Time);
                        return record;
                    }
                    if (!_reader.AtFloor)
                    {
                        OutOfBudget = true;
                        return null;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Unreadable(file); }
                await DisposeAsync();
                _next++;
                await OpenAsync(token);
            }
            return null;
        }

        private void StartMemory()
        {
            _next = resume is null ? 0 : memory.FindIndex(record => record.Offset < resume.Offset);
            if (_next < 0) _next = memory.Count;
            if (resume is null) _scanned = new(source.Id, null, memory.Count == 0 ? 0 : memory[0].Offset);
        }

        private LogRecord? NextInMemory()
        {
            if (_next == memory.Count)
            {
                _scanned = _scanned with { Ended = true };
                return null;
            }
            var record = memory[_next++];
            _scanned = new(source.Id, null, record.Offset, record.Time);
            return record;
        }

        private void Unreadable(FileInfo file) => owner._notices.Add($"{source.Label}: {file.Name} could not be read.");

        public async ValueTask DisposeAsync()
        {
            if (_reader is null) return;
            await _reader.DisposeAsync();
            _reader = null;
        }
    }
}
