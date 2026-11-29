namespace Quasar.Ui.Components;

/// <summary>Compares table values with nulls always last, in either direction.</summary>
internal sealed class QuasarNullsLastComparer : IComparer<object?>
{
    public static readonly QuasarNullsLastComparer Ascending = new(descending: false);
    public static readonly QuasarNullsLastComparer Descending = new(descending: true);

    private readonly bool _descending;

    private QuasarNullsLastComparer(bool descending) => _descending = descending;

    public int Compare(object? x, object? y)
    {
        if (x is null && y is null)
            return 0;
        if (x is null)
            return 1;
        if (y is null)
            return -1;

        var result = CompareValues(x, y);
        return _descending ? -result : result;
    }

    // One total order, so a column that mixes types gives the same rows however its rows arrive. Values are ranked first:
    // numbers (of any numeric type, compared as numbers), then text, then other values that can be compared (grouped by
    // type, and compared within a type), then values with no order of their own (by their text form).
    private static int CompareValues(object x, object y)
    {
        var rankX = RankOf(x);
        var rankY = RankOf(y);
        if (rankX != rankY)
            return rankX.CompareTo(rankY);

        switch (rankX)
        {
            case NumberRank:
                return CompareNumbers(x, y);
            case TextRank:
                return CompareText((string)x, (string)y);
            case OrderedRank:
                return x.GetType() == y.GetType()
                    ? ((IComparable)x).CompareTo(y)
                    : string.CompareOrdinal(x.GetType().AssemblyQualifiedName, y.GetType().AssemblyQualifiedName);
            default:
                return CompareText(
                    Convert.ToString(x, System.Globalization.CultureInfo.CurrentCulture),
                    Convert.ToString(y, System.Globalization.CultureInfo.CurrentCulture));
        }
    }

    private const int NumberRank = 0;
    private const int TextRank = 1;
    private const int OrderedRank = 2;
    private const int TextFormRank = 3;

    private static int RankOf(object value) => value switch
    {
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => NumberRank,
        string => TextRank,
        IComparable => OrderedRank,
        _ => TextFormRank,
    };

    // Floating point on either side compares as double (double.CompareTo puts NaN first, so it stays an order); two exact
    // numbers compare as decimal, which holds every integer type without rounding.
    private static int CompareNumbers(object x, object y) =>
        x is float or double || y is float or double
            ? ToDouble(x).CompareTo(ToDouble(y))
            : Convert.ToDecimal(x, System.Globalization.CultureInfo.InvariantCulture)
                .CompareTo(Convert.ToDecimal(y, System.Globalization.CultureInfo.InvariantCulture));

    private static double ToDouble(object value) => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);

    // Visible text sorts by the reader's language and ignores case, which is not an ordinal order.
    private static int CompareText(string? left, string? right) =>
        System.Globalization.CultureInfo.CurrentCulture.CompareInfo.Compare(
            left, right, System.Globalization.CompareOptions.IgnoreCase);
}
