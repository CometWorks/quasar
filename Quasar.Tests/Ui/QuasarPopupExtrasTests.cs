using Bunit;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarPopupExtrasTests
{
    [Theory]
    [InlineData(QuasarPlacement.Top, null)]
    [InlineData(QuasarPlacement.Bottom, "quasar-tip-bottom")]
    [InlineData(QuasarPlacement.Start, "quasar-tip-start")]
    [InlineData(QuasarPlacement.End, "quasar-tip-end")]
    public void TooltipPlacementIsAClass(QuasarPlacement placement, string? expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.Placement, placement)
            .AddChildContent("x"));

        var classes = cut.Find(".quasar-tip").ClassList;
        if (expected is null)
            Assert.DoesNotContain(classes, name => name.StartsWith("quasar-tip-", StringComparison.Ordinal));
        else
            Assert.Contains(expected, classes, StringComparer.Ordinal);
    }

    [Fact]
    public void TooltipDelayIsClampedIntoAStyleVariable()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.ShowDelay, 999_999)
            .AddChildContent("x"));

        Assert.Contains("--quasar-tip-delay:5000ms", cut.Find(".quasar-tip").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public void TooltipWithoutADelayAddsNoVariable()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p.Add(x => x.Text, "Hint").AddChildContent("x"));

        Assert.DoesNotContain("--quasar-tip-delay", cut.Find(".quasar-tip").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public void TooltipWithANegativeDelayAddsNoVariable()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Hint")
            .Add(x => x.ShowDelay, -5)
            .AddChildContent("x"));

        Assert.DoesNotContain("--quasar-tip-delay", cut.Find(".quasar-tip").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(QuasarPlacement.Bottom, QuasarAlign.Start, null)]
    [InlineData(QuasarPlacement.Top, QuasarAlign.End, "block-start span-inline-start")]
    [InlineData(QuasarPlacement.End, QuasarAlign.Start, "inline-end span-block-end")]
    [InlineData(QuasarPlacement.Start, QuasarAlign.Center, "inline-start")]
    public void MenuPlacementBecomesAnAnchorArea(QuasarPlacement placement, QuasarAlign align, string? area)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Placement, placement)
            .Add(x => x.Align, align));

        var style = cut.Find("[popover]").GetAttribute("style");
        if (area is null)
            Assert.DoesNotContain("--quasar-pos-area", style, StringComparison.Ordinal);
        else
            Assert.Contains("--quasar-pos-area:" + area, style, StringComparison.Ordinal);
    }

    [Fact]
    public void PopoverAcceptsAPlacementToo()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Details")
            .Add(x => x.Placement, QuasarPlacement.Top));

        Assert.Contains("--quasar-pos-area:block-start span-inline-end", cut.Find("[popover]").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public void SubmenuIsAMenuItemThatOwnsANestedMenu()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .AddChildContent(builder =>
            {
                builder.OpenComponent<QuasarSubmenu>(0);
                builder.AddComponentParameter(1, nameof(QuasarSubmenu.Label), "More");
                builder.CloseComponent();
            }));

        var trigger = cut.Find("[data-quasar-submenu]");
        Assert.Equal("menuitem", trigger.GetAttribute("role"));
        Assert.Equal("menu", trigger.GetAttribute("aria-haspopup"));
        var nested = cut.Find("#" + trigger.GetAttribute("aria-controls"));
        Assert.Equal("More", nested.GetAttribute("aria-label"));
        Assert.Equal(2, cut.FindAll("[data-quasar-menu]").Count);
    }

    [Fact]
    public void ContextMenuPairsARegionWithAMenuById()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarContextMenu>(p => p
            .Add(x => x.Label, "Row actions")
            .Add(x => x.ChildContent, builder => builder.AddContent(0, "Right-click me"))
            .Add(x => x.MenuContent, builder => builder.AddContent(0, "Items")));

        var region = cut.Find("[data-quasar-context]");
        var menu = cut.Find("#" + region.GetAttribute("data-quasar-context"));
        Assert.Equal("menu", menu.GetAttribute("role"));
        Assert.True(menu.HasAttribute("popover"));
        Assert.Equal("Right-click me", region.TextContent.Trim());
    }
}
