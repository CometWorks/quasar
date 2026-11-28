using System.Runtime.InteropServices;

namespace Quasar.Ui.Components;

/// <summary>
/// What <see cref="QuasarGrid.OnSizeChanged"/> reports: the band of widths the grid is in now, the band it was in before,
/// and the measured size.
/// </summary>
/// <param name="Size">The band the measured width is in now.</param>
/// <param name="Previous">The band before this change. On the first report it is the same as <paramref name="Size"/>.</param>
/// <param name="Width">The measured width in CSS pixels: the grid's own content box, or the window when the grid follows the window.
/// The browser reports it, so it is a hint for layout choices, not a trusted number: it is between 0 and 100000.</param>
/// <param name="Height">The measured height in CSS pixels, reported by the browser like <paramref name="Width"/>, between 0 and 100000.</param>
/// <param name="Orientation">Landscape when the measured area is at least as wide as it is tall.</param>
/// <param name="IsInitial">True for the first report after the grid starts measuring (see <see cref="QuasarGrid.ReportInitialSize"/>).</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct QuasarViewportSizeChange(
    QuasarViewportSize Size,
    QuasarViewportSize Previous,
    double Width,
    double Height,
    QuasarViewportOrientation Orientation,
    bool IsInitial);
