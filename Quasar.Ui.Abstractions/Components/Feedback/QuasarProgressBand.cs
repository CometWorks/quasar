using System.Runtime.InteropServices;

namespace Quasar.Ui;

/// <summary>
/// One threshold of a <see cref="Components.QuasarProgress"/> bar. The bar takes the tone of the first band whose
/// <paramref name="Limit"/> the value is at or under; above the last limit it takes the last band's tone.
/// </summary>
/// <param name="Limit">The highest value, in the bar's own range (<see cref="Components.QuasarProgress.Min"/> to <see cref="Components.QuasarProgress.Max"/>), this band covers.</param>
/// <param name="Tone">The tone the bar takes while the value is inside this band.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct QuasarProgressBand(double Limit, QuasarTone Tone);
