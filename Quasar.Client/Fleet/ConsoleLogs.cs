namespace Quasar.Client.Fleet;

/// <summary>
/// A run of log lines. <see cref="FileLength"/> is where the next append read starts: the end of the
/// file, or the start of its last line while that line has no line break yet
/// (<see cref="OpenLine"/>), so that the finished line replaces the partial one.
/// </summary>
public sealed record ServerLogLineWindow(
    IReadOnlyList<string> Lines,
    int StartLine,
    int TotalLineCount,
    long FileLength,
    bool OpenLine = false);

public sealed record ServerLogAppend(
    IReadOnlyList<string> Lines,
    long FileLength,
    bool Reset,
    bool OpenLine = false);

/// <summary>Zero-based numbers of the matching lines, oldest first. Capped results keep the newest matches.</summary>
public sealed record LogSearchResult(int[] Lines, bool Capped, string? Error = null);

/// <summary>The zero-based first line at or after a time, or the reason there is none.</summary>
public sealed record LogTimeResult(int Line, string? Error = null);

public sealed record LogExcerpt(int StartLine, string[] Lines);
public sealed record LogErrorExcerpts(LogExcerpt[] Excerpts, int? NewestError);

/// <summary>One row of the log viewer. A heading between excerpts has no line number.</summary>
public sealed record LogRow(int? Line, string Text);

public sealed record LogFileInfo(string Path, string FileName, long Bytes, DateTime LastWriteTimeUtc);
public sealed record ConsoleFiles(string Directory, LogFileInfo[] Files);
public sealed record ConsoleLogRequest(
    string Server,
    string Kind,
    string? Name = null,
    string Mode = "latest",
    long Offset = 0,
    int Start = 0,
    string? Query = null,
    bool Regex = false,
    bool CaseSensitive = false,
    int[]? Lines = null);
