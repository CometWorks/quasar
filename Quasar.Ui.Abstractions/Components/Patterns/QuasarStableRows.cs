using System.Text.Json;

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
/// member type, or a property that throws) is always taken as changed, so its fresh instance is used.
/// </remarks>
public sealed class QuasarStableRows<T>(Func<T, string> key)
    where T : class
{
    private Dictionary<string, T> _rows = new(StringComparer.Ordinal);

    /// <summary>Returns <paramref name="items"/> with unchanged rows replaced by their previous instances.</summary>
    /// <param name="items">The freshly built rows.</param>
    public List<T> Reuse(IEnumerable<T> items)
    {
        var next = new Dictionary<string, T>(StringComparer.Ordinal);
        var result = new List<T>();
        foreach (var fresh in items)
        {
            var id = key(fresh);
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
        return result;
    }
}

// The comparison of QuasarStableRows, outside the generic type so its options are made once and not once per row type.
internal static class QuasarStableRowsComparison
{
    // Fields count too: a row type that keeps its data in public fields still has that data compared.
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };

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
