namespace Quasar.Ui.Components;

/// <summary>The messages a field can show, with what the callers need worked out once.</summary>
internal sealed class QuasarFieldMessageSet(
    QuasarValidationMessage[] messages,
    string[] errors,
    QuasarSeverity? worst,
    bool hasError)
{
    public static readonly QuasarFieldMessageSet Empty = new([], [], null, false);

    public QuasarValidationMessage[] Messages { get; } = messages;

    public string[] Errors { get; } = errors;

    // Read-only views made once with the set, so a caller that casts the public lists back to arrays cannot write to them.
    public IReadOnlyList<QuasarValidationMessage> MessageList { get; } = Array.AsReadOnly(messages);

    public IReadOnlyList<string> ErrorList { get; } = Array.AsReadOnly(errors);

    public QuasarSeverity? Worst { get; } = worst;

    public bool HasError { get; } = hasError;
}
