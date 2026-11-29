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
/// Auto-dismiss uses timers from <see cref="TimeProvider"/> so tests can
/// advance time deterministically. Pausing stops the timer and stores the
/// remaining duration; resuming starts a new timer with that remainder. A
/// toast whose timer is already due when it is paused is removed immediately,
/// so it cannot be stranded without a timer.
/// </para>
/// <para>
/// Every mutation happens under <see cref="_sync"/>, and <see cref="Changed"/>
/// is raised after the lock is released. That keeps a host re-render from
/// deadlocking against a timer callback. The service owns every timer in
/// <see cref="_timers"/> and disposes it when it takes it out of the table;
/// disposing a timer never runs its callback, so that is safe under the lock.
/// </para>
/// </remarks>
internal sealed class QuasarToastService(TimeProvider time, QuasarToastHostOptions options) : IQuasarToastService, IDisposable
{
    /// <summary>
    /// The dismiss timer of one toast, with the duration it was started with and when it started, so a pause can
    /// work out the time left. The timer callback receives this object as its state.
    /// </summary>
    private sealed class ToastTimer : IDisposable
    {
        private readonly ITimer _timer;
        private readonly TimeProvider _time;
        private readonly long _startedAt;

        public ToastTimer(TimeProvider time, Guid toastId, TimeSpan duration, TimerCallback elapsed)
        {
            ToastId = toastId;
            Duration = duration;
            _time = time;
            _startedAt = time.GetTimestamp();
            _timer = time.CreateTimer(elapsed, this, duration, Timeout.InfiniteTimeSpan);
        }

        public Guid ToastId { get; }
        public TimeSpan Duration { get; }

        // The time since the timer started, from the clock's steady timestamp, so a step of the wall clock (a clock
        // change, a daylight-saving jump) while a toast is held does not make it live too long or vanish at once.
        public TimeSpan Elapsed => _time.GetElapsedTime(_startedAt);

        public void Dispose() => _timer.Dispose();
    }

    internal const int MaxMessageLength = 1_000;
    internal static readonly TimeSpan MaxTimerDuration = TimeSpan.FromHours(24);
    private readonly Lock _sync = new();
    private readonly List<QuasarToast> _toasts = [];
    private readonly Dictionary<Guid, ToastTimer> _timers = [];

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
        // The id's timestamp and the creation time are one reading of the app's clock. A version 7 id cannot hold a
        // time before 1970, which a test clock may be set to, so such a time gives the id the earliest one it can.
        var createdAt = time.GetUtcNow();
        var id = Guid.CreateVersion7(createdAt < DateTimeOffset.UnixEpoch ? DateTimeOffset.UnixEpoch : createdAt);
        var toast = new QuasarToast(id, message, severity, toastSnapshot, createdAt);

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
                    ScheduleLocked(repeated, repeated.Options.Duration);

                return repeated.Id;
            }

            _toasts.Add(toast);

            // Keep the public list bounded even when a burst of callers adds
            // toasts faster than they can be read.
            while (_toasts.Count > Math.Max(1, options.MaxVisibleToasts))
                RemoveLocked(_toasts[0].Id);
            ScheduleLocked(toast, toastSnapshot.Duration);
        }

        RaiseChanged();
        return id;
    }

    /// <inheritdoc />
    public bool Remove(Guid id)
    {
        bool removed;
        lock (_sync)
            removed = RemoveLocked(id);

        if (removed)
            RaiseChanged();
        return removed;
    }

    /// <inheritdoc />
    public void Clear()
    {
        lock (_sync)
            ClearLocked();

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
        lock (_sync)
        {
            if (!_timers.Remove(id, out var timer))
                return;

            var remaining = timer.Duration - timer.Elapsed;
            timer.Dispose();
            if (remaining > TimeSpan.Zero)
            {
                _remaining[id] = remaining;
                removed = false;
            }
            else
            {
                // The timer was already due but its callback had not run.
                // Remove now instead of leaving a toast with no timer.
                removed = RemoveLocked(id);
            }
        }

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
        lock (_sync)
        {
            if (_timers.ContainsKey(id))
                return;
            if (!_remaining.Remove(id, out var remaining) || remaining <= TimeSpan.Zero)
                return;

            var toast = _toasts.Find(candidate => candidate.Id == id);
            if (toast is null)
                return;

            ScheduleLocked(toast, remaining);
        }
    }

    /// <summary>
    /// Starts a dismiss timer unless the toast requires interaction, has no
    /// positive duration, or the service is shutting down. Callers must hold
    /// <see cref="_sync"/>. A timer the toast already has is stopped first, so
    /// a toast never has two.
    /// </summary>
    private void ScheduleLocked(QuasarToast toast, TimeSpan duration)
    {
        if (toast.Options.RequireInteraction || duration <= TimeSpan.Zero || _disposed)
            return;

        if (_timers.Remove(toast.Id, out var existing))
            existing.Dispose();

        // The callback cannot act before the timer is in the table: it takes the lock this method runs under.
        _timers[toast.Id] = new ToastTimer(time, toast.Id, duration, OnTimerElapsed);
    }

    /// <summary>
    /// Removes the toast whose timer ran out. A timer that was stopped or replaced can still call back, because a
    /// stopped timer may already be on its way; only the timer the toast currently has may remove it.
    /// </summary>
    private void OnTimerElapsed(object? state)
    {
        if (state is not ToastTimer timer)
            return;

        bool removed;
        lock (_sync)
        {
            if (!_timers.TryGetValue(timer.ToastId, out var current) || !ReferenceEquals(current, timer))
                return;

            removed = RemoveLocked(timer.ToastId);
        }

        if (removed)
            RaiseChanged();
    }

    /// <summary>
    /// Removes a toast, stops its timer and forgets its remaining time. Callers
    /// must hold <see cref="_sync"/>; they are responsible for raising
    /// <see cref="Changed"/>.
    /// </summary>
    private bool RemoveLocked(Guid id)
    {
        var index = _toasts.FindIndex(candidate => candidate.Id == id);
        if (index < 0)
            return false;

        _toasts.RemoveAt(index);
        if (_timers.Remove(id, out var timer))
            timer.Dispose();
        _remaining.Remove(id);
        return true;
    }

    /// <summary>
    /// Stops every timer and forgets every toast. Callers must hold <see cref="_sync"/>.
    /// </summary>
    private void ClearLocked()
    {
        foreach (var timer in _timers.Values)
            timer.Dispose();
        _timers.Clear();
        _remaining.Clear();
        _toasts.Clear();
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
    /// Stops every timer and clears the toast list. A timer callback already on its way finds its timer gone from
    /// the table and does nothing.
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            ClearLocked();
        }

        Changed = null;
    }

    private void RaiseChanged() => Changed?.Invoke();
}
