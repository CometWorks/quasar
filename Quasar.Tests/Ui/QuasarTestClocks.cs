using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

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

    /// <summary>Lets the renderer run what a timer queued before this call.</summary>
    public static Task SettleAsync<T>(IRenderedComponent<T> cut) where T : IComponent => cut.InvokeAsync(() => { });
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
