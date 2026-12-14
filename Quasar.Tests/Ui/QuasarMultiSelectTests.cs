using Bunit;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The popover links its trigger and panel, can be disabled, and can match the trigger's width.
/// </summary>
public sealed class QuasarMultiSelectTests
{
    [Fact]
    public void PopoverLinksItsTriggerAndPanel()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPopover>(parameters => parameters
            .Add(p => p.Label, "Filters")
            .Add(p => p.TriggerContent, "Open")
            .Add(p => p.ChildContent, "Body"));

        var trigger = cut.Find("button.quasar-popover-trigger");
        var panel = cut.Find("[popover]");
        Assert.Equal(panel.Id, trigger.GetAttribute("popovertarget"));
        Assert.Equal(panel.Id, trigger.GetAttribute("aria-controls"));
        Assert.Equal("false", trigger.GetAttribute("aria-expanded"));
        Assert.Equal("dialog", panel.GetAttribute("role"));
        Assert.Equal("Filters", panel.GetAttribute("aria-label"));
        Assert.True(panel.HasAttribute("data-quasar-popover"));
    }

    [Fact]
    public void PopoverCanBeDisabledAndMatchTheTriggerWidth()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarPopover>(parameters => parameters
            .Add(p => p.Label, "Filters")
            .Add(p => p.Disabled, true)
            .Add(p => p.MatchTriggerWidth, true));

        Assert.True(cut.Find("button").HasAttribute("disabled"));
        Assert.Contains("is-anchor-width", cut.Find("[popover]").ClassName, StringComparison.Ordinal);
    }
}
