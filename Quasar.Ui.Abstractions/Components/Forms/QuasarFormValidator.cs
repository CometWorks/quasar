namespace Quasar.Ui.Components;

/// <summary>
/// A rule that looks at the whole form instead of one field, for example "the end must be after the start".
/// </summary>
/// <remarks>
/// It runs after every field has validated, when the form is submitted or <see cref="QuasarForm.ValidateAsync"/> is called.
/// It returns the same messages a field rule does, with a severity for each. Only an error makes the form invalid.
/// </remarks>
/// <param name="cancellationToken">Cancelled when a newer run starts or the form is disposed.</param>
public delegate ValueTask<QuasarValidationResult> QuasarFormValidator(CancellationToken cancellationToken);
