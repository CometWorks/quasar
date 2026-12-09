using System.Collections.Frozen;

namespace Quasar.Ui.Components;

/// <summary>Values every table type shares, kept out of the generic table so one copy exists for all item types.</summary>
internal static class QuasarTableStatics
{
    // A bool written once as an object, for the lists a table compares on every render, so the sort direction is not boxed each time.
    internal static readonly object BoxedTrue = true;
    internal static readonly object BoxedFalse = false;

    // The names a column's heading cell draws itself; an extra attribute with one of them (in any letter case) is not drawn.
    internal static readonly string[] HeadingOwnedNames =
        ["id", "tabindex", "scope", "class", "aria-sort", "data-sort-rank", "hidden", "data-quasar-mirror-keys", "data-quasar-move-keys",
            "onquasarmovecolumnleft", "onquasarmovecolumnright", "onquasarmovecolumnup", "onquasarmovecolumndown"];

    internal static readonly int[] DefaultPageSizes = [10, 25, 50, 100];

    // The longest filter text: what the filter box takes (its maxlength), what the table keeps and what a saved view gives back.
    internal const int MaxFilterLength = 200;

    // A filter text cut to MaxFilterLength, never between the two halves of a character made of two.
    internal static string CutFilterText(string text)
    {
        if (text.Length <= MaxFilterLength)
            return text;

        var length = char.IsHighSurrogate(text[MaxFilterLength - 1]) ? MaxFilterLength - 1 : MaxFilterLength;
        return text[..length].TrimEnd();
    }

    // Draws nothing: the cell of a column whose Property was refused.
    internal static readonly Microsoft.AspNetCore.Components.RenderFragment EmptyFragment = static _ => { };

    // The table's own row classes for every combination of clickable, selected and expanded, built once.
    internal static readonly string[] BuiltInRowClasses = BuildRowClasses();

    private static string[] BuildRowClasses()
    {
        var classes = new string[8];
        for (var bits = 0; bits < classes.Length; bits++)
        {
            classes[bits] = string.Concat(
                "quasar-table-row",
                (bits & 1) != 0 ? " quasar-table-row-clickable" : null,
                (bits & 2) != 0 ? " is-selected" : null,
                (bits & 4) != 0 ? " is-expanded" : null);
        }

        return classes;
    }

    // Names the table keeps for itself on a row: the ones it writes (class, aria-rowindex) and the ones its row click and
    // keyboard movement depend on (a role makes the whole row count as a control, so no click on it is a row click; a
    // tabindex adds a tab stop to every row). The row's event handlers (every name that starts with "on"), the table's
    // data-quasar-* markers and Blazor's own __internal_* event settings are refused by prefix.
    internal static readonly FrozenSet<string> ReservedRowAttributes = new[]
    {
        "role", "tabindex", "class", "aria-rowindex",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // The look of a row: style, and the old presentational attributes a browser still turns into a row's style (a
    // background colour, a background image fetched from a URL, alignment and size).
    internal static readonly FrozenSet<string> PresentationalRowAttributes = new[]
    {
        "style", "background", "bgcolor", "align", "valign", "height", "width",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // States that are not valid on a row of a plain table (only in a grid or a tree grid). The table shows selection with
    // each row's checkbox or radio button, and the page's button that opens a detail row is the element that carries
    // aria-expanded.
    internal static readonly FrozenSet<string> GridOnlyRowAttributes = new[]
    {
        "aria-selected", "aria-expanded",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
