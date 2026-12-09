using System.Runtime.InteropServices;

namespace Quasar.Ui.Components;

/// <summary>Describes one move in a list whose items the user reordered.</summary>
/// <param name="From">The index the item had before the move.</param>
/// <param name="To">The index the item has after the move.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct QuasarReorderEventArgs(int From, int To)
{
    /// <summary>
    /// Moves the item in <paramref name="list"/> the way this event describes.
    /// Call it on your own list in the handler.
    /// </summary>
    /// <typeparam name="T">The list item type.</typeparam>
    /// <param name="list">The list to change.</param>
    public void Apply<T>(IList<T> list)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (From < 0 || From >= list.Count || To < 0 || To >= list.Count || From == To)
            return;

        var item = list[From];
        list.RemoveAt(From);
        list.Insert(To, item);
    }
}
