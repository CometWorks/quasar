namespace Quasar.Ui.Components;

/// <summary>
/// Works out which items of a long list are in view, along one axis, for a list whose items differ in size.
/// Every item starts with an estimated size. When an item has been drawn and measured, its real size replaces the
/// estimate. Positions are sums of those sizes, kept in a Fenwick tree so a size change and a lookup both take
/// logarithmic time. It holds no component state and does no drawing, so the arithmetic can be tested alone.
/// </summary>
internal sealed class QuasarWindowState
{
    // Size of a view that has not reported yet, so the first draw already fills a normal screen.
    private const double DefaultViewport = 600;

    /// <summary>The most items a window will track. A larger count from a server is cut to this. The two size tables at this
    /// cap are about 3.2 MB per mounted grid, so a server-reported total cannot allocate an unbounded amount.</summary>
    public const int MaxCount = 200_000;

    private const double MaxItemSize = 100_000;

    // The most items drawn at once, so a container with no height of its own (which reports the size of the whole list)
    // cannot make every row draw.
    private const int MaxDrawn = 500;

    // Items drawn beyond each edge of the view. A window that has not been told yet still draws a few extra.
    private int _overscan = 6;
    private double[] _tree = new double[1];
    private double[] _extra = [];

    /// <summary>How many items the list has.</summary>
    public int Count { get; private set; }

    /// <summary>The size assumed for an item that has not been measured.</summary>
    public double Estimate { get; private set; } = 40;

    /// <summary>The first item to draw.</summary>
    public int First { get; private set; }

    /// <summary>The last item to draw, or one less than <see cref="First"/> when there is nothing to draw.</summary>
    public int Last { get; private set; } = -1;

    /// <summary>How far the view has scrolled, along the axis.</summary>
    public double ScrollOffset { get; private set; }

    /// <summary>The size of the view, along the axis. 0 until the view has reported.</summary>
    public double Viewport { get; private set; }

    /// <summary>The space taken by the items before <see cref="First"/>.</summary>
    public double Before => OffsetOf(First);

    /// <summary>The space taken by the items after <see cref="Last"/>.</summary>
    public double After => OffsetOf(Count) - OffsetOf(Last + 1);

    /// <summary>Starts over for a list of <paramref name="count"/> items, forgetting every measurement.</summary>
    public void Reset(int count, double estimate)
    {
        Count = Math.Clamp(count, 0, MaxCount);
        Estimate = Math.Max(1, estimate);
        _tree = new double[Count + 1];
        _extra = new double[Count];
        First = 0;
        Last = -1;
        Update(ScrollOffset, Viewport, _overscan);
    }

    /// <summary>
    /// Changes the number of items and keeps the sizes already measured, so a list that grows or shrinks does not lose them.
    /// The sizes are kept with room to grow: a list that grows within that room (a server total that keeps rising, such as a
    /// live log) costs nothing, and the sums are rebuilt only when the list shrinks or outgrows the room, which doubles.
    /// </summary>
    public void Resize(int count)
    {
        count = Math.Clamp(count, 0, MaxCount);
        if (count == Count)
            return;

        if (count > _extra.Length)
        {
            var capacity = (int)Math.Min(MaxCount, Math.Max(count, (long)_extra.Length * 2));
            var extra = new double[capacity];
            Array.Copy(_extra, extra, Count);
            _extra = extra;
            Count = count;
            Rebuild();
        }
        else if (count < Count)
        {
            // The items that went lose their sizes, so one that comes back later starts from the estimate again. The room
            // beyond the count always holds no size, which is what lets the list grow back into it without a rebuild.
            Array.Clear(_extra, count, Count - count);
            Count = count;
            Rebuild();
        }
        else
        {
            // The new items have no measured size yet, and the sums over the room already count them as such.
            Count = count;
        }

        Update(ScrollOffset, Viewport, _overscan);
    }

    // Builds the tree over the whole room from the sizes, in one pass.
    private void Rebuild()
    {
        var length = _extra.Length;
        if (_tree.Length == length + 1)
            Array.Clear(_tree);
        else
            _tree = new double[length + 1];

        for (var node = 1; node <= length; node++)
        {
            _tree[node] += _extra[node - 1];
            var parent = node + (node & -node);
            if (parent <= length)
                _tree[parent] += _tree[node];
        }
    }

    /// <summary>Records the measured size of an item. Returns true when it differs from what was known by half a pixel or more.</summary>
    public bool SetSize(int index, double size)
    {
        // A container that is hidden (a closed tab or dialog) measures 0, which says nothing about the items. The size comes
        // from the browser, so anything that is not a finite number is refused too, and a huge one is capped so the sums
        // cannot overflow.
        if (index < 0 || index >= Count || !double.IsFinite(size) || size <= 0)
            return false;

        size = Math.Min(size, MaxItemSize);

        var extra = size - Estimate;
        var change = extra - _extra[index];
        if (Math.Abs(change) < 0.5)
            return false;

        // Over the whole room, not only the count, so the sums stay right when the list grows into it.
        _extra[index] = extra;
        for (var node = index + 1; node < _tree.Length; node += node & -node)
            _tree[node] += change;

        return true;
    }

    /// <summary>The distance from the start of the list to the start of an item.</summary>
    public double OffsetOf(int index)
    {
        index = Math.Clamp(index, 0, Count);
        var extra = 0d;
        for (var node = index; node > 0; node -= node & -node)
            extra += _tree[node];

        return (index * Estimate) + extra;
    }

    /// <summary>The item that covers a distance from the start of the list.</summary>
    public int IndexAt(double offset)
    {
        if (Count == 0)
            return 0;

        var low = 0;
        var high = Count - 1;
        while (low < high)
        {
            var middle = low + ((high - low + 1) / 2);
            if (OffsetOf(middle) <= offset)
                low = middle;
            else
                high = middle - 1;
        }

        return low;
    }

    /// <summary>
    /// Takes the view's position and size and works out which items to draw: the ones in view plus
    /// <paramref name="overscan"/> on each side. Returns true when that changes <see cref="First"/> or <see cref="Last"/>.
    /// </summary>
    public bool Update(double scrollOffset, double viewport, int overscan)
    {
        // Both come from the browser: a value that is not a number keeps the last known one.
        if (double.IsFinite(scrollOffset))
            // Not past the end of the list: a forged or stale value would otherwise size the spacers by it.
            ScrollOffset = Count > 0 ? Math.Clamp(scrollOffset, 0, OffsetOf(Count)) : Math.Max(0, scrollOffset);

        // A view as tall as the list is believed, because nothing lies below it: a container with no height of its own
        // reports the height of the whole list and then draws the rows it holds and stops there. MaxDrawn keeps a tall view
        // from drawing more rows at once.
        Viewport = double.IsFinite(viewport) ? Math.Clamp(viewport, 0, Math.Max(DefaultViewport, OffsetOf(Count))) : Viewport;
        _overscan = overscan;

        var first = 0;
        var last = -1;
        if (Count > 0)
        {
            var size = Viewport > 0 ? Viewport : DefaultViewport;
            first = Math.Max(0, IndexAt(ScrollOffset) - overscan);
            last = Math.Min(Math.Min(Count - 1, IndexAt(ScrollOffset + size) + overscan), first + MaxDrawn - 1);
        }

        if (first == First && last == Last)
            return false;

        First = first;
        Last = last;
        return true;
    }
}
