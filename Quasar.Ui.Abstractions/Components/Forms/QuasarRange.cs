using System.Runtime.InteropServices;

namespace Quasar.Ui.Components;

/// <summary>The lower and upper end of a chosen range, as set by <see cref="QuasarRangeSlider"/>.</summary>
/// <param name="Low">The lower end.</param>
/// <param name="High">The upper end. It is never below <paramref name="Low"/> once the slider has set it.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct QuasarRange(double Low, double High);
