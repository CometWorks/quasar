namespace Quasar.Ui.Components;

/// <summary>
/// Validates a field value and returns zero or more messages. It returns a <see cref="ValueTask{TResult}"/>, like
/// <see cref="QuasarFormValidator"/>, so a rule that finishes at once allocates nothing: return
/// <c language="text">ValueTask.FromResult(...)</c>, or write the method <c language="text">async</c> when it awaits.
/// </summary>
/// <typeparam name="T">The bound value type.</typeparam>
/// <param name="value">The current value.</param>
/// <param name="cancellationToken">
/// Cancelled when the value changes, a newer validation starts, or the field is
/// disposed.
/// </param>
public delegate ValueTask<QuasarValidationResult> QuasarValidator<T>(
    T value,
    CancellationToken cancellationToken);
