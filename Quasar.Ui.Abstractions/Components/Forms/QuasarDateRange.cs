using System.Runtime.InteropServices;

namespace Quasar.Ui;

/// <summary>The first and last day of a period, as chosen in <see cref="Components.QuasarDateRangeField"/>.</summary>
/// <param name="Start">The first day, or nothing.</param>
/// <param name="End">The last day, or nothing. It is not before <paramref name="Start"/> once the field has accepted it.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct QuasarDateRange(DateOnly? Start, DateOnly? End);
