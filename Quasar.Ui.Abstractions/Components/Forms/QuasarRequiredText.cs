namespace Quasar.Ui.Components;

/// <summary>The text of a required message, with the field's label put in.</summary>
internal static class QuasarRequiredText
{
    /// <summary>The text shown when a validation rule throws and the page has not set its own text.</summary>
    internal const string ValidationFailed = "Validation failed. Try again.";

    /// <summary>
    /// Returns true when the template has words before its first <c language="text">{0}</c>, so it needs a label to read
    /// as a sentence: without one it would leave stray words behind.
    /// </summary>
    internal static bool NeedsLabel(string template)
    {
        // A marker in the middle of a sentence leaves stray words and punctuation behind when there is no label to put in.
        var found = template.AsSpan().IndexOf("{0}", StringComparison.Ordinal);
        return found > 0 && !template.AsSpan(0, found).IsWhiteSpace();
    }

    /// <summary>
    /// Replaces every <c language="text">{0}</c> in a template with the label, in one allocation. With no label the marker
    /// becomes empty and the result is trimmed.
    /// </summary>
    internal static string ApplyLabel(string template, string? label)
    {
        const string marker = "{0}";
        var value = label ?? string.Empty;

        var occurrences = 0;
        for (var rest = template.AsSpan(); ; )
        {
            var found = rest.IndexOf(marker, StringComparison.Ordinal);
            if (found < 0)
                break;

            occurrences++;
            rest = rest[(found + marker.Length)..];
        }

        if (occurrences == 0)
            return template;

        var length = template.Length + occurrences * (value.Length - marker.Length);
        var result = string.Create(length, (template, value), static (buffer, state) =>
        {
            var source = state.template.AsSpan();
            var position = 0;
            while (true)
            {
                var found = source.IndexOf(marker, StringComparison.Ordinal);
                if (found < 0)
                {
                    source.CopyTo(buffer[position..]);
                    return;
                }

                source[..found].CopyTo(buffer[position..]);
                position += found;
                state.value.AsSpan().CopyTo(buffer[position..]);
                position += state.value.Length;
                source = source[(found + marker.Length)..];
            }
        });

        return value.Length == 0 ? result.Trim() : result;
    }
}
