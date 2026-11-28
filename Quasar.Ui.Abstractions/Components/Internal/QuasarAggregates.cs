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
                IComparable? best = null;
                foreach (var row in rows)
                {
                    if (value(row) is not IComparable candidate || (best is not null && candidate.GetType() != best.GetType()))
                        continue;

                    if (best is null || (kind == QuasarAggregate.Min ? candidate.CompareTo(best) < 0 : candidate.CompareTo(best) > 0))
                        best = candidate;
                }

                return best;

            default:
                return null;
        }
    }

    // Sums in decimal when every value allows it, so 0.1 + 0.2 shows as 0.3; a double or an overflow falls back to double. A
    // sum of whole numbers that fits is a long, so a whole-number Format such as D3 or X2 still applies to it.
    private static object? Total<T>(IReadOnlyList<T> rows, Func<T, object?> value, bool average)
    {
        decimal exact = 0;
        var approximate = 0d;
        var useDouble = false;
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
            if (useDouble)
                continue;

            if (raw is double or float)
            {
                useDouble = true;
                continue;
            }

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
            return average ? approximate / count : approximate;

        if (average)
            return exact / count;

        // Boxed apart: a conditional of long and decimal would turn the long back into a decimal.
        if (wholeNumbers && exact is >= long.MinValue and <= long.MaxValue)
            return (long)exact;

        return exact;
    }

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
