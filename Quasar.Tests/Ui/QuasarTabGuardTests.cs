using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarTabGuardTests
{
    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    // A tab that holds a form with one text field, so the tab can have unsaved changes.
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

    private static QuasarTabItem[] FormAndPlain() =>
    [
        new("form", "Form", FormTab()),
        new("plain", "Plain", Text("Plain content")),
    ];

    [Fact]
    public void ATabWithoutATooltipOrAReasonRendersNoWrapperAndNoDescription()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, FormAndPlain()));

        Assert.Empty(cut.FindAll(".quasar-tab-wrap"));
        Assert.Empty(cut.FindAll("[role=tooltip]"));
        Assert.All(cut.FindAll("[role=tab]"), tab =>
        {
            Assert.Null(tab.GetAttribute("aria-describedby"));
            Assert.Null(tab.GetAttribute("aria-disabled"));
            Assert.Equal("quasar-tab", tab.ClassName);
        });
    }

    [Fact]
    public void ATooltipIsRenderedOnlyForTheTabThatHasOneAndDescribesTheTab()
    {
        using var context = new QuasarUiTestContext();
        QuasarTabItem[] tabs =
        [
            new("a", "A", Text("A content")) { Tooltip = "First tab" },
            new("b", "B", Text("B content")),
        ];
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, tabs));

        var tooltip = Assert.Single(cut.FindAll("[role=tooltip]"));
        Assert.Equal("First tab", tooltip.TextContent);
        Assert.Contains("quasar-tip", Assert.Single(cut.FindAll(".quasar-tab-wrap")).ClassName, StringComparison.Ordinal);
        Assert.Equal(tooltip.Id, cut.FindAll("[role=tab]")[0].GetAttribute("aria-describedby"));
        Assert.Null(cut.FindAll("[role=tab]")[1].GetAttribute("aria-describedby"));
    }

    [Fact]
    public async Task ADisabledTabStaysFocusableIsAnnouncedAsDisabledAndExplainsWhy()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string?>();
        QuasarTabItem[] tabs =
        [
            new("a", "A", Text("A content")),
            new("b", "B", Text("B content")) { Disabled = true, DisabledReason = "Needs a connected host", Tooltip = "ignored while disabled" },
        ];
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        var disabled = cut.FindAll("[role=tab]")[1];
        Assert.Equal("true", disabled.GetAttribute("aria-disabled"));
        Assert.False(disabled.HasAttribute("disabled"));
        Assert.Contains("is-disabled", disabled.ClassName, StringComparison.Ordinal);
        Assert.Equal("Needs a connected host", Assert.Single(cut.FindAll("[role=tooltip]")).TextContent);

        await disabled.ClickAsync();

        Assert.Empty(changes);
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));
    }

    [Fact]
    public void TheReasonFallsBackToTheTooltipAndAnEnabledTabShowsItsTooltip()
    {
        using var context = new QuasarUiTestContext();
        QuasarTabItem[] tabs =
        [
            new("a", "A", Text("A content")) { Disabled = true, Tooltip = "Fallback text" },
            new("b", "B", Text("B content")) { Disabled = false, DisabledReason = "never shown", Tooltip = "Enabled hint" },
        ];
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, tabs).Add(x => x.ActiveTab, "b"));

        var tooltips = cut.FindAll("[role=tooltip]");
        Assert.Equal(2, tooltips.Count);
        Assert.Equal("Fallback text", tooltips[0].TextContent);
        Assert.Equal("Enabled hint", tooltips[1].TextContent);
    }

    [Fact]
    public async Task ArrowKeysLandOnADisabledTabWithoutOpeningIt()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string?>();
        QuasarTabItem[] tabs =
        [
            new("a", "A", Text("A content")),
            new("b", "B", Text("B content")) { Disabled = true },
        ];
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Empty(changes);
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));

        // Focus went to the disabled second tab, not back to the first.
        var focus = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "Blazor._internal.domWrapper.focus");
        Assert.Equal(cut.FindAll("[role=tab]")[1].GetAttribute("blazor:elementReference"), ((ElementReference)focus.Arguments[0]!).Id);
    }

    [Fact]
    public async Task OnTabChangingCanCancelTheChange()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string?>();
        var seen = new List<(string? From, string To)>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add))
            .Add(x => x.OnTabChanging, EventCallback.Factory.Create<QuasarTabChangingEventArgs>(this, args =>
            {
                seen.Add((args.From, args.To));
                args.Cancel = true;
            })));

        await cut.FindAll("[role=tab]")[1].ClickAsync();

        Assert.Empty(changes);
        Assert.Equal([("form", "plain")], seen);
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));
    }

    [Fact]
    public async Task OnTabChangingReportsUnsavedChangesOfTheTabBeingLeft()
    {
        await using var context = new QuasarUiTestContext();
        var dirtyFlags = new List<bool>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.OnTabChanging, EventCallback.Factory.Create<QuasarTabChangingEventArgs>(this, args => dirtyFlags.Add(args.IsDirty))));

        // Nothing is edited yet.
        await cut.FindAll("[role=tab]")[1].ClickAsync();
        Assert.Equal([false], dirtyFlags);

        await cut.FindAll("[role=tab]")[0].ClickAsync();
        await cut.Find("input").ChangeAsync("edited");
        await cut.FindAll("[role=tab]")[1].ClickAsync();

        Assert.Equal([false, false, true], dirtyFlags);
    }

    [Fact]
    public async Task GuardDirtyAsksBeforeLeavingATabWithUnsavedChangesAndStaysOnNo()
    {
        await using var context = new QuasarUiTestContext();
        context.Dialogs.MessageBoxAnswer = false;
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.GuardDirty, true)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        await cut.Find("input").ChangeAsync("edited");
        await cut.FindAll("[role=tab]")[1].ClickAsync();

        var asked = Assert.Single(context.Dialogs.Shown);
        Assert.Equal("Discard unsaved changes?", asked.Title);
        Assert.Empty(changes);
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));
    }

    [Fact]
    public async Task GuardDirtyLeavesTheTabWhenTheUserAgrees()
    {
        await using var context = new QuasarUiTestContext();
        context.Dialogs.MessageBoxAnswer = true;
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.GuardDirty, true)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        await cut.Find("input").ChangeAsync("edited");
        await cut.FindAll("[role=tab]")[1].ClickAsync();

        Assert.Equal(["plain"], changes);
        Assert.Single(context.Dialogs.Shown);
    }

    [Fact]
    public async Task GuardDirtyDoesNotAskWhenNothingWasEdited()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.GuardDirty, true)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        await cut.FindAll("[role=tab]")[1].ClickAsync();

        Assert.Empty(context.Dialogs.Shown);
        Assert.Equal(["plain"], changes);
    }

    [Fact]
    public async Task AGuardedTabBarMovesFocusWithTheArrowsAndLeavesTheOpeningToEnterOrSpace()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.GuardDirty, true)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Empty(changes);
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));

        // Focus went to the second tab without opening it.
        var focus = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "Blazor._internal.domWrapper.focus");
        Assert.Equal(cut.FindAll("[role=tab]")[1].GetAttribute("blazor:elementReference"), ((ElementReference)focus.Arguments[0]!).Id);

        // Enter or Space on a focused tab is a click on it, which opens it.
        await cut.FindAll("[role=tab]")[1].ClickAsync();
        Assert.Equal(["plain"], changes);
    }

    [Fact]
    public async Task GuardDirtyWithoutTheDialogServiceIsOffSoTabsStillChangeAndTheLogSaysWhy()
    {
        // A plain bUnit context has no IQuasarDialogService, so the guard could never ask.
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.GuardDirty, true));

        await cut.Find("input").ChangeAsync("edited");
        await cut.FindAll("[role=tab]")[1].ClickAsync();

        Assert.Equal("true", cut.FindAll("[role=tab]")[1].GetAttribute("aria-selected"));
        Assert.Contains(capture.Messages, message => message.Contains("IQuasarDialogService, which is not registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GuardDirtyWithABlankTitleIsOffSoTabsStillChangeAndTheLogSaysWhy()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.GuardDirty, true)
            .Add(x => x.GuardTitle, "  "));

        await cut.Find("input").ChangeAsync("edited");
        await cut.FindAll("[role=tab]")[1].ClickAsync();

        Assert.Equal("true", cut.FindAll("[role=tab]")[1].GetAttribute("aria-selected"));
        Assert.Contains(capture.Messages, message => message.Contains("needs a GuardTitle that is not blank", StringComparison.Ordinal));
    }

    [Fact]
    public void ABlankTitleIsFineWhenTheGuardIsOff()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.GuardTitle, ""));

        Assert.Equal(2, cut.FindAll("[role=tab]").Count);
    }

    private static QuasarTabItem[] ADisabledBetweenTwo() =>
    [
        new("a", "A", Text("A content")),
        new("b", "B", Text("B content")) { Disabled = true },
        new("c", "C", Text("C content")),
    ];

    [Fact]
    public async Task ArrowKeysOfAnAutomaticBarMovePastADisabledTab()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, ADisabledBetweenTwo())
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        var list = cut.Find("[role=tablist]");
        await list.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Empty(changes);

        // Focus is on the disabled tab now, so the next arrow goes on from there.
        await list.KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Equal(["c"], changes);
    }

    [Fact]
    public async Task TheArrowsStartFromTheTabThatTheBrowserFocused()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<string?>();
        QuasarTabItem[] tabs = [new("a", "A", Text("A")), new("b", "B", Text("B")), new("c", "C", Text("C"))];
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        // The user put focus on the last tab, which is not the active one.
        await cut.FindAll("[role=tab]")[2].TriggerEventAsync("onfocus", new FocusEventArgs());
        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowLeft" });

        Assert.Equal(["b"], changes);
    }

    [Fact]
    public async Task ASecondClickWhileTheHandlerIsStillWorkingStartsNoSecondChange()
    {
        await using var context = new QuasarUiTestContext();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add))
            .Add(x => x.OnTabChanging, EventCallback.Factory.Create<QuasarTabChangingEventArgs>(this, async _ =>
            {
                calls++;
                await gate.Task.WaitAsync(QuasarTestWait.Gate);
            })));

        var first = cut.FindAll("[role=tab]")[1].ClickAsync();
        Task second;
        try
        {
            second = cut.FindAll("[role=tab]")[1].ClickAsync();
        }
        finally
        {
            // Released even when the line above throws, so the held handler never outlives the test.
            gate.TrySetResult();
        }

        await Task.WhenAll(first, second).WaitAsync(QuasarTestWait.Gate);

        await cut.WaitForAssertionAsync(() => Assert.Equal(["plain"], changes));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ATabThatWasRemovedWhileTheHandlerWorkedIsNotOpened()
    {
        await using var context = new QuasarUiTestContext();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = new List<string?>();
        var tabs = FormAndPlain();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add))
            .Add(x => x.OnTabChanging, EventCallback.Factory.Create<QuasarTabChangingEventArgs>(this, async _ => await gate.Task.WaitAsync(QuasarTestWait.Gate))));

        var click = cut.FindAll("[role=tab]")[1].ClickAsync();
        try
        {
            cut.Render(p => p.Add(x => x.Tabs, [tabs[0]]));
        }
        finally
        {
            gate.TrySetResult();
        }

        await click;

        Assert.Empty(changes);
        Assert.Single(cut.FindAll("[role=tab]"));
    }

    [Fact]
    public async Task NothingIsRaisedWhenTheTabBarIsRemovedWhileTheHandlerWorked()
    {
        await using var context = new QuasarUiTestContext();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, FormAndPlain())
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add))
            .Add(x => x.OnTabChanging, EventCallback.Factory.Create<QuasarTabChangingEventArgs>(this, async _ => await gate.Task.WaitAsync(QuasarTestWait.Gate))));

        var click = cut.FindAll("[role=tab]")[1].ClickAsync();
        try
        {
            await context.Renderer.DisposeComponents();
        }
        finally
        {
            gate.TrySetResult();
        }

        // The click ends quietly: no timeout and no other exception from the removed tab bar.
        var settled = await Record.ExceptionAsync(async () => await click.WaitAsync(QuasarTestWait.Gate));
        Assert.Null(settled);

        Assert.Empty(changes);
    }

    [Fact]
    public async Task AClickLosesToAPageThatMovedTheActiveTabWhileTheHandlerWorked()
    {
        await using var context = new QuasarUiTestContext();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = new List<string?>();
        QuasarTabItem[] tabs = [new("a", "A", Text("A")), new("b", "B", Text("B")), new("c", "C", Text("C"))];
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.ActiveTab, "a")
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add))
            .Add(x => x.OnTabChanging, EventCallback.Factory.Create<QuasarTabChangingEventArgs>(this, async _ => await gate.Task.WaitAsync(QuasarTestWait.Gate))));

        var click = cut.FindAll("[role=tab]")[1].ClickAsync();
        try
        {
            cut.Render(p => p.Add(x => x.ActiveTab, "c"));
        }
        finally
        {
            gate.TrySetResult();
        }

        await click;

        Assert.Empty(changes);
        Assert.Equal("true", cut.FindAll("[role=tab]")[2].GetAttribute("aria-selected"));
    }
}
