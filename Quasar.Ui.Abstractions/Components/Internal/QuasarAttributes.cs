using System.Collections;

namespace Quasar.Ui.Components;

/// <summary>Small helpers for the extra attributes a page passes to a control.</summary>
internal static class QuasarAttributes
{
    /// <summary>
    /// True when both sets hold the same names and values. Blazor passes a new dictionary on every parameter set, so a control
    /// that keeps work built from the attributes compares them by content: a reference check would never match.
    /// </summary>
    public static bool Same(IReadOnlyDictionary<string, object>? current, IReadOnlyDictionary<string, object>? seen)
    {
        if (ReferenceEquals(current, seen))
            return true;

        if (current is null || seen is null || current.Count != seen.Count)
            return false;

        foreach (var (name, value) in new AttributePairs(current))
        {
            if (!seen.TryGetValue(name, out var before) || !Equals(value, before))
                return false;
        }

        return true;
    }

    /// <summary>
    /// The attributes without <c language="html">href</c>. A link draws its address from its own checked
    /// <c language="csharp">Href</c> parameter, so an address passed as an extra attribute must not replace it, and a link that is drawn as
    /// disabled must not get one.
    /// </summary>
    public static IReadOnlyDictionary<string, object>? WithoutHref(IReadOnlyDictionary<string, object>? attributes)
    {
        if (attributes is null)
            return null;

        var found = false;
        foreach (var (name, _) in new AttributePairs(attributes))
        {
            if (string.Equals(name, "href", StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                break;
            }
        }

        if (!found)
            return Safe(attributes);

        var rest = new Dictionary<string, object>(attributes.Count, StringComparer.Ordinal);
        foreach (var (name, value) in new AttributePairs(attributes))
        {
            if (!string.Equals(name, "href", StringComparison.OrdinalIgnoreCase))
                rest[name] = value;
        }

        return Safe(rest);
    }

    /// <summary>
    /// The attributes without the ones with these names (any letter case), for a part that draws those itself: a name written in
    /// another letter case would otherwise be drawn next to the part's own, and the browser keeps the first.
    /// </summary>
    public static IReadOnlyDictionary<string, object>? WithoutNames(IReadOnlyDictionary<string, object>? attributes, IReadOnlyCollection<string> names)
    {
        if (attributes is null)
            return null;

        var found = false;
        foreach (var (key, _) in new AttributePairs(attributes))
        {
            if (ContainsName(names, key))
            {
                found = true;
                break;
            }
        }

        if (!found)
            return Safe(attributes);

        var rest = new Dictionary<string, object>(attributes.Count, StringComparer.Ordinal);
        foreach (var (key, value) in new AttributePairs(attributes))
        {
            if (!ContainsName(names, key))
                rest[key] = value;
        }

        return Safe(rest);
    }

    /// <summary>The attributes without the one with this name (any letter case), for a control that draws that one itself.</summary>
    public static IReadOnlyDictionary<string, object>? WithoutName(IReadOnlyDictionary<string, object>? attributes, string name)
    {
        if (attributes is null)
            return null;

        var found = false;
        foreach (var (key, _) in new AttributePairs(attributes))
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                break;
            }
        }

        if (!found)
            return Safe(attributes);

        var rest = new Dictionary<string, object>(attributes.Count, StringComparer.Ordinal);
        foreach (var (key, value) in new AttributePairs(attributes))
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                rest[key] = value;
        }

        return Safe(rest);
    }

    /// <summary>The text of one extra attribute, or <see langword="null"/>.</summary>
    public static string? Text(IReadOnlyDictionary<string, object>? attributes, string name)
    {
        if (attributes is null)
            return null;

        foreach (var (key, value) in new AttributePairs(attributes))
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value?.ToString();
        }

        return null;
    }

    /// <summary>True when the attributes hold one with this name (any letter case).</summary>
    public static bool Has(IReadOnlyDictionary<string, object>? attributes, string name)
    {
        if (attributes is null)
            return false;

        foreach (var (key, _) in new AttributePairs(attributes))
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The <c language="html">rel</c> a link gets: a link that opens anywhere but this frame cannot reach back to the
    /// panel (<c language="js">window.opener</c>) or learn its address, and a rel the page passed keeps its own words.
    /// </summary>
    public static string? LinkRel(string? target, string? own)
    {
        if (string.IsNullOrEmpty(target) || string.Equals(target, "_self", StringComparison.OrdinalIgnoreCase))
            return own;

        if (string.IsNullOrWhiteSpace(own))
            return "noopener noreferrer";

        var words = own.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var rel = own.Trim();
        if (!words.Contains("noopener", StringComparer.OrdinalIgnoreCase))
            rel += " noopener";
        if (!words.Contains("noreferrer", StringComparer.OrdinalIgnoreCase))
            rel += " noreferrer";
        return rel;
    }

    /// <summary>
    /// The attributes a control may draw: empty or malformed names, event handlers (<c>on*</c>), Blazor's
    /// <c>__internal_*</c> directives, form submission overrides (<c>form</c>, <c>formaction</c>, <c>formmethod</c>,
    /// <c>formtarget</c>, <c>formenctype</c>, <c>formnovalidate</c>), <c>srcdoc</c> and <c>xlink:href</c> are dropped even
    /// when a page passes them as extras. Values remain trusted markup; a name that can install script, navigate or switch
    /// a submission is never drawn.
    /// </summary>
    public static IReadOnlyDictionary<string, object>? Safe(IReadOnlyDictionary<string, object>? attributes)
    {
        if (attributes is null || attributes.Count == 0)
            return attributes;

        var found = false;
        foreach (var (name, _) in new AttributePairs(attributes))
        {
            if (IsDangerousName(name))
            {
                found = true;
                break;
            }
        }

        if (!found)
            return attributes;

        var rest = new Dictionary<string, object>(attributes.Count, StringComparer.Ordinal);
        foreach (var (name, value) in new AttributePairs(attributes))
        {
            if (!IsDangerousName(name))
                rest[name] = value;
        }

        return rest;
    }

    private static bool IsDangerousName(string name) =>
        name.Length == 0
        || HasInvalidNameCharacter(name)
        || name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("__internal_", StringComparison.Ordinal)
        || string.Equals(name, "formaction", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "formmethod", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "formtarget", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "formenctype", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "formnovalidate", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "form", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "srcdoc", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "xlink:href", StringComparison.OrdinalIgnoreCase);

    // The browser rejects these names in setAttribute, which breaks the whole render batch, and none of them can name an
    // attribute the page owns.
    private static bool HasInvalidNameCharacter(string name)
    {
        foreach (var character in name)
        {
            if (character <= ' ' || character is '"' or '\'' or '<' or '=' or '>' or '/')
                return true;
        }

        return false;
    }

    // A control's own names are a string[] it keeps, so they are searched without an enumerator: Enumerable.Contains with a
    // comparer allocates one, and these helpers run while drawing.
    private static bool ContainsName(IReadOnlyCollection<string> names, string key)
    {
        if (names is string[] array)
        {
            for (var index = 0; index < array.Length; index++)
            {
                if (string.Equals(array[index], key, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        if (names is List<string> list)
        {
            for (var index = 0; index < list.Count; index++)
            {
                if (string.Equals(list[index], key, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        foreach (var name in names)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    // The attributes of a control, walked with the dictionary's own enumerator when the caller passed one: the framework gives a
    // Dictionary<string, object>, and walking it through the interface boxes the enumerator on every call. A control reads its
    // attributes more than once per render (a page's aria-label, target and rel, the address check), so not boxing it keeps a
    // steady render free of allocation.
    private readonly struct AttributePairs : IEnumerable<KeyValuePair<string, object>>
    {
        private readonly IReadOnlyDictionary<string, object> _attributes;

        public AttributePairs(IReadOnlyDictionary<string, object> attributes) => _attributes = attributes;

        // The walk a foreach uses: the struct enumerator, so no interface enumerator is boxed.
        public Enumerator GetEnumerator() => new(_attributes);

        // The same walk for a caller that holds the pairs as an IEnumerable.
        IEnumerator<KeyValuePair<string, object>> IEnumerable<KeyValuePair<string, object>>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        internal struct Enumerator : IEnumerator<KeyValuePair<string, object>>
        {
            private Dictionary<string, object>.Enumerator _dictionary;
            private readonly IEnumerator<KeyValuePair<string, object>>? _other;
            private readonly bool _typed;

            public Enumerator(IReadOnlyDictionary<string, object> attributes)
            {
                if (attributes is Dictionary<string, object> dictionary)
                {
                    _dictionary = dictionary.GetEnumerator();
                    _other = null;
                    _typed = true;
                }
                else
                {
                    _dictionary = default;
                    _other = attributes.GetEnumerator();
                    _typed = false;
                }
            }

            public KeyValuePair<string, object> Current => _typed ? _dictionary.Current : _other!.Current;

            object IEnumerator.Current => Current;

            public bool MoveNext() => _typed ? _dictionary.MoveNext() : _other!.MoveNext();

            public readonly void Reset() => throw new NotSupportedException();

            // A foreach disposes the enumerator it stops using, so this releases the one the attributes gave.
            public void Dispose()
            {
                _dictionary.Dispose();
                _other?.Dispose();
            }
        }
    }
}
