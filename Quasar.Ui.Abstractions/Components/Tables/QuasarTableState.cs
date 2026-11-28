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
    /// <summary>Creates the state without filters or tie-breaking columns. It keeps the original four-value shape.</summary>
    public QuasarTableState(int page, int pageSize, string? sortKey, bool descending)
        : this(page, pageSize, sortKey, descending, null, null)
    {
    }
}

/// <summary>One column in a table's sort order.</summary>
/// <param name="Key">The column key.</param>
/// <param name="Descending">True for descending order.</param>
public readonly record struct QuasarSortKey(string Key, bool Descending);
