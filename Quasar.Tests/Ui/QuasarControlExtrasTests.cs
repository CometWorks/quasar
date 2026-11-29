using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarControlExtrasTests
{
    private sealed record Node(string Id, List<Node> Kids);

    private static readonly QuasarOption<string>[] Fruit = [new("a", "Apple"), new("b", "Banana"), new("c", "Cherry")];

    [Fact]
    public async Task ChipGroupSelectsOneChipAtATimeByDefault()
    {
        IReadOnlyList<string> value = [];
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarChipGroup<string>>(p => p
            .Add(x => x.Items, Fruit)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<string>>(this, next => value = next)));

        await cut.FindAll("button.quasar-chip-action")[0].ClickAsync();
        Assert.Equal(["a"], value, StringComparer.Ordinal);

        await cut.FindAll("button.quasar-chip-action")[2].ClickAsync();
        Assert.Equal(["c"], value, StringComparer.Ordinal);

        await cut.FindAll("button.quasar-chip-action")[2].ClickAsync();
        Assert.Empty(value);
    }

    [Fact]
    public async Task ChipGroupWithMultipleKeepsOptionOrder()
    {
        IReadOnlyList<string> value = [];
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarChipGroup<string>>(p => p
            .Add(x => x.Items, Fruit)
            .Add(x => x.Multiple, true)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<string>>(this, next => value = next)));

        await cut.FindAll("button.quasar-chip-action")[2].ClickAsync();
        await cut.FindAll("button.quasar-chip-action")[0].ClickAsync();

        Assert.Equal(["a", "c"], value, StringComparer.Ordinal);
    }

    [Fact]
    public void ChipGroupMarksSelectedChipsAsPressed()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarChipGroup<string>>(p => p
            .Add(x => x.Items, Fruit)
            .Add(x => x.Value, ["b"]));

        var pressed = cut.FindAll("button.quasar-chip-action").Select(b => b.GetAttribute("aria-pressed")).ToArray();
        Assert.Equal(["false", "true", "false"], pressed, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RangeSliderKeepsTheLowerThumbBelowTheUpperOne()
    {
        QuasarRange value = new(20, 60);
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarRangeSlider>(p => p
            .Add(x => x.Value, value)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarRange>(this, next => value = next)));

        var inputs = cut.FindAll("input[type=range]");
        Assert.Equal("Minimum", inputs[0].GetAttribute("aria-label"));
        Assert.Equal("Maximum", inputs[1].GetAttribute("aria-label"));

        await inputs[0].ChangeAsync("80");
        Assert.Equal(new QuasarRange(60, 60), value);

        // The upper thumb moves first, so the pulled-down value below shows a change, not an event that was ignored.
        await cut.FindAll("input[type=range]")[1].ChangeAsync("70");
        Assert.Equal(new QuasarRange(60, 70), value);

        await cut.FindAll("input[type=range]")[1].ChangeAsync("10");
        Assert.Equal(new QuasarRange(60, 60), value);
    }

    [Fact]
    public void RangeSliderShowsTheRangeAndTicks()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarRangeSlider>(p => p
            .Add(x => x.Value, new QuasarRange(10, 40))
            .Add(x => x.Unit, "%")
            .Add(x => x.Ticks, 10));

        Assert.Contains("10% – 40%", cut.Find("output").TextContent, StringComparison.Ordinal);
        Assert.Contains("--quasar-slider-ticks:10", cut.Find(".quasar-range-track").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public void SliderTicksBecomeAStyleVariable()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSlider>(p => p.Add(x => x.Ticks, 4));

        Assert.Contains("--quasar-slider-ticks:4", cut.Find(".quasar-slider-row").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TreeLoadsChildrenWhenAnItemIsOpened()
    {
        var root = new Node("root", []);
        var expanded = new List<string>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, [root])
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Text, node => node.Id)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.HasChildren, node => node.Kids.Count == 0 && node.Id == "root")
            .Add(x => x.OnExpand, EventCallback.Factory.Create<Node>(this, node =>
            {
                expanded.Add(node.Id);
                node.Kids.Add(new Node("child", []));
            })));

        Assert.Equal("false", cut.Find("[role=treeitem]").GetAttribute("aria-expanded"));

        await cut.Find(".quasar-tree-toggle").ClickAsync();

        Assert.Equal(["root"], expanded, StringComparer.Ordinal);
        Assert.Equal(2, cut.FindAll("[role=treeitem]").Count);
    }

    [Fact]
    public void TreeDrawsAnItemListedAsItsOwnChildOnceInsteadOfLoopingForever()
    {
        var loop = new Node("loop", []);
        loop.Kids.Add(loop);

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Loop")
            .Add(x => x.Items, [loop])
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.InitiallyExpanded, ["loop"]));

        // An item listed as its own child is a loop: it is drawn once, with nothing under it to open.
        var item = Assert.Single(cut.FindAll("[role=treeitem]"));
        Assert.Null(item.GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll("[role=group]"));
    }

    [Fact]
    public async Task TreeCheckboxesRaiseTheTickedKeys()
    {
        IReadOnlyCollection<string> ticked = [];
        Node[] items = [new("one", []), new("two", [])];
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, items)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Text, node => node.Id)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.ShowCheckboxes, true)
            .Add(x => x.CheckedKeysChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, next => ticked = next)));

        await cut.FindAll(".quasar-tree-check")[1].ChangeAsync(true);

        Assert.Equal(["two"], ticked, StringComparer.Ordinal);
        Assert.Equal("two", cut.FindAll(".quasar-tree-check")[1].GetAttribute("aria-label"));
    }

    [Fact]
    public async Task StepperShowsTheCurrentStepContentAndMovesWithItsButtons()
    {
        var index = 0;
        var finished = 0;
        await using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        QuasarStepItem[] steps =
        [
            new("One") { Content = builder => builder.AddContent(0, "First panel") },
            new("Two") { Content = builder => builder.AddContent(0, "Second panel") },
        ];
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, steps)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndex, index)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, next => index = next))
            .Add(x => x.OnFinish, EventCallback.Factory.Create(this, () => finished++)));

        Assert.Equal("First panel", cut.Find(".quasar-step-panel").TextContent);

        await cut.FindAll(".quasar-step-actions button")[1].ClickAsync();
        Assert.Equal(1, index);

        cut.Render(p => p.Add(x => x.ActiveIndex, 1));
        await cut.FindAll(".quasar-step-actions button")[1].ClickAsync();
        Assert.Equal(1, finished);
    }

    [Fact]
    public void StepperNextStaysDisabledUntilTheStepIsValid()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One"), new QuasarStepItem("Two")])
            .Add(x => x.ShowButtons, true)
            .Add(x => x.CanAdvance, false));

        Assert.True(cut.FindAll(".quasar-step-actions button")[1].HasAttribute("disabled"));
    }

    [Fact]
    public void CarouselWithoutAutoplayRegistersNoPointerHandlersAndNoPauseButton()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Items, ["a", "b"]));

        Assert.DoesNotContain("blazor:onmouseenter", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("[aria-label='Pause slideshow']"));
    }

    [Fact]
    public async Task CarouselWithAutoplayHasAPauseButtonThatTogglesToPlay()
    {
        // The autoplay timer runs on a fake clock that the test never moves, so no real timer is left running.
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.AutoPlayMilliseconds, 600_000)
            .Add(x => x.Items, ["a", "b"]));

        Assert.Equal("off", cut.Find(".quasar-carousel-viewport").GetAttribute("aria-live"));

        await cut.Find("[aria-label='Pause slideshow']").ClickAsync();

        Assert.NotEmpty(cut.FindAll("[aria-label='Start slideshow']"));
        Assert.Equal("polite", cut.Find(".quasar-carousel-viewport").GetAttribute("aria-live"));
    }

    [Fact]
    public void SkeletonTableDrawsTheRequestedGridAndIsAnnounced()
    {
        using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarSkeletonTable>(p => p
            .Add(x => x.Rows, 3)
            .Add(x => x.Columns, 5));

        Assert.Equal(3, cut.FindAll(".quasar-skeleton-table-row").Count);
        Assert.Equal(15, cut.FindAll(".quasar-skeleton").Count);
        Assert.Equal("Loading", cut.Find("[role=status] .quasar-sr-only").TextContent);
    }

    [Fact]
    public void SkeletonTableClampsAbsurdSizes()
    {
        using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarSkeletonTable>(p => p
            .Add(x => x.Rows, 100_000)
            .Add(x => x.Columns, 100_000));

        Assert.Equal(50 * 12, cut.FindAll(".quasar-skeleton").Count);
    }
}
