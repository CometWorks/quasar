namespace Quasar.Ui.Components;

/// <summary>
/// The result of one field validation run: zero or more messages, each with a severity.
/// </summary>
/// <remarks>
/// A single message converts implicitly from <see cref="string"/> and becomes an error; use
/// <see cref="FromErrors"/> when a rule produces several errors at once, and <see cref="Warning"/>, <see cref="Info"/>,
/// <see cref="Success"/> or <see cref="FromMessages"/> for messages that do not make the field invalid. Only an error does.
/// </remarks>
public readonly struct QuasarValidationResult
{
    // Read-only views made once, when the result is made, so reading Messages or Errors allocates nothing.
    private readonly System.Collections.ObjectModel.ReadOnlyCollection<QuasarValidationMessage>? _messages;
    private readonly System.Collections.ObjectModel.ReadOnlyCollection<string>? _errors;

    private QuasarValidationResult(QuasarValidationMessage[] messages)
    {
        _messages = Array.AsReadOnly(messages);

        var errorCount = 0;
        foreach (var message in messages)
        {
            if (message.IsBlocking)
                errorCount++;
        }

        if (errorCount == 0)
        {
            _errors = null;
            return;
        }

        var errors = new string[errorCount];
        var index = 0;
        foreach (var message in messages)
        {
            if (message.IsBlocking)
                errors[index++] = message.Text;
        }

        _errors = Array.AsReadOnly(errors);
    }

    /// <summary>A valid result with no messages.</summary>
    public static QuasarValidationResult Valid => default;

    /// <summary>Every message of the result, whatever its severity. Empty when there are none.</summary>
    public IReadOnlyList<QuasarValidationMessage> Messages => (IReadOnlyList<QuasarValidationMessage>?)_messages ?? Array.Empty<QuasarValidationMessage>();

    /// <summary>The texts of the error messages. Empty when the value is valid.</summary>
    public IReadOnlyList<string> Errors => (IReadOnlyList<string>?)_errors ?? Array.Empty<string>();

    /// <summary>True when the result carries no error. Warnings and information do not make a value invalid.</summary>
    public bool IsValid => _errors is null || _errors.Count == 0;

    /// <summary>True when the result carries any message at all, of any severity.</summary>
    public bool HasMessages => _messages is { Count: > 0 };

    /// <summary>
    /// Creates a result from the supplied error messages, ignoring null, empty and
    /// whitespace entries.
    /// </summary>
    public static QuasarValidationResult FromErrors(params string[] errors)
    {
        ArgumentNullException.ThrowIfNull(errors);

        var filtered = new List<QuasarValidationMessage>(errors.Length);
        foreach (var error in errors)
        {
            if (!string.IsNullOrWhiteSpace(error))
                filtered.Add(new QuasarValidationMessage(error));
        }

        return filtered.Count == 0 ? Valid : new QuasarValidationResult([.. filtered]);
    }

    /// <summary>
    /// Creates a result from messages that carry their own severity, ignoring entries whose text is null, empty or
    /// whitespace.
    /// </summary>
    public static QuasarValidationResult FromMessages(params QuasarValidationMessage[] messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var filtered = new List<QuasarValidationMessage>(messages.Length);
        foreach (var message in messages)
        {
            if (!string.IsNullOrWhiteSpace(message.Text))
                filtered.Add(message);
        }

        return filtered.Count == 0 ? Valid : new QuasarValidationResult([.. filtered]);
    }

    /// <summary>A result with one warning. The value stays valid.</summary>
    public static QuasarValidationResult Warning(string message) => Single(message, QuasarSeverity.Warning);

    /// <summary>A result with one information message. The value stays valid.</summary>
    public static QuasarValidationResult Info(string message) => Single(message, QuasarSeverity.Info);

    /// <summary>A result with one success message. The value stays valid.</summary>
    public static QuasarValidationResult Success(string message) => Single(message, QuasarSeverity.Success);

    /// <summary>Converts one error message, or <see langword="null"/>, into a result.</summary>
    public static implicit operator QuasarValidationResult(string? error) =>
        string.IsNullOrWhiteSpace(error) ? Valid : FromErrors(error);

    private static QuasarValidationResult Single(string message, QuasarSeverity severity) =>
        string.IsNullOrWhiteSpace(message)
            ? Valid
            : new QuasarValidationResult([new QuasarValidationMessage(message, severity)]);
}
