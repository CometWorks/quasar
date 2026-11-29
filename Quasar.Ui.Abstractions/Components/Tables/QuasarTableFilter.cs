using System.Globalization;

namespace Quasar.Ui.Components;

/// <summary>
/// The rule behind a column filter box. Plain text matches anywhere in the cell, ignoring case.
/// A leading symbol changes that: <c language="text">=</c> an exact match,
/// <c language="text">!</c> text that is not in the cell, and <c language="text">&gt;</c>,
/// <c language="text">&gt;=</c>, <c language="text">&lt;</c>, <c language="text">&lt;=</c> a comparison,
/// numeric when both sides are numbers and alphabetical otherwise.
/// </summary>
internal static class QuasarTableFilter
{
    public static bool Matches(string? cell, string filter)
    {
        var text = cell ?? string.Empty;
        var rule = filter.Trim();
        if (rule.Length == 0)
            return true;

        if (rule[0] == '=')
        {
            // A lone symbol is a rule still being typed, not a request: it filters nothing, as `!`, `>` and `<` do.
            var exact = rule[1..].Trim();
            return exact.Length == 0 || Compare(text.Trim(), exact) == 0;
        }

        if (rule[0] == '!')
        {
            var unwanted = rule[1..].Trim();
            return unwanted.Length == 0 || !text.Contains(unwanted, StringComparison.CurrentCultureIgnoreCase);
        }

        if (rule[0] is '>' or '<')
        {
            var orEqual = rule.Length > 1 && rule[1] == '=';
            var operand = rule[(orEqual ? 2 : 1)..].Trim();
            if (operand.Length == 0)
                return true;

            var order = Compare(text.Trim(), operand);
            return (rule[0], orEqual) switch
            {
                ('>', true) => order >= 0,
                ('>', false) => order > 0,
                (_, true) => order <= 0,
                _ => order < 0,
            };
        }

        return text.Contains(rule, StringComparison.CurrentCultureIgnoreCase);
    }

    private static int Compare(string left, string right) =>
        decimal.TryParse(left, NumberStyles.Number, CultureInfo.CurrentCulture, out var a)
        && decimal.TryParse(right, NumberStyles.Number, CultureInfo.CurrentCulture, out var b)
            ? a.CompareTo(b)
            : CultureInfo.CurrentCulture.CompareInfo.Compare(left, right, CompareOptions.IgnoreCase);
}
