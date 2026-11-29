using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarDisplayExtrasTests
{
    private static readonly QuasarBreadcrumbItem[] LongTrail =
    [
        new("Home", "/"), new("A", "/a"), new("B", "/b"), new("C", "/c"), new("D", "/d"), new("Here", null),
    ];

    [Fact]
    public async Task NoticeShowsACloseButtonOnlyWhenAHandlerIsGiven()
    {
        var closed = 0;
        await using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));

        using var plain = context.Render<QuasarInlineNotice>(p => p.AddChildContent("Text"));
        Assert.Empty(plain.FindAll(".quasar-notice-close"));
        Assert.Empty(plain.FindAll(".quasar-notice-content"));

        using var closable = context.Render<QuasarInlineNotice>(p => p
            .AddChildContent("Text")
            .Add(x => x.CloseLabel, "Hide")
            .Add(x => x.OnClose, EventCallback.Factory.Create(this, () => closed++)));

        var button = closable.Find(".quasar-notice-close");
        Assert.Equal("Hide", button.GetAttribute("aria-label"));
        await button.ClickAsync();
        Assert.Equal(1, closed);
    }

    [Fact]
    public void NoticeShowsAnIconAndActions()
    {
        using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarInlineNotice>(p => p
            .AddChildContent("Text")
            .Add(x => x.Icon, QuasarIcons.Info)
            .Add(x => x.ActionContent, builder => builder.AddContent(0, "Retry")));

        Assert.Single(cut.FindAll(".quasar-notice-icon"));
        Assert.Equal("Retry", cut.Find(".quasar-notice-actions").TextContent);
    }

    [Fact]
    public async Task OpeningOneDisclosureInAnAccordionClosesTheOthers()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarAccordion>(p => p.AddChildContent(TwoDisclosures));

        var summaries = cut.FindAll("summary");
        await summaries[0].ClickAsync();
        Assert.True(cut.FindAll("details")[0].HasAttribute("open"));

        await cut.FindAll("summary")[1].ClickAsync();

        var details = cut.FindAll("details");
        Assert.False(details[0].HasAttribute("open"));
        Assert.True(details[1].HasAttribute("open"));
    }

    [Fact]
    public async Task AccordionThatAllowsMultipleKeepsBothOpen()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarAccordion>(p => p
            .Add(x => x.AllowMultiple, true)
            .AddChildContent(TwoDisclosures));

        await cut.FindAll("summary")[0].ClickAsync();
        await cut.FindAll("summary")[1].ClickAsync();

        Assert.All(cut.FindAll("details"), details => Assert.True(details.HasAttribute("open")));
    }

    [Fact]
    public void LongBreadcrumbTrailKeepsTheEndsAndHidesTheMiddle()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarBreadcrumbs>(p => p
            .Add(x => x.Trail, LongTrail)
            .Add(x => x.MaxItems, 4));

        var more = cut.Find(".quasar-breadcrumbs-more");
        var hidden = more.QuerySelectorAll("li").Select(item => item.TextContent.Trim()).ToArray();
        Assert.Equal(["A", "B"], hidden, StringComparer.Ordinal);
        Assert.Equal("Home", cut.Find("nav > ol > li:first-child a").TextContent);
        Assert.Equal("Here", cut.Find("[aria-current=page]").TextContent);
        Assert.Contains(cut.FindAll("nav > ol > li"), item => string.Equals(item.TextContent.Trim(), "C", StringComparison.Ordinal));
    }

    [Fact]
    public void ShortBreadcrumbTrailIsNotCollapsed()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarBreadcrumbs>(p => p
            .Add(x => x.Trail, LongTrail)
            .Add(x => x.MaxItems, 6));

        Assert.Empty(cut.FindAll(".quasar-breadcrumbs-more"));
    }

    [Fact]
    public async Task PaginationEdgeButtonsJumpToTheFirstAndLastPage()
    {
        var page = 5;
        await using var context = new BunitContext();

        // The pager moves focus when the pressed edge button turns disabled, which is a call to the page script.
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPagination>(p => p
            .Add(x => x.Page, page)
            .Add(x => x.PageCount, 9)
            .Add(x => x.ShowEdges, true)
            .Add(x => x.PageChanged, EventCallback.Factory.Create<int>(this, next => page = next)));

        await cut.Find("button[aria-label='First page']").ClickAsync();
        Assert.Equal(1, page);

        await cut.Find("button[aria-label='Last page']").ClickAsync();
        Assert.Equal(9, page);
    }

    [Fact]
    public void PaginationWithoutEdgesHasNoJumpButtons()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPagination>(p => p.Add(x => x.PageCount, 9));

        Assert.Empty(cut.FindAll("button[aria-label='First page']"));
    }

    [Fact]
    public void AvatarGroupNamesTheGroupAndTheHiddenCount()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarAvatarGroup>(p => p
            .Add(x => x.Label, "Members")
            .Add(x => x.Extra, 3));

        Assert.Equal("Members", cut.Find("[role=group]").GetAttribute("aria-label"));
        Assert.Equal("3 more", cut.Find(".quasar-avatar-more").GetAttribute("aria-label"));
    }

    [Fact]
    public void ANewWindowLinkGetsNoopenerAndNoreferrer()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "https://example.com/")
            .Add(x => x.Target, "_blank")
            .AddChildContent("Open"));

        var link = cut.Find("a");
        Assert.Equal("_blank", link.GetAttribute("target"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
    }

    [Fact]
    public void DialogOptionsDefaultToACenteredWindowedDialog()
    {
        var options = new QuasarDialogOptions();

        Assert.False(options.FullScreen);
        Assert.Equal(QuasarDialogPosition.Center, options.Position);
    }

    private static void TwoDisclosures(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarDisclosure>(0);
        builder.AddComponentParameter(1, nameof(QuasarDisclosure.Summary), "Item 0");
        builder.CloseComponent();
        builder.OpenComponent<QuasarDisclosure>(2);
        builder.AddComponentParameter(3, nameof(QuasarDisclosure.Summary), "Item 1");
        builder.CloseComponent();
    }
}
