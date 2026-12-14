using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Quasar.Ui.Components;

/// <summary>
/// Keeps row objects the same instances across rebuilds while their content is unchanged. A table or list that keys each
/// row by its object (<c language="text">@key="item"</c> does)
/// recreates every row, with its tooltips, menus and other popovers, when the list is rebuilt from fresh copies on each
/// update, and with many rows that churn can freeze the browser (it was seen in Firefox). Pass each freshly built list
/// through <see cref="Reuse"/>: unchanged rows keep their previous instances. A changed row still gets its fresh instance,
/// so for rows that change on most updates give the row type equality by its key instead (override
/// <c language="text">Equals</c> and <c language="text">GetHashCode</c> to compare the key).
/// </summary>
/// <remarks>
/// One instance belongs to one view: it keeps the rows it was given and is not thread-safe, so do not share an instance
/// between circuits or call it from two threads at once.
/// Two instances count as unchanged when they are of the same runtime type and their public properties and fields, written
/// as JSON for that runtime type, are the same. A member marked <c language="text">[JsonIgnore]</c> is not compared, so a
/// change only there keeps the previous instance. A row that cannot be written as JSON (a reference cycle, an unsupported
/// member type, or a property that throws) is always taken as changed, so its fresh instance is used. A
/// <c language="text">double</c> or <c language="text">float</c> that holds NaN or an infinity is compared as text, so it does not
/// make the row count as changed. The key function must give every row a text; a null key throws an
/// <see cref="ArgumentException"/> that names the row. A list that holds the very same row objects as the previous call's list
/// (the same snapshot read again) gets the previous result without any comparison, so such a call costs only a pass over the
/// references; change the content of an object in place and give it again in the same list, and it is not noticed. To
/// recognise that snapshot the cache keeps a reference to each row of the last call, the fresh ones included, until the
/// next call.
/// </remarks>
public sealed class QuasarStableRows<T>
    where T : class
{
    // A buffer that grew past this many bytes for one very large row is let go after the comparison instead of being kept.
    private const int MaxKeptBufferBytes = 1 << 20;

    private readonly Func<T, string> _key;
    private Dictionary<string, T> _rows = new(StringComparer.Ordinal);

    // The dictionary the next call fills; the two trade places so a refresh builds no new one.
    private Dictionary<string, T> _spare = new(StringComparer.Ordinal);

    // The objects the last call was given and the list it returned, so the same snapshot given again (a page calls Reuse from a
    // property that is read many times per render) is answered by comparing references, and returns the same list as before.
    private T[] _lastFresh = [];
    private IReadOnlyList<T> _lastResult = [];

    // Where rows that are not a list are read once, and the two rows being compared are written. All are kept between calls, so a
    // steady stream of refreshes allocates nothing for them.
    private readonly List<T> _input = [];
    private ArrayBufferWriter<byte>? _previousBytes;
    private ArrayBufferWriter<byte>? _freshBytes;

    /// <summary>Creates the cache.</summary>
    /// <param name="key">Gives the id of a row: the same text for the same row on every rebuild.</param>
    public QuasarStableRows(Func<T, string> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _key = key;
    }

    /// <summary>Returns <paramref name="items"/> with unchanged rows replaced by their previous instances.</summary>
    /// <param name="items">The freshly built rows.</param>
    /// <returns>The rows. The list is the cache's own, so do not change it (copy it first with
    /// <c language="text">ToList()</c>): the same snapshot given again returns the same list.</returns>
    public IReadOnlyList<T> Reuse(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items is IReadOnlyList<T> list)
            return ReuseList(list);

        // Anything else can be read only once, so it is read into a buffer the cache keeps, and the buffer is emptied again so
        // it holds no rows between calls.
        _input.Clear();
        try
        {
            _input.AddRange(items);
            return ReuseList(_input);
        }
        finally
        {
            _input.Clear();
        }
    }

    private IReadOnlyList<T> ReuseList(IReadOnlyList<T> items)
    {
        if (SameObjectsAsLastCall(items))
            return _lastResult;

        var next = _spare;
        next.Clear();
        var result = new List<T>(items.Count);
        for (var index = 0; index < items.Count; index++)
        {
            var fresh = items[index];
            var id = _key(fresh);
            if (id is null)
                throw new ArgumentException($"The key function returned null for row {result.Count}; every row needs a text id.", nameof(items));

            var item = fresh;
            // Compares the previous instance as it is now, so an instance edited in place is replaced.
            // A duplicate id keeps its fresh instance, so one object never shows up as two rows.
            if (!next.ContainsKey(id) && _rows.TryGetValue(id, out var previous) && !ReferenceEquals(previous, fresh)
                && SameContent(previous, fresh))
                item = previous;
            next.TryAdd(id, item);
            result.Add(item);
        }

        // The old rows are let go, so the cache does not keep rows that are no longer shown alive.
        (_rows, _spare) = (next, _rows);
        _spare.Clear();

        if (_lastFresh.Length != items.Count)
            _lastFresh = new T[items.Count];
        for (var index = 0; index < _lastFresh.Length; index++)
            _lastFresh[index] = items[index];

        _lastResult = result;
        return result;
    }

    private bool SameObjectsAsLastCall(IReadOnlyList<T> given)
    {
        if (given.Count != _lastFresh.Length || given.Count == 0)
            return false;

        for (var index = 0; index < _lastFresh.Length; index++)
        {
            if (!ReferenceEquals(given[index], _lastFresh[index]))
                return false;
        }

        return true;
    }

    // Written for the runtime type, so a member only a derived type has is compared as well. Both rows are written as UTF-8 into
    // buffers the cache keeps, and the bytes are compared, so no text is made for either row.
    private bool SameContent(T previous, T fresh)
    {
        var type = previous.GetType();
        if (type != fresh.GetType())
            return false;

        _previousBytes ??= new ArrayBufferWriter<byte>();
        _freshBytes ??= new ArrayBufferWriter<byte>();
        _previousBytes.ResetWrittenCount();
        _freshBytes.ResetWrittenCount();
        var previousWriter = QuasarStableRowsJson.Rent(_previousBytes);
        var freshWriter = QuasarStableRowsJson.Rent(_freshBytes);
        try
        {
            JsonSerializer.Serialize(previousWriter, previous, type, QuasarStableRowsJson.Options);
            JsonSerializer.Serialize(freshWriter, fresh, type, QuasarStableRowsJson.Options);
            return _previousBytes.WrittenSpan.SequenceEqual(_freshBytes.WrittenSpan);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            QuasarStableRowsJson.Return(previousWriter);
            QuasarStableRowsJson.Return(freshWriter);
            if (_previousBytes.Capacity > MaxKeptBufferBytes || _freshBytes.Capacity > MaxKeptBufferBytes)
                (_previousBytes, _freshBytes) = (null, null);
        }
    }
}

// What the comparison of QuasarStableRows shares, outside the generic type so one copy exists for every row type: the options, and
// writers that are reused between comparisons (like pooled arrays, they live as long as the process and hold no output between uses).
internal static class QuasarStableRowsJson
{
    // Fields count too: a row type that keeps its data in public fields still has that data compared.
    internal static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true,

        // NaN and the infinities are written as text, so a row with an unknown ratio is still compared, not always taken as changed.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly ConcurrentBag<Utf8JsonWriter> Writers = [];

    internal static Utf8JsonWriter Rent(IBufferWriter<byte> output)
    {
        if (!Writers.TryTake(out var writer))
            return new Utf8JsonWriter(output);

        writer.Reset(output);
        return writer;
    }

    internal static void Return(Utf8JsonWriter writer)
    {
        // Pointed away from the buffer it wrote to, so a large row's buffer is not kept alive by an idle writer.
        writer.Reset(Stream.Null);
        Writers.Add(writer);
    }
}
