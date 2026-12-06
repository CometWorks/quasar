namespace Quasar.Ui.Components;

/// <summary>Builds <see cref="QuasarValidator{T}"/> delegates from synchronous checks.</summary>
public static class QuasarValidators
{
    /// <summary>
    /// Wraps a synchronous check that returns an error message, or <c>null</c> or an empty
    /// string when the value is valid. The upstream pages pass their rules this way.
    /// </summary>
    /// <example>
    /// <code language="razor">
    /// &lt;QuasarTextField @bind-Value="_name" Validation="@QuasarValidators.From&lt;string&gt;(ValidateName)" /&gt;
    /// </code>
    /// </example>
    public static QuasarValidator<T> From<T>(Func<T, string?> validate)
    {
        ArgumentNullException.ThrowIfNull(validate);
        return (value, _) => ValueTask.FromResult<QuasarValidationResult>(validate(value));
    }
}
