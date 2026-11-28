namespace Quasar.Ui.Components;

/// <summary>
/// A band of widths, as used by <see cref="QuasarGrid"/> and <see cref="QuasarGridItem"/>. The bands start at the same widths
/// as the grid's CSS breakpoints: 0, 600, 960, 1280, 1920 and 2560 px. A grid measures its own box, or the browser window
/// when it follows the window.
/// </summary>
public enum QuasarViewportSize
{
    /// <summary>Narrower than 600 px, typically a phone held upright.</summary>
    Xs,

    /// <summary>600 to 959 px, typically a phone held sideways or a small tablet.</summary>
    Sm,

    /// <summary>960 to 1279 px, typically a tablet or a narrow window.</summary>
    Md,

    /// <summary>1280 to 1919 px, typically a laptop.</summary>
    Lg,

    /// <summary>1920 to 2559 px, typically a desktop monitor.</summary>
    Xl,

    /// <summary>2560 px and wider.</summary>
    Xxl,
}
