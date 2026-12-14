using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// A focus call the browser cancels fails quietly, and a menu closed while the page's open handler waits does not start
/// its load.
/// </summary>
public sealed class QuasarRebasedReviewFixTests
{
    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    // ----- Forms -----

    [Fact]
    public async Task AFocusCallCancelledByTheBrowserIsACourtesyThatFailsQuietly()
    {
        await using var context = Loose();
        using var focusCall = context.JSInterop.SetupVoid("quasarUi.focus");
        focusCall.SetException(new TaskCanceledException("timed out"));
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Value, "text")
            .Add(x => x.Clearable, true));

        await cut.Find(".quasar-input-action.is-clear").ClickAsync(new MouseEventArgs());

        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus"));
        Assert.Empty(cut.FindAll(".quasar-input-action.is-clear"));

        // The cancelled call is caught in the field, so nothing reaches the renderer as an unhandled failure. The check runs
        // after a drain, so an escape that arrives through a later dispatcher turn is seen too.
        await QuasarFieldClock.DrainAsync(cut);
        Assert.False(context.Renderer.UnhandledException.IsCompleted, "The cancelled focus call escaped the field.");
    }

    // ----- Navigation -----

    private static DotNetObjectReference<QuasarOpenObserver> TheObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarOpenObserver>)context.JSInterop.Invocations
            .Single(call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is not null)
            .Arguments[1]!;

    private static RenderFragment MenuItems => builder =>
    {
        builder.OpenComponent<QuasarMenuItem>(0);
        builder.AddAttribute(1, "ChildContent", (RenderFragment)(inner => inner.AddContent(0, "Edit")));
        builder.CloseComponent();
    };

    // With close the menu is closed while the page's open handler waits and the load never starts; without it the same flow
    // does start the load, so the zero is the close and not a load that cannot run.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMenuClosedWhileThePagesOpenHandlerWaitsDoesNotStartItsLoad(bool close)
    {
        var handler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        await using var context = Loose();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, _ =>
            {
                Interlocked.Increment(ref loads);
                return Task.CompletedTask;
            })
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, async open =>
            {
                if (open)
                    await handler.Task.WaitAsync(QuasarTestWait.Gate);
            }))
            .Add(x => x.ChildContent, MenuItems));

        var observer = TheObserver(context).Value;
        var opening = cut.InvokeAsync(async () => await observer.OnToggled(true));
        try
        {
            if (close)
                await cut.InvokeAsync(() => observer.OnToggled(false));
        }
        finally
        {
            // Released even when an assertion above fails, so the held handler never outlives the test.
            handler.TrySetResult();
        }

        await opening.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(close ? 0 : 1, Volatile.Read(ref loads));
        if (close)
        {
            // The menu marks busy state with aria-busy, not an is-busy class, so assert the real markers.
            Assert.Null(cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-busy"));
            Assert.Null(cut.Find("[popover]").GetAttribute("aria-busy"));
            Assert.DoesNotContain("quasar-menu-status", cut.Markup, StringComparison.Ordinal);
        }
    }
}
