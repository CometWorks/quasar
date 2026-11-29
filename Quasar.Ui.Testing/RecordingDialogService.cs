using Microsoft.AspNetCore.Components;

namespace Quasar.Ui.Testing;

/// <summary>
/// A dialog service for tests. It records each dialog that was asked for and does not render it. Finish a
/// dialog from the test with <see cref="IQuasarDialogReference.Close"/> or
/// <see cref="IQuasarDialogReference.Cancel"/>; a message box answers with <see cref="MessageBoxAnswer"/>.
/// The arguments are checked as the host's service checks them, so a test fails where the page would. A dialog asked for
/// with a cancellation token is still recorded; it finishes as cancelled when the token is cancelled, at once when it was
/// cancelled already, and a message box asked for with a cancelled token answers with nothing (Cancel).
/// </summary>
public sealed class RecordingDialogService : IQuasarDialogService
{
    private readonly List<RecordedDialog> _shown = [];
    private readonly Lock _sync = new();
    private readonly Func<TimeProvider> _clock;

    /// <summary>Creates the service. Dialog ids are stamped with <see cref="TimeProvider.System"/>.</summary>
    public RecordingDialogService()
        : this(static () => TimeProvider.System)
    {
    }

    // QuasarUiTestContext passes its services' clock, read when a dialog is recorded.
    internal RecordingDialogService(Func<TimeProvider> clock) => _clock = clock;

    /// <summary>What a message box answers with: true for Yes, false for No, null for Cancel. Defaults to true.</summary>
    public bool? MessageBoxAnswer { get; set; } = true;

    /// <summary>The dialogs asked for so far, in order.</summary>
    public IReadOnlyList<RecordedDialog> Shown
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
        QuasarDialogOptions? options, string? message)
    {
        var reference = new RecordedReference(QuasarUiTestClock.NewId(_clock().GetUtcNow()));
        lock (_sync)
            _shown.Add(new RecordedDialog(componentType, title, parameters, options, reference, message));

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
        // The host's checks: a message box needs a title and a message.
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(message);
        Record(null, title, null, options, message);

        // The host's message box never opens for a cancelled token, and answers as if Cancel was pressed.
        return Task.FromResult(cancellationToken.IsCancellationRequested ? null : MessageBoxAnswer);
    }

    private sealed class RecordedReference(Guid id) : IQuasarDialogReference
    {
        private readonly TaskCompletionSource<QuasarDialogResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _registration;

        public Guid Id { get; } = id;

        public Task<QuasarDialogResult> Result => _result.Task.WaitAsync(CancellationToken.None);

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
public sealed record RecordedDialog(
    Type? ComponentType,
    string? Title,
    QuasarDialogParameters? Parameters,
    QuasarDialogOptions? Options,
    IQuasarDialogReference Reference,
    string? Message = null);
