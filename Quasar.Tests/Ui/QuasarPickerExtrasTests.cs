using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarPickerExtrasTests
{
    private static readonly DateOnly March15 = new(2026, 3, 15);

    [Fact]
    public async Task ColorFieldTakesTypedHexAndShowsItInThePicker()
    {
        QuasarColor value = default;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarColorPicker>(p => p
            .Add(x => x.Value, new QuasarColor(0, 0, 0, 255))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarColor>(this, next => value = next)));

        await cut.Find(".quasar-colorpick-text").ChangeAsync("#00C0FD");

        Assert.Equal(new QuasarColor(0, 192, 253, 255), value);
        Assert.Equal("#00c0fd", cut.Find("input[type=color]").GetAttribute("value"));
    }

    [Fact]
    public async Task ColorFieldExplainsTextThatIsNotAColor()
    {
        var changes = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarColorPicker>(p => p
            .Add(x => x.Value, new QuasarColor(1, 2, 3, 255))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarColor>(this, _ => changes++)));

        await cut.Find(".quasar-colorpick-text").ChangeAsync("banana");

        // The explanation is one of the field's messages, in its polite live region, and the text box points at it.
        Assert.Equal(0, changes);
        var message = cut.Find("[aria-live=polite] .quasar-input-error");
        Assert.Contains("Enter a colour", message.TextContent, StringComparison.Ordinal);
        Assert.Equal("true", cut.Find(".quasar-colorpick-text").GetAttribute("aria-invalid"));
        Assert.Contains(message.Id!, cut.Find(".quasar-colorpick-text").GetAttribute("aria-describedby")!.Split(' '), StringComparer.Ordinal);
        Assert.False(cut.Instance.IsValid);
    }

    [Fact]
    public async Task ColorFieldIgnoresOpacityUnlessAllowed()
    {
        QuasarColor value = default;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarColorPicker>(p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarColor>(this, next => value = next)));

        Assert.Empty(cut.FindAll(".quasar-colorpick-alpha"));
        await cut.Find(".quasar-colorpick-text").ChangeAsync("#11223344");

        Assert.Equal(new QuasarColor(0x11, 0x22, 0x33, 255), value);
    }

    [Fact]
    public async Task ColorFieldWithAlphaKeepsEightDigits()
    {
        QuasarColor value = default;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarColorPicker>(p => p
            .Add(x => x.AllowAlpha, true)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarColor>(this, next => value = next)));

        await cut.Find(".quasar-colorpick-text").ChangeAsync("#11223344");
        Assert.Equal(new QuasarColor(0x11, 0x22, 0x33, 0x44), value);

        await cut.Find(".quasar-colorpick-alpha").ChangeAsync(255);
        Assert.Equal(255, value.A);
    }

    [Fact]
    public async Task ColorSwatchesSkipTextThatIsNotAColorAndPickOnClick()
    {
        QuasarColor value = default;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarColorPicker>(p => p
            .Add(x => x.Swatches, ["#ff0000", "nope", "rgb(0, 0, 255)"])
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarColor>(this, next => value = next)));

        var swatches = cut.FindAll(".quasar-colorpick-swatch");
        Assert.Equal(2, swatches.Count);

        await swatches[1].ClickAsync();
        Assert.Equal(new QuasarColor(0, 0, 255, 255), value);
    }

    [Fact]
    public void CalendarShowsTheMonthOfItsValueAndMarksTheSelectedDay()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, March15));

        Assert.Equal(March15.ToString("MMMM yyyy", CultureInfo.CurrentCulture), cut.Find(".quasar-calendar-title").TextContent);
        Assert.Equal(31, cut.FindAll(".quasar-calendar-day").Count);
        var selected = cut.Find(".quasar-calendar-day.is-selected");
        Assert.Equal("15", selected.TextContent);
        Assert.Equal("0", selected.GetAttribute("tabindex"));
    }

    [Fact]
    public async Task CalendarPicksADateAndRefusesADisabledOne()
    {
        DateOnly? picked = null;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p
            .Add(x => x.Value, March15)
            .Add(x => x.DisabledDate, day => day.Day == 20)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, day => picked = day)));

        await cut.FindAll(".quasar-calendar-day")[19].ClickAsync();
        Assert.Null(picked);
        Assert.Equal("true", cut.FindAll(".quasar-calendar-day")[19].GetAttribute("aria-disabled"));

        await cut.FindAll(".quasar-calendar-day")[9].ClickAsync();
        Assert.Equal(new DateOnly(2026, 3, 10), picked);
    }

    [Fact]
    public void CalendarDimsDatesOutsideMinAndMax()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p
            .Add(x => x.Value, March15)
            .Add(x => x.Min, new DateOnly(2026, 3, 10))
            .Add(x => x.Max, new DateOnly(2026, 3, 20)));

        Assert.Equal(9 + 11, cut.FindAll(".quasar-calendar-day.is-disabled").Count);
    }

    [Fact]
    public async Task CalendarMovesByMonthWithItsButtons()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, March15));

        await cut.Find("button[aria-label='Next month']").ClickAsync();

        Assert.Equal(new DateOnly(2026, 4, 1).ToString("MMMM yyyy", CultureInfo.CurrentCulture), cut.Find(".quasar-calendar-title").TextContent);
        Assert.Equal(30, cut.FindAll(".quasar-calendar-day").Count);
    }

    [Fact]
    public async Task CalendarArrowKeysMoveTheFocusedDay()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, March15));

        await cut.Find("table").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal("16", cut.Find(".quasar-calendar-day[tabindex='0']").TextContent);

        await cut.Find("table").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal("23", cut.Find(".quasar-calendar-day[tabindex='0']").TextContent);

        await cut.Find("table").KeyDownAsync(new KeyboardEventArgs { Key = "PageDown" });
        Assert.Equal(new DateOnly(2026, 4, 1).ToString("MMMM yyyy", CultureInfo.CurrentCulture), cut.Find(".quasar-calendar-title").TextContent);
        Assert.Equal("23", cut.Find(".quasar-calendar-day[tabindex='0']").TextContent);
    }

    [Fact]
    public async Task DateRangeFieldPullsTheOtherEndAlongWhenTheyCross()
    {
        QuasarDateRange value = new(new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 20));
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDateRangeField>(p => p
            .Add(x => x.Value, value)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<QuasarDateRange>(this, next => value = next)));

        var inputs = cut.FindAll("input[type=date]");
        Assert.Equal(2, inputs.Count);
        Assert.Null(inputs[1].GetAttribute("min"));

        await inputs[0].ChangeAsync("2026-03-25");

        Assert.Equal(new DateOnly(2026, 3, 25), value.Start);
        Assert.Equal(new DateOnly(2026, 3, 25), value.End);
    }

    [Fact]
    public async Task DateRangeFieldRejectsADisabledDate()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDateRangeField>(p => p
            .Add(x => x.Value, new QuasarDateRange(new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 11)))
            .Add(x => x.DisabledDate, day => day.DayOfWeek == DayOfWeek.Sunday));

        // A range of weekdays passes: the check has run (the rule answers at once) and found nothing.
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.True(cut.Instance.IsValid);
        Assert.DoesNotContain("Choose dates", cut.Markup, StringComparison.Ordinal);

        // A range that starts on a Sunday fails with the message.
        cut.Render(p => p.Add(x => x.Value, new QuasarDateRange(new DateOnly(2026, 3, 8), new DateOnly(2026, 3, 11))));
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        Assert.False(cut.Instance.IsValid);
        Assert.Contains("Choose dates that are available.", cut.Markup, StringComparison.Ordinal);
    }
}
