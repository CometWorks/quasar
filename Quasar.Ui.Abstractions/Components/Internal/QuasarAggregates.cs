using System.Globalization;

namespace Quasar.Ui.Components;

/// <summary>Works out the footer totals of a table column over a list of rows.</summary>
internal static class QuasarAggregates
{
    /// <summary>Returns the total, or null when there is nothing to total.</summary>
    /// <typeparam name="T">Row type.</typeparam>
    /// <param name="rows">The rows to total.</param>
    /// <param name="value">Reads the column's value from a row.</param>
    /// <param name="kind">Which total to work out.</param>
    public static object? Compute<T>(IReadOnlyList<T> rows, Func<T, object?> value, QuasarAggregate kind)
    {
        switch (kind)
        {
            case QuasarAggregate.Count:
                return rows.Count(row => value(row) is not null);

            case QuasarAggregate.Sum:
            case QuasarAggregate.Average:
                return Total(rows, value, kind == QuasarAggregate.Average);

            case QuasarAggregate.Min:
            case QuasarAggregate.Max:
                // The first comparable value decides the type; values of another type are skipped, so a column should hold
                // one type. Text compares by the viewer's language and ignores case, the order the column sorts by, not by
                // whatever string.CompareTo happens to use.
                IComparable? best = null;
                foreach (var row in rows)
                {
                    if (value(row) is not IComparable candidate || (best is not null && candidate.GetType() != best.GetType()))
                        continue;

                    if (best is null)
                    {
                        best = candidate;
                        continue;
                    }

                    var order = candidate is string text
                        ? StringComparer.CurrentCultureIgnoreCase.Compare(text, (string)best)
                        : candidate.CompareTo(best);
                    if (kind == QuasarAggregate.Min ? order < 0 : order > 0)
                        best = candidate;
                }

                return best;

            default:
                return null;
        }
    }

    // Sums in decimal, so 0.1 + 0.2 shows as 0.3. A float or a double is taken at the precision its type really has (7
    // significant digits for a float, 15 for a double: the rounding Convert.ToDecimal does), so neither the noise a float
    // shows once widened (0.1f is 0.10000000149011612 as a double) nor the noise of a double sum (0.1 + 0.2 is
    // 0.30000000000000004) reaches the footer. A total of float or double values is still returned as a double, so a format
    // made for the column keeps working. Only a value decimal cannot hold (NaN, an infinity, or beyond about 7.9e28) falls
    // back to a double sum, rounded to the 15 digits a double keeps. A sum of whole numbers that fits is a long, so a
    // whole-number Format such as D3 or X2 still applies to it.
    private static object? Total<T>(IReadOnlyList<T> rows, Func<T, object?> value, bool average)
    {
        decimal exact = 0;
        var approximate = 0d;
        var useDouble = false;
        var floating = false;
        var wholeNumbers = true;
        var count = 0;
        foreach (var row in rows)
        {
            var raw = value(row);
            if (!TryNumber(raw, out var number))
                continue;

            count++;
            approximate += number;
            wholeNumbers &= Type.GetTypeCode(raw!.GetType()) is >= TypeCode.SByte and <= TypeCode.UInt64;
            floating |= raw is double or float;
            if (useDouble)
                continue;

            try
            {
                exact += Convert.ToDecimal(raw, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                useDouble = true;
            }
        }

        if (count == 0)
            return null;

        if (useDouble)
            return RoundToDoublePrecision(average ? approximate / count : approximate);

        if (floating)
        {
            // Below about 1e-28 decimal holds nothing but zero: a total that is not zero in a double must not show as 0.
            if (exact == 0 && approximate != 0)
                return RoundToDoublePrecision(average ? approximate / count : approximate);

            return (double)(average ? exact / count : exact);
        }

        if (average)
            return exact / count;

        // Boxed apart: a conditional of long and decimal would turn the long back into a decimal.
        if (wholeNumbers && exact is >= long.MinValue and <= long.MaxValue)
            return (long)exact;

        return exact;
    }

    // The 15 significant digits a double holds exactly, so the noise in the digits past them is not shown. NaN and the
    // infinities are kept as they are.
    private static double RoundToDoublePrecision(double value) =>
        double.IsFinite(value)
            ? double.Parse(value.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
            : value;

    private static bool TryNumber(object? value, out double number)
    {
        if (value is not null and not Enum && Type.GetTypeCode(value.GetType()) is >= TypeCode.SByte and <= TypeCode.Decimal)
        {
            number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return true;
        }

        number = 0;
        return false;
    }
}
