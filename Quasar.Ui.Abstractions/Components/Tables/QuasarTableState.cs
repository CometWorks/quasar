namespace Quasar.Ui.Components;

/// <summary>Page, size, sort and filter state passed to <see cref="QuasarTableBase{T}.LoadData"/>.</summary>
/// <param name="Page">One-based page number.</param>
/// <param name="PageSize">Rows per page.</param>
/// <param name="SortKey">Active column key, or null when unsorted.</param>
/// <param name="Descending">True for descending order.</param>
/// <param name="Filters">
/// The text typed into each column's filter box, by column key. Null when no
/// filter is active. It is what the user typed, so treat it as untrusted input: parameterise
/// it in queries and never build commands or paths from it.
/// </param>
/// <param name="AlsoSortBy">
/// The columns that break ties, in order, after the user Shift-clicked more headers. Null when only
/// <paramref name="SortKey"/> sorts.
/// </param>
public readonly record struct QuasarTableState(
    int Page,
    int PageSize,
    string? SortKey,
    bool Descending,
    IReadOnlyDictionary<string, string>? Filters,
    IReadOnlyList<QuasarSortKey>? AlsoSortBy)
{
    /// <summary>
    /// True when both states ask for the same page, size and sort, with the same filter texts (by column key) and the same
    /// tie-breaking columns in the same order. A missing filter list equals an empty one. Filter keys are compared
    /// <see cref="StringComparison.Ordinal"/>, like the table itself, whatever comparer the caller's dictionary uses, so the
    /// hash code agrees with this equality.
    /// </summary>
    /// <param name="other">The state to compare with.</param>
    public bool Equals(QuasarTableState other) =>
        Page == other.Page
        && PageSize == other.PageSize
        && string.Equals(SortKey, other.SortKey, StringComparison.Ordinal)
        && Descending == other.Descending
        && SameFilters(Filters, other.Filters)
        && SameSort(AlsoSortBy, other.AlsoSortBy);

    /// <summary>A hash code that agrees with <see cref="Equals(QuasarTableState)"/>.</summary>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Page);
        hash.Add(PageSize);
        hash.Add(SortKey, StringComparer.Ordinal);
        hash.Add(Descending);

        // The filters are added in an order that does not depend on the dictionary, so equal filters hash alike.
        var filterHash = 0;
        if (Filters is not null)
        {
            foreach (var pair in Filters)
                filterHash ^= HashCode.Combine(StringComparer.Ordinal.GetHashCode(pair.Key), StringComparer.Ordinal.GetHashCode(pair.Value ?? string.Empty));
        }

        hash.Add(filterHash);
        if (AlsoSortBy is not null)
        {
            foreach (var sort in AlsoSortBy)
                hash.Add(sort);
        }

        return hash.ToHashCode();
    }

    private static bool SameFilters(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        var leftCount = left?.Count ?? 0;
        if (leftCount != (right?.Count ?? 0))
            return false;

        if (leftCount == 0)
            return true;

        // Ordinal keys, like the table itself, whatever comparer the caller's dictionary uses. A dictionary that ignores case
        // must not make two different keys equal while the hash code (also ordinal) gives them different values.
        foreach (var pair in left!)
        {
            var found = false;
            foreach (var other in right!)
            {
                if (!string.Equals(pair.Key, other.Key, StringComparison.Ordinal))
                    continue;

                if (!string.Equals(pair.Value, other.Value, StringComparison.Ordinal))
                    return false;

                found = true;
                break;
            }

            if (!found)
                return false;
        }

        return true;
    }

    private static bool SameSort(IReadOnlyList<QuasarSortKey>? left, IReadOnlyList<QuasarSortKey>? right)
    {
        var leftCount = left?.Count ?? 0;
        if (leftCount != (right?.Count ?? 0))
            return false;

        for (var index = 0; index < leftCount; index++)
        {
            if (!left![index].Equals(right![index]))
                return false;
        }

        return true;
    }
}

/// <summary>One column in a table's sort order.</summary>
/// <param name="Key">The column key.</param>
/// <param name="Descending">True for descending order.</param>
public readonly record struct QuasarSortKey(string Key, bool Descending);
