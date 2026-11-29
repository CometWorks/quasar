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

        foreach (var (name, value) in current)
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
        foreach (var name in attributes.Keys)
        {
            if (string.Equals(name, "href", StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                break;
            }
        }

        if (!found)
            return attributes;

        var rest = new Dictionary<string, object>(attributes.Count, StringComparer.Ordinal);
        foreach (var (name, value) in attributes)
        {
            if (!string.Equals(name, "href", StringComparison.OrdinalIgnoreCase))
                rest[name] = value;
        }

        return rest;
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
        foreach (var key in attributes.Keys)
        {
            if (names.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                found = true;
                break;
            }
        }

        if (!found)
            return attributes;

        var rest = new Dictionary<string, object>(attributes.Count, StringComparer.Ordinal);
        foreach (var (key, value) in attributes)
        {
            if (!names.Contains(key, StringComparer.OrdinalIgnoreCase))
                rest[key] = value;
        }

        return rest;
    }

    /// <summary>The attributes without the one with this name (any letter case), for a control that draws that one itself.</summary>
    public static IReadOnlyDictionary<string, object>? WithoutName(IReadOnlyDictionary<string, object>? attributes, string name)
    {
        if (attributes is null)
            return null;

        var found = false;
        foreach (var key in attributes.Keys)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                break;
            }
        }

        if (!found)
            return attributes;

        var rest = new Dictionary<string, object>(attributes.Count, StringComparer.Ordinal);
        foreach (var (key, value) in attributes)
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                rest[key] = value;
        }

        return rest;
    }

    /// <summary>The text of one extra attribute, or <see langword="null"/>.</summary>
    public static string? Text(IReadOnlyDictionary<string, object>? attributes, string name)
    {
        if (attributes is null)
            return null;

        foreach (var (key, value) in attributes)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value?.ToString();
        }

        return null;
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
}
