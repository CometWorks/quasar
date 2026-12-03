using System.Globalization;
using System.Text;

namespace Quasar.Ui.Components;

/// <summary>
/// Fills the translatable text parameters of the kit. A text the page passes may be null (an unchecked resource lookup),
/// blank or not a valid format; none of that may take the page down, so the control's own default is used instead, and a
/// template that cannot be formatted is shown as it is.
/// </summary>
internal static class QuasarText
{
    /// <summary>
    /// Replaces {0}, {1} and so on with the values in one pass from left to right, so the text of a value is never read for
    /// placeholders: a value holding "{0}" or "{1}" is shown as it is. A placeholder with no value is left as it is. There is
    /// no escape for a brace (unlike <see cref="Format"/>, where "{{" is a literal brace): "{{0}}" is a brace, the value and a
    /// brace.
    /// </summary>
    public static string Fill(string? template, string fallback, params string?[] values)
    {
        var format = string.IsNullOrWhiteSpace(template) ? fallback : template;
        if (values.Length == 0 || !format.Contains('{', StringComparison.Ordinal))
            return format;

        var text = new StringBuilder(format.Length + 16);
        var position = 0;
        while (position < format.Length)
        {
            var open = format.IndexOf('{', position);
            if (open < 0)
            {
                text.Append(format, position, format.Length - position);
                break;
            }

            text.Append(format, position, open - position);
            var end = open + 1;
            while (end < format.Length && char.IsAsciiDigit(format[end]))
                end++;

            // Only the plain form of a number names a value: {1}, not {01} or {+1}.
            var digits = format.AsSpan(open + 1, end - open - 1);
            if (end < format.Length && format[end] == '}' && digits.Length > 0 && (digits.Length == 1 || digits[0] != '0')
                && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < values.Length)
            {
                text.Append(values[index]);
                position = end + 1;
            }
            else
            {
                text.Append('{');
                position = open + 1;
            }
        }

        return text.ToString();
    }

    /// <summary>Formats with the current culture; a template that is not a valid format is shown as it is.</summary>
    public static string Format(string? template, string fallback, params object?[] args)
    {
        var format = string.IsNullOrWhiteSpace(template) ? fallback : template;
        try
        {
            return string.Format(CultureInfo.CurrentCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }
}
