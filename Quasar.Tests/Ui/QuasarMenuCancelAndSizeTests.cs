using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The cancellable <see cref="QuasarMenu.OnOpening"/>, sizes that are logged instead of thrown, the menu's fit to the free
/// space, and the click-to-show tooltip's single tab stop.
/// </summary>
public sealed class QuasarMenuCancelAndSizeTests
{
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

    private static string RepositoryFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return Path.Combine([directory.FullName, .. parts]);
    }

    private sealed class SlowLoad
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<CancellationToken> Tokens { get; } = [];

        public void Release() => _release.TrySetResult();

        // Waits for the release and ignores the token, like a handler written before the token existed.
        public Task RunAsync(CancellationToken token)
        {
            Tokens.Add(token);
            return _release.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ClosingTheMenuCancelsTheRunningLoad()
    {
        var load = new SlowLoad();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, load.RunAsync)
            .Add(x => x.ChildContent, Items));

        var observer = TheObserver(context).Value;
        var opening = cut.InvokeAsync(async () => await observer.OnToggled(true));
        await cut.WaitForAssertionAsync(() => Assert.Single(load.Tokens));
        Assert.False(load.Tokens[0].IsCancellationRequested);

        await cut.InvokeAsync(() => observer.OnToggled(false));

        Assert.True(load.Tokens[0].IsCancellationRequested);
        load.Release();
        await opening;
        Assert.Empty(cut.FindAll(".quasar-menu-item"));
    }

    [Fact]
    public async Task OpeningAgainCancelsTheEarlierLoadAndShowsOnlyTheNewOne()
    {
        var load = new SlowLoad();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, load.RunAsync)
            .Add(x => x.ChildContent, Items));

        var observer = TheObserver(context).Value;
        var first = cut.InvokeAsync(async () => await observer.OnToggled(true));
        await cut.WaitForAssertionAsync(() => Assert.Single(load.Tokens));
        await cut.InvokeAsync(() => observer.OnToggled(false));
        var second = cut.InvokeAsync(async () => await observer.OnToggled(true));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, load.Tokens.Count));

        Assert.True(load.Tokens[0].IsCancellationRequested);
        Assert.False(load.Tokens[1].IsCancellationRequested);

        load.Release();
        await first;
        await second;
        Assert.Single(cut.FindAll(".quasar-menu-item"));
    }

    [Fact]
    public async Task RemovingTheMenuCancelsTheRunningLoad()
    {
        var load = new SlowLoad();

        // Disposed in the test as the step under test; the using also disposes it when an earlier line fails.
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, load.RunAsync)
            .Add(x => x.ChildContent, Items));

        var opening = cut.InvokeAsync(async () => await TheObserver(context).Value.OnToggled(true));
        await cut.WaitForAssertionAsync(() => Assert.Single(load.Tokens));

        await context.DisposeAsync();

        Assert.True(load.Tokens[0].IsCancellationRequested);
        load.Release();
        await opening.WaitAsync(QuasarTestWait.Gate);
    }

    [Fact]
    public async Task AHandlerThatStopsOnTheTokenIsNotReportedAsAnError()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, async token =>
            {
                started.TrySetResult();

                // A load that never ends by itself and stops on the token, as a cancelled request does. No timer or clock.
                await new TaskCompletionSource().Task.WaitAsync(token);
            })
            .Add(x => x.ChildContent, Items));

        var observer = TheObserver(context).Value;
        var opening = cut.InvokeAsync(async () => await observer.OnToggled(true));
        await started.Task.WaitAsync(QuasarTestWait.Gate);
        await cut.InvokeAsync(() => observer.OnToggled(false)).WaitAsync(QuasarTestWait.Gate);

        // The cancelled wait throws inside the handler; the closed menu has nothing to report, so nothing reaches the
        // renderer's error handling either.
        await opening.WaitAsync(QuasarTestWait.Gate);
        Assert.Empty(cut.FindAll(".quasar-menu-item"));
        Assert.Empty(cut.FindAll(".quasar-menu-status"));
        Assert.False(context.Renderer.UnhandledException.IsCompleted, "The cancelled load was reported as an error.");
    }

    [Fact]
    public void ABadMaxHeightIsLoggedOnceUntilItChanges()
    {
        const string bad = "tall-b2-once";
        using var trace = new QuasarTraceCapture();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.MaxHeight, bad));

        cut.Render(p => p.Add(x => x.Label, "Actions again").Add(x => x.MaxHeight, bad));

        Assert.Single(trace.Messages, message => message.Contains(bad, StringComparison.Ordinal));

        // A different bad value is a new mistake and is logged too.
        const string other = "tall-b2-changed";
        cut.Render(p => p.Add(x => x.MaxHeight, other));
        Assert.Single(trace.Messages, message => message.Contains(other, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("wide-b2-skeleton", null)]
    [InlineData(null, "high-b2-skeleton")]
    public void ASkeletonSizeThatIsNotALengthIsIgnoredAndLogged(string? width, string? height)
    {
        using var trace = new QuasarTraceCapture();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p
            .Add(x => x.Width, width)
            .Add(x => x.Height, height));

        Assert.Null(cut.Find(".quasar-skeleton").GetAttribute("style"));
        var bad = width ?? height!;
        var parameter = width is null ? "QuasarSkeleton.Height" : "QuasarSkeleton.Width";
        Assert.Single(trace.Messages, message =>
            message.Contains(bad, StringComparison.Ordinal) && message.Contains(parameter, StringComparison.Ordinal));
    }

    private sealed record Row(string Name);

    [Fact]
    public void ATableHeightThatIsNotALengthIsIgnoredAndLoggedOnce()
    {
        const string bad = "huge-b2-table";
        using var trace = new QuasarTraceCapture();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, new[] { new Row("a") })
            .Add(x => x.Height, bad));

        cut.Render(p => p.Add(x => x.Items, new[] { new Row("a"), new Row("b") }).Add(x => x.Height, bad));

        Assert.DoesNotContain("height:", cut.Find(".quasar-table-viewport").GetAttribute("style") ?? string.Empty, StringComparison.Ordinal);
        Assert.Single(trace.Messages, message =>
            message.Contains(bad, StringComparison.Ordinal) && message.Contains("QuasarTable.Height", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheMenuCapLeavesRoomForTheFitThatTheScriptMeasures()
    {
        var css = QuasarSourceText.Code(await File.ReadAllTextAsync(RepositoryFile("Quasar", "wwwroot", "quasar-ui.css")));
        var script = QuasarSourceText.Code(await File.ReadAllTextAsync(RepositoryFile("Quasar", "wwwroot", "quasar-ui.js")));

        Assert.Contains("max-height: min(var(--quasar-menu-own-max-height, var(--quasar-menu-max-height, 360px)), 60vh, var(--quasar-menu-fit-height, 100vh));", css, StringComparison.Ordinal);
        Assert.Contains("addEventListener('beforetoggle'", script, StringComparison.Ordinal);
        Assert.Contains("'--quasar-menu-fit-height'", script, StringComparison.Ordinal);
        Assert.Contains("document.documentElement.clientHeight", script, StringComparison.Ordinal);
    }

    [Fact]
    public void AClickTooltipWrapperIsAButtonThatReportsItsState()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.ShowOnClick, true)
            .AddChildContent("i"));

        var tip = cut.Find(".quasar-tip");
        Assert.Equal("0", tip.GetAttribute("tabindex"));
        Assert.Equal("button", tip.GetAttribute("role"));
        Assert.Equal("false", tip.GetAttribute("aria-expanded"));
    }

    [Fact]
    public void APinnedClickTooltipReportsItselfExpanded()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.ShowOnClick, true)
            .Add(x => x.Visible, true)
            .AddChildContent("i"));

        Assert.Equal("true", cut.Find(".quasar-tip").GetAttribute("aria-expanded"));
    }

    [Theory]
    [InlineData(false, "Hint")]
    [InlineData(true, "")]
    public void AHoverTooltipOrOneWithoutTextIsNotAButton(bool showOnClick, string text)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, text)
            .Add(x => x.ShowOnClick, showOnClick)
            .AddChildContent("i"));

        var tip = cut.Find(".quasar-tip");
        Assert.Null(tip.GetAttribute("tabindex"));
        Assert.Null(tip.GetAttribute("role"));
        Assert.Null(tip.GetAttribute("aria-expanded"));
    }

    [Fact]
    // The script itself runs only in a browser (the harness checks the behaviour); this pins the contract it must keep:
    // only a control that can really take focus takes the tab stop, and the wrapper becomes the button again otherwise.
    public async Task TheScriptHandsTheTabStopOnlyToAChildThatCanTakeFocus()
    {
        var script = QuasarSourceText.Code(await File.ReadAllTextAsync(RepositoryFile("Quasar", "wwwroot", "quasar-ui.js")));

        // The tooltip's own list of elements that can take focus. A part of it alone (such as "button:not(:disabled)") also
        // appears in the menu, drawer and other selectors, so the start of the whole list is pinned.
        Assert.Contains(
            "const focusable = 'a[href], button:not(:disabled), input:not([type=\"hidden\"]):not(:disabled), select:not(:disabled), '",
            script,
            StringComparison.Ordinal);
        Assert.Contains("checkVisibility", script, StringComparison.Ordinal);
        Assert.Contains("removeAttr(tip, 'tabindex');", script, StringComparison.Ordinal);
        Assert.Contains("setAttr(tip, 'role', 'button');", script, StringComparison.Ordinal);
    }
}
