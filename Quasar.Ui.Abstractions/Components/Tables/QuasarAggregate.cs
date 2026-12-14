namespace Quasar.Ui.Components;

/// <summary>A total that <see cref="QuasarTableColumn{T}.Aggregate"/> draws in the footer under a column.</summary>
public enum QuasarAggregate
{
    /// <summary>No total for this column.</summary>
    None = 0,

    /// <summary>The sum of the numbers in the column.</summary>
    Sum = 1,

    /// <summary>The average of the numbers in the column.</summary>
    Average = 2,

    /// <summary>How many rows have a value in the column.</summary>
    Count = 3,

    /// <summary>The smallest value in the column.</summary>
    Min = 4,

    /// <summary>The largest value in the column.</summary>
    Max = 5,
}

/// <summary>Keeps a column in view while the table scrolls sideways.</summary>
public enum QuasarColumnPin
{
    /// <summary>The column scrolls with the rest.</summary>
    None = 0,

    /// <summary>The column stays at the start edge. Pin the first column, and only one.</summary>
    Start = 1,

    /// <summary>The column stays at the end edge. Pin the last column, and only one.</summary>
    End = 2,
}
