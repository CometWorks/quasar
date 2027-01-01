using System.Globalization;
using System.Text;

namespace Quasar.Services.CentralLogs;

/// <summary>One log entry: a line with a time and the lines without one that follow it, such as a stack trace.</summary>
internal sealed record LogRecord(DateTimeOffset Time, string Level, string Text, long Offset);

/// <summary>The bytes one request may still read.</summary>
internal sealed class LogBudget(long bytes)
{
    public long Left { get; set; } = bytes;
}

/// <summary>
/// Reads a log file's entries from a position back to an earlier one, a small window at a time, so a
/// large log costs only what is asked of it. Understands the time formats of the Dedicated Server,
/// Magnetar and the Cluster Gateway; a file without any times gives one entry per line.
/// </summary>
internal sealed class LogFileReader : IAsyncDisposable
{
    internal const int WindowBytes = 64 * 1024;
    private const int MaxEntryLines = 200;
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PartialLineAge = TimeSpan.FromSeconds(10);

    private readonly FileStream _stream;
    private readonly long _floor;
    private readonly Stack<LogRecord> _ready = new();
    private long _position;
    private DateTimeOffset _anchor;

    private LogFileReader(FileStream stream, long position, long floor, DateTimeOffset anchor) =>
        (_stream, _position, _floor, _anchor) = (stream, position, floor, anchor);

    /// <summary>Opens <paramref name="path"/> to read back from <paramref name="end"/>, or from its last complete line.</summary>
    public static async Task<LogFileReader> OpenAsync(string path, long? end, long floor, DateTimeOffset? anchor, CancellationToken token)
    {
        var stream = Open(path);
        try
        {
            var written = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            var position = end is { } known ? Math.Clamp(known, 0, stream.Length) : await CompleteLengthAsync(stream, written, token);
            return new(stream, position, Math.Min(floor, position), anchor ?? written);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    public long Position => _position;
    public long Length => _stream.Length;
    public bool AtFloor => _ready.Count == 0 && _position <= _floor;

    /// <summary>The next older entry. Null at the floor, or once the budget is spent.</summary>
    public async Task<LogRecord?> NextAsync(LogBudget budget, CancellationToken token)
    {
        while (_ready.Count == 0)
        {
            if (_position <= _floor || budget.Left <= 0) return null;
            await ReadWindowAsync(budget, token);
        }
        return _ready.Pop();
    }

    /// <summary>
    /// An offset after which every entry is newer than <paramref name="until"/>, found by bisection, so
    /// going back to a time doesn't read all that was logged since.
    /// </summary>
    public static async Task<long?> FindEndAsync(string path, DateTimeOffset until, CancellationToken token)
    {
        await using var stream = Open(path);
        long low = 0, high = stream.Length;
        var found = false;
        while (high - low > 4 * WindowBytes)
        {
            var middle = low + (high - low) / 2;
            var bytes = await ReadAsync(stream, middle, WindowBytes, token);
            var time = Lines(bytes, start: 1).Select(line => Parse(line.Text)).FirstOrDefault(header => header.Time is not null).Time;
            if (time is null) return null;
            if (time > until) (high, found) = (middle, true);
            else low = middle;
        }
        // The line that spans the offset ends within the next window.
        if (!found) return null;
        var after = await ReadAsync(stream, high, WindowBytes, token);
        var newline = Array.IndexOf(after, (byte)'\n');
        return newline < 0 ? null : high + newline + 1;
    }

    public ValueTask DisposeAsync() => _stream.DisposeAsync();

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous);

    // A line still being written is left for the next read. An old one without a newline is all there will be.
    private static async Task<long> CompleteLengthAsync(FileStream stream, DateTimeOffset written, CancellationToken token)
    {
        var length = stream.Length;
        if (length == 0 || DateTimeOffset.UtcNow - written > PartialLineAge) return length;
        var start = Math.Max(0, length - WindowBytes);
        var bytes = await ReadAsync(stream, start, (int)(length - start), token);
        var newline = Array.LastIndexOf(bytes, (byte)'\n');
        return newline < 0 ? start == 0 ? 0 : length : start + newline + 1;
    }

    private static async Task<byte[]> ReadAsync(FileStream stream, long start, int count, CancellationToken token)
    {
        var bytes = new byte[count];
        stream.Position = start;
        var read = await stream.ReadAtLeastAsync(bytes, count, throwOnEndOfStream: false, token);
        return read == count ? bytes : bytes[..read];
    }

    private async Task ReadWindowAsync(LogBudget budget, CancellationToken token)
    {
        var start = Math.Max(_floor, _position - WindowBytes);
        var bytes = await ReadAsync(_stream, start, (int)(_position - start), token);
        budget.Left -= Math.Max(1, bytes.Length);

        var entries = new List<(long Offset, Header Header, StringBuilder Text, int Lines)>();
        var headless = new List<(long Offset, string Text)>();
        // Above the floor the window starts inside a line, which belongs to the next window.
        foreach (var (offset, line) in Lines(bytes, start > _floor ? 1 : 0))
        {
            var header = Parse(line);
            if (header.Time is not null || header.Clock is not null)
                entries.Add((start + offset, header, new StringBuilder(header.Text), 1));
            else if (entries.Count == 0)
                headless.Add((start + offset, line));
            else if (entries[^1].Lines < MaxEntryLines)
            {
                var last = entries[^1];
                last.Text.Append('\n').Append(line);
                entries[^1] = last with { Lines = last.Lines + 1 };
            }
            else
                entries.Add((start + offset, entries[^1].Header, new StringBuilder(line), 1));
        }

        if (entries.Count > 0 && start > _floor)
        {
            // The leading lines belong to an entry that starts before this window.
            _position = entries[0].Offset;
            headless.Clear();
        }
        else
        {
            // At the floor these lines follow an entry the viewer already has; elsewhere the log has no times here.
            _position = headless.Count > 0 && start > _floor ? headless[0].Offset : start;
            if (entries.Count == 0 && headless.Count == 0 && bytes.Length > 0)
                headless.Add((start, Encoding.UTF8.GetString(bytes))); // Part of one endless line.
        }

        // Newest first: a time without a date, and a line without a time, take theirs from the entry after them.
        var records = new List<LogRecord>(entries.Count + headless.Count);
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var (offset, header, text, _) = entries[i];
            _anchor = header.Time ?? BeforeAnchor(header.Clock!.Value);
            records.Add(Record(_anchor, header.Level, text.ToString(), offset));
        }
        for (var i = headless.Count - 1; i >= 0; i--)
            if (headless[i].Text.Length > 0)
                records.Add(Record(_anchor, null, headless[i].Text, headless[i].Offset));
        for (var i = records.Count - 1; i >= 0; i--)
            _ready.Push(records[i]);
    }

    private static LogRecord Record(DateTimeOffset time, string? level, string text, long offset) =>
        new(time, level ?? InferLevel(text), DedicatedServerSupervisor.RedactLogText(text), offset);

    private DateTimeOffset BeforeAnchor(TimeSpan clock)
    {
        var local = _anchor.ToLocalTime().DateTime;
        var time = Local(local.Date + clock);
        return time > _anchor + ClockSlack ? Local(local.Date.AddDays(-1) + clock) : time;
    }

    private static IEnumerable<(int Offset, string Text)> Lines(byte[] bytes, int start)
    {
        var position = 0;
        if (start > 0 && (position = Array.IndexOf(bytes, (byte)'\n') + 1) == 0) yield break;
        while (position < bytes.Length)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', position);
            if (end < 0) end = bytes.Length;
            yield return (position, Encoding.UTF8.GetString(bytes, position, end - position).TrimEnd('\r').TrimStart('\uFEFF'));
            position = end + 1;
        }
    }

    internal readonly record struct Header(DateTimeOffset? Time, TimeSpan? Clock, string? Level, string Text);

    /// <summary>
    /// Splits the time and level off a line: <c>2027-01-01 12:00:00.123 - Thread: 1 -> text</c> (Dedicated Server),
    /// <c>2027-01-01 12:00:00.1234 [INFO] (1) text</c> (Magnetar), <c>2027-01-01 12:00:00.123456 Info: [Plugin] text</c>
    /// (plugins in Magnetar's log) and <c>12:00:00 text</c> (Cluster Gateway).
    /// </summary>
    internal static Header Parse(string line)
    {
        DateTimeOffset? time = null;
        TimeSpan? clock = null;
        int end;
        if (line.Length >= 19 && line[4] == '-' && line[10] is ' ' or 'T'
            && DateTime.TryParseExact(line.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && TimeSpan.TryParseExact(line.AsSpan(11, 8), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var ofDay))
        {
            end = Fraction(line, 19, out var fraction);
            var local = date + ofDay + fraction;
            if (end < line.Length && line[end] == 'Z') (time, end) = (new(local, TimeSpan.Zero), end + 1);
            else time = Local(local);
        }
        else if (line.Length >= 9 && line[2] == ':' && line[8] is ' ' or '.'
            && TimeSpan.TryParseExact(line.AsSpan(0, 8), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out ofDay))
        {
            end = Fraction(line, 8, out var fraction);
            clock = ofDay + fraction;
        }
        else return new(null, null, null, line);

        var text = line.AsSpan(end).TrimStart();
        if (text.StartsWith("- ")) text = text[2..].TrimStart();
        string? level = null;
        if (text.Length > 0 && text[0] == '[' && text.IndexOf(']') is > 1 and < 12 and var close && (level = Level(text[1..close])) is not null)
            text = text[(close + 1)..].TrimStart();
        else if (text.IndexOf(':') is > 1 and < 10 and var colon && (level = Level(text[..colon])) is not null)
            text = text[(colon + 1)..].TrimStart();
        return new(time, clock, level, text.ToString());
    }

    private static int Fraction(string line, int start, out TimeSpan fraction)
    {
        fraction = default;
        if (start >= line.Length || line[start] is not ('.' or ',')) return start;
        var end = start + 1;
        while (end < line.Length && char.IsAsciiDigit(line[end])) end++;
        if (double.TryParse("0." + line[(start + 1)..end], CultureInfo.InvariantCulture, out var seconds)) fraction = TimeSpan.FromSeconds(seconds);
        return end;
    }

    // Servers and nodes on this machine log in its local time.
    private static DateTimeOffset Local(DateTime time) =>
        new(DateTime.SpecifyKind(time, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(time));

    internal static string? Level(ReadOnlySpan<char> name) => name.ToString().ToUpperInvariant() switch
    {
        "TRACE" or "DEBUG" => "Debug",
        "INFO" or "INFORMATION" => "Info",
        "WARN" or "WARNING" => "Warning",
        "ERROR" => "Error",
        "FATAL" or "CRITICAL" => "Critical",
        _ => null,
    };

    // The Dedicated Server writes no level; use the words the consoles' Errors button looks for.
    private static string InferLevel(string text)
    {
        if (text.Length > 4096) text = text[..4096];
        return DedicatedServerSupervisor.IsErrorLogLine(text) ? "Error"
            : text.Contains("warn", StringComparison.OrdinalIgnoreCase) ? "Warning" : "Info";
    }
}
