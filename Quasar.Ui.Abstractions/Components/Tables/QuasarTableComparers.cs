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

    // Values of one comparable type sort naturally. Anything else falls back to
    // the text form, so a column that mixes types or holds objects without an
    // order still sorts instead of throwing.
    private static int CompareValues(object x, object y)
    {
        if (x is string left && y is string right)
            return CompareText(left, right);

        if (x is IComparable comparable && x.GetType() == y.GetType())
            return comparable.CompareTo(y);

        return CompareText(
            Convert.ToString(x, System.Globalization.CultureInfo.CurrentCulture),
            Convert.ToString(y, System.Globalization.CultureInfo.CurrentCulture));
    }

    // Visible text sorts by the reader's language and ignores case, which is not an ordinal order.
    private static int CompareText(string? left, string? right) =>
        System.Globalization.CultureInfo.CurrentCulture.CompareInfo.Compare(
            left, right, System.Globalization.CompareOptions.IgnoreCase);
}
