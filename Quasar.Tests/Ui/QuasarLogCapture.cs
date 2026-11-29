using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Quasar.Tests.Ui;

/// <summary>One line written to a logger: its category, level, formatted text and exception.</summary>
internal sealed record QuasarLogEntry(string Category, LogLevel Level, string Message, Exception? Exception);

/// <summary>
/// A logger provider that keeps every line written to any logger made from it, for a test that checks what the kit logs. The
/// lines are kept in a thread-safe queue, so a callback on another thread can write while the test reads.
/// </summary>
internal sealed class QuasarLogCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<QuasarLogEntry> _entries = new();

    /// <summary>A copy of the lines written so far.</summary>
    public IReadOnlyCollection<QuasarLogEntry> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class CaptureLogger(string category, ConcurrentQueue<QuasarLogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new QuasarLogEntry(category, logLevel, formatter(state, exception), exception));
    }
}
