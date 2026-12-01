using Microsoft.AspNetCore.Components;

namespace Quasar.Ui.Testing;

/// <summary>
/// A dialog service for tests. It records each dialog that was asked for and does not render it. Finish a
/// dialog from the test with <see cref="IQuasarDialogReference.Close"/> or
/// <see cref="IQuasarDialogReference.Cancel"/>; a message box answers with <see cref="MessageBoxAnswer"/>.
/// The arguments are checked as the host's service checks them, so a test fails where the page would. A dialog asked for
/// with a cancellation token is still recorded; it finishes as cancelled when the token is cancelled, at once when it was
/// cancelled already, and a message box asked for with a cancelled token answers with nothing (Cancel). A recorded message box's reference is finished with the answer (Yes: OK with true, No: OK with false, Cancel: cancelled), and a bad argument faults the returned task, as in the host. A dialog asked for with no parameters or options records empty parameters and default options, as the host stores them. A recorded title is
/// trimmed, and none for a blank one, as the host does. The button texts of a message box are recorded as the host shows them: the Yes text is trimmed and "OK" when blank, and the No and Cancel texts are trimmed and none when blank.
/// </summary>
public sealed class QuasarRecordingDialogService : IQuasarDialogService
{
    private readonly List<QuasarRecordedDialog> _shown = [];
    private readonly Lock _sync = new();
    private readonly Func<TimeProvider> _clock;

    /// <summary>Creates the service. Dialog ids are stamped with <see cref="TimeProvider.System"/>.</summary>
    public QuasarRecordingDialogService()
        : this(static () => TimeProvider.System)
    {
    }

    // QuasarUiTestContext passes its services' clock, read when a dialog is recorded.
    internal QuasarRecordingDialogService(Func<TimeProvider> clock) => _clock = clock;

    private bool? _messageBoxAnswer = true;

    /// <summary>What a message box answers with: true for Yes, false for No, null for Cancel. Defaults to true.</summary>
    /// <remarks>
    /// The answer is given whatever buttons the box was asked for, so a No answer is possible even when no No text was
    /// passed. It is read and written under the same lock as the recordings, so a test may set it from another thread.
    /// </remarks>
    public bool? MessageBoxAnswer
    {
        get
        {
            lock (_sync)
                return _messageBoxAnswer;
        }
        set
        {
            lock (_sync)
                _messageBoxAnswer = value;
        }
    }

    /// <summary>The dialogs asked for so far, in order.</summary>
    public IReadOnlyList<QuasarRecordedDialog> Shown
    {
        get
        {
            lock (_sync)
                return _shown.ToArray();
        }
    }

    /// <inheritdoc />
    public IQuasarDialogReference Show<TComponent>(string? title = null, QuasarDialogParameters? parameters = null,
        QuasarDialogOptions? options = null, CancellationToken cancellationToken = default)
        where TComponent : IComponent => Show(typeof(TComponent), title, parameters, options, cancellationToken);

    /// <inheritdoc />
    public IQuasarDialogReference Show(Type componentType, string? title = null, QuasarDialogParameters? parameters = null,
        QuasarDialogOptions? options = null, CancellationToken cancellationToken = default) =>
        RecordComponent(componentType, title, parameters, options, cancellationToken);

    // The host's checks for a component dialog, then the record, then the token.
    private RecordedReference RecordComponent(Type componentType, string? title, QuasarDialogParameters? parameters,
        QuasarDialogOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(componentType);
        if (!typeof(IComponent).IsAssignableFrom(componentType) || componentType.IsAbstract)
            throw new ArgumentException($"{componentType} is not a concrete Blazor component.", nameof(componentType));

        var reference = Record(componentType, title, parameters, options, null);
        reference.CancelWith(cancellationToken);
        return reference;
    }

    /// <summary>Forgets the dialogs recorded so far.</summary>
    public void Clear()
    {
        lock (_sync)
            _shown.Clear();
    }

    private RecordedReference Record(Type? componentType, string? title, QuasarDialogParameters? parameters,
        QuasarDialogOptions? options, string? message, string? yesText = null, string? noText = null, string? cancelText = null)
    {
        var reference = new RecordedReference(QuasarUiTestClock.NewId(_clock().GetUtcNow()));

        // The host keeps the trimmed title, and none for a blank one; a test sees the same text the dialog would show.
        var recordedTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();

        // The host stores empty parameters and default options when none are given, so a test never reads null for them.
        // A message box has no component parameters.
        var recordedParameters = componentType is null ? null : parameters ?? new QuasarDialogParameters();
        lock (_sync)
            _shown.Add(new QuasarRecordedDialog(componentType, recordedTitle, recordedParameters, options ?? new QuasarDialogOptions(), reference, message, yesText, noText, cancelText));

        return reference;
    }

    /// <inheritdoc />
    public Task<IQuasarDialogReference> ShowAsync<TComponent>(string? title = null, QuasarDialogParameters? parameters = null,
        QuasarDialogOptions? options = null, CancellationToken cancellationToken = default)
        where TComponent : IComponent => Task.FromResult<IQuasarDialogReference>(RecordComponent(typeof(TComponent), title, parameters, options, cancellationToken));

    /// <inheritdoc />
    public Task<IQuasarDialogReference> ShowAsync(Type componentType, string? title = null, QuasarDialogParameters? parameters = null,
        QuasarDialogOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IQuasarDialogReference>(RecordComponent(componentType, title, parameters, options, cancellationToken));

    /// <inheritdoc />
    public Task<bool?> ShowMessageBoxAsync(string title, string message, string yesText = "OK", string? noText = null,
        string? cancelText = null, QuasarDialogOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return Task.FromResult(RecordMessageBox(title, message, yesText, noText, cancelText, options, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            // The host's method is async, so a bad argument lands in the returned task and not at the call.
            return Task.FromException<bool?>(exception);
        }
    }

    private bool? RecordMessageBox(string title, string message, string yesText, string? noText, string? cancelText,
        QuasarDialogOptions? options, CancellationToken cancellationToken)
    {
        // The host's checks: a message box needs a title and a message.
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(message);
        // The host keeps the trimmed texts: the Yes text is "OK" when blank, the other two are none when blank.
        var reference = Record(null, title, null, options, message,
            string.IsNullOrWhiteSpace(yesText) ? "OK" : yesText.Trim(),
            string.IsNullOrWhiteSpace(noText) ? null : noText.Trim(),
            string.IsNullOrWhiteSpace(cancelText) ? null : cancelText.Trim());

        // The host's message box never opens for a cancelled token, and answers as if Cancel was pressed.
        var answer = cancellationToken.IsCancellationRequested ? null : MessageBoxAnswer;

        // The recorded reference finishes with the answer, as the host's box does: Yes and No are OK results with true and
        // false, Cancel is a cancelled result, so a test that awaits the reference does not hang.
        reference.Close(answer is null ? QuasarDialogResult.Cancel() : QuasarDialogResult.Ok(answer.Value));
        return answer;
    }

    private sealed class RecordedReference : IQuasarDialogReference
    {
        private readonly TaskCompletionSource<QuasarDialogResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _registration;

        public RecordedReference(Guid id)
        {
            Id = id;
            // Taken once, so every read returns the same task.
            Result = _result.Task;
        }

        public Guid Id { get; }

        public Task<QuasarDialogResult> Result { get; }

        // No result is a cancel, as in the contract and the host's reference.
        public void Close(QuasarDialogResult? result = null) => Finish(result ?? QuasarDialogResult.Cancel());

        public void Cancel() => Finish(QuasarDialogResult.Cancel());

        // Finishes as cancelled when the token is cancelled (at once when it is already), like the host's dialog.
        public void CancelWith(CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled)
                return;

            _registration = cancellationToken.Register(static state => ((RecordedReference)state!).Cancel(), this);
            if (_result.Task.IsCompleted)
                _registration.Unregister();
        }

        // A finished dialog takes its callback off the token. Unregister does not wait for a callback that is running (as
        // Dispose does, which would block Close or Cancel): that callback only tries to finish the dialog again, which does
        // nothing once it has a result.
        private void Finish(QuasarDialogResult result)
        {
            if (_result.TrySetResult(result))
                _registration.Unregister();
        }
    }
}

/// <summary>One dialog a test's component asked for.</summary>
/// <param name="ComponentType">The component the dialog would show, or nothing for a message box.</param>
/// <param name="Title">The title.</param>
/// <param name="Parameters">The parameters passed to the component.</param>
/// <param name="Options">The dialog options.</param>
/// <param name="Reference">The reference; use it to close or cancel the dialog.</param>
/// <param name="Message">The message of a message box, or nothing.</param>
/// <param name="YesText">The text of the Yes button of a message box, or nothing for a component dialog.</param>
/// <param name="NoText">The text of the No button of a message box, or nothing when it has none.</param>
/// <param name="CancelText">The text of the Cancel button of a message box, or nothing when it has none.</param>
public sealed record QuasarRecordedDialog(
    Type? ComponentType,
    string? Title,
    QuasarDialogParameters? Parameters,
    QuasarDialogOptions? Options,
    IQuasarDialogReference Reference,
    string? Message = null,
    string? YesText = null,
    string? NoText = null,
    string? CancelText = null);
