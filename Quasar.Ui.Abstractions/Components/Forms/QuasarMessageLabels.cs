namespace Quasar.Ui.Components;

/// <summary>
/// The short words that introduce a field message for assistive technology, one per severity. They are visually hidden by
/// default, so a message is never carried by colour alone, and a theme can reveal them with CSS.
/// </summary>
/// <remarks>
/// Set <see cref="QuasarForm.MessageLabels"/> once to translate them for a whole form. An error has no label by default,
/// because <c language="html">aria-invalid</c> already says the field is invalid.
/// </remarks>
public sealed record QuasarMessageLabels
{
    /// <summary>The label of an information message.</summary>
    public string Info { get; init; } = "Information:";

    /// <summary>The label of a success message.</summary>
    public string Success { get; init; } = "Success:";

    /// <summary>The label of a warning.</summary>
    public string Warning { get; init; } = "Warning:";

    /// <summary>The label of an error. Empty by default.</summary>
    public string Error { get; init; } = string.Empty;

    /// <summary>The labels with their English defaults.</summary>
    public static QuasarMessageLabels Default { get; } = new();

    /// <summary>Returns the label for a severity. A normal message has none.</summary>
    /// <param name="severity">The severity of the message.</param>
    public string For(QuasarSeverity severity) => severity switch
    {
        QuasarSeverity.Info => Info,
        QuasarSeverity.Success => Success,
        QuasarSeverity.Warning => Warning,
        QuasarSeverity.Error => Error,
        _ => string.Empty,
    };
}
