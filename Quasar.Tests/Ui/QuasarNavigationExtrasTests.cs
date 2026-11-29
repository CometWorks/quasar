using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarNavigationExtrasTests
{
    private static QuasarTabItem[] Tabs() =>
    [
        new("a", "Alpha", builder => builder.AddContent(0, "Alpha body")) { Icon = QuasarIcons.Info, Badge = "3" },
        new("b", "Beta", builder => builder.AddContent(0, "Beta body")),
    ];

    [Fact]
    public void TabShowsItsIconAndBadge()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, Tabs()));

        var first = cut.FindAll("[role=tab]")[0];
        Assert.Single(first.QuerySelectorAll(".quasar-icon"));
        Assert.Equal("3", first.QuerySelector(".quasar-tab-badge")!.TextContent);
        Assert.Empty(cut.FindAll("[role=tab]")[1].QuerySelectorAll(".quasar-tab-badge"));
    }

    [Fact]
    public async Task KeepAliveRendersVisitedPanelsAndHidesTheInactiveOnes()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, Tabs())
            .Add(x => x.KeepAlive, true));

        Assert.Single(cut.FindAll("[role=tabpanel]"));

        await cut.FindAll("[role=tab]")[1].ClickAsync();

        var panels = cut.FindAll("[role=tabpanel]");
        Assert.Equal(2, panels.Count);
        Assert.True(panels[0].HasAttribute("hidden"));
        Assert.False(panels[1].HasAttribute("hidden"));
        Assert.Contains("Alpha body", panels[0].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutKeepAliveOnlyTheActivePanelIsRendered()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, Tabs()));

        Assert.Single(cut.FindAll("[role=tabpanel]"));
    }

    [Fact]
    public async Task ClosableTabsDrawAPointerCloseMarkAndTheDeleteKeyClosesTheFocusedTab()
    {
        var closed = new List<string>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, Tabs())
            .Add(x => x.OnClose, EventCallback.Factory.Create<string>(this, closed.Add)));

        var buttons = cut.FindAll(".quasar-tab-close");
        Assert.Equal(2, buttons.Count);
        Assert.Equal("Close Beta", buttons[1].GetAttribute("title"));
        Assert.Equal("true", buttons[1].GetAttribute("aria-hidden"));
        Assert.Equal("Delete", cut.FindAll("[role=tab]")[0].GetAttribute("aria-keyshortcuts"));

        await buttons[1].ClickAsync();
        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Delete" });

        Assert.Equal(["b", "a"], closed, StringComparer.Ordinal);
    }

    [Fact]
    public async Task SideTabsUseTheUpAndDownArrows()
    {
        string? active = null;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, Tabs())
            .Add(x => x.Position, QuasarPlacement.Start)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, id => active = id)));

        Assert.Equal("vertical", cut.Find("[role=tablist]").GetAttribute("aria-orientation"));
        Assert.Contains("quasar-tabs-start", cut.Find(".quasar-tabs").ClassList, StringComparer.Ordinal);

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Null(active);

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal("b", active);
    }

    [Fact]
    public void ListItemsCanNestAndHaveADescription()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .AddChildContent("Parent")
            .Add(x => x.Description, "More text")
            .Add(x => x.NestedContent, builder => builder.AddMarkupContent(0, "<li>Child</li>")));

        Assert.Equal("More text", cut.Find(".quasar-list-description").TextContent);
        Assert.Equal("Child", cut.Find("ul.quasar-list-nested > li").TextContent);
    }
}
