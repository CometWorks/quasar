namespace Quasar.Ui.Components;

/// <summary>
/// The widths where each <see cref="QuasarViewportSize"/> band starts. The same numbers are the grid's CSS breakpoints in
/// <c language="text">quasar-ui.css</c> (a test keeps the two in step), and the page script receives them from here.
/// </summary>
internal static class QuasarViewportSizes
{
    /// <summary>The start of each band, in CSS pixels, in the order of <see cref="QuasarViewportSize"/>.</summary>
    internal static readonly int[] Thresholds = [0, 600, 960, 1280, 1920, 2560];

    // The largest width or height passed on to a page: the numbers come from the browser and are not trusted.
    internal const double MaxReportedLength = 100_000;

    /// <summary>
    /// The band a width falls in. A width that is not a number counts as 0. The page script works the band out itself
    /// (<c language="text">bandOf</c> in <c language="text">quasar-ui.js</c>, with these thresholds) and reports only its
    /// index, which <see cref="FromIndex"/> reads; this is the same rule in C#, which the tests check the thresholds with.
    /// A change to the rule is made in both.
    /// </summary>
    internal static QuasarViewportSize FromWidth(double width)
    {
        var size = QuasarViewportSize.Xs;
        if (double.IsNaN(width))
            return size;

        for (var index = 1; index < Thresholds.Length; index++)
        {
            if (width >= Thresholds[index])
                size = (QuasarViewportSize)index;
        }

        return size;
    }

    /// <summary>The band for an index the page script reported, clamped to the bands that exist.</summary>
    internal static QuasarViewportSize FromIndex(int index) =>
        (QuasarViewportSize)Math.Clamp(index, 0, Thresholds.Length - 1);
}
