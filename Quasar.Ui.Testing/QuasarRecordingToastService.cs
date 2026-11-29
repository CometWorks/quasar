namespace Quasar.Ui.Testing;

/// <summary>
/// A toast service for tests. It keeps every toast it is given, and never dismisses one by itself. A toast's
/// <see cref="QuasarToast.CreatedAt"/> comes from a clock, as in the host: in a <see cref="QuasarUiTestContext"/> it is
/// the <see cref="TimeProvider"/> registered in the context's services (for example a fake clock), otherwise
/// <see cref="TimeProvider.System"/>.
/// </summary>
public sealed class QuasarRecordingToastService : IQuasarToastService
{
    private const int MaxMessageLength = 1_000;

    // The longest timer the real service sets.
    private static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);
    private readonly List<QuasarToast> _toasts = [];
    private readonly Lock _sync = new();
    private readonly Func<TimeProvider> _clock;

    /// <summary>Creates the service. Toast creation times come from <see cref="TimeProvider.System"/>.</summary>
    public QuasarRecordingToastService()
        : this(static () => TimeProvider.System)
    {
    }

    // QuasarUiTestContext passes its services' clock, read when a toast is added.
    internal QuasarRecordingToastService(Func<TimeProvider> clock) => _clock = clock;

    /// <inheritdoc />
    public event Action? Changed;

    /// <inheritdoc />
    public IReadOnlyList<QuasarToast> Snapshot
    {
        get
        {
            lock (_sync)
                return _toasts.ToArray();
        }
    }

    /// <inheritdoc />
    public Guid Add(string message, QuasarSeverity severity = QuasarSeverity.Normal, Action<QuasarToastOptions>? configure = null)
    {
        // The same checks as the real service, so a test fails where production would.
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (message.Length > MaxMessageLength)
        {
            // The real service's cut, which never splits a surrogate pair.
            var cut = MaxMessageLength - 1;
            if (char.IsHighSurrogate(message[cut - 1]))
                cut--;
            message = message[..cut] + "…";
        }

        var configured = new QuasarToastOptions();
        configure?.Invoke(configured);

        // Copied after the callback, as the real service does, so a caller that keeps the options object cannot change a
        // recorded toast; the duration is held to what the real service allows.
        var options = new QuasarToastOptions
        {
            Duration = HeldDuration(configured.Duration),
            RequireInteraction = configured.RequireInteraction,
            Closable = configured.Closable,
            ShowIcon = configured.ShowIcon,
            Icon = configured.Icon,
            ActionText = configured.ActionText,
            OnAction = configured.OnAction,
            Class = configured.Class,
            Style = configured.Style,
        };
        // One reading of the clock for the id and the creation time, as the real service does.
        var createdAt = _clock().GetUtcNow();
        var toast = new QuasarToast(QuasarUiTestClock.NewId(createdAt), message, severity, options, createdAt);
        lock (_sync)
            _toasts.Add(toast);

        Changed?.Invoke();
        return toast.Id;
    }

    // The real service's rule: below zero means no timer (zero), above the limit is held to the limit.
    private static TimeSpan HeldDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            return TimeSpan.Zero;

        return duration > MaxDuration ? MaxDuration : duration;
    }

    /// <inheritdoc />
    public bool Remove(Guid id)
    {
        bool removed;
        lock (_sync)
            removed = _toasts.RemoveAll(toast => toast.Id == id) > 0;

        if (removed)
            Changed?.Invoke();
        return removed;
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_sync)
            _toasts.Clear();

        Changed?.Invoke();
    }
}
