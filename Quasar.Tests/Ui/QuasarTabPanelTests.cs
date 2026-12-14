using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Tabs declared in markup with QuasarTabPanel, as SchemaConfigEditor and WorldLibrary draw them.
public sealed class QuasarTabPanelTests
{
    // Each panel is a fragment of its own; the caller places it with AddContent and a literal sequence number, so each panel of
    // a tab bar keeps its place in the render tree from one render to the next.
    private static RenderFragment Panel(string title, string body, bool keepAlive = false) => builder =>
    {
        builder.OpenComponent<QuasarTabPanel>(0);
        builder.AddAttribute(1, nameof(QuasarTabPanel.Title), title);
        builder.AddAttribute(2, nameof(QuasarTabPanel.KeepAlive), keepAlive);
        builder.AddAttribute(3, nameof(QuasarTabPanel.ChildContent), (RenderFragment)(inner => inner.AddContent(0, body)));
        builder.CloseComponent();
    };

    private static RenderFragment NamedPanel(string id, string title, string body) => builder =>
    {
        builder.OpenComponent<QuasarTabPanel>(0);
        builder.AddAttribute(1, nameof(QuasarTabPanel.Id), id);
        builder.AddAttribute(2, nameof(QuasarTabPanel.Title), title);
        builder.AddAttribute(3, nameof(QuasarTabPanel.ChildContent), (RenderFragment)(inner => inner.AddContent(0, body)));
        builder.CloseComponent();
    };

    private static async Task AssertEachTabShowsItsOwnPanelAsync(IRenderedComponent<QuasarTabs> cut, params string[] bodies)
    {
        Assert.Equal(bodies.Length, cut.FindAll("[role=tab]").Count);
        for (var i = 0; i < bodies.Length; i++)
        {
            await cut.FindAll("[role=tab]")[i].ClickAsync();
            var shown = i;
            await cut.WaitForAssertionAsync(() =>
            {
                Assert.Equal("true", cut.FindAll("[role=tab]")[shown].GetAttribute("aria-selected"));
                Assert.Contains(bodies[shown], cut.Markup, StringComparison.Ordinal);
                foreach (var other in bodies.Where((_, j) => j != shown))
                    Assert.DoesNotContain(other, cut.Markup, StringComparison.Ordinal);
            });
        }
    }

    // A panel without an Id never shares its generated id with a tab the page named: neither with a listed tab nor with a
    // declared panel, also one declared after it.
    [Fact]
    public async Task APanelWithoutAnIdIsNeverTakenForAListedTabThePageNamedLikeIt()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, new[] { new QuasarTabItem("panel-0", "Listed", inner => inner.AddContent(0, "content-listed")) })
            .Add(x => x.ChildContent, builder => builder.AddContent(0, Panel("Declared", "content-declared"))));
        await cut.WaitForAssertionAsync(() => Assert.Contains("content-listed", cut.Markup, StringComparison.Ordinal));

        await AssertEachTabShowsItsOwnPanelAsync(cut, "content-listed", "content-declared");
    }

    [Fact]
    public async Task APanelWithoutAnIdGivesUpItsIdToAPanelDeclaredLaterWithThatIdAndStaysShown()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.ChildContent, builder => builder.AddContent(0, Panel("Unnamed", "content-unnamed"))));
        await cut.WaitForAssertionAsync(() => Assert.Contains("content-unnamed", cut.Markup, StringComparison.Ordinal));

        cut.Render(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.AddContent(0, Panel("Unnamed", "content-unnamed"));
            builder.AddContent(10, NamedPanel("panel-0", "Named", "content-named"));
        }));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("[role=tab]").Count));
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));
        Assert.Contains("content-unnamed", cut.Markup, StringComparison.Ordinal);

        await AssertEachTabShowsItsOwnPanelAsync(cut, "content-unnamed", "content-named");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APanelShowsTheContentOfTheLatestPageRender(bool keepAlive)
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.ChildContent, builder => builder.AddContent(0, Panel("Only", "body-one", keepAlive))));
        cut.WaitForAssertion(() => Assert.Contains("body-one", cut.Markup, StringComparison.Ordinal));

        cut.Render(p => p.Add(x => x.ChildContent, builder => builder.AddContent(0, Panel("Only", "body-two", keepAlive))));
        Assert.Contains("body-two", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("body-one", cut.Markup, StringComparison.Ordinal);

        cut.Render(p => p.Add(x => x.ChildContent, builder => builder.AddContent(0, Panel("Only", "body-three", keepAlive))));
        Assert.Contains("body-three", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("body-two", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTabBarsKeepAliveKeepsAVisitedPanelHidden()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.KeepAlive, true)
            .Add(x => x.ChildContent, builder =>
            {
                builder.AddContent(0, Panel("A", "content-a"));
                builder.AddContent(10, Panel("B", "content-b"));
            }));
        cut.WaitForAssertion(() => Assert.Contains("content-a", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("content-b", cut.Markup, StringComparison.Ordinal);

        cut.FindAll("[role=tab]")[1].Click();
        cut.WaitForAssertion(() => Assert.Contains("content-b", cut.Markup, StringComparison.Ordinal));

        var panels = cut.FindAll("[role=tabpanel]");
        Assert.Equal(2, panels.Count);
        Assert.True(panels[0].HasAttribute("hidden"));
        Assert.False(panels[1].HasAttribute("hidden"));
    }

    [Fact]
    public void WithoutKeepAliveALeftPanelIsNotDrawn()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.AddContent(0, Panel("A", "content-a"));
            builder.AddContent(10, Panel("B", "content-b"));
        }));
        cut.WaitForAssertion(() => Assert.Contains("content-a", cut.Markup, StringComparison.Ordinal));

        cut.FindAll("[role=tab]")[1].Click();
        cut.WaitForAssertion(() => Assert.Contains("content-b", cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("content-a", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void APanelForwardsExtraAttributesAndKeepsItsOwnRole()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.OpenComponent<QuasarTabPanel>(0);
            builder.AddAttribute(1, nameof(QuasarTabPanel.Title), "Panel");
            builder.AddAttribute(2, nameof(QuasarTabPanel.ChildContent), (RenderFragment)(inner => inner.AddContent(0, "body")));
            builder.AddAttribute(3, nameof(QuasarTabPanel.AdditionalAttributes),
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["data-testid"] = "panel-one",
                    ["ROLE"] = "presentation",
                });
            builder.CloseComponent();
        }));

        var panel = cut.Find("[role=tabpanel]");
        Assert.Equal("panel-one", panel.GetAttribute("data-testid"));
        Assert.Equal("tabpanel", panel.GetAttribute("role"));
    }

    [Fact]
    public void DisposingTheTabBarTwiceDoesNotThrow()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, new[] { new QuasarTabItem("a", "A", static _ => { }) }));

        cut.Instance.Dispose();
        cut.Instance.Dispose();
        Assert.NotNull(cut.Instance);
    }

    [Fact]
    public void ABoundPageHearsTheFallbackWhenTheShownPanelGoesAway()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var indexes = new List<int>();
        var ids = new List<string?>();
        var showSecond = true;
        void Parameters(ComponentParameterCollectionBuilder<QuasarTabs> p) => p
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, indexes.Add))
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, ids.Add))
            .Add(x => x.ChildContent, builder =>
            {
                builder.AddContent(0, Panel("A", "content-a"));
                if (showSecond)
                    builder.AddContent(10, Panel("B", "content-b"));
            });

        using var cut = context.Render<QuasarTabs>(Parameters);
        cut.WaitForAssertion(() => Assert.Contains("content-b", cut.Markup, StringComparison.Ordinal));

        showSecond = false;
        cut.Render(Parameters);
        cut.WaitForAssertion(() => Assert.Contains("content-a", cut.Markup, StringComparison.Ordinal));
        cut.WaitForAssertion(() => Assert.Equal([0], indexes));
        Assert.Single(ids);
        Assert.NotNull(ids[0]);
    }

    [Fact]
    public void ABoundIndexHearsTheFallbackWhenTheShownListedTabGoesAway()
    {
        using var context = new BunitContext();
        var indexes = new List<int>();
        QuasarTabItem[] two =
        [
            new("a", "Alpha", builder => builder.AddContent(0, "Alpha body")),
            new("b", "Beta", builder => builder.AddContent(0, "Beta body")),
        ];
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, two)
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, indexes.Add)));
        Assert.Contains("Beta body", cut.Markup, StringComparison.Ordinal);

        cut.Render(p => p
            .Add(x => x.Tabs, two[..1])
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, indexes.Add)));
        Assert.Contains("Alpha body", cut.Markup, StringComparison.Ordinal);
        cut.WaitForAssertion(() => Assert.Equal([0], indexes));
    }

    [Fact]
    public void AnActiveTabNamingADeclaredPanelOpensItWhenThePanelArrives()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.ActiveTab, "second")
            .Add(x => x.ChildContent, builder =>
            {
                builder.AddContent(0, Panel("A", "content-a"));
                builder.OpenComponent<QuasarTabPanel>(10);
                builder.AddAttribute(11, nameof(QuasarTabPanel.Title), "B");
                builder.AddAttribute(12, nameof(QuasarTabPanel.Id), "second");
                builder.AddAttribute(13, nameof(QuasarTabPanel.ChildContent), (RenderFragment)(inner => inner.AddContent(0, "content-b")));
                builder.CloseComponent();
            }));

        cut.WaitForAssertion(() => Assert.Contains("content-b", cut.Markup, StringComparison.Ordinal));
        Assert.Equal("true", cut.FindAll("[role=tab]")[1].GetAttribute("aria-selected"));
    }
}
