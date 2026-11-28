using System.Globalization;

namespace Quasar.Ui.Components;

/// <summary>
/// Fills the translatable text parameters of the kit. A text the page passes may be null (an unchecked resource lookup),
/// blank or not a valid format; none of that may take the page down, so the control's own default is used instead, and a
/// template that cannot be formatted is shown as it is.
/// </summary>
internal static class QuasarText
{
    /// <summary>Replaces {0}, {1} and so on with the values, last placeholder first, so a value holding "{1}" is not replaced again.</summary>
    public static string Fill(string? template, string fallback, params string?[] values)
    {
        var format = string.IsNullOrWhiteSpace(template) ? fallback : template;
        for (var index = values.Length - 1; index >= 0; index--)
            format = format.Replace("{" + index.ToString(CultureInfo.InvariantCulture) + "}", values[index] ?? string.Empty, StringComparison.Ordinal);

        return format;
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
