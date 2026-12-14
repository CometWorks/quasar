using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Open state, lazy items, the button-style trigger and the height cap of <see cref="QuasarMenu"/>, and the open state of
/// <see cref="QuasarPopover"/>. The browser tells the component about a change through a .NET reference that the page script
/// holds; these tests take that reference from the script call and use it the way the script would.
/// </summary>
public sealed class QuasarMenuOpenStateTests
{
    private static readonly bool[] Expected1 = [true];
    private static readonly bool[] Expected2 = [true, false];
    private static readonly bool[] Expected3 = [false];

    private static RenderFragment Items => builder =>
    {
        builder.OpenComponent<QuasarMenuItem>(0);
        builder.AddAttribute(1, "ChildContent", (RenderFragment)(inner => inner.AddContent(0, "Edit")));
        builder.CloseComponent();
    };

    private static DotNetObjectReference<QuasarOpenObserver> TheObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarOpenObserver>)context.JSInterop.Invocations
            .Single(call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is not null)
            .Arguments[1]!;

    [Fact]
    public void AMenuNobodyObservesMakesNoScriptCalls()
    {
        // Strict mode: an unplanned script call would throw, so this also proves there is none.
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.ChildContent, Items));

        Assert.Empty(context.JSInterop.Invocations);
        Assert.Equal("false", cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task OpenChangedReportsWhatTheBrowserDoesAndNothingTwice()
    {
        var events = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, events.Add)));

        var observer = TheObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnToggled(true));
        await cut.InvokeAsync(() => observer.OnToggled(true));
        Assert.Equal(Expected1, events);
        Assert.Equal("true", cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-expanded"));

        await cut.InvokeAsync(() => observer.OnToggled(false));
        Assert.Equal(Expected2, events);
        Assert.Equal("false", cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task OpeningFromCodeAsksTheScriptOnceAndIsNotReportedBack()
    {
        var events = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var openCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", call => call.Arguments[1] is true).SetResult(true);
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, events.Add)));

        var id = cut.Find("[popover]").Id;
        var open = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.setPopoverOpen");
        Assert.Equal(id, (string?)open.Arguments[0]);
        Assert.True(open.Arguments[1] is true);

        // The browser then reports the open that was asked for. It is not news.
        await cut.InvokeAsync(() => TheObserver(context).Value.OnToggled(true));
        Assert.Empty(events);

        cut.Render(p => p.Add(x => x.Open, false));
        var calls = context.JSInterop.Invocations.Where(call => call.Identifier == "quasarUi.setPopoverOpen").ToList();
        Assert.Equal(2, calls.Count);
        Assert.True(calls[1].Arguments[1] is false);
    }

    [Fact]
    public async Task ALazyMenuDrawsItsItemsOnlyWhileItIsOpen()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.ChildContent, Items));

        Assert.True(cut.Find("[popover]").HasAttribute("data-quasar-lazy"));
        Assert.Empty(cut.FindAll(".quasar-menu-item"));

        var observer = TheObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnToggled(true));
        Assert.Single(cut.FindAll(".quasar-menu-item"));
        Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.menuFocusFirst");

        await cut.InvokeAsync(() => observer.OnToggled(false));
        Assert.Empty(cut.FindAll(".quasar-menu-item"));
    }

    [Fact]
    public async Task KeepRenderedLeavesTheItemsInPlaceAfterTheMenuCloses()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.KeepRendered, true)
            .Add(x => x.ChildContent, Items));

        var observer = TheObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnToggled(true));
        await cut.InvokeAsync(() => observer.OnToggled(false));

        Assert.Single(cut.FindAll(".quasar-menu-item"));
    }

    [Fact]
    public async Task ALazyMenuShowsALoadingRowAndABusyTriggerWhileOnOpeningRuns()
    {
        var release = new TaskCompletionSource();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, async _ => await release.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None))
            .Add(x => x.ChildContent, Items));

        var opening = cut.InvokeAsync(async () => await TheObserver(context).Value.OnToggled(true));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal("Loading...", cut.Find(".quasar-menu-status").TextContent.Trim());
            Assert.Equal("true", cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-busy"));
            Assert.Equal("true", cut.Find("[data-quasar-menu]").GetAttribute("aria-busy"));
        });
        Assert.Empty(cut.FindAll(".quasar-menu-item"));

        release.SetResult();
        await opening;

        Assert.Single(cut.FindAll(".quasar-menu-item"));
        Assert.Empty(cut.FindAll(".quasar-menu-status"));
        Assert.Null(cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-busy"));
        Assert.Null(cut.Find("[data-quasar-menu]").GetAttribute("aria-busy"));
    }

    [Fact]
    public async Task AMenuThatClosesWhileItsItemsLoadDoesNotShowThemLater()
    {
        var release = new TaskCompletionSource();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, async _ => await release.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None))
            .Add(x => x.ChildContent, Items));

        var observer = TheObserver(context).Value;
        var opening = cut.InvokeAsync(async () => await observer.OnToggled(true));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll(".quasar-menu-status")));

        await cut.InvokeAsync(() => observer.OnToggled(false));
        release.SetResult();
        await opening;

        Assert.Empty(cut.FindAll(".quasar-menu-item"));
        Assert.Empty(cut.FindAll(".quasar-menu-status"));
    }

    [Fact]
    public void TextAndIconsDrawTheTriggerAsAButtonNamedByItsText()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Text, "Act on selected")
            .Add(x => x.StartIcon, QuasarIcons.Menu)
            .Add(x => x.Tone, QuasarTone.Error)
            .Add(x => x.Variant, QuasarVariant.Filled)
            .Add(x => x.Size, QuasarSize.Small));

        var trigger = cut.Find("button[aria-haspopup=menu]");
        Assert.Contains("quasar-button", trigger.ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-tone-error", trigger.ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-variant-filled", trigger.ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-size-small", trigger.ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("quasar-menu-trigger", trigger.ClassList, StringComparer.Ordinal);
        Assert.Contains("Act on selected", trigger.TextContent, StringComparison.Ordinal);

        // The visible text names the button; the label still names the menu.
        Assert.Null(trigger.GetAttribute("aria-label"));
        Assert.Equal("Actions", cut.Find("[popover]").GetAttribute("aria-label"));
    }

    [Fact]
    public void AnIconOnlyButtonStyleTriggerKeepsTheLabelAsItsName()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "More actions")
            .Add(x => x.EndIcon, QuasarIcons.Menu));

        var trigger = cut.Find("button[aria-haspopup=menu]");
        Assert.Contains("quasar-button", trigger.ClassList, StringComparer.Ordinal);
        Assert.Equal("More actions", trigger.GetAttribute("aria-label"));
    }

    [Fact]
    public void WithoutButtonParametersTheTriggerIsTheMenuIconAsBefore()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p.Add(x => x.Label, "Actions"));

        var trigger = cut.Find("button[aria-haspopup=menu]");
        Assert.Contains("quasar-menu-trigger", trigger.ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("quasar-button", trigger.ClassList, StringComparer.Ordinal);
        Assert.Equal("Actions", trigger.GetAttribute("aria-label"));
        Assert.NotNull(trigger.QuerySelector(".quasar-icon"));
    }

    [Fact]
    public void TriggerContentWinsOverText()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Text, "Ignored")
            .Add(x => x.TriggerContent, builder => builder.AddContent(0, "Custom")));

        var trigger = cut.Find("button[aria-haspopup=menu]");
        Assert.Contains("Custom", trigger.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Ignored", trigger.TextContent, StringComparison.Ordinal);
        Assert.Equal("Actions", trigger.GetAttribute("aria-label"));
    }

    [Fact]
    public void LoadingMarksTheTriggerBusy()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Loading, true));

        var trigger = cut.Find("button[aria-haspopup=menu]");
        Assert.Equal("true", trigger.GetAttribute("aria-busy"));
        Assert.NotNull(trigger.QuerySelector(".quasar-button-spinner"));
    }

    [Fact]
    public void MaxHeightBecomesAStyleVariableOnTheMenuOnly()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.MaxHeight, "20rem"));

        Assert.Contains(";--quasar-menu-own-max-height:20rem", cut.Find("[popover]").GetAttribute("style"), StringComparison.Ordinal);
        Assert.DoesNotContain("max-height", cut.Find("button[aria-haspopup=menu]").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("red; color: blue")]
    [InlineData("url(javascript:alert(1))")]
    [InlineData("20rem } body { display: none")]
    [InlineData("20")]
    [InlineData("1.5")]
    public void AMaxHeightThatIsNotALengthIsIgnoredAndLogged(string value)
    {
        using var trace = new QuasarTraceCapture();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.MaxHeight, value));

        Assert.DoesNotContain("--quasar-menu-own-max-height", cut.Find("[popover]").GetAttribute("style"), StringComparison.Ordinal);
        Assert.Contains(trace.Messages, message =>
            message.Contains("QuasarMenu.MaxHeight", StringComparison.Ordinal)
            && message.Contains(value.ReplaceLineEndings(" "), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("40dvh")]
    [InlineData("30svh")]
    [InlineData("50vmin")]
    [InlineData("0")]
    [InlineData("calc(100vh - 8rem)")]
    public void AMaxHeightWithAUnitOrAZeroIsAccepted(string value)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.MaxHeight, value));

        Assert.Contains(";--quasar-menu-own-max-height:" + value, cut.Find("[popover]").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMenuThatWasOpenBeforeTheScriptListenedIsCaughtUp()
    {
        var events = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var observeCall = context.JSInterop.Setup<bool>("quasarUi.menuObserve", call => call.Arguments[1] is not null).SetResult(true);

        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, events.Add))
            .Add(x => x.ChildContent, Items));

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll(".quasar-menu-item")));
        Assert.Equal(Expected1, events);
        Assert.Equal("true", cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task ALazyMenuDrawsItsItemsWhenTheScriptCannotBeReached()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var observeCall = context.JSInterop.Setup<bool>("quasarUi.menuObserve", call => call.Arguments[1] is not null).SetException(new JSException("missing"));

        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.ChildContent, Items));

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll(".quasar-menu-item")));
    }

    [Fact]
    public void AFailedObserveIsNotRetriedOnEveryRender()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var observeCall = context.JSInterop.Setup<bool>("quasarUi.menuObserve", call => call.Arguments[1] is not null).SetException(new JSException("missing"));

        static ComponentParameterCollectionBuilder<QuasarMenu> All(ComponentParameterCollectionBuilder<QuasarMenu> p, string? css) =>
            p.Add(x => x.Label, "Actions")
                .Add(x => x.Lazy, true)
                .Add(x => x.Class, css)
                .Add(x => x.ChildContent, Items);

        using var cut = context.Render<QuasarMenu>(p => All(p, null));
        // Keep Label/Lazy/ChildContent: bUnit replaces the whole parameter set, and without Lazy the component would stop
        // observing for reasons unrelated to the failure-retry rule this test proves.
        cut.Render(p => All(p, "one"));
        cut.Render(p => All(p, "two"));

        Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is not null);
    }

    [Fact]
    public async Task AReopenThatArrivesWhileTheCloseHandlerYieldsKeepsTheItems()
    {
        var gate = new TaskCompletionSource();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, async open =>
            {
                if (!open)
                    await gate.Task.WaitAsync(QuasarTestWait.Gate);
            }))
            .Add(x => x.ChildContent, Items));

        var observer = TheObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnToggled(true));
        var closing = cut.InvokeAsync(async () => await observer.OnToggled(false));
        await cut.InvokeAsync(() => observer.OnToggled(true));
        gate.SetResult();
        await closing;

        Assert.Single(cut.FindAll(".quasar-menu-item"));
    }

    [Fact]
    public async Task AnOpenChangedHandlerThatThrowsIsNotLostInsideTheScriptCall()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Details")
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, _ => throw new InvalidOperationException("handler failed"))));

        var observer = TheObserver(context).Value;
        var error = await Record.ExceptionAsync(() => cut.InvokeAsync(() => observer.OnToggled(true)));

        // The call itself succeeds, so the script gets no failed promise to ignore. The error goes to the renderer's error
        // handling instead, which records it as unhandled.
        Assert.Null(error);
        var unhandled = context.Renderer.UnhandledException;
        Assert.True(unhandled.IsCompleted, "The handler's exception was swallowed.");
        Assert.Equal("handler failed", (await unhandled).Message);
    }

    // One awaited use of the observer's ValueTask; the call itself starts when this method is called.
    private static async Task<bool> ObserveOnceAsync(QuasarOpenObserver observer) => await observer.ObserveAsync();

    [Fact]
    public async Task TheObserverStopsWhenItIsDisposedWhileTheScriptCallIsPending()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var pending = context.JSInterop.Setup<bool>("quasarUi.menuObserve", call => call.Arguments[1] is not null);
        var observer = new QuasarOpenObserver(context.JSInterop.JSRuntime, "popover-id", _ => Task.CompletedTask);

        // The script call stays pending until the test releases it after the disposal, so every await before that is bounded:
        // a call that waited for the pending one fails here instead of hanging the run.
        var first = ObserveOnceAsync(observer);
        var overlapping = await ObserveOnceAsync(observer).WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        Assert.False(overlapping);
        Assert.True(observer.IsObserving);

        await observer.DisposeAsync().AsTask().WaitAsync(QuasarTestWait.Gate);
        pending.SetResult(true);
        var alreadyOpen = await first.WaitAsync(QuasarTestWait.Gate);

        Assert.False(alreadyOpen);

        // The observer is no longer observing: the reference it handed to the script is released, and the script was told
        // to stop. Both are what the browser sees, read without touching the disposed observer.
        var observed = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is not null);
        var handedToScript = Assert.IsType<DotNetObjectReference<QuasarOpenObserver>>(observed.Arguments[1]);
        Assert.Throws<ObjectDisposedException>(() => handedToScript.Value);
        Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is null);
    }

    [Fact]
    public async Task APopoverReportsAndOpensLikeAMenu()
    {
        var events = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var openCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", call => call.Arguments[1] is true).SetResult(true);
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Details")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, events.Add)));

        Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.setPopoverOpen" && Equals(call.Arguments[1], true));

        var observer = TheObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnToggled(true));
        Assert.Empty(events);

        await cut.InvokeAsync(() => observer.OnToggled(false));
        Assert.Equal(Expected3, events);
        Assert.Equal("false", cut.Find("button[aria-haspopup=dialog]").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void APopoverNobodyObservesMakesNoScriptCalls()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPopover>(p => p.Add(x => x.Label, "Details"));

        Assert.Empty(context.JSInterop.Invocations);
    }

    [Fact]
    public async Task AnOpenTheBrowserRefusedIsReportedBackAsClosed()
    {
        var events = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var openCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", _ => true).SetResult(false);
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, events.Add)));

        await cut.WaitForAssertionAsync(() => Assert.Equal(Expected3, events));
        Assert.Equal("false", cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task AStyleOnTheTriggerJoinsTheAnchorInsteadOfReplacingIt()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .AddUnmatched("style", "margin:0")
            .AddUnmatched("data-test", "x"));

        var button = cut.Find("button[aria-haspopup=menu]");
        var style = button.GetAttribute("style");
        Assert.Contains("anchor-name:--quasar-menu-", style, StringComparison.Ordinal);
        Assert.Contains("margin:0", style, StringComparison.Ordinal);
        Assert.Equal("x", button.GetAttribute("data-test"));
    }

    [Fact]
    public async Task AButtonStyleTriggerNamedByItsTextStillGivesTheLabelAsItsDescription()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions for Row 3")
            .Add(x => x.Text, "Actions"));

        var button = cut.Find("button[aria-haspopup=menu]");
        Assert.Null(button.GetAttribute("aria-label"));
        var describedBy = button.GetAttribute("aria-describedby");
        Assert.False(string.IsNullOrEmpty(describedBy));
        Assert.Equal("Actions for Row 3", cut.Find("#" + describedBy).TextContent.Trim());
    }

    [Fact]
    public async Task ALoadThatFailsAfterANewerOneStartedDoesNotClearTheNewerOnesBusyState()
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var calls = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, async _ => await (Interlocked.Increment(ref calls) == 1 ? first.Task : second.Task).WaitAsync(QuasarTestWait.Gate, CancellationToken.None))
            .Add(x => x.ChildContent, Items));

        var observer = TheObserver(context).Value;
        var opening = cut.InvokeAsync(async () => await observer.OnToggled(true));
        await cut.WaitForAssertionAsync(() => Assert.Equal(1, calls));
        await cut.InvokeAsync(() => observer.OnToggled(false));
        var reopening = cut.InvokeAsync(async () => await observer.OnToggled(true));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, calls));

        first.SetException(new InvalidOperationException("older load failed"));
        await opening;

        // The replaced load has nothing to report: the newer one is still running and keeps its busy state.
        Assert.False(context.Renderer.UnhandledException.IsCompleted, "The replaced load was reported as an error.");
        Assert.Equal("true", cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-busy"));

        second.SetResult();
        await reopening;
        Assert.Single(cut.FindAll(".quasar-menu-item"));
    }
}
