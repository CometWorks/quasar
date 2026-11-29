using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The integration pass: every input field resets the browser's typed text when it locks (masked and date fields too), and
/// every translatable text of the kit falls back to its default instead of throwing when the page passes null, blank or a
/// template that is not a valid format.
/// </summary>
public sealed class QuasarIntegrationVerificationTests
{
    private static readonly string[] Slides = ["iv-one", "iv-two"];
    private static readonly string[] Names = ["iv-a", "iv-b"];

    [Fact]
    public async Task LockingAMaskedFieldResetsTheBrowsersTextToTheDrawnValue()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMaskedField>(parameters => parameters
            .Add(p => p.Id, "iv-masked")
            .Add(p => p.Mask, "00-00")
            .Add(p => p.Value, "12-34"));

        cut.Render(parameters => parameters.Add(p => p.ReadOnly, true));

        var reset = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.resetInputValue");
        Assert.Equal("iv-masked", reset.Arguments[0]);
        Assert.Equal("12-34", reset.Arguments[1]);
    }

    [Fact]
    public async Task LockingADateFieldResetsTheBrowsersTextToTheFormattedValue()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDateField>(parameters => parameters
            .Add(p => p.Id, "iv-date")
            .Add(p => p.Value, new DateOnly(2026, 3, 9)));
        var drawn = cut.Find("input").GetAttribute("value");

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));

        var reset = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.resetInputValue");
        Assert.Equal("iv-date", reset.Arguments[0]);
        Assert.Equal(drawn, reset.Arguments[1]);
    }

    [Fact]
    public async Task AFieldThatIsAlreadyLockedDoesNotResetAgainOnTheNextRender()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Id, "iv-text")
            .Add(p => p.Value, "iv-kept"));

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));
        cut.Render(parameters => parameters.Add(p => p.Disabled, true).Add(p => p.Label, "iv-label"));

        Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.resetInputValue");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void TextFillUsesTheDefaultForAMissingText(string? template)
    {
        Assert.Equal("Move iv-x up", QuasarText.Fill(template, "Move {0} up", "iv-x"));
        Assert.Equal("Page 2 of 5", QuasarText.Format(template, "Page {0} of {1}", 2, 5));
    }

    [Fact]
    public void TextFillReplacesLastFirstAndTreatsANullValueAsEmpty()
    {
        Assert.Equal("iv-{1} moved to 3", QuasarText.Fill("{0} moved to {1}", "x", "iv-{1}", "3"));
        Assert.Equal("Sorted by , ascending", QuasarText.Fill("Sorted by {0}, {1}", "x", null, "ascending"));
    }

    [Fact]
    public void TextFormatShowsATemplateThatIsNotAValidFormatAsItIs()
    {
        Assert.Equal("{0 broken", QuasarText.Format("{0 broken", "x", 1));
    }

    [Fact]
    public async Task ACarouselWithNullSlideTextsUsesTheDefaults()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCarousel<string>>(parameters => parameters
            .Add(p => p.Label, "iv-gallery")
            .Add(p => p.Items, Slides)
            .Add(p => p.SlideLabel, null!)
            .Add(p => p.GoToSlideLabel, null!)
            .Add(p => p.ItemTemplate, item => builder => builder.AddContent(0, item)));

        Assert.Equal("1 of 2", cut.FindAll(".quasar-carousel-slide")[0].GetAttribute("aria-label"));
        Assert.Equal("Go to slide 2", cut.FindAll(".quasar-carousel-dot")[1].GetAttribute("aria-label"));
    }

    [Fact]
    public async Task AReorderListWithNullMoveTextsUsesTheDefaults()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarReorderList<string>>(parameters => parameters
            .Add(p => p.Label, "iv-order")
            .Add(p => p.Items, Names)
            .Add(p => p.MoveUpLabel, null!)
            .Add(p => p.MoveDownLabel, " ")
            .Add(p => p.ItemTemplate, item => builder => builder.AddContent(0, item)));

        var buttons = cut.FindAll(".quasar-reorder-actions button");
        Assert.Contains(buttons, b => string.Equals(b.GetAttribute("title"), "Move iv-b up", StringComparison.Ordinal));
        Assert.Contains(buttons, b => string.Equals(b.GetAttribute("title"), "Move iv-a down", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TabsWithANullCloseTextUseTheDefault()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarTabItem[] tabs = [new("iv-t1", "iv-first", builder => builder.AddContent(0, "one"))];
        using var cut = context.Render<QuasarTabs>(parameters => parameters
            .Add(p => p.Tabs, tabs)
            .Add(p => p.CloseLabelFormat, null!)
            .Add(p => p.OnClose, EventCallback.Factory.Create<string>(this, _ => { })));

        Assert.Equal("Close iv-first", cut.Find(".quasar-tab-close").GetAttribute("title"));
    }

    private sealed class Row
    {
        public string Name { get; init; } = string.Empty;
    }

    [Fact]
    public async Task ATableAnnouncementWithANullTextUsesTheDefault()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        Row[] rows = [new() { Name = "iv-row" }];
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters.Add(p => p.Items, rows));

        await cut.InvokeAsync(() => cut.Instance.Announce(null, "Page {0} of {1}", "2", "7"));

        Assert.Equal("Page 2 of 7", cut.Instance._announcement?.TrimEnd('\u200B'));
    }
}
