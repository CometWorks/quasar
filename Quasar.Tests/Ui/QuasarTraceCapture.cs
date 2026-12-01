using System.Collections.Concurrent;
using System.Diagnostics;

namespace Quasar.Tests.Ui;

/// <summary>
/// Collects what is written to <see cref="Trace"/> while it is alive, by the test that created it. Trace listeners are
/// shared by every test that runs at the same time, so a capture keeps only the lines written from its own test's flow
/// (the async flow that created it, which bUnit's renders, event handlers and timers started there carry along); a line
/// another test class writes at the same moment, even with the same text, is not collected.
/// </summary>
/// <remarks>
/// Create the capture in the test method itself (<c>using var capture = new QuasarTraceCapture();</c>), not in an async
/// helper: the flow mark is set when the constructor runs and is undone when an async method that set it returns.
/// </remarks>
internal sealed class QuasarTraceCapture : TraceListener
{
    // The captures created in the current async flow. The constructor runs synchronously, so what it sets stays with the
    // test method that called it and flows into everything that method starts.
    private static readonly AsyncLocal<QuasarTraceCapture[]?> Active = new();

    private readonly ConcurrentQueue<string> _messages = new();

    public QuasarTraceCapture()
    {
        Active.Value = [.. Active.Value ?? [], this];
        Trace.Listeners.Add(this);
    }

    public IReadOnlyCollection<string> Messages => _messages.ToArray();

    public override void Write(string? message)
    {
        if (message is not null && Active.Value is { } active && Array.IndexOf(active, this) >= 0)
            _messages.Enqueue(message);
    }

    public override void WriteLine(string? message) => Write(message);

    protected override void Dispose(bool disposing)
    {
        Trace.Listeners.Remove(this);
        if (Active.Value is { } active)
            Active.Value = Array.FindAll(active, capture => !ReferenceEquals(capture, this));
        base.Dispose(disposing);
    }
}
