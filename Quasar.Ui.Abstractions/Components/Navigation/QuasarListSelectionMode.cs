namespace Quasar.Ui.Components;

/// <summary>How many items of a <see cref="QuasarListbox{T}"/> can be selected.</summary>
/// <remarks>
/// <see cref="QuasarTableSelectionMode"/> is for table rows and has a mode for no selection at all. A list box always
/// selects, so it has its own two-value mode.
/// </remarks>
public enum QuasarListSelectionMode
{
    /// <summary>One item at a time. Choosing another item replaces the selection, and choosing the selected item keeps it.</summary>
    Single,

    /// <summary>Any number of items. Choosing an item toggles it, and Shift selects a range.</summary>
    Multiple,
}
