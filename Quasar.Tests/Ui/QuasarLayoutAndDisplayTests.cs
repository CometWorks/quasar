using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarLayoutAndDisplayTests
{
    [Fact]
    public void BadgeShowsACountAndCapsItAtMax()
    {
        using var context = new BunitContext();
        using var small = context.Render<QuasarBadge>(p => p.Add(x => x.Count, 3).Add(x => x.Label, "3 unread"));
        using var large = context.Render<QuasarBadge>(p => p.Add(x => x.Count, 250));

        Assert.Equal("3", small.Find(".quasar-badge").TextContent);
        Assert.Equal("true", small.Find(".quasar-badge").GetAttribute("aria-hidden"));
        Assert.Equal("3 unread", small.Find(".quasar-sr-only").TextContent);
        Assert.Equal("99+", large.Find(".quasar-badge").TextContent);
    }

    [Fact]
    public void BadgeIsHiddenAtZeroUnlessAskedToShowIt()
    {
        using var context = new BunitContext();
        using var hidden = context.Render<QuasarBadge>(p => p.Add(x => x.Count, 0));
        using var shown = context.Render<QuasarBadge>(p => p.Add(x => x.Count, 0).Add(x => x.ShowZero, true));
        using var off = context.Render<QuasarBadge>(p => p.Add(x => x.Count, 4).Add(x => x.Visible, false));

        Assert.Empty(hidden.FindAll(".quasar-badge"));
        Assert.Equal("0", shown.Find(".quasar-badge").TextContent);
        Assert.Empty(off.FindAll(".quasar-badge"));
    }

    [Fact]
    public void BadgeCanBeADotWithATone()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarBadge>(p => p.Add(x => x.Dot, true).Add(x => x.Tone, QuasarTone.Success));

        var badge = cut.Find(".quasar-badge");
        Assert.Contains("is-dot", badge.ClassName, StringComparison.Ordinal);
        Assert.Contains("quasar-tone-success", badge.ClassName, StringComparison.Ordinal);
        Assert.Equal(string.Empty, badge.TextContent);
    }

    [Theory]
    [InlineData("Ada Lovelace", "AL")]
    [InlineData("grace", "G")]
    [InlineData("  ", "?")]
    [InlineData("mary-jane watson", "MW")]
    public void AvatarBuildsInitials(string name, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, name));

        Assert.Equal(expected, cut.Find("span[aria-hidden]").TextContent);
        Assert.Equal("img", cut.Find(".quasar-avatar").GetAttribute("role"));
    }

    [Fact]
    public void AvatarOnlyRendersSafeImageAddresses()
    {
        using var context = new BunitContext();
        using var safe = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ada").Add(x => x.ImageUrl, "/img/ada.png"));
        using var unsafeUrl = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ada").Add(x => x.ImageUrl, "javascript:alert(1)"));

        Assert.Equal("/img/ada.png", safe.Find("img").GetAttribute("src"));
        Assert.Empty(unsafeUrl.FindAll("img"));
        Assert.Equal("A", unsafeUrl.Find("span[aria-hidden]").TextContent);
    }

    [Theory]
    [InlineData("mailto:ada@example.com")]
    [InlineData("tel:+15551234567")]
    public void AvatarDoesNotUseAMailOrPhoneAddressAsAPicture(string address)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ada").Add(x => x.ImageUrl, address));

        Assert.Empty(cut.FindAll("img"));
    }

    [Fact]
    public void DividerHasAHorizontalAndAVerticalForm()
    {
        using var context = new BunitContext();
        using var horizontal = context.Render<QuasarDivider>();
        using var vertical = context.Render<QuasarDivider>(p => p.Add(x => x.Vertical, true));

        Assert.NotNull(horizontal.Find("hr.quasar-divider"));
        var rule = vertical.Find("[role=separator]");
        Assert.Equal("vertical", rule.GetAttribute("aria-orientation"));
    }

    [Fact]
    public void CardNamesItselfFromItsTitleAndRendersItsSlots()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCard>(p => p
            .Add(x => x.Title, "Servers")
            .Add(x => x.Subtitle, "All hosts")
            .Add(x => x.HeadingLevel, 2)
            .Add(x => x.ChildContent, "Body text")
            .Add(x => x.FooterContent, "Footer text")
            .Add(x => x.HeaderContent, "Header action"));

        var heading = cut.Find("[role=heading]");
        Assert.Equal("2", heading.GetAttribute("aria-level"));
        Assert.Equal(heading.Id, cut.Find("section").GetAttribute("aria-labelledby"));
        Assert.Contains("Body text", cut.Find(".quasar-card-body").TextContent, StringComparison.Ordinal);
        Assert.Contains("Footer text", cut.Find(".quasar-card-footer").TextContent, StringComparison.Ordinal);
        Assert.Contains("Header action", cut.Find(".quasar-card-header-actions").TextContent, StringComparison.Ordinal);
        Assert.Contains("All hosts", cut.Find(".quasar-card-subtitle").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void CardWithoutATitleHasNoHeaderOrLabel()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCard>(p => p.Add(x => x.ChildContent, "Plain").Add(x => x.Padded, false));

        Assert.Empty(cut.FindAll("header"));
        Assert.Null(cut.Find("section").GetAttribute("aria-labelledby"));
        Assert.Contains("is-flush", cut.Find("section").ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void AppBarRendersItsParts()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarAppBar>(p => p
            .Add(x => x.Title, "Dashboard")
            .Add(x => x.Sticky, true)
            .Add(x => x.Dense, true)
            .Add(x => x.StartContent, "start")
            .Add(x => x.ActionsContent, "actions")
            .Add(x => x.ChildContent, "middle"));

        var bar = cut.Find("header.quasar-appbar");
        Assert.Contains("is-sticky", bar.ClassName, StringComparison.Ordinal);
        Assert.Contains("is-dense", bar.ClassName, StringComparison.Ordinal);
        Assert.Equal("Dashboard", cut.Find(".quasar-appbar-title").TextContent);
        Assert.Equal("start", cut.Find(".quasar-appbar-start").TextContent);
        Assert.Equal("actions", cut.Find(".quasar-appbar-actions").TextContent);
        Assert.Equal("middle", cut.Find(".quasar-appbar-main").TextContent);
    }

    [Fact]
    public void DrawerRendersLandmarkSlotsAndAScrim()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDrawer>(p => p
            .Add(x => x.Id, "nav")
            .Add(x => x.Label, "Main navigation")
            .Add(x => x.HeaderContent, "head")
            .Add(x => x.ChildContent, "body")
            .Add(x => x.FooterContent, "foot"));

        var drawer = cut.Find("aside#nav");
        Assert.Equal("Main navigation", drawer.GetAttribute("aria-label"));
        Assert.True(drawer.HasAttribute("data-open"));
        Assert.Equal("start", drawer.GetAttribute("data-side"));
        Assert.Equal("head", cut.Find(".quasar-drawer-header").TextContent);
        Assert.Equal("body", cut.Find(".quasar-drawer-body").TextContent);
        Assert.Equal("foot", cut.Find(".quasar-drawer-footer").TextContent);
        var scrim = cut.Find("button.quasar-drawer-scrim");
        Assert.Equal("nav", scrim.GetAttribute("data-quasar-drawer-scrim"));
        Assert.Equal("Close navigation", scrim.GetAttribute("aria-label"));
    }

    [Fact]
    public void DrawerCanStartClosedAndAtTheEnd()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDrawer>(p => p
            .Add(x => x.Id, "panel")
            .Add(x => x.Label, "Filters")
            .Add(x => x.DefaultOpen, false)
            .Add(x => x.Side, QuasarDrawerSide.End));

        var drawer = cut.Find("aside");
        Assert.False(drawer.HasAttribute("data-open"));
        Assert.Equal("end", drawer.GetAttribute("data-side"));
    }

    [Fact]
    public void DrawerToggleTargetsTheDrawer()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDrawerToggle>(p => p.Add(x => x.For, "nav"));

        var button = cut.Find("button");
        Assert.Equal("nav", button.GetAttribute("data-quasar-drawer-toggle"));
        Assert.Equal("nav", button.GetAttribute("aria-controls"));
        Assert.Equal("Toggle navigation", button.GetAttribute("aria-label"));
        Assert.Equal("false", button.GetAttribute("aria-expanded"));
        Assert.NotNull(button.QuerySelector("svg"));
    }

    [Fact]
    public void SkeletonTextCanHaveSeveralLinesAndIsHiddenFromAssistiveTechnology()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p.Add(x => x.Lines, 3));

        Assert.Equal(3, cut.FindAll(".quasar-skeleton").Count);
        Assert.Single(cut.FindAll(".is-last"));
        Assert.Equal("true", cut.Find(".quasar-skeleton-lines").GetAttribute("aria-hidden"));
    }

    [Theory]
    [InlineData("12rem", "width:12rem")]
    [InlineData("60%", "width:60%")]
    [InlineData("calc(100% - 2rem)", "width:calc(100% - 2rem)")]
    public void SkeletonAcceptsPlainLengths(string width, string style)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p.Add(x => x.Width, width).Add(x => x.Shape, QuasarSkeletonShape.Rectangle));

        Assert.Equal(style, cut.Find(".quasar-skeleton").GetAttribute("style"));
        Assert.Contains("is-rect", cut.Find(".quasar-skeleton").ClassName, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("10px; background:url(x)")]
    [InlineData("expression(alert(1))")]
    [InlineData("red")]
    public void SkeletonIgnoresAnythingButALength(string width)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p.Add(x => x.Width, width));

        Assert.Null(cut.Find(".quasar-skeleton").GetAttribute("style"));
    }

    [Fact]
    public void SpinnerWithAValueIsADeterminateProgressBar()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSpinner>(p => p.Add(x => x.Label, "Uploading").Add(x => x.Value, 40));

        var bar = cut.Find("[role=progressbar]");
        Assert.Equal("Uploading", bar.GetAttribute("aria-label"));
        Assert.Equal("40", bar.GetAttribute("aria-valuenow"));
        Assert.DoesNotContain("is-indeterminate", bar.ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void SpinnerWithoutAValueIsIndeterminateAndHasNoNumber()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSpinner>(p => p.Add(x => x.Label, "Loading"));

        var bar = cut.Find("[role=progressbar]");
        Assert.Contains("is-indeterminate", bar.ClassName, StringComparison.Ordinal);
        Assert.Null(bar.GetAttribute("aria-valuenow"));
    }

    [Fact]
    public void ButtonGroupIsANamedGroup()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButtonGroup>(p => p.Add(x => x.Label, "View").Add(x => x.ChildContent, "buttons"));

        var group = cut.Find("[role=group]");
        Assert.Equal("View", group.GetAttribute("aria-label"));
        Assert.Equal("buttons", group.TextContent);
    }

    [Fact]
    public void BreadcrumbsMarkTheLastItemAsTheCurrentPageAndLinkTheRest()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarBreadcrumbs>(p => p.Add(x => x.Trail, new[]
        {
            new QuasarBreadcrumbItem("Home", "/"),
            new QuasarBreadcrumbItem("Servers", "javascript:alert(1)"),
            new QuasarBreadcrumbItem("Alpha", "/servers/alpha"),
        }));

        Assert.Equal("Breadcrumb", cut.Find("nav").GetAttribute("aria-label"));
        var links = cut.FindAll("a");
        Assert.Single(links);
        Assert.Equal("/", links[0].GetAttribute("href"));
        Assert.Equal("Alpha", cut.Find("[aria-current=page]").TextContent);
        Assert.Equal(3, cut.FindAll("li").Count);
    }

    [Fact]
    public void PaginationMarksTheCurrentPageAndDisablesTheEnds()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPagination>(p => p.Add(x => x.Page, 1).Add(x => x.PageCount, 5));

        var buttons = cut.FindAll("button");
        Assert.Equal("Previous page", buttons[0].GetAttribute("aria-label"));
        Assert.True(buttons[0].HasAttribute("disabled"));
        var current = Assert.Single(cut.FindAll("[aria-current=page]"));
        Assert.Equal("1", current.TextContent.Trim());
        Assert.Equal("Page 1", current.GetAttribute("aria-label"));
        Assert.Equal("Next page", buttons[^1].GetAttribute("aria-label"));
        Assert.False(buttons[^1].HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(1, 10, "1,2,…,10")]
    [InlineData(5, 10, "1,…,4,5,6,…,10")]
    [InlineData(10, 10, "1,…,9,10")]
    [InlineData(3, 5, "1,2,3,4,5")]
    public void PaginationCollapsesLongRangesWithGaps(int page, int count, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPagination>(p => p.Add(x => x.Page, page).Add(x => x.PageCount, count));

        var shown = cut.FindAll("li")
            .Skip(1)
            .SkipLast(1)
            .Select(item => item.TextContent.Trim())
            .ToArray();
        Assert.Equal(expected, string.Join(',', shown));
    }

    [Fact]
    public void PaginationRaisesThePickedPage()
    {
        var picked = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPagination>(p => p
            .Add(x => x.Page, 2)
            .Add(x => x.PageCount, 5)
            .Add(x => x.PageChanged, EventCallback.Factory.Create<int>(this, page => picked = page)));

        cut.FindAll("button").First(b => b.GetAttribute("aria-label") == "Next page").Click();

        Assert.Equal(3, picked);
    }

    [Fact]
    public void StepperMarksCompleteCurrentAndUpcomingSteps()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.Items, new[]
            {
                new QuasarStepItem("Choose"),
                new QuasarStepItem("Configure", "Pick options"),
                new QuasarStepItem("Review") { Error = false },
                new QuasarStepItem("Done"),
            }));

        var steps = cut.FindAll("li.quasar-step");
        Assert.Contains("is-complete", steps[0].ClassName, StringComparison.Ordinal);
        Assert.Contains("is-current", steps[1].ClassName, StringComparison.Ordinal);
        Assert.Equal("step", steps[1].GetAttribute("aria-current"));
        Assert.Contains("is-upcoming", steps[2].ClassName, StringComparison.Ordinal);
        Assert.Contains("Pick options", steps[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("completed", steps[0].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void StepperOnlyMakesCompletedStepsClickableWhenAHandlerIsGiven()
    {
        var clicked = -1;
        using var context = new BunitContext();
        using var without = context.Render<QuasarStepper>(p => p
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.Items, new[] { new QuasarStepItem("A"), new QuasarStepItem("B") }));
        using var with = context.Render<QuasarStepper>(p => p
            .Add(x => x.ActiveIndex, 2)
            .Add(x => x.Items, new[] { new QuasarStepItem("A"), new QuasarStepItem("B"), new QuasarStepItem("C") })
            .Add(x => x.OnStepClick, EventCallback.Factory.Create<int>(this, index => clicked = index)));

        Assert.Empty(without.FindAll("button"));
        var buttons = with.FindAll("button.quasar-step-button");
        Assert.Equal(2, buttons.Count);
        buttons[0].Click();
        Assert.Equal(0, clicked);
    }

    [Fact]
    public void StepperShowsAnErrorStep()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.Items, new[] { new QuasarStepItem("A") { Error = true }, new QuasarStepItem("B") }));

        Assert.Contains("is-error", cut.FindAll("li.quasar-step")[0].ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void AnErrorOnTheCurrentStepKeepsItMarkedAsCurrent()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.Items, new[] { new QuasarStepItem("A"), new QuasarStepItem("B") { Error = true } }));

        Assert.Equal("step", cut.FindAll("li.quasar-step")[1].GetAttribute("aria-current"));
        Assert.Contains("is-error", cut.FindAll("li.quasar-step")[1].ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void PaginationNearTheLargestPageNumberStillRenders()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPagination>(p => p
            .Add(x => x.Page, int.MaxValue - 1)
            .Add(x => x.PageCount, int.MaxValue)
            .Add(x => x.Siblings, int.MaxValue));

        Assert.NotEmpty(cut.FindAll("button"));
        Assert.True(cut.FindAll("button").Count < 60);
    }

    [Fact]
    public void AvatarPicturesAreRequestedWithoutAReferrer()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ada").Add(x => x.ImageUrl, "https://example.com/a.png").Add(x => x.AllowRemoteImage, true));

        Assert.Equal("no-referrer", cut.Find("img").GetAttribute("referrerpolicy"));
    }

    [Theory]
    [InlineData("https://example.com/a.png")]
    [InlineData("http://example.com/a.png")]
    [InlineData("HTTPS://EXAMPLE.COM/a.png")]
    public void AvatarDoesNotFetchAPictureFromAnotherSiteUnlessAllowed(string address)
    {
        using var context = new BunitContext();
        using var blocked = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ada").Add(x => x.ImageUrl, address));
        using var allowed = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, "Ada").Add(x => x.ImageUrl, address).Add(x => x.AllowRemoteImage, true));

        Assert.Empty(blocked.FindAll("img"));
        Assert.Equal(address, allowed.Find("img").GetAttribute("src"));
    }

    [Fact]
    public void SkeletonLinesAreBounded()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeleton>(p => p.Add(x => x.Lines, 1_000_000));

        Assert.Equal(50, cut.FindAll(".quasar-skeleton").Count);
    }
}
