using Quasar.Ui;

namespace Quasar.Client.Ui.Toasts;

/// <summary>
/// Tracks live toasts and runs their auto-dismiss timers.
/// </summary>
/// <remarks>
/// <para>
/// The service is scoped to the browser application, so toasts survive page
/// navigation and are shared by every page and dialog in the shell. The host
/// component subscribes to <see cref="Changed"/> and renders the
/// <see cref="Snapshot"/>.
/// </para>
/// <para>
/// Auto-dismiss uses <see cref="TimeProvider"/> rather than
/// <c>Task.Delay(TimeSpan)</c> so tests can advance time deterministically.
/// Pausing removes the timer and stores the remaining duration; resuming
/// schedules a new timer with that remainder. A toast whose timer is already
/// due when it is paused is removed immediately, so it cannot be stranded
/// without a timer.
/// </para>
/// <para>
/// Every mutation happens under <see cref="_sync"/>, and <see cref="Changed"/>
/// is raised after the lock is released. That keeps a host re-render from
/// deadlocking against a timer callback.
/// </para>
/// </remarks>
internal sealed class QuasarToastService(TimeProvider time, QuasarToastHostOptions options) : IQuasarToastService, IDisposable
{
    /// <summary>
    /// Remaining timer state for one toast. It owns the token source that stops the timer: pause, remove, clear and
    /// dispose cancel it, and the timer task (<see cref="RemoveAfterAsync"/>) disposes it when it ends.
    /// </summary>
    private sealed class TimerState(TimeSpan duration, DateTimeOffset startedAt) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();

        public TimeSpan Duration { get; } = duration;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public CancellationToken Token => _cancellation.Token;

        public Task CancelAsync() => _cancellation.CancelAsync();

        public void Dispose() => _cancellation.Dispose();
    }

    internal const int MaxMessageLength = 1_000;
    internal static readonly TimeSpan MaxTimerDuration = TimeSpan.FromHours(24);
    private readonly Lock _sync = new();
    private readonly List<QuasarToast> _toasts = [];
    private readonly Dictionary<Guid, TimerState> _timers = [];

    /// <summary>
    /// Remaining time for paused toasts. An entry exists after a pause and is
    /// removed when the toast resumes or closes. A toast paused after its
    /// duration elapsed is removed immediately; it does not store a zero.
    /// </summary>
    private readonly Dictionary<Guid, TimeSpan> _remaining = [];
    private bool _disposed;

    public event Action? Changed;

    /// <inheritdoc />
    public Guid Add(string message, QuasarSeverity severity = QuasarSeverity.Normal,
        Action<QuasarToastOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ObjectDisposedException.ThrowIf(_disposed, this);
        message = Shorten(message);

        // The callback runs before the toast is tracked, so the host never sees
        // a half-configured toast.
        var toastOptions = new QuasarToastOptions();
        configure?.Invoke(toastOptions);
        // Copy the mutable options after the callback. A caller that captures
        // the callback argument cannot change an open toast later.
        var toastSnapshot = CopyOptions(toastOptions);
        // A duration below zero means no timer, the same as zero; one above the limit is held to the limit.
        if (toastSnapshot.Duration < TimeSpan.Zero)
            toastSnapshot.Duration = TimeSpan.Zero;
        else if (toastSnapshot.Duration > MaxTimerDuration)
            toastSnapshot.Duration = MaxTimerDuration;
        var id = Guid.CreateVersion7();
        var toast = new QuasarToast(id, message, severity, toastSnapshot, time.GetUtcNow());
        var stopped = new List<TimerState>();
        Guid? repeatedId = null;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var repeated = options.PreventDuplicates && toastSnapshot.OnAction is null
                ? _toasts.Find(candidate =>
                    candidate.Severity == severity
                    && candidate.Options.OnAction is null
                    && string.Equals(candidate.Message, message, StringComparison.Ordinal))
                : null;
            if (repeated is not null)
            {
                // Show it again for its full time instead of stacking a copy. A reader who is holding the toast
                // (its timer is paused) gets the full time when they let go, and the toast stays where it is.
                if (_remaining.ContainsKey(repeated.Id))
                    _remaining[repeated.Id] = repeated.Options.Duration;
                else
                    ScheduleLocked(repeated, repeated.Options.Duration, stopped);

                repeatedId = repeated.Id;
            }
            else
            {
                _toasts.Add(toast);

                // Keep the public list bounded even when a burst of callers adds
                // toasts faster than they can be read.
                while (_toasts.Count > Math.Max(1, options.MaxVisibleToasts))
                    RemoveLocked(_toasts[0].Id, stopped);
                ScheduleLocked(toast, toastSnapshot.Duration, stopped);
            }
        }

        CancelAll(stopped);
        if (repeatedId is { } same)
            return same;

        RaiseChanged();
        return id;
    }

    /// <inheritdoc />
    public bool Remove(Guid id)
    {
        bool removed;
        var stopped = new List<TimerState>();
        lock (_sync)
            removed = RemoveLocked(id, stopped);

        CancelAll(stopped);
        if (removed)
            RaiseChanged();
        return removed;
    }

    /// <inheritdoc />
    public void Clear()
    {
        List<TimerState> stopped;
        lock (_sync)
        {
            stopped = [.. _timers.Values];
            _timers.Clear();
            _remaining.Clear();
            _toasts.Clear();
        }

        CancelAll(stopped);
        RaiseChanged();
    }

    /// <inheritdoc />
    public IReadOnlyList<QuasarToast> Snapshot
    {
        get
        {
            lock (_sync)
                return _toasts.ToArray();
        }
    }

    /// <summary>
    /// Stops the auto-dismiss timer and remembers the remaining time. The host
    /// calls this while the pointer or keyboard focus is inside a toast.
    /// </summary>
    internal void Pause(Guid id)
    {
        bool removed;
        TimerState? timer;
        lock (_sync)
        {
            if (!_timers.Remove(id, out timer))
                return;

            var elapsed = time.GetUtcNow() - timer.StartedAt;
            var remaining = timer.Duration - elapsed;
            if (remaining > TimeSpan.Zero)
            {
                _remaining[id] = remaining;
                removed = false;
            }
            else
            {
                // The timer was already due but its continuation had not run.
                // Remove now instead of leaving a toast with no timer.
                removed = RemoveLocked(id, null);
            }
        }

        CancelAll([timer]);
        if (removed)
            RaiseChanged();
    }

    /// <summary>
    /// Restarts the auto-dismiss timer with the time left when the toast was
    /// paused. Does nothing when the toast had no remaining time or has already
    /// closed.
    /// </summary>
    internal void Resume(Guid id)
    {
        var stopped = new List<TimerState>();
        lock (_sync)
        {
            if (_timers.ContainsKey(id))
                return;
            if (!_remaining.Remove(id, out var remaining) || remaining <= TimeSpan.Zero)
                return;

            var toast = _toasts.FirstOrDefault(candidate => candidate.Id == id);
            if (toast is null)
                return;

            ScheduleLocked(toast, remaining, stopped);
        }

        CancelAll(stopped);
    }

    /// <summary>
    /// Starts a dismiss timer unless the toast requires interaction, has no
    /// positive duration, or the service is shutting down. Callers must hold
    /// <see cref="_sync"/>. A timer this replaces is added to
    /// <paramref name="stopped"/>; the caller cancels it with
    /// <see cref="CancelAll"/> after it has left the lock, because cancelling
    /// runs the timer's continuations.
    /// </summary>
    private void ScheduleLocked(QuasarToast toast, TimeSpan duration, List<TimerState> stopped)
    {
        if (toast.Options.RequireInteraction || duration <= TimeSpan.Zero || _disposed)
            return;

        // A resume should not create a second timer while one is still active.
        if (_timers.Remove(toast.Id, out var existing))
            stopped.Add(existing);

        var state = new TimerState(duration, time.GetUtcNow());
        _timers[toast.Id] = state;
        _ = RemoveAfterAsync(toast.Id, state);
    }

    /// <summary>
    /// Waits for the toast duration and removes the toast. Cancellation is an
    /// expected part of pause, remove, clear, and dispose, so it is swallowed.
    /// The timer task owns <paramref name="state"/> and disposes it when it ends, however it ends; pause, remove,
    /// clear and dispose only cancel it.
    /// </summary>
    private async Task RemoveAfterAsync(Guid id, TimerState state)
    {
        try
        {
            await Task.Delay(state.Duration, time, state.Token);

            // Cancelling takes a moment, so a timer that was paused or replaced can still get here. Only the timer the
            // toast currently has may remove it; a stopped timer left the table before it was cancelled.
            lock (_sync)
            {
                if (!_timers.TryGetValue(id, out var current) || !ReferenceEquals(current, state))
                    return;
            }

            Remove(id);
        }
        catch (OperationCanceledException) when (state.Token.IsCancellationRequested)
        {
            // Pause, remove, clear and dispose stop the timer this way.
        }
        finally
        {
            state.Dispose();
        }
    }

    /// <summary>
    /// Removes a toast and its timer state. Callers must hold
    /// <see cref="_sync"/>; they are responsible for raising
    /// <see cref="Changed"/>. The toast's timer is added to
    /// <paramref name="stopped"/> (when given) for the caller to cancel
    /// outside the lock with <see cref="CancelAll"/>.
    /// </summary>
    private bool RemoveLocked(Guid id, List<TimerState>? stopped)
    {
        var index = _toasts.FindIndex(candidate => candidate.Id == id);
        if (index < 0)
            return false;

        _toasts.RemoveAt(index);
        if (_timers.Remove(id, out var timer))
            stopped?.Add(timer);
        _remaining.Remove(id);
        return true;
    }

    /// <summary>
    /// Cancels timers that have left <see cref="_sync"/>, so their continuations never run under the lock.
    /// </summary>
    private static void CancelAll(List<TimerState> stopped)
    {
        foreach (var timer in stopped)
            _ = CancelAsync(timer);
    }

    /// <summary>
    /// Cancels a timer without racing the task that disposes its source.
    /// </summary>
    private static async Task CancelAsync(TimerState timer)
    {
        try
        {
            await timer.CancelAsync();
        }
        catch (ObjectDisposedException error)
        {
            // The source is disposed once the timer task has ended, and it may already have.
            System.Diagnostics.Debug.WriteLine(error);
        }
    }

    /// <summary>
    /// Cuts a message longer than <see cref="MaxMessageLength"/> and ends it with an ellipsis. The cut never splits a
    /// surrogate pair, so a character outside the Basic Multilingual Plane (an emoji, for example) is kept whole or
    /// left out, never shown as a broken half.
    /// </summary>
    internal static string Shorten(string message)
    {
        if (message.Length <= MaxMessageLength)
            return message;

        var cut = MaxMessageLength - 1;
        if (char.IsHighSurrogate(message[cut - 1]))
            cut--;
        return message[..cut] + "…";
    }

    /// <summary>
    /// Copies the mutable options supplied to the configure callback, so the
    /// tracked toast is independent of the caller's object.
    /// </summary>
    private static QuasarToastOptions CopyOptions(QuasarToastOptions source) => new()
    {
        Duration = source.Duration,
        RequireInteraction = source.RequireInteraction,
        Closable = source.Closable,
        ShowIcon = source.ShowIcon,
        Icon = source.Icon,
        ActionText = source.ActionText,
        OnAction = source.OnAction,
        Class = source.Class,
        Style = source.Style,
    };

    /// <summary>
    /// Stops every timer and clears the toast list. Pending callers of
    /// <see cref="RemoveAfterAsync"/> observe cancellation and exit quietly.
    /// </summary>
    public void Dispose()
    {
        List<TimerState> stopped;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            stopped = [.. _timers.Values];
            _timers.Clear();
            _remaining.Clear();
            _toasts.Clear();
        }

        CancelAll(stopped);
        Changed = null;
    }

    private void RaiseChanged() => Changed?.Invoke();
}
