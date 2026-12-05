namespace Quasar.Ui.Components;

/// <summary>
/// One message about a field: what it says and how serious it is.
/// </summary>
/// <remarks>
/// Only <see cref="QuasarSeverity.Error"/> makes a field or a form invalid. A warning, an information message or a success
/// message is shown, styled and announced, and never stops a save. A plain <see cref="string"/> returned from a validator
/// becomes an error message.
/// </remarks>
/// <param name="Text">The message text.</param>
/// <param name="Severity">How serious the message is. The default is <see cref="QuasarSeverity.Error"/>.</param>
public readonly record struct QuasarValidationMessage(string Text, QuasarSeverity Severity = QuasarSeverity.Error)
{
    /// <summary>True when the message makes the field or form invalid, which only an error does.</summary>
    public bool IsBlocking => Severity == QuasarSeverity.Error;
}
