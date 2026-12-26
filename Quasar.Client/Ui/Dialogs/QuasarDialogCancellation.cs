namespace Quasar.Client.Ui.Dialogs;

/// <summary>
/// Owns what can cancel one dialog: the optional
/// <see cref="CancellationTokenRegistration"/> and the wait for a dialog host.
/// </summary>
/// <remarks>
/// The registration is created after the dialog entry is visible to the service,
/// while the token may already be canceled. Registration can therefore invoke
/// the close callback synchronously, and the entry can be removed before the
/// registration is stored. The holder makes that race harmless: a registration
/// stored after disposal is rejected so the caller can unregister it instead of
/// leaking the callback.
/// </remarks>
internal sealed class QuasarDialogCancellation : IDisposable
{
    private readonly Lock _sync = new();
    private CancellationTokenRegistration _registration;
    private ITimer? _hostWait;
    private bool _disposed;

    /// <summary>
    /// Stores the registration. Returns <c>false</c> when the holder has already
    /// been disposed; the caller then owns the registration and must unregister it.
    /// </summary>
    public bool TrySet(CancellationTokenRegistration registration)
    {
        lock (_sync)
        {
            if (_disposed)
                return false;

            _registration = registration;
            return true;
        }
    }

    /// <summary>
    /// Calls <paramref name="expired"/> once after <paramref name="limit"/>,
    /// unless the holder is disposed first.
    /// </summary>
    public void StartHostWait(TimeProvider time, TimeSpan limit, Action expired)
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _hostWait?.Dispose();
            _hostWait = time.CreateTimer(_ => expired(), null, limit, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        CancellationTokenRegistration registration;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            registration = _registration;
            _registration = default;
            _hostWait?.Dispose();
        }

        // Unregister instead of Dispose: the entry is already removed from the
        // service, so there is no reason to block on a callback that may still
        // be running.
        registration.Unregister();
    }
}
