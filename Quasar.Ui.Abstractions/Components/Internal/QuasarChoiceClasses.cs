using System.Collections.Concurrent;

namespace Quasar.Ui.Components;

/// <summary>
/// Builds the class list of a checkbox, switch or radio label once per distinct combination of control, label
/// placement, width and tone, so a render never concatenates strings.
/// </summary>
internal static class QuasarChoiceClasses
{
    // The three choice controls, four placements, two widths and seven tone classes (none plus six tones) make at most 120
    // lists. The cap leaves room above that and stops the table growing without end if a value outside those sets (an
    // undefined placement number, for example) is passed again and again; past it a list is built on each call instead.
    private const int MaxCached = 256;

    private static readonly ConcurrentDictionary<(string Control, QuasarLabelPlacement Placement, bool FullWidth, string? Tone), string> Cache = new();

    /// <summary>Returns the class list for one choice label.</summary>
    /// <param name="control">The control's own CSS name: <c language="text">checkbox</c>, <c language="text">switch</c> or <c language="text">radio</c>.</param>
    /// <param name="placement">Where the label sits.</param>
    /// <param name="fullWidth">True when the control fills its row.</param>
    /// <param name="toneClass">The control's own tone class, or <see langword="null"/>.</param>
    internal static string Build(string control, QuasarLabelPlacement placement, bool fullWidth, string? toneClass)
    {
        var key = (Control: control, Placement: placement, FullWidth: fullWidth, Tone: toneClass);
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        return Cache.Count < MaxCached
            ? Cache.GetOrAdd(key, static k => Compose(k.Control, k.Placement, k.FullWidth, k.Tone))
            : Compose(control, placement, fullWidth, toneClass);
    }

    private static string Compose(string control, QuasarLabelPlacement placement, bool fullWidth, string? toneClass)
    {
        var placementClass = placement switch
        {
            QuasarLabelPlacement.Start => " is-label-start",
            QuasarLabelPlacement.Top => " is-label-top",
            QuasarLabelPlacement.Bottom => " is-label-bottom",
            _ => string.Empty,
        };

        return string.Concat(
            "quasar-choice quasar-", control,
            placementClass,
            fullWidth ? " is-full-width" : string.Empty,
            toneClass is null ? string.Empty : " ",
            toneClass);
    }
}
