using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarLaterFixesTests
{
    [Fact]
    public void AFieldThatCanFailKeepsItsMessageLineFree()
    {
        using var context = new BunitContext();
        using var required = context.Render<QuasarTextField>(p => p.Add(x => x.Required, true));
        using var plain = context.Render<QuasarTextField>();

        Assert.Single(required.FindAll(".quasar-input-reserve"));
        Assert.Empty(plain.FindAll(".quasar-input-reserve"));
    }

    [Fact]
    public void TheReservedLineHoldsTheHintAndTheError()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Required, true)
            .Add(x => x.Hint, "Shown to everyone"));

        Assert.Equal("Shown to everyone", cut.Find(".quasar-input-reserve .quasar-input-hint").TextContent);
    }

    [Fact]
    public void ReorderListWithTwoItemsOfOneKeyDrawsThemByPositionAndSaysSo()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();

        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, ["twin-key", "twin-key"])
            .Add(x => x.ItemKey, item => item)
            .Add(x => x.ItemName, item => item));

        Assert.Equal(2, cut.FindAll("li").Count);
        // The log names the position and the item type, never the key value (row data stays out of log lines).
        Assert.Contains(capture.Messages, message => message.Contains("the String at position 1 has the key of an earlier item", StringComparison.Ordinal)
            && message.Contains("matched by position", StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Messages, message => message.Contains("twin-key", StringComparison.Ordinal));
    }

    [Fact]
    public void VerticalSliderIsMarkedForTheStylesheet()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSlider>(p => p.Add(x => x.Vertical, true));

        Assert.Contains("is-vertical", cut.Find(".quasar-slider-row").ClassList, StringComparer.Ordinal);
        Assert.Equal("vertical", cut.Find("input[type=range]").GetAttribute("aria-orientation"));
    }

    [Fact]
    public void HorizontalSliderStaysAsItWas()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSlider>();

        Assert.DoesNotContain("is-vertical", cut.Find(".quasar-slider-row").ClassList, StringComparer.Ordinal);
        Assert.Null(cut.Find("input[type=range]").GetAttribute("aria-orientation"));
    }

    // Whether a dialog gets a close button is checked by drawing it in the host:
    // QuasarFullReviewFixHostTests.TheHostDrawsACornerCloseButtonOnlyWhenTheOptionsAskForOne.

    [Fact]
    public async Task ChipGroupAndMultiSelectStillSelectManyAfterTheSetLookup()
    {
        IReadOnlyList<int> value = [];
        QuasarOption<int>[] items = [new(1, "One"), new(2, "Two"), new(3, "Three")];
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMultiSelect<int>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.Value, [2])
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<int>>(this, next => value = next)));

        var boxes = cut.FindAll("input[type=checkbox]");
        Assert.False(boxes[0].HasAttribute("checked"));
        Assert.True(boxes[1].HasAttribute("checked"));

        await boxes[2].ChangeAsync(true);

        Assert.Equal([2, 3], value);

        // The chip group looks its chips up in the same kind of set.
        IReadOnlyList<int> chips = [];
        using var group = context.Render<QuasarChipGroup<int>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.Multiple, true)
            .Add(x => x.Value, [2])
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<int>>(this, next => chips = next)));

        Assert.Equal(["false", "true", "false"], group.FindAll("button.quasar-chip-action").Select(chip => chip.GetAttribute("aria-pressed")), StringComparer.Ordinal);

        await group.FindAll("button.quasar-chip-action")[2].ClickAsync();

        Assert.Equal([2, 3], chips);
    }
}
