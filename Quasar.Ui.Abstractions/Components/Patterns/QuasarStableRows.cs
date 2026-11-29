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
/// Two instances count as unchanged when they are of the same runtime type and their public properties and fields, written
/// as JSON for that runtime type, are the same. A member marked <c language="text">[JsonIgnore]</c> is not compared, so a
/// change only there keeps the previous instance. A row that cannot be written as JSON (a reference cycle, an unsupported
/// member type, or a property that throws) is always taken as changed, so its fresh instance is used. A
/// <c language="text">double</c> or <c language="text">float</c> that holds NaN or an infinity is compared as text, so it does not
/// make the row count as changed. The key function must give every row a text; a null key throws an
/// <see cref="ArgumentException"/> that names the row. A list that holds the very same row objects as the previous call's list
/// (the same snapshot read again) gets the previous result without any comparison, so such a call costs only a pass over the
/// references; change the content of an object in place and give it again in the same list, and it is not noticed.
/// </remarks>
public sealed class QuasarStableRows<T>
    where T : class
{
    private readonly Func<T, string> _key;
    private Dictionary<string, T> _rows = new(StringComparer.Ordinal);

    // The objects the last call was given and what it returned, so the same snapshot given again (a page calls Reuse from a
    // property that is read many times per render) is answered by comparing references, not by writing every row as JSON twice.
    private T[] _lastFresh = [];
    private T[] _lastResult = [];

    /// <summary>Creates the cache.</summary>
    /// <param name="key">Gives the id of a row: the same text for the same row on every rebuild.</param>
    public QuasarStableRows(Func<T, string> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _key = key;
    }

    /// <summary>Returns <paramref name="items"/> with unchanged rows replaced by their previous instances.</summary>
    /// <param name="items">The freshly built rows.</param>
    public List<T> Reuse(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var given = items as IReadOnlyList<T> ?? [.. items];
        if (SameObjectsAsLastCall(given))
            return [.. _lastResult];

        var next = new Dictionary<string, T>(StringComparer.Ordinal);
        var result = new List<T>();
        foreach (var fresh in given)
        {
            var id = _key(fresh);
            if (id is null)
                throw new ArgumentException($"The key function returned null for row {result.Count}; every row needs a text id.", nameof(items));

            var item = fresh;
            // Compares the previous instance as it is now, so an instance edited in place is replaced.
            // A duplicate id keeps its fresh instance, so one object never shows up as two rows.
            if (!next.ContainsKey(id) && _rows.TryGetValue(id, out var previous) && !ReferenceEquals(previous, fresh)
                && QuasarStableRowsComparison.SameContent(previous, fresh))
                item = previous;
            next.TryAdd(id, item);
            result.Add(item);
        }

        _rows = next;
        _lastFresh = [.. given];
        _lastResult = [.. result];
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
}

// The comparison of QuasarStableRows, outside the generic type so its options are made once and not once per row type.
internal static class QuasarStableRowsComparison
{
    // Fields count too: a row type that keeps its data in public fields still has that data compared.
    private static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true,

        // NaN and the infinities are written as text, so a row with an unknown ratio is still compared, not always taken as changed.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    // Written for the runtime type, so a member only a derived type has is compared as well.
    internal static bool SameContent(object previous, object fresh)
    {
        var type = previous.GetType();
        if (type != fresh.GetType())
            return false;

        try
        {
            return JsonSerializer.Serialize(previous, type, Options) == JsonSerializer.Serialize(fresh, type, Options);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
