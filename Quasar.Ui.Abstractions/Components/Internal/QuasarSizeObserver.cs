using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Quasar.Ui.Components;

/// <summary>
/// Asks the page script to report when an element's width, or the window's, moves into another
/// <see cref="QuasarViewportSize"/> band. The script measures in the browser and calls back only when the band changes,
/// at most once per animation frame, so resizing does not send a message per pixel. Without the script nothing is reported.
/// </summary>
internal sealed class QuasarSizeObserver : IAsyncDisposable
{
    private readonly IJSRuntime _js;
    private readonly Func<int, int, double, double, Task> _changed;

    // The one reference the script is handed, made when observing first starts and released when the observer is
    // disposed. _observing is set from the moment observing starts, so an overlapping call sees it; _observation tells a
    // failed call whether a newer one has started since.
    private DotNetObjectReference<QuasarSizeObserver>? _reference;
    private bool _observing;
    private int _observation;
    private ElementReference _element;
    private bool _disposed;

    public QuasarSizeObserver(IJSRuntime js, Func<int, int, double, double, Task> changed)
    {
        _js = js;
        _changed = changed;
    }

    /// <summary>True while the script reports, or is being asked to report, size changes to this observer.</summary>
    public bool IsObserving => _observing;

    /// <summary>True when the script could not be asked to observe, for example because it is not loaded. It is not retried until <see cref="ResetFailure"/>.</summary>
    public bool HasFailed { get; private set; }

    /// <summary>Why observing failed, when <see cref="HasFailed"/> is true.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>Allows <see cref="ObserveAsync"/> to try again after a failure.</summary>
    public void ResetFailure()
    {
        HasFailed = false;
        Failure = null;
    }

    /// <summary>Called by the page script when the measured width moved into another band.</summary>
    /// <param name="index">The band's position in <see cref="QuasarViewportSize"/>.</param>
    /// <param name="previous">The band before, or -1 for the first measurement.</param>
    /// <param name="width">The measured width in CSS pixels.</param>
    /// <param name="height">The measured height in CSS pixels.</param>
    [JSInvokable]
    public Task OnSizeChanged(int index, int previous, double width, double height) =>
        _disposed ? Task.CompletedTask : _changed(index, previous, width, height);

    /// <summary>Starts reporting. <paramref name="followWindow"/> measures the window instead of the element.</summary>
    public async ValueTask ObserveAsync(ElementReference element, bool followWindow, bool reportInitial)
    {
        if (_disposed || HasFailed || _observing)
            return;

        _observing = true;
        var observation = ++_observation;
        var reference = _reference ??= DotNetObjectReference.Create(this);
        _element = element;
        try
        {
            // The script's answer (whether it found the element) is not needed: a missing element simply never reports.
            await _js.InvokeVoidAsync(
                "quasarUi.sizeObserve", CancellationToken.None, element, reference, followWindow, QuasarViewportSizes.Thresholds, reportInitial);
        }
        catch (Exception ex) when (IsScriptUnavailable(ex))
        {
            if (observation == _observation)
                _observing = false;

            if (!_disposed)
            {
                HasFailed = true;
                Failure = ex;
            }
        }
    }

    /// <summary>Stops reporting.</summary>
    public async ValueTask StopAsync()
    {
        if (!_observing)
            return;

        _observing = false;
        try
        {
            await _js.InvokeVoidAsync("quasarUi.sizeStop", CancellationToken.None, _element);
        }
        catch (Exception ex) when (IsScriptUnavailable(ex))
        {
            // The element or the connection is gone; there is nothing left to stop.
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
