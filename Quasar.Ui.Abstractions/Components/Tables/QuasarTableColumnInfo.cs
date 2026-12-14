namespace Quasar.Ui.Components;

/// <summary>What a column tells its table about itself, so the table can filter and hide it.</summary>
/// <typeparam name="T">Row type.</typeparam>
internal sealed class QuasarTableColumnInfo<T>
{
    public string Key { get; set; } = string.Empty;

    /// <summary>The values the column's picker offers, or null when it draws a text box.</summary>
    public string[]? FilterChoices { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// The name the user's view (hidden columns, column order, the saved view) knows the column by: its title, or for a column
    /// in a <see cref="QuasarTableColumnGroup"/> the group's title and its own, so "CPU › Max" and "RAM › Max" are two columns.
    /// </summary>
    public string ViewName
    {
        get
        {
            if (string.IsNullOrEmpty(Group))
                return Title;

            // Read for every cell of every drawn row, so the joined name is made once per title and group.
            if (_viewName is null || !ReferenceEquals(_viewNameTitle, Title) || !ReferenceEquals(_viewNameGroup, Group))
            {
                _viewNameTitle = Title;
                _viewNameGroup = Group;
                _viewName = Group + " › " + Title;
            }

            return _viewName;
        }
    }

    private string? _viewName;
    private string? _viewNameTitle;
    private string? _viewNameGroup;

    /// <summary>How important the column is on a narrow screen: 1 is always shown, 2 and 3 are hidden on narrower screens.</summary>
    public int Priority { get; set; } = 1;

    /// <summary>Whether the column is pinned to a side, for a compare table's misuse warning.</summary>
    public QuasarColumnPin Pin { get; set; }

    public bool Hideable { get; set; } = true;

    public Func<T, string?>? FilterBy { get; set; }

    /// <summary>True when the column offers a filter box: it sets Filterable or has text to filter by.</summary>
    public bool Filterable { get; set; }

    /// <summary>The text of this column's cell for a row, when the cell is plain text. A compare table uses it to find differences.</summary>
    public Func<T, string?>? Text { get; set; }

    /// <summary>The total drawn under this column, or none.</summary>
    public QuasarAggregate Aggregate { get; set; }

    /// <summary>Reads the column's value from a row, for totals. Null when the column has no property.</summary>
    public Func<T, object?>? Value { get; set; }

    /// <summary>The type of the column's property, so a filter can offer the right control.</summary>
    public Type? ValueType { get; set; }

    /// <summary>The title of the group heading above this column, or none.</summary>
    public string? Group { get; set; }

    /// <summary>The format string of the column's value.</summary>
    public string? Format { get; set; }

    /// <summary>Element id of the heading, so focus can return to it after the column moves.</summary>
    public string Id { get; } = "quasar-th-" + Guid.NewGuid().ToString("n");

    /// <summary>Draws this column's cell for a row, when the column owns its cells.</summary>
    public Func<T, Microsoft.AspNetCore.Components.RenderFragment>? Cell { get; set; }

    /// <summary>Draws this column's heading, so the table can place it.</summary>
    public Microsoft.AspNetCore.Components.RenderFragment? Header { get; set; }

    /// <summary>The extra attributes the page gave this column's group, drawn on the group heading (the table's own attributes win).</summary>
    public IReadOnlyDictionary<string, object>? GroupAttributes { get; set; }

    /// <summary>Extra class of a body cell, by row.</summary>
    public Func<T, string?>? CellClass { get; set; }

    /// <summary>Extra attributes of a body cell, by row.</summary>
    public Func<T, IReadOnlyDictionary<string, object>?>? CellAttributes { get; set; }

    /// <summary>The alignment class of the column's cells.</summary>
    public string? AlignClass { get; set; }
}
