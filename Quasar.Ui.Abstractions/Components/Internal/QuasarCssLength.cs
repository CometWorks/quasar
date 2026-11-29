using System.Text.RegularExpressions;

namespace Quasar.Ui.Components;

/// <summary>
/// Accepts only plain CSS lengths for the size parameters controls turn into inline styles: a number with a unit, a
/// bare <c language="text">0</c>, or a <c language="text">calc()</c> of lengths. A number with no unit is not a length in CSS, so it is refused.
/// The number may leave out the zero before its point (<c language="text">.5rem</c>), as CSS allows.
/// </summary>
internal static partial class QuasarCssLength
{
    [GeneratedRegex(@"^(?:0|(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?:px|%|em|rem|ch|vw|vh|dvw|dvh|svw|svh|lvw|lvh|vmin|vmax)|calc\([0-9a-z%.+\-*/ ()]{1,60}\))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Pattern { get; }

    [GeneratedRegex(@"(?<name>[a-z0-9_\-]+)\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 100)]
    private static partial Regex FunctionName { get; }

    /// <summary>Returns the trimmed length, or <see langword="null"/> when it is empty or not a plain length.</summary>
    public static string? Sanitize(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        // Only plain ASCII: with ignored letter case some other characters count as letters (the Kelvin sign as k), and
        // no CSS length uses one.
        foreach (var character in trimmed)
        {
            if (character > 0x7E || character < 0x20)
                return null;
        }

        // This runs while a control draws, where a throw would break the page: a value that takes too long to check is
        // refused like any other value that is not a plain length.
        try
        {
            if (!Pattern.IsMatch(trimmed))
                return null;

            // A comment opener or unbalanced brackets could swallow the declarations that follow.
            if (trimmed.Contains("/*", StringComparison.Ordinal) || trimmed.Contains("*/", StringComparison.Ordinal))
                return null;

            // Only calc() may appear; a function such as url(), var() or log2() has no place in a size. Without a bracket
            // there is no function to look for.
            if (trimmed.Contains('(', StringComparison.Ordinal))
            {
                foreach (Match call in FunctionName.Matches(trimmed))
                {
                    if (!string.Equals(call.Groups["name"].Value, "calc", StringComparison.OrdinalIgnoreCase))
                        return null;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        var depth = 0;
        foreach (var character in trimmed)
        {
            if (character == '(')
                depth++;
            else if (character == ')' && --depth < 0)
                return null;
        }

        return depth == 0 ? trimmed : null;
    }

    /// <summary>
    /// Like <see cref="Sanitize"/>, but a refused value is written to the host's log as a warning instead of being dropped
    /// silently, so a mistake is found without breaking the page. The caller keeps the last refused value in
    /// <paramref name="lastRefused"/>; the warning is written once per distinct refused value, so a size that is read on
    /// every render is reported only when it changes.
    /// </summary>
    public static string? SanitizeOrLog(string? value, QuasarWarnings warnings, string parameter, ref string? lastRefused)
    {
        var length = Sanitize(value);
        if (length is not null || string.IsNullOrWhiteSpace(value))
        {
            lastRefused = null;
            return length;
        }

        if (!string.Equals(value, lastRefused, StringComparison.Ordinal))
        {
            lastRefused = value;
            if (warnings.Claim(parameter + "=" + value))
            {
                warnings.Warning(
                    $"Quasar {warnings.Category}.{parameter} '{QuasarWarnings.Clean(value)}' is not a plain CSS length and is ignored. "
                    + "Use a value such as 20rem or calc(100vh - 8rem).");
            }
        }

        return null;
    }
}
