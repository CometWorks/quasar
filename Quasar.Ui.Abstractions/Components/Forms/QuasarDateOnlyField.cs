namespace Quasar.Ui.Components;

/// <summary>
/// A native date input bound to a <see cref="DateOnly"/>. An empty field is
/// <see langword="null"/>. It commits when the user picks or types a date.
/// </summary>
public sealed class QuasarDateOnlyField : QuasarTemporalField<DateOnly>
{
}

/// <summary>
/// A native time input bound to a <see cref="TimeOnly"/>. An empty field is
/// <see langword="null"/>. Set <see cref="QuasarTemporalField{TValue}.StepSeconds"/>
/// to a value that is not a multiple of 60 to include seconds.
/// </summary>
public sealed class QuasarTimeOnlyField : QuasarTemporalField<TimeOnly>
{
}
