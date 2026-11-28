using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarMultiSelectTests
{
    private static readonly string[] StringsAD = ["a", "d"];
    private static readonly string[] StringsB = ["b"];
    private static readonly string[] StringsAZzz = ["a", "zzz"];
    private static readonly string[] StringsAB = ["a", "b"];
    private static readonly string[] StringsD = ["d"];
    private static readonly string[] StringsA = ["a"];
    private static readonly string[] StringsZzz = ["zzz"];

    private static readonly QuasarOption<string>[] Options =
    [
        new("a", "Alpha"),
        new("b", "Bravo"),
        new("c", "Charlie") { Disabled = true },
        new("d", "Delta"),
    ];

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

    [Fact]
    public void TriggerLabelsTheFieldAndSummarisesTheSelection()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Label, "Servers")
            .Add(p => p.Id, "servers")
            .Add(p => p.Items, Options)
            .Add(p => p.Value, StringsAD));

        Assert.Equal("servers", cut.Find("label").GetAttribute("for"));
        Assert.Equal("servers", cut.Find("button.quasar-popover-trigger").Id);
        Assert.Equal("Alpha, Delta", cut.Find(".quasar-multiselect-summary").TextContent);
    }

    [Fact]
    public void SummaryShowsAPlaceholderWhenNothingIsSelected()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.Placeholder, "Pick servers")
            .Add(p => p.Value, Array.Empty<string>()));

        var summary = cut.Find(".quasar-multiselect-summary");
        Assert.Equal("Pick servers", summary.TextContent);
        Assert.Contains("is-placeholder", summary.ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void SummaryShowsACountWhenTooManyAreSelected()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.MaxSummaryItems, 1)
            .Add(p => p.Value, StringsAB));

        Assert.Equal("2 selected", cut.Find(".quasar-multiselect-summary").TextContent);
    }

    [Fact]
    public void RendersOneCheckboxPerOptionAndHonoursDisabledOptions()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.Value, StringsB));

        var boxes = cut.FindAll(".quasar-multiselect-option input[type=checkbox]");
        Assert.Equal(4, boxes.Count);
        Assert.False(boxes[0].HasAttribute("checked"));
        Assert.True(boxes[1].HasAttribute("checked"));
        Assert.True(boxes[2].HasAttribute("disabled"));
    }

    [Fact]
    public void TickingAnOptionCommitsTheListInOptionOrder()
    {
        IReadOnlyList<string>? committed = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.Value, StringsD)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<string>>(this, value => committed = value)));

        cut.FindAll(".quasar-multiselect-option input")[0].Change(true);

        Assert.Equal(StringsAD, committed, StringComparer.Ordinal);
    }

    [Fact]
    public void UntickingRemovesTheValue()
    {
        IReadOnlyList<string>? committed = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.Value, StringsAB)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<string>>(this, value => committed = value)));

        cut.FindAll(".quasar-multiselect-option input")[0].Change(false);

        Assert.Equal(StringsB, committed, StringComparer.Ordinal);
    }

    [Fact]
    public void RequiredFieldNeedsAtLeastOneSelection()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Label, "Servers")
            .Add(p => p.Items, Options)
            .Add(p => p.Required, true)
            .Add(p => p.Value, Array.Empty<string>()));

        cut.FindAll(".quasar-multiselect-option input")[0].Change(true);
        cut.FindAll(".quasar-multiselect-option input")[0].Change(false);

        cut.WaitForAssertion(() => Assert.Contains(
            "This field is required.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal));
    }

    [Fact]
    public void ReadOnlyDisablesTheTrigger()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.ReadOnly, true));

        Assert.True(cut.Find("button.quasar-popover-trigger").HasAttribute("disabled"));
    }

    [Fact]
    public void TheCurrentSelectionDescribesTheTrigger()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Label, "Servers")
            .Add(x => x.Id, "servers")
            .Add(x => x.Items, Options)
            .Add(x => x.Value, StringsA));

        var summary = cut.Find(".quasar-multiselect-summary");
        Assert.Equal("servers-summary", summary.Id);
        Assert.Contains("servers-summary", cut.Find("button.quasar-popover-trigger").GetAttribute("aria-describedby"), StringComparison.Ordinal);
    }

    [Fact]
    public void TickingThenUntickingLeavesTheFieldClean()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, Options)
            .Add(x => x.Value, StringsA));
        cut.Instance.CaptureBaseline();

        cut.FindAll(".quasar-multiselect-option input")[0].Change(false);
        Assert.True(cut.Instance.IsDirty);

        cut.FindAll(".quasar-multiselect-option input")[0].Change(true);
        Assert.False(cut.Instance.IsDirty);
    }

    [Fact]
    public void ASelectedValueThatIsNotAmongTheItemsStaysSelected()
    {
        IReadOnlyList<string>? committed = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, Options)
            .Add(x => x.Value, StringsZzz)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<string>>(this, value => committed = value)));

        cut.FindAll(".quasar-multiselect-option input")[0].Change(true);

        Assert.Equal(StringsAZzz, committed, StringComparer.Ordinal);
    }
}
