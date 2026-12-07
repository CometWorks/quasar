using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The tab bar's active tab when the tabs arrive after it or its id is unknown (the page hears the fallback and can open
/// the tab again), and a menu item's own handler while it or its submenu is disabled.
/// </summary>
public sealed class QuasarC1FixNavigationTests
{
    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static QuasarTabItem Tab(string id) => new(id, id.ToUpperInvariant(), b => b.AddContent(0, id + " content"));

    // ---- An ActiveTab that cannot be applied yet, and the fallback the page is not told about ----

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

    // ---- The menu item's own click guard ----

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
}
