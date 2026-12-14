using Microsoft.JSInterop;

namespace Quasar.Ui.Components;

/// <summary>
/// Connects a native popover element to a component's <c language="text">Open</c> and <c language="text">OpenChanged</c> parameters.
/// The browser opens and closes a popover by itself (trigger click, Escape, a click outside), so the page script
/// reports each change here, and only for popovers someone is listening to. Opening and closing from code goes the
/// other way through the same script. Without the script the controls still work; they only lose these refinements.
/// </summary>
internal sealed class QuasarOpenObserver : IAsyncDisposable
{
    private readonly IJSRuntime _js;
    private readonly string _popoverId;
    private readonly Func<bool, Task> _toggled;

    // The one reference the script is handed, made when observing first starts and released when the observer is
    // disposed. _observing is set from the moment observing starts, so an overlapping call sees it; _observation tells a
    // failed call whether a newer one has started since.
    private DotNetObjectReference<QuasarOpenObserver>? _reference;
    private bool _observing;
    private int _observation;
    private bool _failed;
    private bool _disposed;

    public QuasarOpenObserver(IJSRuntime js, string popoverId, Func<bool, Task> toggled)
    {
        _js = js;
        _popoverId = popoverId;
        _toggled = toggled;
    }

    /// <summary>True while the script reports, or is being asked to report, the popover's changes to this observer.</summary>
    public bool IsObserving => _observing;

    /// <summary>True when the script could not be asked to observe, for example because it is not loaded. It is not retried until <see cref="ResetFailure"/>.</summary>
    public bool HasFailed => _failed;

    /// <summary>Why observing failed, when <see cref="HasFailed"/> is true.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>Allows <see cref="ObserveAsync"/> to try again after a failure.</summary>
    public void ResetFailure()
    {
        _failed = false;
        Failure = null;
    }

    /// <summary>Called by the page script when the popover has opened or closed.</summary>
    /// <param name="open">True when the popover is now open.</param>
    [JSInvokable]
    public Task OnToggled(bool open) => _disposed ? Task.CompletedTask : _toggled(open);

    /// <summary>
    /// Starts reporting the popover's changes. Returns true when the popover was already open by the time the script
    /// started listening, so the caller can catch up with a change it never heard about.
    /// </summary>
    public async ValueTask<bool> ObserveAsync()
    {
        if (_disposed || _failed || _observing)
            return false;

        _observing = true;
        var observation = ++_observation;
        var reference = _reference ??= DotNetObjectReference.Create(this);
        try
        {
            var alreadyOpen = await _js.InvokeAsync<bool>("quasarUi.menuObserve", CancellationToken.None, _popoverId, reference);

            // Disposed while the call was pending: DisposeAsync has already told the script to stop and released the reference.
            return !_disposed && alreadyOpen;
        }
        catch (JSDisconnectedException)
        {
            // The circuit is gone, so no script could answer: nothing is wrong with the script, and no one is left to log to.
            if (observation == _observation)
                _observing = false;

            return false;
        }
        catch (Exception ex) when (IsScriptUnavailable(ex))
        {
            if (observation == _observation)
                _observing = false;

            if (!_disposed)
            {
                _failed = true;
                Failure = ex;
            }

            return false;
        }
    }

    /// <summary>Stops reporting the popover's changes.</summary>
    public async ValueTask StopAsync()
    {
        if (!_observing)
            return;

        _observing = false;
        try
        {
            await _js.InvokeVoidAsync("quasarUi.menuObserve", CancellationToken.None, _popoverId, null);
        }
        catch (Exception ex) when (IsScriptUnavailable(ex))
        {
            // The element or the connection is gone; there is nothing left to stop.
        }
    }

    /// <summary>
    /// Opens or closes the popover from code. Returns whether the popover is open afterwards, or <see langword="null"/>
    /// when that is not known (the script is missing, or it did not say).
    /// </summary>
    public async ValueTask<bool?> SetOpenAsync(bool open)
    {
        if (_disposed)
            return null;

        try
        {
            return await _js.InvokeAsync<bool?>("quasarUi.setPopoverOpen", CancellationToken.None, _popoverId, open);
        }
        catch (Exception ex) when (IsScriptUnavailable(ex))
        {
            // Opening from code is a refinement; the trigger still opens the popover.
            return null;
        }
    }

    /// <summary>Moves focus to the first item of a menu, for items that arrived after it opened.</summary>
    public async ValueTask FocusFirstItemAsync()
    {
        if (_disposed)
            return;

        try
        {
            await _js.InvokeVoidAsync("quasarUi.menuFocusFirst", CancellationToken.None, _popoverId);
        }
        catch (Exception ex) when (IsScriptUnavailable(ex))
        {
            // Focus is a courtesy.
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        try
        {
            await StopAsync();
        }
        finally
        {
            // Released after the script was told to stop, so it is never asked to call a released reference.
            _reference?.Dispose();
        }
    }

    private static bool IsScriptUnavailable(Exception ex) =>
        ex is JSException or InvalidOperationException or JSDisconnectedException or TaskCanceledException;
}
