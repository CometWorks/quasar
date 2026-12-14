using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Regression tests for the kit outside the form fields.
/// <summary>
/// The menu's open-state observer calls the browser with CancellationToken.None.
/// </summary>
public sealed class QuasarS1FixKitTests
{
    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    // ---- every browser call has CancellationToken.None ----

    [Fact]
    public async Task TheMenuObserverCallsTheBrowserWithCancellationTokenNone()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, (Func<CancellationToken, Task>)(_ => Task.CompletedTask))
            .Add(x => x.ChildContent, (RenderFragment)(inner =>
            {
                inner.OpenComponent<QuasarMenuItem>(0);
                inner.AddAttribute(1, "ChildContent", (RenderFragment)(item => item.AddContent(0, "Edit")));
                inner.CloseComponent();
            })));
        Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.menuObserve");

        cut.Dispose();

        var observe = context.JSInterop.Invocations.Where(call => call.Identifier == "quasarUi.menuObserve").ToArray();
        Assert.NotEmpty(observe);
        Assert.All(context.JSInterop.Invocations.Where(call => call.Identifier.StartsWith("quasarUi.", StringComparison.Ordinal)),
            call => Assert.Equal(CancellationToken.None, call.CancellationToken));
    }
}
