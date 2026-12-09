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
    /// <summary>What a filter text asks of a cell.</summary>
    public enum Kind
    {
        /// <summary>Nothing: the text is blank or only a symbol being typed.</summary>
        None,
        Contains,
        NotContains,
        Exact,
        Greater,
        GreaterOrEqual,
        Less,
        LessOrEqual,
    }

    /// <summary>
    /// A filter text read once: the rule and its operand. A pass over many rows reads its rules once, so matching a row
    /// cuts no text and parses no rule for each row.
    /// </summary>
    public readonly record struct Rule(Kind Kind, string Operand)
    {
        /// <summary>Reads a filter text. A blank text, or a symbol with no operand, asks for nothing.</summary>
        public static Rule Parse(string? filter)
        {
            var text = filter?.Trim() ?? string.Empty;
            if (text.Length == 0)
                return new Rule(Kind.None, string.Empty);

            switch (text[0])
            {
                case '=':
                {
                    var operand = text[1..].Trim();
                    return operand.Length == 0 ? new Rule(Kind.None, string.Empty) : new Rule(Kind.Exact, operand);
                }

                case '!':
                {
                    var operand = text[1..].Trim();
                    return operand.Length == 0 ? new Rule(Kind.None, string.Empty) : new Rule(Kind.NotContains, operand);
                }

                case '>':
                case '<':
                {
                    var orEqual = text.Length > 1 && text[1] == '=';
                    var operand = text[(orEqual ? 2 : 1)..].Trim();
                    if (operand.Length == 0)
                        return new Rule(Kind.None, string.Empty);

                    return (text[0], orEqual) switch
                    {
                        ('>', true) => new Rule(Kind.GreaterOrEqual, operand),
                        ('>', false) => new Rule(Kind.Greater, operand),
                        (_, true) => new Rule(Kind.LessOrEqual, operand),
                        _ => new Rule(Kind.Less, operand),
                    };
                }

                default:
                    return new Rule(Kind.Contains, text);
            }
        }
    }

    public static bool Matches(string? cell, string filter) => Matches(cell, Rule.Parse(filter));

    public static bool Matches(string? cell, Rule rule)
    {
        var text = cell ?? string.Empty;
        switch (rule.Kind)
        {
            case Kind.None:
                return true;
            case Kind.Exact:
                return Compare(text.AsSpan().Trim(), rule.Operand) == 0;
            case Kind.NotContains:
                return !text.Contains(rule.Operand, StringComparison.CurrentCultureIgnoreCase);
            case Kind.Greater:
                return Compare(text.AsSpan().Trim(), rule.Operand) > 0;
            case Kind.GreaterOrEqual:
                return Compare(text.AsSpan().Trim(), rule.Operand) >= 0;
            case Kind.Less:
                return Compare(text.AsSpan().Trim(), rule.Operand) < 0;
            case Kind.LessOrEqual:
                return Compare(text.AsSpan().Trim(), rule.Operand) <= 0;
            default:
                return text.Contains(rule.Operand, StringComparison.CurrentCultureIgnoreCase);
        }
    }

    private static int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right) =>
        decimal.TryParse(left, NumberStyles.Number, CultureInfo.CurrentCulture, out var a)
        && decimal.TryParse(right, NumberStyles.Number, CultureInfo.CurrentCulture, out var b)
            ? a.CompareTo(b)
            : CultureInfo.CurrentCulture.CompareInfo.Compare(left, right, CompareOptions.IgnoreCase);
}
