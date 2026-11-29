using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Regression tests for the kit navigation, layout and dialog findings of review round C1 (part-C1-code.md,
/// part-C2-code.md, part-SB-security.md and part-E2a-code.md F1), fixed by agent FXC.
/// </summary>
public sealed class QuasarC1FixNavigationTests
{
    private const string FocusCall = "Blazor._internal.domWrapper.focus";

    private static readonly string[] GreekLetters = ["Alpha", "Beta", "Gamma"];

    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static int FocusCalls(BunitContext context) =>
        context.JSInterop.Invocations.Count(call => call.Identifier == FocusCall);

    private static QuasarTabItem Tab(string id) => new(id, id.ToUpperInvariant(), b => b.AddContent(0, id + " content"));

    // ---- C1 finding 1: a disclosure nested in an accordion member ----

    private sealed class NestedAccordionHost : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarAccordion>(0);
            builder.AddComponentParameter(1, nameof(QuasarAccordion.ChildContent), (RenderFragment)(outer =>
            {
                outer.OpenComponent<QuasarDisclosure>(0);
                outer.AddComponentParameter(1, nameof(QuasarDisclosure.Summary), "A");
                outer.AddComponentParameter(2, nameof(QuasarDisclosure.Class), "outer-a");
                outer.AddComponentParameter(3, nameof(QuasarDisclosure.ChildContent), (RenderFragment)(inner =>
                {
                    inner.OpenComponent<QuasarDisclosure>(0);
                    inner.AddComponentParameter(1, nameof(QuasarDisclosure.Summary), "A1");
                    inner.AddComponentParameter(2, nameof(QuasarDisclosure.Class), "inner-a1");
                    inner.AddComponentParameter(3, nameof(QuasarDisclosure.ChildContent), (RenderFragment)(b => b.AddContent(0, "inner body")));
                    inner.CloseComponent();

                    // A nested accordion inside a member is still an accordion of its own.
                    inner.OpenComponent<QuasarAccordion>(4);
                    inner.AddComponentParameter(5, nameof(QuasarAccordion.ChildContent), (RenderFragment)(group =>
                    {
                        group.OpenComponent<QuasarDisclosure>(0);
                        group.AddComponentParameter(1, nameof(QuasarDisclosure.Summary), "X");
                        group.AddComponentParameter(2, nameof(QuasarDisclosure.Class), "nested-x");
                        group.CloseComponent();
                        group.OpenComponent<QuasarDisclosure>(3);
                        group.AddComponentParameter(4, nameof(QuasarDisclosure.Summary), "Y");
                        group.AddComponentParameter(5, nameof(QuasarDisclosure.Class), "nested-y");
                        group.CloseComponent();
                    }));
                    inner.CloseComponent();
                }));
                outer.CloseComponent();

                outer.OpenComponent<QuasarDisclosure>(4);
                outer.AddComponentParameter(5, nameof(QuasarDisclosure.Summary), "B");
                outer.AddComponentParameter(6, nameof(QuasarDisclosure.Class), "outer-b");
                outer.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }

    [Fact]
    public void OpeningADisclosureInsideAnAccordionMemberKeepsItsParentOpen()
    {
        using var context = Loose();
        using var cut = context.Render<NestedAccordionHost>();

        cut.Find("details.outer-a > summary").Click();
        cut.Find("details.inner-a1 > summary").Click();

        Assert.True(cut.Find("details.outer-a").HasAttribute("open"));
        Assert.True(cut.Find("details.inner-a1").HasAttribute("open"));

        // The top-level members still close each other.
        cut.Find("details.outer-b > summary").Click();
        Assert.False(cut.Find("details.outer-a").HasAttribute("open"));
        Assert.True(cut.Find("details.outer-b").HasAttribute("open"));
    }

    [Fact]
    public void AnAccordionNestedInsideAMemberStillClosesItsOwnMembers()
    {
        using var context = Loose();
        using var cut = context.Render<NestedAccordionHost>();

        cut.Find("details.outer-a > summary").Click();
        cut.Find("details.nested-x > summary").Click();
        cut.Find("details.nested-y > summary").Click();

        Assert.False(cut.Find("details.nested-x").HasAttribute("open"));
        Assert.True(cut.Find("details.nested-y").HasAttribute("open"));
        Assert.True(cut.Find("details.outer-a").HasAttribute("open"));
    }

    // ---- C1 findings 3 and 6: autoplay after Play while focus is inside a slide ----

    private static readonly string[] Slides = ["one", "two", "three"];

    private static IRenderedComponent<QuasarCarousel<string>> Carousel(BunitContext context) =>
        context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Items, Slides)
            .Add(x => x.Label, "Slides")
            .Add(x => x.AutoPlayMilliseconds, 2000)
            .Add(x => x.ItemTemplate, item => b =>
            {
                b.OpenElement(0, "a");
                b.AddAttribute(1, "href", "/x");
                b.AddAttribute(2, "class", "slide-link");
                b.AddContent(3, item);
                b.CloseElement();
            }));

    // Waits, with a generous limit, until a condition holds. Used for the autoplay loop, which runs on its own task. The wait is
    // bUnit's, polled on its own schedule; the test's own time is the fake clock.
    private static Task WaitUntilAsync(IRenderedComponent<QuasarCarousel<string>> cut, Func<bool> condition) =>
        cut.WaitForAssertionAsync(() => Assert.True(condition(), "The condition did not hold within the wait limit."), QuasarTestWait.Gate);

    [Fact]
    public async Task AfterPlayTheCarouselDoesNotMoveWhileFocusIsInsideASlide()
    {
        var time = new QuasarCountingClock();
        await using var context = Loose();
        context.Services.AddSingleton<TimeProvider>(time);
        using var cut = Carousel(context);
        string Visible() => cut.Find(".slide-link").TextContent;

        // One autoplay step: the clock passes the interval, and the loop has finished the step once it waits again.
        async Task StepAsync()
        {
            var timers = time.Timers;
            time.Advance(TimeSpan.FromMilliseconds(2100));
            await WaitUntilAsync(cut, () => time.Timers > timers);
            await QuasarFieldClock.SettleAsync(cut);
        }

        await WaitUntilAsync(cut, () => time.Timers > 0);

        // Pause, then Play.
        await cut.Find(".quasar-carousel-controls button").ClickAsync();
        await cut.Find(".quasar-carousel-controls button").ClickAsync();

        // Focus moves into the link of the visible slide. In the browser the focusin event bubbles through the viewport to the
        // carousel; both handlers are given the event here, so the test does not depend on how far the test renderer bubbles.
        await cut.Find(".slide-link").FocusInAsync();
        await cut.Find("section.quasar-carousel").FocusInAsync();
        await StepAsync();
        await StepAsync();
        Assert.Equal("one", Visible());

        // Focus goes back to the Play button: the user's Play choice holds again and the slides move.
        await cut.Find(".slide-link").FocusOutAsync();
        await cut.Find("section.quasar-carousel").FocusOutAsync();
        await cut.Find("section.quasar-carousel").FocusInAsync();
        await StepAsync();
        Assert.Equal("two", Visible());
    }

    // ---- C1 finding 5: the hidden-levels expander after the trail changes ----

    // The key the breadcrumbs give the expander's details element: a new key makes Blazor draw a new element, which starts
    // closed. The browser's open state is not in the render tree, so the key is what decides whether it survives.
    private static object? ExpanderKey(QuasarBreadcrumbs breadcrumbs)
    {
        using var builder = new RenderTreeBuilder();
        typeof(ComponentBase).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(breadcrumbs, [builder]);
        var frames = builder.GetFrames();
        for (var index = 0; index < frames.Count; index++)
        {
            var frame = frames.Array[index];
            if (frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "details")
                return frame.ElementKey;
        }

        return null;
    }

    private static QuasarBreadcrumbItem[] Trail(params string[] names) =>
        [.. names.Select((name, index) => new QuasarBreadcrumbItem(name, index == names.Length - 1 ? null : "/" + name))];

    [Fact]
    public void TheHiddenLevelsExpanderIsDrawnAgainClosedWhenTheTrailChanges()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarBreadcrumbs>(p => p
            .Add(x => x.Trail, Trail("root", "a", "b", "c", "d"))
            .Add(x => x.MaxItems, 3));

        var first = ExpanderKey(cut.Instance);
        Assert.NotNull(first);

        // The parent draws again with an equal trail in a new list: the expander is kept, so an open one stays open.
        cut.Render(p => p.Add(x => x.Trail, Trail("root", "a", "b", "c", "d")));
        Assert.Equal(first, ExpanderKey(cut.Instance));

        // The user picked a hidden level and the same page shows the new trail: the expander is a new, closed element.
        cut.Render(p => p.Add(x => x.Trail, Trail("root", "a", "b", "c", "e", "f")));
        var second = ExpanderKey(cut.Instance);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
    }

    // ---- C2 F1: an ActiveTab that cannot be applied yet, and the fallback the page is not told about ----

    [Fact]
    public void AnActiveTabGivenBeforeTheTabsLoadIsShownWhenTheyArrive()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, Array.Empty<QuasarTabItem>())
            .Add(x => x.ActiveTab, "logs"));

        cut.Render(p => p
            .Add(x => x.Tabs, new[] { Tab("general"), Tab("logs") })
            .Add(x => x.ActiveTab, "logs"));

        var tabs = cut.FindAll("[role=tab]");
        Assert.Equal("true", tabs[1].GetAttribute("aria-selected"));
        Assert.Contains("logs content", cut.Find("[role=tabpanel]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownActiveTabStillShowsTheFirstTabAndDoesNotTellThePage()
    {
        using var context = Loose();
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, new[] { Tab("a"), Tab("b") })
            .Add(x => x.ActiveTab, "missing")
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));
        Assert.Empty(changes);
    }

    // A page that binds the active tab, removes a tab when it is closed and can open it again.
    private sealed class ClosableTabsHost : ComponentBase
    {
        private static readonly QuasarTabItem A = Tab("a");
        private static readonly QuasarTabItem B = Tab("b");
        private static readonly QuasarTabItem C = Tab("c");
        private readonly List<QuasarTabItem> _list = [A, B, C];

        public string? Active { get; private set; } = "c";

        public Task CloseAsync(string id) => InvokeAsync(() =>
        {
            _list.RemoveAll(tab => tab.Id == id);
            StateHasChanged();
        });

        public Task ReopenAsync() => InvokeAsync(() =>
        {
            _list.Add(C);
            Active = "c";
            StateHasChanged();
        });

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarTabs>(0);
            builder.AddComponentParameter(1, nameof(QuasarTabs.Tabs), _list.ToArray());
            builder.AddComponentParameter(2, nameof(QuasarTabs.ActiveTab), Active);
            builder.AddComponentParameter(3, nameof(QuasarTabs.ActiveTabChanged),
                EventCallback.Factory.Create<string?>(this, id => Active = id));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task ABoundPageHearsOfTheFallbackAndCanOpenTheClosedTabAgain()
    {
        await using var context = Loose();
        using var cut = context.Render<ClosableTabsHost>();
        Assert.Equal("true", cut.FindAll("[role=tab]")[2].GetAttribute("aria-selected"));

        await cut.Instance.CloseAsync("c");
        await cut.WaitForAssertionAsync(() => Assert.Equal("a", cut.Instance.Active));
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));

        await cut.Instance.ReopenAsync();
        var tabs = cut.FindAll("[role=tab]");
        Assert.Equal(3, tabs.Count);
        Assert.Equal("true", tabs[2].GetAttribute("aria-selected"));
        Assert.Contains("c content", cut.Find("[role=tabpanel]").TextContent, StringComparison.Ordinal);
    }

    // ---- C2 F2: focus after a close waits for the tab to go ----

    // OnClose asks first (the docs' pattern) and removes the tab only when the answer is yes.
    private sealed class AskingCloseHost : ComponentBase
    {
        private readonly List<QuasarTabItem> _list = [Tab("a"), Tab("b"), Tab("c")];

        private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Answer(bool yes) => _answer.SetResult(yes);

        private async Task CloseAsync(string id)
        {
            if (await _answer.Task.WaitAsync(QuasarTestWait.Gate, TimeProvider.System))
                _list.RemoveAll(tab => tab.Id == id);
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarTabs>(0);
            builder.AddComponentParameter(1, nameof(QuasarTabs.Tabs), _list.ToArray());
            builder.AddComponentParameter(2, nameof(QuasarTabs.ActiveTab), "a");
            builder.AddComponentParameter(3, nameof(QuasarTabs.OnClose), EventCallback.Factory.Create<string>(this, CloseAsync));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task FocusAfterAnAskingCloseWaitsUntilTheTabIsGone()
    {
        await using var context = Loose();
        using var cut = context.Render<AskingCloseHost>();

        await cut.FindAll("[role=tab]")[2].FocusAsync();
        var press = cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Delete" });

        // While the question is open nothing is focused.
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal(0, FocusCalls(context));

        // The answer comes, the tab goes, and focus moves to the tab that is last now.
        cut.Instance.Answer(true);
        await press;
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("[role=tab]").Count));
        await cut.WaitForAssertionAsync(() => Assert.Equal(1, FocusCalls(context)));
    }

    [Fact]
    public async Task ACloseTheUserTurnsDownMovesNoFocusThenOrLater()
    {
        await using var context = Loose();
        using var cut = context.Render<AskingCloseHost>();

        await cut.FindAll("[role=tab]")[1].FocusAsync();
        var press = cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Delete" });
        cut.Instance.Answer(false);
        await press;
        Assert.Equal(3, cut.FindAll("[role=tab]").Count);

        // A later render must not use up the forgotten close.
        cut.Render();
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal(0, FocusCalls(context));
    }

    // ---- C2 F3 / SB-S2: the list box filter waits on the app's clock ----

    [Fact]
    public async Task TheListboxFilterWaitsOnTheAppsClock()
    {
        var time = new QuasarCountingClock();
        await using var context = Loose();
        context.Services.AddSingleton<TimeProvider>(time);
        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Items, GreekLetters)
            .Add(x => x.Label, "List")
            .Add(x => x.Filterable, true));

        // The handler waits on the fake clock, so its task is kept and awaited only after the clock moved.
        var timersBefore = time.Timers;
        var typing = cut.Find("input[type=search]").InputAsync(new ChangeEventArgs { Value = "zz" });
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal(timersBefore + 1, time.Timers);
        Assert.Equal(3, cut.FindAll("[role=option]").Count);

        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("[role=option]")));
    }

    // ---- C2 F4: an ActiveIndex below -1 ----

    [Fact]
    public void AStepperWithAnIndexBelowMinusOneRendersAndNextGoesToTheFirstStep()
    {
        using var context = Loose();
        var moves = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, new[] { new QuasarStepItem("One"), new QuasarStepItem("Two") })
            .Add(x => x.ActiveIndex, -2)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, moves.Add)));

        cut.FindAll(".quasar-step-actions button")[1].Click();
        Assert.Equal([0], moves);
    }

    // ---- E2a F1 (product side): the menu item's own click guard ----

    [Fact]
    public async Task AMenuItemsOwnHandlerRaisesNothingWhileDisabledOrInADisabledSubmenu()
    {
        await using var context = Loose();
        var clicks = 0;
        var onClick = EventCallback.Factory.Create(this, () => clicks++);

        using var disabled = context.Render<QuasarMenuItem>(p => p
            .Add(x => x.Disabled, true)
            .Add(x => x.OnClick, onClick));
        await disabled.InvokeAsync(() => disabled.Instance.ClickWhenAllowedAsync());

        using var inSubmenu = context.Render<CascadingValue<bool>>(p => p
            .Add(x => x.Name, QuasarSubmenu.DisabledCascadeName)
            .Add(x => x.Value, true)
            .Add(x => x.ChildContent, (RenderFragment)(b =>
            {
                b.OpenComponent<QuasarMenuItem>(0);
                b.AddComponentParameter(1, nameof(QuasarMenuItem.OnClick), onClick);
                b.CloseComponent();
            })));
        var item = inSubmenu.FindComponent<QuasarMenuItem>();
        await item.InvokeAsync(() => item.Instance.ClickWhenAllowedAsync());

        Assert.Equal(0, clicks);

        // The same call on an enabled item does raise the click, so the calls above reached the guard.
        using var enabled = context.Render<QuasarMenuItem>(p => p.Add(x => x.OnClick, onClick));
        await enabled.InvokeAsync(() => enabled.Instance.ClickWhenAllowedAsync());
        Assert.Equal(1, clicks);
    }

    // ---- C2 F5 and F6: the tree view ----

    public readonly record struct StructNode(string Id, StructNode[]? Kids);

    public sealed record ClassNode(string Id, ClassNode[]? Kids);

    [Fact]
    public void AValueTypeTreeKeepsATabStopWhenTheSelectedItemIsHidden()
    {
        using var context = Loose();
        StructNode[] roots = [new("root", [new("child", null)]), new("other", null)];
        using var cut = context.Render<QuasarTreeView<StructNode>>(p => p
            .Add(x => x.Items, roots)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Label, "Tree")
            .Add(x => x.SelectedKey, "child"));

        var stops = cut.FindAll("li[tabindex='0']");
        Assert.Single(stops);
        Assert.Contains("root", stops[0].TextContent, StringComparison.Ordinal);
    }

    private sealed class CountingItem : ComponentBase
    {
        public static int Created;

        [Parameter] public string? Text { get; set; }

        protected override void OnInitialized() => Interlocked.Increment(ref Created);

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, Text);
    }

    [Fact]
    public void TurningTreeCheckboxesOnAndOffKeepsTheItemTemplates()
    {
        using var context = Loose();
        ClassNode[] roots = [new("one-c1fix", null), new("two-c1fix", null)];
        RenderFragment<ClassNode> template = node => b =>
        {
            b.OpenComponent<CountingItem>(0);
            b.AddComponentParameter(1, nameof(CountingItem.Text), node.Id);
            b.CloseComponent();
        };

        using var cut = context.Render<QuasarTreeView<ClassNode>>(p => p
            .Add(x => x.Items, roots)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Label, "Tree")
            .Add(x => x.ItemTemplate, template));
        var first = CountingItem.Created;

        cut.Render(p => p.Add(x => x.ShowCheckboxes, true));
        Assert.Equal(2, cut.FindAll("input.quasar-tree-check").Count);
        cut.Render(p => p.Add(x => x.ShowCheckboxes, false));

        Assert.Equal(first, CountingItem.Created);
    }
}
