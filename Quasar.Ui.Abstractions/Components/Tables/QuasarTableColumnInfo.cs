namespace Quasar.Ui.Components;

/// <summary>What a column tells its table about itself, so the table can filter and hide it.</summary>
/// <typeparam name="T">Row type.</typeparam>
internal sealed class QuasarTableColumnInfo<T>
{
    public string Key { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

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

    /// <summary>The alignment class of the column's cells.</summary>
    public string? AlignClass { get; set; }
}
