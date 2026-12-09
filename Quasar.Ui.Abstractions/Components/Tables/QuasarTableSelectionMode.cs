namespace Quasar.Ui.Components;

/// <summary>How the rows of a <see cref="QuasarTable{T}"/> can be selected.</summary>
public enum QuasarTableSelectionMode
{
    /// <summary>Rows cannot be selected.</summary>
    None,

    /// <summary>One row at a time, chosen with a radio button.</summary>
    Single,

    /// <summary>Any number of rows, chosen with checkboxes, with a select-all box in the header.</summary>
    Multiple,
}
