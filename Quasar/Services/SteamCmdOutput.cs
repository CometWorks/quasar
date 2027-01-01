using System.Text;
using System.Text.RegularExpressions;

namespace Quasar.Services;

/// <summary>
/// Collects SteamCMD output for the log (DIS-0262). SteamCMD prints its error last, after thousands of
/// progress lines on a large download. So each run of progress lines is reduced to its first and last line,
/// and output that is still too long loses its middle, never its end. Every cut is marked.
/// </summary>
internal sealed partial class SteamCmdOutput(int maxLength = SteamCmdOutput.LogLength)
{
    /// <summary>Upper bound for the log. With the progress lines collapsed, normal output stays far below it.</summary>
    internal const int LogLength = 16384;

    /// <summary>Upper bound for a message shown in the UI.</summary>
    internal const int MessageLength = 1200;

    private readonly int _headLength = maxLength / 4;
    private readonly int _tailLength = maxLength - maxLength / 4;
    private readonly StringBuilder _head = new();
    private readonly Queue<string> _tail = new();
    private bool _headClosed;
    private int _tailUsed;
    private int _droppedLines;

    private string? _progress;
    private string? _lastProgressLine;
    private int _droppedProgressLines;

    /// <summary>The collapsed and bounded form of output that was read as a whole.</summary>
    public static string Condense(string? text, int maxLength = LogLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var output = new SteamCmdOutput(maxLength);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
            output.Add(line);
        return output.Complete();
    }

    /// <summary>
    /// Replaces the account name and password. Call it before <see cref="Condense"/>, which can cut a
    /// long line in the middle of a secret.
    /// </summary>
    public static string Redact(string text, SteamWorkshopCredentials? account)
    {
        if (account is null)
            return text;

        // The longer value first: one can contain the other.
        foreach (var secret in new[] { account.SteamPassword, account.SteamPassword.Trim(), account.SteamUsername.Trim() }
                     .Where(value => value.Length > 0)
                     .OrderByDescending(value => value.Length))
            text = text.Replace(secret, "***", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    public void Add(string line)
    {
        var match = ProgressLine().Match(line);
        var progress = match.Success ? match.Groups["activity"].Value : null;
        if (progress is not null && progress == _progress)
        {
            if (_lastProgressLine is not null)
                _droppedProgressLines++;
            _lastProgressLine = line;
            return;
        }

        EndProgress();
        _progress = progress;
        Append(line);
    }

    /// <summary>The output collected so far.</summary>
    public string Complete()
    {
        EndProgress();
        var output = new StringBuilder(_head.ToString());
        if (_droppedLines > 0)
            output.Append("[... ").Append(_droppedLines).AppendLine(" lines omitted ...]");
        foreach (var line in _tail)
            output.AppendLine(line);
        return output.ToString().TrimEnd();
    }

    private void EndProgress()
    {
        if (_droppedProgressLines > 0)
            Append($"[... {_droppedProgressLines} progress lines omitted ...]");
        if (_lastProgressLine is not null)
            Append(_lastProgressLine);
        _progress = null;
        _lastProgressLine = null;
        _droppedProgressLines = 0;
    }

    private void Append(string line)
    {
        // One line may take at most half of the tail, so that the lines around it stay too.
        var lineLength = _tailLength / 2;
        if (line.Length > lineLength)
            line = $"{line[..(lineLength / 4)]}[... {line.Length - lineLength} characters omitted ...]{line[^(lineLength - lineLength / 4)..]}";

        if (!_headClosed && _head.Length + line.Length <= _headLength)
        {
            _head.AppendLine(line);
            return;
        }

        _headClosed = true;
        _tail.Enqueue(line);
        _tailUsed += line.Length + Environment.NewLine.Length;
        while (_tailUsed > _tailLength)
        {
            _tailUsed -= _tail.Dequeue().Length + Environment.NewLine.Length;
            _droppedLines++;
        }
    }

    // " Update state (0x61) downloading, progress: 18.39 (1501265292 / 8722022773)", and while SteamCMD
    // updates itself "[ 12%] Downloading update (4,096 of 33,120 KB)...".
    [GeneratedRegex(@"^\s*(?:(?<activity>Update state \([^)]+\) [^,]+), progress:|\[\s*\d+%\]\s*(?<activity>Downloading update)\b)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProgressLine();
}
