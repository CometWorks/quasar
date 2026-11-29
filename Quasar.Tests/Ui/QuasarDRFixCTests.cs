using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Quasar.Ui;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Fixes of the deep review (second pass), part C: the kit's navigation, layout and dialog contracts.</summary>
public sealed class QuasarDRFixCTests
{
    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    // The extra attributes the controls must refuse to take over: the control's own value always wins.
    private static IRenderedComponent<TComponent> RenderWith<TComponent>(
        BunitContext context,
        Action<ComponentParameterCollectionBuilder<TComponent>> parameters)
        where TComponent : IComponent => context.Render<TComponent>(parameters);

    // ----- C-F1 and F4: extra attributes on QuasarDivider, QuasarMenuItem and QuasarSubmenu -----

    [Fact]
    public void ADividerDrawsExtraAttributesAndKeepsItsOwnRole()
    {
        using var context = Context();

        using var line = RenderWith<QuasarDivider>(context, p => p.AddUnmatched("data-testid", "rule").AddUnmatched("id", "d1"));
        var rule = line.Find("hr");
        Assert.Equal("rule", rule.GetAttribute("data-testid"));
        Assert.Equal("d1", rule.Id);

        using var vertical = RenderWith<QuasarDivider>(context, p => p
            .Add(x => x.Vertical, true)
            .AddUnmatched("data-testid", "v")
            .AddUnmatched("role", "presentation")
            .AddUnmatched("aria-orientation", "horizontal"));
        var span = vertical.Find("span.quasar-divider");
        Assert.Equal("v", span.GetAttribute("data-testid"));
        Assert.Equal("separator", span.GetAttribute("role"));
        Assert.Equal("vertical", span.GetAttribute("aria-orientation"));
    }

    [Fact]
    public void AMenuItemAndASubmenuDrawExtraAttributesAndKeepTheirOwn()
    {
        using var context = Context();
        RenderFragment content = builder =>
        {
            builder.OpenComponent<QuasarMenuItem>(0);
            builder.AddAttribute(1, "data-testid", "item");
            builder.AddAttribute(2, "role", "button");
            builder.AddAttribute(3, "tabindex", "5");
            builder.AddAttribute(4, "aria-describedby", "hint");
            builder.AddAttribute(5, nameof(QuasarMenuItem.ChildContent), Text("Open"));
            builder.CloseComponent();

            builder.OpenComponent<QuasarSubmenu>(10);
            builder.AddAttribute(11, nameof(QuasarSubmenu.Label), "More");
            builder.AddAttribute(12, "data-testid", "sub");
            builder.AddAttribute(13, "aria-haspopup", "dialog");
            builder.AddAttribute(14, "style", "color:red");
            builder.AddAttribute(15, nameof(QuasarSubmenu.ChildContent), Text("Inner"));
            builder.CloseComponent();
        };

        using var cut = RenderWith<QuasarMenu>(context, p => p.Add(x => x.Label, "Actions").Add(x => x.ChildContent, content));

        var item = cut.Find("[data-testid=item]");
        Assert.Equal("menuitem", item.GetAttribute("role"));
        Assert.Equal("-1", item.GetAttribute("tabindex"));
        Assert.Equal("hint", item.GetAttribute("aria-describedby"));
        Assert.NotNull(item.GetAttribute("popovertarget"));

        var trigger = cut.Find("[data-testid=sub]");
        Assert.Equal("menu", trigger.GetAttribute("aria-haspopup"));
        var style = trigger.GetAttribute("style");
        Assert.NotNull(style);
        Assert.Contains("anchor-name:--quasar-submenu-", style, StringComparison.Ordinal);
        Assert.Contains("color:red", style, StringComparison.Ordinal);
    }

    // ----- C-F2: the control's own attributes win over an extra with the same name -----

    [Fact]
    public void TheDrawerToggleKeepsItsOwnWiringAgainstExtraAttributes()
    {
        using var context = Context();
        using var cut = RenderWith<QuasarDrawerToggle>(context, p => p
            .Add(x => x.For, "nav")
            .AddUnmatched("aria-controls", "evil")
            .AddUnmatched("data-quasar-drawer-toggle", "evil")
            .AddUnmatched("aria-expanded", "true"));

        var button = cut.Find("button");
        Assert.Equal("nav", button.GetAttribute("aria-controls"));
        Assert.Equal("nav", button.GetAttribute("data-quasar-drawer-toggle"));
        Assert.Equal("false", button.GetAttribute("aria-expanded"));
    }

    [Fact]
    public void LayoutControlsKeepTheirOwnAttributesAgainstExtraAttributes()
    {
        using var context = Context();

        using var drawer = RenderWith<QuasarDrawer>(context, p => p
            .Add(x => x.Id, "nav")
            .Add(x => x.Label, "Main")
            .AddUnmatched("data-side", "evil")
            .AddUnmatched("data-quasar-drawer", "evil")
            .AddUnmatched("tabindex", "3")
            .AddUnmatched("aria-label", "evil"));
        var aside = drawer.Find("aside");
        Assert.Equal("start", aside.GetAttribute("data-side"));
        Assert.Equal("-1", aside.GetAttribute("tabindex"));
        Assert.Equal("Main", aside.GetAttribute("aria-label"));
        Assert.NotEqual("evil", aside.GetAttribute("data-quasar-drawer"));

        using var card = RenderWith<QuasarCard>(context, p => p
            .Add(x => x.Title, "Hosts")
            .AddUnmatched("aria-labelledby", "evil"));
        var section = card.Find("section");
        Assert.NotEqual("evil", section.GetAttribute("aria-labelledby"));
        Assert.Equal(section.GetAttribute("aria-labelledby"), card.Find(".quasar-card-title").Id);
    }

    [Fact]
    public void NavigationControlsKeepTheirOwnAttributesAgainstExtraAttributes()
    {
        using var context = Context();

        using var contextMenu = RenderWith<QuasarContextMenu>(context, p => p
            .Add(x => x.Label, "Row")
            .Add(x => x.ChildContent, Text("area"))
            .AddUnmatched("data-quasar-context", "evil"));
        var region = contextMenu.Find(".quasar-context-region");
        Assert.Equal(contextMenu.Find("[role=menu]").Id, region.GetAttribute("data-quasar-context"));

        using var disclosure = RenderWith<QuasarDisclosure>(context, p => p
            .Add(x => x.Summary, "More")
            .AddUnmatched("data-quasar-open", "evil"));
        Assert.Equal("false", disclosure.Find("details").GetAttribute("data-quasar-open"));

        using var carousel = RenderWith<QuasarCarousel<string>>(context, p => p
            .Add(x => x.Label, "Slides")
            .Add(x => x.Items, new[] { "a", "b" })
            .AddUnmatched("role", "evil")
            .AddUnmatched("aria-roledescription", "evil"));
        var section = carousel.Find("section.quasar-carousel");
        Assert.Equal("region", section.GetAttribute("role"));
        Assert.Equal("carousel", section.GetAttribute("aria-roledescription"));

        using var menu = RenderWith<QuasarMenu>(context, p => p
            .Add(x => x.Label, "Actions")
            .AddUnmatched("aria-haspopup", "evil")
            .AddUnmatched("aria-controls", "evil"));
        var trigger = menu.Find("button.quasar-menu-trigger");
        Assert.Equal("menu", trigger.GetAttribute("aria-haspopup"));
        Assert.Equal(menu.Find("[role=menu]").Id, trigger.GetAttribute("aria-controls"));

        using var popover = RenderWith<QuasarPopover>(context, p => p
            .Add(x => x.Label, "Details")
            .AddUnmatched("aria-haspopup", "evil")
            .AddUnmatched("aria-controls", "evil"));
        var popoverTrigger = popover.Find("button.quasar-popover-trigger");
        Assert.Equal("dialog", popoverTrigger.GetAttribute("aria-haspopup"));
        Assert.Equal(popover.Find("[role=dialog]").Id, popoverTrigger.GetAttribute("aria-controls"));
    }

    [Fact]
    public void AListItemKeepsItsOwnAttributesAndNamesASelectedButtonWithTrue()
    {
        using var context = Context();

        using var link = RenderWith<QuasarListItem>(context, p => p
            .Add(x => x.Href, "/a")
            .Add(x => x.Selected, true)
            .AddUnmatched("aria-current", "evil")
            .AddUnmatched("class", "x"));
        Assert.Equal("page", link.Find("a").GetAttribute("aria-current"));

        using var button = RenderWith<QuasarListItem>(context, p => p
            .Add(x => x.OnClick, EventCallback.Factory.Create(this, () => { }))
            .Add(x => x.Selected, true)
            .AddUnmatched("type", "submit"));
        Assert.Equal("true", button.Find("button").GetAttribute("aria-current"));
        Assert.Equal("button", button.Find("button").GetAttribute("type"));

        using var plain = RenderWith<QuasarListItem>(context, p => p.Add(x => x.Selected, true));
        Assert.Equal("true", plain.Find("span.quasar-list-item").GetAttribute("aria-current"));
    }

    // ----- C-F4: a chord with Ctrl, Alt or Meta is not a navigation key -----

    private static QuasarTabItem[] ThreeTabs() =>
    [
        new("a", "A", Text("A")),
        new("b", "B", Text("B")),
        new("c", "C", Text("C")),
    ];

    [Fact]
    public async Task TheTabBarIgnoresAChordButFollowsThePlainKey()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, ThreeTabs())
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));
        var list = cut.Find("[role=tablist]");

        await list.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight", AltKey = true });
        await list.KeyDownAsync(new KeyboardEventArgs { Key = "End", CtrlKey = true });
        await list.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight", MetaKey = true });

        Assert.Empty(changes);

        await list.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal(["b"], changes);
    }

    [Fact]
    public async Task TheCarouselIgnoresAChordButFollowsThePlainKey()
    {
        await using var context = Context();
        var moves = new List<int>();
        using var cut = RenderWith<QuasarCarousel<string>>(context, p => p
            .Add(x => x.Label, "Slides")
            .Add(x => x.Items, new[] { "a", "b", "c" })
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, moves.Add)));
        var region = cut.Find("section.quasar-carousel");

        await region.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowLeft", AltKey = true });
        await region.KeyDownAsync(new KeyboardEventArgs { Key = "End", CtrlKey = true });

        Assert.Empty(moves);

        await region.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal([1], moves);
    }

    [Fact]
    public async Task TheTreeIgnoresAChordButFollowsThePlainKey()
    {
        await using var context = Context();
        using var cut = RenderWith<QuasarTreeView<string>>(context, p => p
            .Add(x => x.Label, "Files")
            .Add(x => x.Items, new[] { "a", "b" })
            .Add(x => x.Key, item => item)
            .Add(x => x.Children, _ => null));
        var tree = cut.Find("ul[role=tree]");

        await tree.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown", AltKey = true });
        await tree.KeyDownAsync(new KeyboardEventArgs { Key = "End", CtrlKey = true });

        Assert.Equal("0", cut.FindAll("[role=treeitem]")[0].GetAttribute("tabindex"));

        await tree.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        Assert.Equal("0", cut.FindAll("[role=treeitem]")[1].GetAttribute("tabindex"));
    }

    // ----- C-F9 and C-F10: tabs with repeated ids, and the cost of a render -----

    [Fact]
    public void ATabListWithARepeatedIdSelectsOneTabAndTheLogSaysWhy()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new QuasarUiTestContext();
        QuasarTabItem[] tabs =
        [
            new("same", "First", Text("First content")),
            new("same", "Second", Text("Second content")),
        ];

        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, tabs));

        Assert.Equal(["true", "false"], cut.FindAll("[role=tab]").Select(tab => tab.GetAttribute("aria-selected")).ToArray());
        Assert.Equal(["0", "-1"], cut.FindAll("[role=tab]").Select(tab => tab.GetAttribute("tabindex")).ToArray());
        Assert.Contains(capture.Messages, message => message.Contains("two tabs have the same Id", StringComparison.Ordinal));
    }

    private sealed class CountingList(IReadOnlyList<QuasarTabItem> items) : IReadOnlyList<QuasarTabItem>
    {
        public int Reads { get; private set; }

        public int Count => items.Count;

        public QuasarTabItem this[int index]
        {
            get
            {
                Reads++;
                return items[index];
            }
        }

        public IEnumerator<QuasarTabItem> GetEnumerator() => items.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void ARenderOfManyTabsDoesNotScanTheListOncePerTab()
    {
        using var context = new QuasarUiTestContext();
        var tabs = Enumerable.Range(0, 60).Select(index => new QuasarTabItem("t" + index, "Tab " + index, Text("x"))).ToArray();
        var list = new CountingList(tabs);

        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, list).Add(x => x.ActiveTab, "t59"));

        Assert.Equal("true", cut.FindAll("[role=tab]")[59].GetAttribute("aria-selected"));
        // One scan to find the active tab, one to build the views, one to check the ids and a few more: far below one scan
        // per tab (60 tabs x 3 asks x 60 reads).
        Assert.True(list.Reads < 60 * 12, $"read the list {list.Reads} times");
    }

    // ----- P17B-14: removing the tab bar does not throw when a cancellation callback does -----

    private sealed class ThrowingOnCancelDialogs : IQuasarDialogService
    {
        public IQuasarDialogReference Show<TComponent>(string? title = null, QuasarDialogParameters? parameters = null, QuasarDialogOptions? options = null, CancellationToken cancellationToken = default)
            where TComponent : IComponent => throw new NotSupportedException();

        public IQuasarDialogReference Show(Type componentType, string? title = null, QuasarDialogParameters? parameters = null, QuasarDialogOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IQuasarDialogReference> ShowAsync<TComponent>(string? title = null, QuasarDialogParameters? parameters = null, QuasarDialogOptions? options = null, CancellationToken cancellationToken = default)
            where TComponent : IComponent => throw new NotSupportedException();

        public Task<IQuasarDialogReference> ShowAsync(Type componentType, string? title = null, QuasarDialogParameters? parameters = null, QuasarDialogOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool?> ShowMessageBoxAsync(string title, string message, string yesText = "OK", string? noText = null, string? cancelText = null, QuasarDialogOptions? options = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.Register(static () => throw new InvalidOperationException("a callback of the page"));
            return new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        }
    }

    private static RenderFragment FormTab() => builder =>
    {
        builder.OpenComponent<QuasarForm>(0);
        builder.AddAttribute(1, nameof(QuasarForm.ChildContent), (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTextField>(0);
            inner.AddAttribute(1, nameof(QuasarTextField.Value), "start");
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };

    [Fact]
    public async Task RemovingTheTabBarWhileTheQuestionIsOpenDoesNotThrowWhenACancellationCallbackDoes()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = Context();
        context.Services.AddSingleton<IQuasarDialogService>(new ThrowingOnCancelDialogs());
        QuasarTabItem[] tabs = [new("form", "Form", FormTab()), new("plain", "Plain", Text("Plain"))];
        using var cut = RenderWith<QuasarTabs>(context, p => p.Add(x => x.Tabs, tabs).Add(x => x.GuardDirty, true));

        await cut.Find("input").ChangeAsync("edited");
        var click = cut.FindAll("[role=tab]")[1].ClickAsync();

        var failure = await Record.ExceptionAsync(async () => await context.Renderer.DisposeComponents());

        Assert.Null(failure);
        Assert.Contains(capture.Messages, message => message.Contains("cancellation callback", StringComparison.Ordinal));
        await Record.ExceptionAsync(async () => await click.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ----- C-F7: a page that binds OpenChanged hears nothing without the script, and the log now says so -----

    [Fact]
    public void AMenuAndAPopoverThatCannotReachTheScriptSayThatOpenChangedIsNeverRaised()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Context();
        context.JSInterop.Setup<bool>("quasarUi.menuObserve", call => call.Arguments[1] is not null).SetException(new JSException("missing"));

        using var menu = RenderWith<QuasarMenu>(context, p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, _ => { })));
        using var popover = RenderWith<QuasarPopover>(context, p => p
            .Add(x => x.Label, "Details")
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, _ => { })));
        menu.Render(p => p.Add(x => x.Class, "again"));

        Assert.Single(capture.Messages, message => message.Contains("QuasarMenu: the page script could not start listening", StringComparison.Ordinal));
        Assert.Single(capture.Messages, message => message.Contains("QuasarPopover: the page script could not start listening", StringComparison.Ordinal));
    }

    // ----- P17B-10: a blank Label is said once and no empty aria-label is drawn -----

    [Fact]
    public void ABlankLabelDrawsNoEmptyNameAndIsWrittenToTheLog()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Context();

        using var menu = RenderWith<QuasarMenu>(context, _ => { });
        using var popover = RenderWith<QuasarPopover>(context, _ => { });
        using var contextMenu = RenderWith<QuasarContextMenu>(context, _ => { });
        using var carousel = RenderWith<QuasarCarousel<string>>(context, p => p.Add(x => x.Items, new[] { "a" }));
        using var tree = RenderWith<QuasarTreeView<string>>(context, p => p.Add(x => x.Items, new[] { "a" }).Add(x => x.Key, i => i));
        using var reorder = RenderWith<QuasarReorderList<string>>(context, p => p.Add(x => x.Items, new[] { "a" }));

        Assert.Null(menu.Find("[role=menu]").GetAttribute("aria-label"));
        Assert.Null(menu.Find("button.quasar-menu-trigger").GetAttribute("aria-label"));
        Assert.Null(popover.Find("[role=dialog]").GetAttribute("aria-label"));
        Assert.Null(contextMenu.Find("[role=menu]").GetAttribute("aria-label"));
        Assert.Null(carousel.Find("section").GetAttribute("aria-label"));
        Assert.Null(tree.Find("[role=tree]").GetAttribute("aria-label"));
        Assert.Null(reorder.Find("ul").GetAttribute("aria-label"));
        foreach (var control in new[] { "QuasarMenu", "QuasarPopover", "QuasarContextMenu", "QuasarCarousel", "QuasarTreeView", "QuasarReorderList" })
            Assert.Contains(capture.Messages, message => message.Contains(control + ": Label is blank", StringComparison.Ordinal));
    }

    // ----- C-F6 and P17B-15: a button that the press disables does not leave focus on the page -----

    [Fact]
    public async Task APagerMovesFocusToTheCurrentPageWhenTheButtonItPressedIsDisabled()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarPagination>(p => p
            .Add(x => x.PageCount, 3)
            .Add(x => x.Page, 2));

        var next = cut.FindAll("button[aria-label='Next page']")[0];
        await next.ClickAsync();

        Assert.True(cut.Find("button[aria-label='Next page']").HasAttribute("disabled"));
        var focus = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus");
        var current = cut.Find("button.is-current");
        Assert.Equal(current.Id, focus.Arguments[0]);
        Assert.Equal("Page 3", current.GetAttribute("aria-label"));
    }

    [Fact]
    public async Task APagerKeepsFocusAloneWhenThePressedButtonStaysEnabled()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarPagination>(p => p
            .Add(x => x.PageCount, 5)
            .Add(x => x.Page, 2));

        await cut.Find("button[aria-label='Next page']").ClickAsync();

        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus");
    }

    private static QuasarStepItem[] ThreeSteps() =>
    [
        new("One"),
        new("Two"),
        new("Three"),
    ];

    [Fact]
    public async Task AStepperMovesFocusToItsButtonsWhenBackIsDisabledByTheMove()
    {
        await using var context = new QuasarUiTestContext();
        var requested = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, ThreeSteps())
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, requested.Add)));

        var actions = cut.Find(".quasar-step-actions").GetAttribute("blazor:elementReference");
        Assert.False(string.IsNullOrEmpty(actions));
        await cut.FindAll(".quasar-step-actions button")[0].ClickAsync();
        Assert.Equal([0], requested);

        // The page binds the index, so it answers with the step the stepper asked for.
        cut.Render(p => p.Add(x => x.ActiveIndex, 0));

        Assert.True(cut.FindAll(".quasar-step-actions button")[0].HasAttribute("disabled"));
        var focus = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "Blazor._internal.domWrapper.focus");
        Assert.Equal(actions, ((ElementReference)focus.Arguments[0]!).Id);
    }

    [Fact]
    public async Task AStepperLeavesFocusAloneWhenTheBackButtonStaysEnabled()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, ThreeSteps())
            .Add(x => x.ActiveIndex, 2)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => { })));

        await cut.FindAll(".quasar-step-actions button")[0].ClickAsync();
        cut.Render(p => p.Add(x => x.ActiveIndex, 1));

        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "Blazor._internal.domWrapper.focus");
    }

    // ----- P17B-12, P17B-16 and P17D2-4: the stepper says the new step, says "current" for a failed step, and shows why a step is off -----

    [Fact]
    public async Task AStepperWithButtonsSaysTheNewStepAfterBackOrNext()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, ThreeSteps())
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => { })));

        await cut.FindAll(".quasar-step-actions button")[1].ClickAsync();
        cut.Render(p => p.Add(x => x.ActiveIndex, 1));

        Assert.Equal("Step 2 of 3: Two", cut.Find("[role=status]").TextContent.Trim());
    }

    [Fact]
    public void ACurrentStepThatHasAnErrorSaysBoth()
    {
        using var context = new QuasarUiTestContext();
        QuasarStepItem[] steps = [new("One"), new("Two") { Error = true }, new("Three")];
        using var cut = context.Render<QuasarStepper>(p => p.Add(x => x.Items, steps).Add(x => x.ActiveIndex, 0));

        Assert.Equal("has an error", cut.FindAll(".quasar-step")[1].QuerySelector(".quasar-sr-only")!.TextContent);

        cut.Render(p => p.Add(x => x.ActiveIndex, 1));

        Assert.Equal("has an error, current step", cut.FindAll(".quasar-step")[1].QuerySelector(".quasar-sr-only")!.TextContent);

        cut.Render(p => p.Add(x => x.ActiveIndex, 0));

        Assert.Equal("has an error", cut.FindAll(".quasar-step")[1].QuerySelector(".quasar-sr-only")!.TextContent);
    }

    [Fact]
    public void TheReasonAStepIsOffIsATooltipTheButtonPointsAt()
    {
        using var context = new QuasarUiTestContext();
        QuasarStepItem[] steps = [new("One"), new("Two"), new("Three") { Disabled = true, DisabledReason = "Needs a host" }];
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, steps)
            .Add(x => x.NonLinear, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.OnStepClick, EventCallback.Factory.Create<int>(this, _ => { })));

        var button = cut.FindAll("button.quasar-step-button")[1];
        Assert.Null(button.GetAttribute("title"));
        var tip = Assert.Single(cut.FindAll("[role=tooltip]"));
        Assert.Equal("Needs a host", tip.TextContent);
        Assert.Equal(tip.Id, button.GetAttribute("aria-describedby"));
        Assert.Contains("quasar-tip", button.ParentElement!.ClassName, StringComparison.Ordinal);

        // A step with no reason has no tooltip and no wrapper class.
        Assert.Null(cut.FindAll("button.quasar-step-button")[0].GetAttribute("aria-describedby"));
        Assert.DoesNotContain("quasar-tip", cut.FindAll(".quasar-step")[1].ClassName, StringComparison.Ordinal);
    }

    // ----- P17B-11: the same count twice is still said -----

    [Fact]
    public async Task TheListboxFilterSaysTheCountAgainWhenItDidNotChange()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Filterable, true)
            .Add(x => x.Items, new[] { "Apple", "Banana", "Cherry" }));

        async Task FilterAsync(string text)
        {
            var typing = cut.Find("input[type=search]").InputAsync(text);
            await QuasarFieldClock.SettleAsync(cut);
            time.Advance(TimeSpan.FromMilliseconds(150));
            await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        }

        await FilterAsync("p");
        var first = cut.Find("div[role=status]").TextContent;
        await FilterAsync("pp");
        var second = cut.Find("div[role=status]").TextContent;

        Assert.Equal("Items shown: 1", first.Trim('​'));
        Assert.Equal("Items shown: 1", second.Trim('​'));
        Assert.NotEqual(first, second);
    }

    // ----- C-F12: only the handle starts a drag -----

    [Fact]
    public void AReorderRowIsNotDraggableSoItsContentCanBeSelectedAndTypedIn()
    {
        using var context = Context();
        using var cut = RenderWith<QuasarReorderList<string>>(context, p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, new[] { "a", "b" })
            .Add(x => x.ItemTemplate, item => builder =>
            {
                builder.OpenElement(0, "input");
                builder.AddAttribute(1, "value", item);
                builder.CloseElement();
            }));

        foreach (var row in cut.FindAll("li.quasar-reorder-item"))
        {
            Assert.False(row.HasAttribute("draggable"));
            Assert.Equal("true", row.QuerySelector(".quasar-reorder-handle")!.GetAttribute("draggable"));
        }
    }

    [Fact]
    public async Task ADragThatStartsOnTheHandleReachesTheRowsHandlers()
    {
        await using var context = Context();
        var moved = new List<QuasarReorderEventArgs>();
        using var cut = RenderWith<QuasarReorderList<string>>(context, p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, new[] { "a", "b" })
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, moved.Add)));

        await cut.FindAll("li.quasar-reorder-item")[0].QuerySelector(".quasar-reorder-handle")!.TriggerEventAsync("ondragstart", new DragEventArgs());
        await cut.FindAll("li.quasar-reorder-item")[1].TriggerEventAsync("ondrop", new DragEventArgs());

        Assert.Single(moved);
    }

    // ----- C-F5 / extra attributes: Tabs still draws extras on its container, ahead of the kit's own attributes -----

    [Fact]
    public void TabsDrawExtraAttributesOnTheContainer()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, ThreeTabs())
            .AddUnmatched("data-testid", "tabs"));

        Assert.Equal("tabs", cut.Find(".quasar-tabs").GetAttribute("data-testid"));
    }
}
