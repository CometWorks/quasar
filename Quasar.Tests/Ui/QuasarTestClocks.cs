using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// A bUnit context whose field commit pauses, autocomplete search pauses and searching rows wait on a fake clock, so a test
/// decides when time passes instead of racing the real clock.
/// </summary>
internal static class QuasarFieldClock
{
    /// <summary>A loose-interop context with a <see cref="FakeTimeProvider"/> registered as the app's clock.</summary>
    public static BunitContext Context(out FakeTimeProvider time)
    {
        time = new FakeTimeProvider();
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<TimeProvider>(time);
        return context;
    }

    /// <summary>The same context with a clock that counts the timers made on it, for a test that waits for a pause.</summary>
    public static BunitContext CountingContext(out QuasarCountingClock time)
    {
        time = new QuasarCountingClock();
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<TimeProvider>(time);
        return context;
    }

    /// <summary>
    /// Types into a filter box whose pause runs on <paramref name="clock"/>. The input event lasts through the pause, so the
    /// event's task is kept, the clock is moved once the control has made its timer, and only then is the task awaited.
    /// Waiting for the timer rather than assuming one dispatcher turn is enough keeps the test right when the control awaits
    /// before its pause; a control that makes no timer fails here instead of at the gate.
    /// </summary>
    public static async Task FilterAsync<T>(IRenderedComponent<T> cut, QuasarCountingClock clock, string selector, string text)
        where T : IComponent
    {
        var timers = clock.Timers;
        var typing = cut.Find(selector).InputAsync(text);
        for (var turn = 0; turn < DrainTurns && clock.Timers == timers; turn++)
        {
            await SettleAsync(cut);
        }

        Assert.True(clock.Timers != timers, "The control did not make its filter pause on the clock.");
        clock.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    /// <summary>
    /// One dispatcher turn: the renderer runs the work already queued on it, and nothing more. It is enough for a handler that
    /// finishes inside one turn; it does not wait for work that needs a second turn, so a check that something did not
    /// happen uses <see cref="DrainAsync{T}"/> or waits for a signal the test owns.
    /// </summary>
    public static Task SettleAsync<T>(IRenderedComponent<T> cut) where T : IComponent => cut.InvokeAsync(() => { });

    /// <summary>
    /// A fixed number of yields and dispatcher turns, long enough for any chain of continuations the kit's handlers make
    /// today. It is the one place that decides the number, for a negative check ("nothing was raised", "no second load"). A
    /// negative check also needs a positive control that finishes through the same drain, so a chain longer than the number
    /// is noticed.
    /// </summary>
    public static async Task DrainAsync<T>(IRenderedComponent<T> cut) where T : IComponent
    {
        for (var turn = 0; turn < DrainTurns; turn++)
        {
            await Task.Yield();
            await cut.InvokeAsync(() => { });
        }
    }

    private const int DrainTurns = 20;
}

/// <summary>A fake clock that counts the timers made on it, so a test moves it only once the code under test waits on it.</summary>
internal sealed class QuasarCountingClock : FakeTimeProvider
{
    private int _timers;

    /// <summary>How many timers were made on this clock so far.</summary>
    public int Timers => Volatile.Read(ref _timers);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Interlocked.Increment(ref _timers);
        return base.CreateTimer(callback, state, dueTime, period);
    }
}
