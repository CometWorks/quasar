using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Quasar.Ui.Components;

/// <summary>
/// Reports a mistake in a page's parameters or data, and errors from the page's own handlers, without breaking the page: a
/// throw while a component draws would end a Blazor Server user's connection. One instance belongs to one component.
/// </summary>
/// <remarks>
/// <para>
/// The lines go to the logging of the place the component runs (<see cref="ILogger"/>: the browser console under WebAssembly,
/// which is where the Quasar host runs plugin pages; a server's logs only when the component is rendered on the server) under the
/// component's type name as the category, at <see cref="LogLevel.Warning"/> for a mistake and <see cref="LogLevel.Error"/> for
/// a failing handler. When no logger factory is registered (or only the null factory), or the host's logging does not take
/// that level for the category, they go to <see cref="Trace"/> instead.
/// </para>
/// <para>
/// Each mistake is written once per connection: the reports are shared by every component that has the same services (one
/// Blazor Server circuit, one WebAssembly app, one test context), so a mistake in a control drawn on every row is written
/// once, not once per row. Each kind of mistake of each component type has its own budget of <see cref="MaxKeys"/> different
/// mistakes, shared by every instance of that type on the connection (and the connection at most <see cref="MaxScopeKeys"/> in
/// all), so bad data in one list cannot silence the other kinds of warning of that control or the warnings of other controls;
/// past a budget, one line names the limit that was hit. A used-up budget, of one kind or of the whole connection, is lifted
/// again once <see cref="ErrorSummaryMilliseconds"/> has passed since it filled: the mistakes it remembered are forgotten then,
/// so a mistake may be written once more, and bad data silences a kind of warning for one interval at most. A caller builds its
/// message, and cleans the values in it, only after <see cref="Claim(string, string)"/> returned <see langword="true"/>, so
/// nothing is allocated for a mistake already reported. A key longer than <see cref="MaxKeyLength"/> is remembered by its
/// start only.
/// </para>
/// <para>
/// An error from a page's handler is written once at <see cref="LogLevel.Error"/> with the kit's fixed text and the exception's
/// type name only; the exception's own message (cleaned) and the full exception with its stack go only to
/// <see cref="LogLevel.Debug"/>, because they can hold what a user typed. Errors are grouped by the component type, a fixed
/// kind given by the caller (such as <c language="text">validation</c>) and the exception type, never by text that names one
/// instance. The same error again is counted, and a summary line (at <see cref="LogLevel.Warning"/>) says how often it
/// repeated: at most one per <see cref="ErrorSummaryMilliseconds"/>, and also when a burst stops, through a timer. At most
/// <see cref="MaxErrorKinds"/> different errors are written per connection in one interval; past that, one line says so, and
/// the limit is lifted again once an interval has passed or once older errors have aged out (the line is then written again
/// the next time the limit is reached). A pending summary holds the reports weakly, so it does not keep a finished
/// connection's services alive.
/// </para>
/// </remarks>
internal sealed class QuasarWarnings
{
    /// <summary>The most different mistakes one component type reports on a connection, and the most a component without
    /// services reports; later new ones are not written.</summary>
    internal const int MaxKeys = 32;

    /// <summary>The most different mistakes remembered for one set of services (one connection), across all component types.</summary>
    internal const int MaxScopeKeys = 512;

    /// <summary>The most different errors (component, kind and exception type) written for one set of services in one interval.</summary>
    internal const int MaxErrorKinds = 32;

    /// <summary>The shortest time between two summary lines for an error that keeps repeating, and how long the error limit lasts.</summary>
    internal const long ErrorSummaryMilliseconds = 60_000;

    /// <summary>The longest part of a value from the page or its data that goes into a log line.</summary>
    internal const int MaxValueLength = 100;

    /// <summary>
    /// The longest part of the kit's own error text that goes into a log line. It is not shortened in normal use, but a
    /// message that names an instance is still bounded so a runaway value cannot flood the log.
    /// </summary>
    internal const int MaxFixedLength = 4096;

    /// <summary>The longest part of a key that is remembered by <see cref="Claim(string, string)"/>.</summary>
    internal const int MaxKeyLength = 200;

    // One set of reports per service provider (a circuit's scope, a test context). Collected with the provider.
    // Keyed by the connection's service provider, or by the component's own key when it has no services. The table owns the
    // reports, so they live as long as their key.
    private static readonly ConditionalWeakTable<object, Reports> Shared = new();

    private readonly IServiceProvider? _services;
    private readonly string _category;
    private ILogger? _logger;
    private bool _resolved;
    private Reports? _reports;
    private readonly object _ownKey = new();

    /// <summary>Creates the reporter of one component.</summary>
    /// <param name="services">The component's services, used to find the host's logger factory, its clock
    /// (<see cref="TimeProvider"/>) and the shared reports.</param>
    /// <param name="component">The component type; its name, without a generic suffix, is the log category.</param>
    internal QuasarWarnings(IServiceProvider? services, Type component)
    {
        _services = services;
        _category = CategoryOf(component);
    }

    /// <summary>The log category: the component type's name without its generic suffix, such as <c language="text">QuasarTable</c>.</summary>
    internal string Category => _category;

    /// <summary>Same as <see cref="Claim(string, string)"/> with no kind.</summary>
    internal bool Claim(string key) => Claim(string.Empty, key);

    /// <summary>
    /// Returns <see langword="true"/> the first time a mistake of this <paramref name="kind"/> with this <paramref name="key"/> is
    /// seen for this component type on this connection, and <see langword="false"/> afterwards, or once the component type has
    /// used its budget. The kind keeps keys of different mistakes apart, such as an attribute name and a fixed key. The key may
    /// be a raw value from the page or its data: it is never written, and only its first <see cref="MaxKeyLength"/> characters
    /// are kept.
    /// </summary>
    internal bool Claim(string kind, string key)
    {
        var stored = key.Length > MaxKeyLength ? key[..MaxKeyLength] : key;
        var reports = ReportsOf();
        int limit;
        bool scopeFull;
        using (reports.EnterGate())
        {
            // The connection's budget is lifted once an interval has passed since it filled: the remembered mistakes are
            // forgotten, so bad data that used it up cannot silence every later warning for the rest of the session. A
            // mistake can then be written once more, at most once per interval while the budget keeps filling.
            if (reports.ScopeFull && reports.Time.GetElapsedTime(reports.ScopeFullAt).TotalMilliseconds >= ErrorSummaryMilliseconds)
                reports.ForgetKeys();

            // The same for one kind of mistake of one control: once an interval has passed since its budget filled, its
            // remembered mistakes are forgotten, so bad data in one list silences that kind for one interval at most.
            var budget = (_category, kind);
            if (reports.FullKinds.TryGetValue(budget, out var kindFullAt)
                && reports.Time.GetElapsedTime(kindFullAt).TotalMilliseconds >= ErrorSummaryMilliseconds)
                reports.ForgetKind(budget);

            var entry = (_category, kind, stored);
            if (reports.Keys.Contains(entry))
                return false;

            reports.PerKind.TryGetValue(budget, out var used);
            limit = Math.Min(MaxKeys, reports.KeyLimit);
            if (used < limit && reports.Keys.Count < reports.KeyLimit)
            {
                reports.Keys.Add(entry);
                reports.PerKind[budget] = used + 1;
                return true;
            }

            // Name the limit that was hit: this kind of mistake of this control, or the whole connection.
            scopeFull = used < limit;
            if (scopeFull ? reports.ScopeFull : !reports.FullKinds.TryAdd(budget, reports.Time.GetTimestamp()))
                return false;

            if (scopeFull)
            {
                reports.ScopeFull = true;
                reports.ScopeFullAt = reports.Time.GetTimestamp();
            }
        }

        Warning(scopeFull
            ? string.Create(CultureInfo.InvariantCulture,
                $"Quasar {_category}: this connection has reported {reports.KeyLimit} different mistakes; further warnings are not written on it.")
            : string.Create(CultureInfo.InvariantCulture,
                $"Quasar {_category}: more than {limit} different mistakes of one kind were reported for it on this connection; further warnings of that kind are not written."));
        return false;
    }

    /// <summary>Writes <paramref name="message"/> once for <paramref name="key"/>. For a message built from values, call
    /// <see cref="Claim(string, string)"/> first and build it only when that returns <see langword="true"/>.</summary>
    internal void Once(string key, string message)
    {
        if (Claim(key))
            Warning(message);
    }

    /// <summary>Writes a detail for diagnosis at debug level only (no trace fallback): nothing the page must act on.</summary>
    internal void Debug(string message)
    {
        var logger = Logger;
        if (logger is not null && logger.IsEnabled(LogLevel.Debug))
            logger.Log(LogLevel.Debug, 0, message, null, static (state, _) => state);
    }

    /// <summary>Writes a mistake in the page's parameters or data.</summary>
    internal void Warning(string message)
    {
        var logger = Logger;
        if (logger is null || !logger.IsEnabled(LogLevel.Warning))
        {
            Trace.TraceWarning("{0}", message);
            return;
        }

        logger.Log(LogLevel.Warning, 0, message, null, static (state, _) => state);
    }

    /// <summary>Same as <see cref="Error(string, string, Exception?)"/> with the message as the kind. Use it only for a fixed
    /// message that names no instance.</summary>
    internal void Error(string message, Exception? exception) => Error(message, message, exception);

    /// <summary>
    /// Writes an error from a handler or a rule of the page. <paramref name="kind"/> is a fixed word for what failed (such as
    /// <c language="text">validation</c> or <c language="text">search</c>) and groups the error with the same failure of other
    /// instances; <paramref name="message"/> is the kit's text and may name the instance. Both are cleaned for a single
    /// log line and kept whole up to <see cref="MaxFixedLength"/> units. The first time it is written with the
    /// exception's type name at error level (the cleaned exception message and the full exception only at debug level); then
    /// it is counted, with at most one summary line per interval and one more when the burst stops.
    /// </summary>
    internal void Error(string kind, string message, Exception? exception)
    {
        // A caller may name the instance; the first line and the repeat summary are each one log line.
        kind = Clean(kind, MaxFixedLength);
        message = Clean(message, MaxFixedLength);

        var reports = ReportsOf();
        var type = exception?.GetType();
        List<(QuasarWarnings Owner, string Text)>? pending = null;
        string? summary = null;
        var announceFull = false;
        var repeatDetails = false;
        using (reports.EnterGate())
        {
            var now = reports.Time.GetTimestamp();
            var entry = (_category, kind, type);
            if (reports.Errors.TryGetValue(entry, out var seen))
            {
                seen.Repeats++;

                // A repeat can come from another instance; its details stay reachable at debug level, at most once per interval.
                if (exception is not null && reports.Time.GetElapsedTime(seen.DebugWritten, now).TotalMilliseconds >= ErrorSummaryMilliseconds)
                {
                    seen.DebugWritten = now;
                    repeatDetails = true;
                }

                if (reports.Time.GetElapsedTime(seen.Written, now).TotalMilliseconds < ErrorSummaryMilliseconds)
                {
                    reports.ArmFlush(ErrorSummaryMilliseconds - reports.Time.GetElapsedTime(seen.Written, now).TotalMilliseconds);
                }
                else
                {
                    summary = SummaryOf(seen);
                    seen.Repeats = 0;
                    seen.Written = now;
                }

                if (summary is null && !repeatDetails)
                    return;
            }
            else
            {
                // The limit counts the errors of one interval: an error written at least an interval ago that has not
                // repeated since no longer takes a place.
                if (reports.Errors.Count >= MaxErrorKinds)
                    reports.AgeOut(now);

                // A place is free again (old errors aged out), so the limit is not reached: when the table fills up again,
                // the limit line is written again and the interval counts from then, instead of the old limit being taken
                // as long expired and every entry cleared at once.
                if (reports.Errors.Count < MaxErrorKinds)
                    reports.ErrorsFull = false;

                if (reports.Errors.Count >= MaxErrorKinds)
                {
                    if (!reports.ErrorsFull)
                    {
                        reports.ErrorsFull = true;
                        reports.ErrorsFullAt = now;
                        announceFull = true;
                    }
                    else if (reports.Time.GetElapsedTime(reports.ErrorsFullAt, now).TotalMilliseconds >= ErrorSummaryMilliseconds)
                    {
                        // The limit lasts one interval: what is still counted is summarised, and new errors are written again.
                        pending = reports.TakeRepeats(now);
                        reports.Errors.Clear();
                        reports.ErrorsFull = false;
                    }
                    else
                    {
                        return;
                    }
                }

                if (!announceFull)
                    reports.Errors.Add(entry, new ErrorSeen(this, _category, kind, message, type?.Name) { Written = now, DebugWritten = now });
            }
        }

        if (pending is not null)
        {
            foreach (var (owner, text) in pending)
                owner.Warning(text);
        }

        if (announceFull)
        {
            Warning(string.Create(CultureInfo.InvariantCulture,
                $"Quasar {_category}: more than {MaxErrorKinds} different errors were written on this connection; further errors are not written for {ErrorSummaryMilliseconds / 1000} seconds."));
            return;
        }

        if (summary is not null || repeatDetails)
        {
            if (summary is not null)
                Warning(summary);

            if (repeatDetails)
                WriteDetails(message, exception!);

            return;
        }

        var line = type is null ? message : message + " (" + type.Name + ")";
        var logger = Logger;
        if (logger is null || !logger.IsEnabled(LogLevel.Error))
        {
            Trace.TraceError("{0}", line);
            return;
        }

        logger.Log(LogLevel.Error, 0, line, null, static (state, _) => state);

        // The exception's message and stack can hold what a user typed, so they are kept for debugging only.
        if (exception is not null)
            WriteDetails(message, exception);
    }

    // The cleaned exception message and the full exception, at debug level only.
    private void WriteDetails(string message, Exception exception)
    {
        var logger = Logger;
        if (logger is not null && logger.IsEnabled(LogLevel.Debug))
            logger.Log(LogLevel.Debug, 0, message + " (" + exception.GetType().Name + ": " + Clean(exception.Message) + ")", exception, static (state, _) => state);
    }

    /// <summary>
    /// A value from the page or its data made safe for one log line: control characters (line breaks among them), line and
    /// paragraph separators, invisible format characters (such as text-direction marks, and those outside the basic plane
    /// such as tag characters) and a lone half of a two-part character become spaces, and it is cut to
    /// <see cref="MaxValueLength"/> characters without splitting a character made of two halves. <see langword="null"/> is
    /// written as <c language="text">null</c>.
    /// </summary>
    internal static string Clean(object? value) => Clean(value, MaxValueLength);

    /// <summary>
    /// The same cleaning, cut to <paramref name="maxLength"/> UTF-16 units (the kit's fixed text passes
    /// <see cref="MaxFixedLength"/>, so normal messages are not shortened).
    /// </summary>
    internal static string Clean(object? value, int maxLength)
    {
        var text = value?.ToString();
        if (text is null)
            return "null";

        var cut = text.Length > maxLength;
        var length = cut ? maxLength : text.Length;
        if (cut && char.IsHighSurrogate(text[length - 1]))
            length--;

        var clean = true;
        var scanned = text.AsSpan(0, length);
        var at = 0;
        while (at < scanned.Length)
        {
            at += WidthAt(scanned, at, out var unsafeHere);
            if (unsafeHere)
            {
                clean = false;
                break;
            }
        }

        if (clean && !cut)
            return text;

        return string.Create(cut ? length + 1 : length, (text, length, cut), static (buffer, state) =>
        {
            var source = state.text.AsSpan(0, state.length);
            var i = 0;
            while (i < source.Length)
            {
                var width = WidthAt(source, i, out var unsafeHere);
                for (var part = 0; part < width; part++)
                    buffer[i + part] = unsafeHere ? ' ' : source[i + part];
                i += width;
            }

            if (state.cut)
                buffer[^1] = '…';
        });
    }

    // How many UTF-16 units the character at index takes (2 for a complete pair, else 1), and whether it is unsafe.
    private static int WidthAt(ReadOnlySpan<char> text, int index, out bool unsafeHere)
    {
        var character = text[index];
        if (char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
        {
            unsafeHere = IsUnsafe(new Rune(character, text[index + 1]));
            return 2;
        }

        unsafeHere = char.IsSurrogate(character) || IsUnsafe(character);
        return 1;
    }

    /// <summary>The name of a component type without its generic suffix.</summary>
    internal static string CategoryOf(Type component)
    {
        var name = component.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        return tick < 0 ? name : name[..tick];
    }

    // Built from fixed parts only (the control, the kind of failure and the exception type), never from text naming one
    // instance: the repeats can come from other instances.
    private static string SummaryOf(ErrorSeen seen)
    {
        var type = seen.TypeName is null ? "" : " (" + seen.TypeName + ")";
        var times = seen.Repeats == 1 ? "1 more time" : string.Create(CultureInfo.InvariantCulture, $"{seen.Repeats} more times");
        return string.Equals(seen.Kind, seen.Message, StringComparison.Ordinal)
            ? $"{seen.Message} It happened {times} since it was last written{type}."
            : $"Quasar {seen.Category}: the {seen.Kind} failure happened {times} since it was last written{type}.";
    }

    // Control characters, line and paragraph separators and invisible format characters (text-direction marks and
    // overrides among them): never written as they are into a log line or a file name.
    internal static bool IsUnsafe(char character)
    {
        if (char.IsControl(character))
            return true;

        var category = char.GetUnicodeCategory(character);
        return category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format;
    }

    /// <summary>The same test for a whole character, so one outside the basic plane (such as a tag character, which is an
    /// invisible format character written as two UTF-16 halves) is caught too.</summary>
    internal static bool IsUnsafe(Rune character)
    {
        if (Rune.IsControl(character))
            return true;

        var category = Rune.GetUnicodeCategory(character);
        return category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format;
    }

    private Reports ReportsOf()
    {
        if (_reports is not null)
            return _reports;

        _reports = _services is null
            ? Shared.GetValue(_ownKey, static _ => new Reports(MaxKeys, TimeProvider.System))
            : Shared.GetValue(_services, static services => new Reports(MaxScopeKeys, ((IServiceProvider)services).GetService(typeof(TimeProvider)) as TimeProvider ?? TimeProvider.System));
        return _reports;
    }

    // Resolved once, on the first line written. The null factory counts as none, so a test or host without logging still sees
    // the trace. The logger is published through a volatile write, so the timer thread that writes a summary sees the
    // logger itself, not only the flag that says it is there.
    private ILogger? Logger
    {
        get
        {
            if (Volatile.Read(ref _resolved))
                return _logger;

            if (_services?.GetService(typeof(ILoggerFactory)) is ILoggerFactory factory and not NullLoggerFactory)
                _logger = factory.CreateLogger(_category);

            Volatile.Write(ref _resolved, true);
            return _logger;
        }
    }

    // The table above never disposes its values: the reports are collected with their key, which a pending summary cannot
    // prevent because the timer holds them weakly. The reports own their flush timer and dispose it as soon as no summary is
    // pending, so reports at rest hold no timer; Dispose releases one that is still armed.
    private sealed class Reports(int keyLimit, TimeProvider time) : IDisposable
    {
        private readonly Lock _gate = new();

        // Holds the gate until the scope ends; the lock object itself stays private to this type.
        public Lock.Scope EnterGate() => _gate.EnterScope();

        public int KeyLimit { get; } = keyLimit;

        public TimeProvider Time { get; } = time;

        public HashSet<(string Category, string Kind, string Key)> Keys { get; } = [];

        public Dictionary<(string Category, string Kind), int> PerKind { get; } = [];

        // The budgets of one kind of mistake that are used up, with the time each filled.
        public Dictionary<(string Category, string Kind), long> FullKinds { get; } = [];

        public bool ScopeFull { get; set; }

        public long ScopeFullAt { get; set; }

        // Called under the gate: lifts the connection's budget by forgetting every remembered mistake and every full budget.
        public void ForgetKeys()
        {
            Keys.Clear();
            PerKind.Clear();
            FullKinds.Clear();
            ScopeFull = false;
        }

        // Called under the gate: lifts one used-up budget by forgetting the mistakes of that kind of that control.
        public void ForgetKind((string Category, string Kind) budget)
        {
            Keys.RemoveWhere(key => string.Equals(key.Category, budget.Category, StringComparison.Ordinal)
                && string.Equals(key.Kind, budget.Kind, StringComparison.Ordinal));
            PerKind.Remove(budget);
            FullKinds.Remove(budget);
        }

        public Dictionary<(string Category, string Kind, Type? Type), ErrorSeen> Errors { get; } = [];

        public bool ErrorsFull { get; set; }

        public long ErrorsFullAt { get; set; }

        private ITimer? _flush;
        private bool _flushArmed;

        // Called under the gate: makes sure counted repeats are summarised when the burst stops, not only at the next error.
        public void ArmFlush(double milliseconds)
        {
            if (_flushArmed)
                return;

            _flushArmed = true;
            var due = TimeSpan.FromMilliseconds(Math.Max(1, milliseconds));
            if (_flush is null)
                _flush = Time.CreateTimer(FlushIfAlive, new WeakReference<Reports>(this), due, Timeout.InfiniteTimeSpan);
            else
                _flush.Change(due, Timeout.InfiniteTimeSpan);
        }

        // The timer holds the reports weakly. A pending summary must not keep them alive, and through the errors' owners the
        // connection's services, after the connection is gone: then the reports are collected with it and the summary is
        // dropped with them.
        private static void FlushIfAlive(object? state)
        {
            if (state is WeakReference<Reports> owner && owner.TryGetTarget(out var reports))
                reports.Flush();
        }

        // Called under the gate: forgets errors written at least one interval ago that have not repeated since.
        public void AgeOut(long now)
        {
            List<(string, string, Type?)>? old = null;
            foreach (var (key, seen) in Errors)
            {
                if (seen.Repeats == 0 && Time.GetElapsedTime(seen.Written, now).TotalMilliseconds >= ErrorSummaryMilliseconds)
                    (old ??= []).Add(key);
            }

            if (old is null)
                return;

            foreach (var key in old)
                Errors.Remove(key);
        }

        // Called under the gate: the summary lines of every error with counted repeats, whose counts are then reset.
        public List<(QuasarWarnings Owner, string Text)> TakeRepeats(long now)
        {
            var lines = new List<(QuasarWarnings, string)>();
            foreach (var seen in Errors.Values)
            {
                if (seen.Repeats == 0)
                    continue;

                lines.Add((seen.Owner, SummaryOf(seen)));
                seen.Repeats = 0;
                seen.Written = now;
            }

            return lines;
        }

        private void Flush()
        {
            var lines = new List<(QuasarWarnings Owner, string Text)>();
            lock (_gate)
            {
                _flushArmed = false;
                var now = Time.GetTimestamp();
                double? next = null;
                foreach (var seen in Errors.Values)
                {
                    if (seen.Repeats == 0)
                        continue;

                    var elapsed = Time.GetElapsedTime(seen.Written, now).TotalMilliseconds;
                    if (elapsed >= ErrorSummaryMilliseconds)
                    {
                        lines.Add((seen.Owner, SummaryOf(seen)));
                        seen.Repeats = 0;
                        seen.Written = now;
                    }
                    else
                    {
                        var left = ErrorSummaryMilliseconds - elapsed;
                        next = next is null ? left : Math.Min(next.Value, left);
                    }
                }

                if (next is not null)
                    ArmFlush(next.Value);
                else
                    ReleaseFlushLocked();
            }

            // This runs on a timer thread: a log provider that throws must not take the process down.
            foreach (var (owner, text) in lines)
            {
                try
                {
                    owner.Warning(text);
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning("{0} ({1} while writing it)", text, ex.GetType().Name);
                }
            }
        }

        // Called under the gate: no summary is pending, so the timer is disposed; the next ArmFlush creates a new one.
        private void ReleaseFlushLocked()
        {
            _flushArmed = false;
            _flush?.Dispose();
            _flush = null;
        }

        public void Dispose()
        {
            lock (_gate)
                ReleaseFlushLocked();
        }
    }

    private sealed class ErrorSeen(QuasarWarnings owner, string category, string kind, string message, string? typeName)
    {
        public QuasarWarnings Owner { get; } = owner;

        public string Category { get; } = category;

        public string Kind { get; } = kind;

        public long DebugWritten { get; set; }

        public string Message { get; } = message;

        public string? TypeName { get; } = typeName;

        public long Written { get; set; }

        public int Repeats { get; set; }
    }
}
