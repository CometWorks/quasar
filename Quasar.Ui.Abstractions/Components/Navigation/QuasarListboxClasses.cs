namespace Quasar.Ui.Components;

/// <summary>The class text of a list box option, built once for every item type.</summary>
internal static class QuasarListboxClasses
{
    /// <summary>The class of an option for each combination of selected (1), active (2) and disabled (4).</summary>
    internal static readonly string[] Option = Build();

    /// <summary>Stands in for the key of an item that was left out. It equals nothing else, so no selection finds it.</summary>
    internal static readonly object NoKey = new();

    private static string[] Build()
    {
        var classes = new string[8];
        for (var flags = 0; flags < classes.Length; flags++)
        {
            classes[flags] = "quasar-listbox-option"
                + ((flags & 1) != 0 ? " is-selected" : string.Empty)
                + ((flags & 2) != 0 ? " is-active" : string.Empty)
                + ((flags & 4) != 0 ? " is-disabled" : string.Empty);
        }

        return classes;
    }

    /// <summary>True when two heights are the same number, bit for bit. A height is only ever copied, never worked out here.</summary>
    internal static bool SameHeight(double left, double right) =>
        BitConverter.DoubleToInt64Bits(left) == BitConverter.DoubleToInt64Bits(right);
}
