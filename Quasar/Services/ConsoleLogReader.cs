using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Quasar.Client.Fleet;

namespace Quasar.Services;

/// <summary>
/// Reads and searches one log file for the server console. Line numbers are zero-based and count
/// every line of the file, so a search hit, an excerpt and a window all name the same line.
/// Every read stops at the file length it started with, because the server keeps writing.
/// </summary>
internal static class ConsoleLogReader
{
    internal const int WindowLines = 500;
    internal const int MaxMatches = 5000;
    private const int MaxAppendBytes = 4 * 1024 * 1024;
    private const int ErrorMatchLimit = 10;
    private const int ErrorContextLines = 50;
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(20);

    private static readonly string[] TimeFormats =
    [
        "H:mm", "H:mm:ss", "H:mm:ss.FFFFFFF",
        "yyyy-MM-dd", "yyyy-MM-dd H:mm", "yyyy-MM-dd H:mm:ss", "yyyy-MM-dd H:mm:ss.FFFFFFF",
    ];

    /// <summary>Reads the window that starts at a line, or the newest one without a line.</summary>
    internal static async Task<ServerLogLineWindow> ReadWindowAsync(string path, int? startLine, CancellationToken token)
    {
        await using var stream = Open(path);
        var length = stream.Length;
        var openLine = await FindOpenLineAsync(stream, length, token);

        var window = new List<string>(WindowLines);
        var newest = new Queue<string>(WindowLines + 1);
        var total = 0;
        await foreach (var line in ReadLinesAsync(stream, 0, length, token))
        {
            if (total >= startLine && window.Count < WindowLines)
                window.Add(line);
            newest.Enqueue(line);
            if (newest.Count > WindowLines)
                newest.Dequeue();
            total++;
        }

        var newestStart = total - newest.Count;
        return startLine is { } start && start < newestStart
            ? new(window, start, total, openLine, openLine < length)
            : new(newest.ToArray(), newestStart, total, openLine, openLine < length);
    }

    internal static async Task<ServerLogAppend> ReadAppendedLinesAsync(string path, long offset, CancellationToken token)
    {
        await using var stream = Open(path);
        var length = stream.Length;
        if (offset < 0 || offset > length || length - offset > MaxAppendBytes)
            return new([], length, Reset: true);

        var lines = new List<string>();
        await foreach (var line in ReadLinesAsync(stream, offset, length, token))
            lines.Add(line);

        var openLine = Math.Max(offset, await FindOpenLineAsync(stream, length, token));
        return new(lines, openLine, Reset: false, openLine < length);
    }

    /// <summary>Reads the given lines, which must be in ascending order.</summary>
    internal static async Task<string[]> ReadLinesAtAsync(string path, int[] numbers, CancellationToken token)
    {
        await using var stream = Open(path);
        var lines = new List<string>(numbers.Length);
        if (numbers.Length == 0)
            return [];

        var current = 0;
        await foreach (var line in ReadLinesAsync(stream, 0, stream.Length, token))
        {
            if (current++ != numbers[lines.Count])
                continue;
            lines.Add(line);
            if (lines.Count == numbers.Length)
                break;
        }
        return lines.ToArray();
    }

    internal static async Task<LogSearchResult> SearchAsync(string path, LogMatcher matcher, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(SearchTimeout);
        try
        {
            await using var stream = Open(path);
            var matches = new Queue<int>();
            var capped = false;
            var current = 0;
            await foreach (var line in ReadLinesAsync(stream, 0, stream.Length, limit.Token))
            {
                limit.Token.ThrowIfCancellationRequested();
                if (matcher.IsMatch(line))
                {
                    matches.Enqueue(current);
                    if (matches.Count > MaxMatches)
                    {
                        matches.Dequeue();
                        capped = true;
                    }
                }
                current++;
            }
            return new(matches.ToArray(), capped);
        }
        catch (Exception exception) when (exception is RegexMatchTimeoutException ||
                                          exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            return new([], false, "The search took too long. Try a simpler pattern.");
        }
    }

    /// <summary>
    /// Finds the first line at or after a time, read as written in the log. A time without a date
    /// means the last time the log passed it.
    /// </summary>
    internal static async Task<LogTimeResult> FindTimeAsync(string path, string text, CancellationToken token)
    {
        text = text.Trim();
        if (!DateTime.TryParseExact(text.Replace('T', ' ').Replace(',', '.'), TimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.NoCurrentDateDefault, out var target))
            return new(-1, "Enter a time such as 15:33, 15:33:27 or 2027-01-01 15:33.");

        var anyDay = target.Date == DateTime.MinValue;
        int found = -1, current = -1;
        DateTime? first = null;
        var latest = DateTime.MinValue;
        await using var stream = Open(path);
        await foreach (var line in ReadLinesAsync(stream, 0, stream.Length, token))
        {
            current++;
            // Threads can write slightly out of order; only a line that moves the clock forward counts.
            if (ReadTimestamp(line) is not { } time || time <= latest)
                continue;

            if (anyDay)
            {
                // The clock passed the target when it lies between the previous line and this one,
                // today or, for a gap over midnight, yesterday.
                var passed = time.Date + target.TimeOfDay;
                if (passed > time && first is not null)
                    passed -= passed.Date > DateTime.MinValue ? TimeSpan.FromDays(1) : TimeSpan.Zero;
                if (passed <= time && passed > latest)
                    found = current;
            }
            else if (time >= target)
            {
                found = current;
                break;
            }

            first ??= time;
            latest = time;
        }

        if (found >= 0)
            return new(found);
        return new(-1, first is null
            ? "This log has no times to go to."
            : $"No entry at or after {text}. The log runs from {Format(first.Value)} to {Format(latest)}.");

        static string Format(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>Returns the newest error lines of the whole file with the lines after them.</summary>
    internal static async Task<LogErrorExcerpts> ReadErrorsAsync(string path, CancellationToken token)
    {
        await using var stream = Open(path);
        var length = stream.Length;
        var errors = new Queue<int>();
        var current = 0;
        await foreach (var line in ReadLinesAsync(stream, 0, length, token))
        {
            if (DedicatedServerSupervisor.IsErrorLogLine(line))
            {
                errors.Enqueue(current);
                if (errors.Count > ErrorMatchLimit)
                    errors.Dequeue();
            }
            current++;
        }

        var ranges = new List<(int Start, int End)>();
        foreach (var error in errors)
        {
            var end = Math.Min(current - 1, error + ErrorContextLines);
            if (ranges.Count > 0 && error <= ranges[^1].End + 1)
                ranges[^1] = (ranges[^1].Start, end);
            else
                ranges.Add((error, end));
        }

        var excerpts = ranges.Select(range => new List<string>()).ToArray();
        var index = 0;
        current = 0;
        if (ranges.Count > 0)
        {
            await foreach (var line in ReadLinesAsync(stream, 0, length, token))
            {
                if (current >= ranges[index].Start)
                    excerpts[index].Add(line);
                if (current++ == ranges[index].End && ++index == ranges.Count)
                    break;
            }
        }
        return new(ranges.Select((range, i) => new LogExcerpt(range.Start, excerpts[i].ToArray())).ToArray(),
            errors.Count > 0 ? errors.Last() : null);
    }

    private static DateTime? ReadTimestamp(string line)
    {
        const int seconds = 19; // yyyy-MM-dd HH:mm:ss
        if (line.Length < seconds || !char.IsAsciiDigit(line[0]) || line[4] != '-' || line[10] is not (' ' or 'T'))
            return null;

        var end = seconds;
        if (line.Length > end && line[end] is '.' or ',')
        {
            end++;
            while (end < line.Length && end <= seconds + 7 && char.IsAsciiDigit(line[end]))
                end++;
        }
        return DateTime.TryParseExact(line[..end].Replace('T', ' ').Replace(',', '.'), "yyyy-MM-dd HH:mm:ss.FFFFFFF",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static async IAsyncEnumerable<string> ReadLinesAsync(
        FileStream stream, long start, long end, [EnumeratorCancellation] CancellationToken token)
    {
        stream.Position = start;
        using var reader = new StreamReader(new SnapshotStream(stream, end), bufferSize: 64 * 1024);
        while (await reader.ReadLineAsync(token) is { } line)
            yield return line;
    }

    /// <summary>Returns where the last line starts while it has no line break, else the end.</summary>
    private static async Task<long> FindOpenLineAsync(FileStream stream, long end, CancellationToken token)
    {
        var buffer = new byte[4096];
        for (var position = end; position > 0;)
        {
            var count = (int)Math.Min(buffer.Length, position);
            position -= count;
            stream.Position = position;
            await stream.ReadExactlyAsync(buffer.AsMemory(0, count), token);
            var lineBreak = buffer.AsSpan(0, count).LastIndexOf((byte)'\n');
            if (lineBreak >= 0)
                return position + lineBreak + 1;
        }
        return 0;
    }

    /// <summary>Ends a growing file at a fixed length and leaves the file open when disposed.</summary>
    private sealed class SnapshotStream(FileStream inner, long end) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Limit(count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer[..Limit(buffer.Length)], cancellationToken);

        private int Limit(int count) => (int)Math.Clamp(end - inner.Position, 0, count);

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
