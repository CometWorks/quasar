namespace Quasar.Ui.Components;

/// <summary>
/// A rule that looks at the whole form instead of one field, for example "the end must be after the start".
/// </summary>
/// <remarks>
/// It runs after every field has validated, when the form is submitted or <see cref="QuasarForm.ValidateAsync"/> is called.
/// It returns the same messages a field rule does, with a severity for each. Only an error makes the form invalid.
/// </remarks>
/// <param name="cancellationToken">
/// Cancelled when a newer run starts, when the user edits a field of the form, when <see cref="QuasarForm.ClearErrors"/> is
/// called, or when the form is disposed. A cancelled run's answer is not used.
/// </param>
public delegate ValueTask<QuasarValidationResult> QuasarFormValidator(CancellationToken cancellationToken);
