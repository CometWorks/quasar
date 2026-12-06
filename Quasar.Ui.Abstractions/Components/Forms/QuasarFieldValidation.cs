namespace Quasar.Ui.Components;

/// <summary>
/// What a field reports to <see cref="QuasarFieldBase{T}.OnValidated"/>: whether it is valid, the worst severity present
/// and every message.
/// </summary>
/// <remarks>
/// The messages are the field's real state, including a validation message the field does not show yet because the field
/// is still untouched. The callback is raised only when this state changes.
/// </remarks>
/// <param name="IsValid">False only when a message has <see cref="QuasarSeverity.Error"/>.</param>
/// <param name="Worst">The most serious severity among the messages, or <see langword="null"/> when there are none.</param>
/// <param name="Messages">Every message of the field, in the order it is shown.</param>
public readonly record struct QuasarFieldValidation(
    bool IsValid,
    QuasarSeverity? Worst,
    IReadOnlyList<QuasarValidationMessage> Messages);
