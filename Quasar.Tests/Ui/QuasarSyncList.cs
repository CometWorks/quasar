namespace Quasar.Tests.Ui;

/// <summary>
/// A list a test fills from a callback that the renderer may run on another thread and reads from the test thread. Every
/// access takes the same lock, so a read never meets a write half-way.
/// </summary>
internal sealed class QuasarSyncList<T>
{
    private readonly List<T> _items = [];

    /// <summary>How many items were added.</summary>
    public int Count
    {
        get
        {
            lock (_items)
                return _items.Count;
        }
    }

    /// <summary>The item at a position.</summary>
    public T this[int index]
    {
        get
        {
            lock (_items)
                return _items[index];
        }
    }

    /// <summary>Adds an item.</summary>
    public void Add(T item)
    {
        lock (_items)
            _items.Add(item);
    }

    /// <summary>A copy of the items added so far, safe to enumerate and compare.</summary>
    public IReadOnlyList<T> Snapshot()
    {
        lock (_items)
            return [.. _items];
    }
}
