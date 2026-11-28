using Microsoft.AspNetCore.Components;

namespace Quasar.Ui.Components;

/// <summary>Small helpers shared by the table components. They live here because a static member of a generic type is repeated for every row type.</summary>
internal static class QuasarTableParts
{
    /// <summary>Key of the detail row under a row.</summary>
    internal const string DetailKey = "detail";

    /// <summary>Direction names of a row move button, used in element ids.</summary>
    internal const string RowUp = "up";

    /// <summary>Direction names of a row move button, used in element ids.</summary>
    internal const string RowDown = "down";

    /// <summary>Items drawn beyond each edge of the view in a windowed table.</summary>
    internal const int WindowOverscan = 6;

    /// <summary>The most blocks of rows a windowed table asks the server for at the same time.</summary>
    internal const int MaxBlockRequests = 4;

    /// <summary>Tip shown on a row's grip.</summary>
    internal static string RowMoveHint => "Drag to move this row, or use the buttons";

    /// <summary>
    /// Draws content when this piece renders, after its siblings have taken their parameters. QuasarDeferred is internal,
    /// and Razor only finds public components as tags, so it is opened from code.
    /// </summary>
    /// <param name="content">What to draw.</param>
    internal static RenderFragment Deferred(RenderFragment content) => builder =>
    {
        builder.OpenComponent<QuasarDeferred>(0);
        builder.AddComponentParameter(1, nameof(QuasarDeferred.Content), content);
        builder.CloseComponent();
    };

    /// <summary>A size in pixels for a style attribute, always with a dot for the decimal point.</summary>
    /// <param name="value">The size.</param>
    internal static string Px(double value) =>
        value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "px";

    /// <summary>Orders group headings by their text, in the reader's language and ignoring case.</summary>
    internal static readonly IComparer<object?> GroupOrder =
        Comparer<object?>.Create(static (left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left as string, right as string));

    /// <summary>Stands for a value a table did not read, because the row had already failed a filter.</summary>
    internal static readonly object NotRead = new();

    /// <summary>At most <paramref name="limit"/> elements of a stored list, read by index, so no enumerator is created.</summary>
    /// <param name="array">A JSON array.</param>
    /// <param name="limit">The most to read.</param>
    internal static List<System.Text.Json.JsonElement> FirstElements(System.Text.Json.JsonElement array, int limit)
    {
        var elements = new List<System.Text.Json.JsonElement>();
        var count = Math.Min(limit, array.GetArrayLength());
        for (var index = 0; index < count; index++)
            elements.Add(array[index]);

        return elements;
    }

    /// <summary>At most <paramref name="limit"/> properties of a stored object.</summary>
    /// <param name="obj">A JSON object.</param>
    /// <param name="limit">The most to read.</param>
    internal static List<System.Text.Json.JsonProperty> FirstProperties(System.Text.Json.JsonElement obj, int limit)
    {
        var properties = new List<System.Text.Json.JsonProperty>();
        using var enumerator = obj.EnumerateObject();
        while (properties.Count < limit && enumerator.MoveNext())
            properties.Add(enumerator.Current);

        return properties;
    }
}
