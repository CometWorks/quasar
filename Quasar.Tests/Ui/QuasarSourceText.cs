using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The shared reader of the repository's script, stylesheet and project text used by the text-pin tests. It finds the
/// repository root in one place and hands back the code without its comments, so a pin that sits in a comment does not
/// count. <see cref="Code"/> also collapses white space so a reformat does not break a pin. A pin proves the line is
/// present, not that the rule wins in a browser; the browser harness proves behaviour.
/// </summary>
internal static class QuasarSourceText
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The text without comments (block comments and line comments, also after code), white space collapsed.</summary>
    public static string Code(string text) =>
        Regex.Replace(WithoutComments(text), @"\s+", " ", RegexOptions.None, RegexTimeout);

    /// <summary>
    /// The text without block comments, line comments (also after code) and XML comments, with its line breaks kept (as LF),
    /// for pins that read a stylesheet or project file line by line.
    /// </summary>
    public static string Stripped(string text) =>
        WithoutComments(Regex.Replace(text.ReplaceLineEndings("\n"), "<!--.*?-->", string.Empty, RegexOptions.Singleline, RegexTimeout));

    /// <summary>
    /// Removes <c>/* */</c> blocks and <c>//</c> comments in one pass that knows about strings (single, double and template
    /// literals) and regular-expression literals, so a comment marker inside a string or a pattern is code and a name that only
    /// a trailing comment holds is gone. A <c>//</c> right after a colon is a URL, not a comment. A line break ends a quoted
    /// string or a pattern that was never closed, so one stray quote cannot hide the rest of the file.
    /// </summary>
    /// <param name="text">The script, stylesheet or project text.</param>
    /// <returns>The text with its comments removed and its line breaks kept (as LF).</returns>
    public static string WithoutComments(string text)
    {
        var lf = text.ReplaceLineEndings("\n");
        var result = new StringBuilder(lf.Length);
        var braces = new Stack<int>();
        var depth = 0;
        var inTemplate = false;
        var i = -1;
        while (++i < lf.Length)
        {
            var c = lf[i];
            if (inTemplate)
            {
                result.Append(c);
                if (c == '\\' && i + 1 < lf.Length)
                {
                    result.Append(lf[++i]);
                }
                else if (c == '`')
                {
                    inTemplate = false;
                }
                else if (c == '$' && i + 1 < lf.Length && lf[i + 1] == '{')
                {
                    // A ${ } hole in a template is code again until its closing brace.
                    result.Append(lf[++i]);
                    braces.Push(depth);
                    depth = 0;
                    inTemplate = false;
                }

                continue;
            }

            switch (c)
            {
                case '{':
                    depth++;
                    result.Append(c);
                    break;
                case '}':
                    if (depth == 0 && braces.Count > 0)
                    {
                        depth = braces.Pop();
                        inTemplate = true;
                    }
                    else if (depth > 0)
                    {
                        depth--;
                    }

                    result.Append(c);
                    break;
                case '`':
                    inTemplate = true;
                    result.Append(c);
                    break;
                case '"' or '\'':
                    i = CopyQuoted(lf, i, c, result);
                    break;
                case '/' when i + 1 < lf.Length && lf[i + 1] == '*':
                    var close = lf.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    var end = close < 0 ? lf.Length : close + 1;

                    // The line breaks inside the comment stay, so a line number counted in the result is the line of the source.
                    for (var inside = i + 2; inside < end; inside++)
                    {
                        if (lf[inside] == '\n')
                            result.Append('\n');
                    }

                    i = end;
                    break;
                case '/' when i + 1 < lf.Length && lf[i + 1] == '/' && !AfterColon(result) && !InUrl(result):
                    while (i + 1 < lf.Length && lf[i + 1] != '\n')
                        i++;
                    break;
                case '/' when StartsPattern(result):
                    i = CopyPattern(lf, i, result);
                    break;
                default:
                    result.Append(c);
                    break;
            }
        }

        return result.ToString();
    }

    // Copies a quoted string whole (a backslash keeps the next character) and returns the index of its last character. A line
    // break ends it, as a string in these files never spans lines.
    private static int CopyQuoted(string text, int start, char quote, StringBuilder result)
    {
        result.Append(quote);
        var i = start;
        while (++i < text.Length)
        {
            var c = text[i];
            if (c == '\n')
                return i - 1;

            result.Append(c);
            if (c == '\\' && i + 1 < text.Length && text[i + 1] != '\n')
                result.Append(text[++i]);
            else if (c == quote)
                return i;
        }

        return text.Length;
    }

    // Copies a regular-expression literal whole (a slash inside [] or after a backslash does not end it) and returns the index
    // of its last character. A line break ends it.
    private static int CopyPattern(string text, int start, StringBuilder result)
    {
        result.Append('/');
        var inClass = false;
        var i = start;
        while (++i < text.Length)
        {
            var c = text[i];
            if (c == '\n')
                return i - 1;

            result.Append(c);
            if (c == '\\' && i + 1 < text.Length && text[i + 1] != '\n')
                result.Append(text[++i]);
            else if (c == '[')
                inClass = true;
            else if (c == ']')
                inClass = false;
            else if (c == '/' && !inClass)
                return i;
        }

        return text.Length;
    }

    private static bool AfterColon(StringBuilder result) => result.Length > 0 && result[^1] == ':';

    // True inside an unclosed url( ... ) of a stylesheet, where // is part of the address and not a comment.
    private static bool InUrl(StringBuilder result)
    {
        var start = result.Length - 1;
        while (start >= 0 && result[start] is not (')' or '\n' or ';' or '{' or '}'))
            start--;

        for (var i = start + 1; i + 3 < result.Length; i++)
        {
            if (char.ToLowerInvariant(result[i]) == 'u' && char.ToLowerInvariant(result[i + 1]) == 'r'
                && char.ToLowerInvariant(result[i + 2]) == 'l' && result[i + 3] == '(')
                return true;
        }

        return false;
    }

    // Words after which a slash starts a pattern and is not a division.
    private static readonly HashSet<string> KeywordsBeforeAPattern =
        new(StringComparer.Ordinal) { "return", "typeof", "case", "in", "of", "delete", "void", "throw", "new", "else", "do", "yield", "await" };

    // A slash starts a pattern (not a division) after an operator, an opening bracket, a separator, or the start of the text.
    private static bool StartsPattern(StringBuilder result)
    {
        var i = result.Length - 1;
        while (i >= 0 && (result[i] == ' ' || result[i] == '\t'))
            i--;

        if (i < 0 || "(,=:[!&|?{};\n".Contains(result[i], StringComparison.Ordinal))
            return true;

        var wordEnd = i;
        while (i >= 0 && (char.IsAsciiLetter(result[i]) || result[i] == '_' || result[i] == '$'))
            i--;

        return wordEnd > i && KeywordsBeforeAPattern.Contains(result.ToString(i + 1, wordEnd - i));
    }

    /// <summary>The full path of a file under the repository root (the folder that holds Quasar.sln).</summary>
    public static string RepositoryPath(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return Path.Combine([directory.FullName, .. parts]);
    }

    /// <summary>The repository file read as code: <see cref="Code"/> is always applied.</summary>
    public static async Task<string> ReadCodeAsync(params string[] parts) =>
        Code(await File.ReadAllTextAsync(RepositoryPath(parts)));

    /// <summary>The repository file read with comments removed and its lines kept: <see cref="Stripped"/> is always applied.</summary>
    public static async Task<string> ReadStrippedAsync(params string[] parts) =>
        Stripped(await File.ReadAllTextAsync(RepositoryPath(parts)));
}
