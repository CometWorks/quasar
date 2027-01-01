using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Quasar.Client.Fleet;

/// <summary>
/// Matches log lines against a search. Quasar finds the lines with it and the browser marks the text
/// with it, so both agree on what matches.
/// </summary>
public sealed class LogMatcher
{
    public const int MaxQueryLength = 1000;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private readonly Regex _pattern;

    private LogMatcher(Regex pattern) => _pattern = pattern;

    public static bool TryCreate(string query, bool regex, bool caseSensitive,
        [NotNullWhen(true)] out LogMatcher? matcher, [NotNullWhen(false)] out string? error)
    {
        matcher = null;
        error = null;
        if (query.Length > MaxQueryLength)
        {
            error = $"Use at most {MaxQueryLength} characters.";
            return false;
        }

        var options = RegexOptions.CultureInvariant;
        if (!caseSensitive)
            options |= RegexOptions.IgnoreCase;
        // Anyone who can view the server can send a pattern. This engine's time grows linearly with the
        // line, whatever the pattern, where a backtracking one can hang on a single line.
        if (regex)
            options |= RegexOptions.NonBacktracking;

        try
        {
            matcher = new(new Regex(regex ? query : Regex.Escape(query), options, MatchTimeout));
            return true;
        }
        catch (NotSupportedException)
        {
            error = "This regex is too complex, or uses a lookaround, backreference or atomic group. Those aren't supported.";
        }
        catch (RegexParseException exception)
        {
            // The browser build leaves out .NET's own message texts.
            var reason = Regex.Replace(exception.Error.ToString(), "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant();
            error = $"Invalid regex: {reason} at character {exception.Offset}.";
        }
        return false;
    }

    public bool IsMatch(string line) => _pattern.IsMatch(line);

    /// <summary>Splits a line into plain and matching parts. Adjacent matches become one part.</summary>
    public IReadOnlyList<(string Text, bool Match)> Split(string line)
    {
        var parts = new List<(string, bool)>();
        int plainStart = 0, matchStart = 0, matchEnd = 0;

        void Flush()
        {
            if (matchEnd == matchStart)
                return;
            if (matchStart > plainStart)
                parts.Add((line[plainStart..matchStart], false));
            parts.Add((line[matchStart..matchEnd], true));
            plainStart = matchEnd;
        }

        try
        {
            foreach (var match in _pattern.EnumerateMatches(line))
            {
                if (match.Length == 0)
                    continue;
                if (match.Index != matchEnd || matchEnd == matchStart)
                {
                    Flush();
                    matchStart = match.Index;
                }
                matchEnd = match.Index + match.Length;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return [(line, false)];
        }

        Flush();
        if (plainStart < line.Length || parts.Count == 0)
            parts.Add((line[plainStart..], false));
        return parts;
    }
}
