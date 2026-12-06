using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarTemporalFieldTests
{
    [Fact]
    public void DateFieldRendersANativeDateInputWithInvariantText()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.Label, "From")
            .Add(p => p.Value, new DateOnly(2026, 3, 9))
            .Add(p => p.Min, new DateOnly(2026, 1, 1))
            .Add(p => p.Max, new DateOnly(2026, 12, 31)));

        var input = cut.Find("input");
        Assert.Equal("date", input.GetAttribute("type"));
        Assert.Equal("2026-03-09", input.GetAttribute("value"));
        Assert.Equal("2026-01-01", input.GetAttribute("min"));
        Assert.Equal("2026-12-31", input.GetAttribute("max"));
        Assert.Equal(input.Id, cut.Find("label").GetAttribute("for"));
    }

    [Fact]
    public void DateChangeCommitsTheParsedDate()
    {
        DateOnly? committed = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, value => committed = value)));

        cut.Find("input").Change("2026-07-04");

        Assert.Equal(new DateOnly(2026, 7, 4), committed);
    }

    [Fact]
    public void EmptyDateCommitsNullWhenTheFieldLosesFocus()
    {
        DateOnly? committed = new DateOnly(2026, 1, 1);
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.Value, new DateOnly(2026, 1, 1))
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, value => committed = value)));

        cut.Find("input").Change(string.Empty);
        // Emptying a segment while typing is not a request to clear the date.
        Assert.Equal(new DateOnly(2026, 1, 1), committed);

        cut.Find("input").TriggerEvent("onblur", new Microsoft.AspNetCore.Components.Web.FocusEventArgs());

        Assert.Null(committed);
    }

    [Fact]
    public void TheFirstDigitsOfAYearAreNotCommitted()
    {
        var commits = new List<DateOnly?>();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, value => commits.Add(value))));

        // A browser raises change for each of these while a year is typed.
        cut.Find("input").Change("0002-10-05");
        cut.Find("input").Change("0020-10-05");
        cut.Find("input").Change("0202-10-05");
        Assert.Empty(commits);

        cut.Find("input").Change("2026-10-05");

        Assert.Equal(new DateOnly?[] { new DateOnly(2026, 10, 5) }, commits);
    }

    [Fact]
    public void AClampedValueIsCommittedAndStillShownAfterTheFieldLosesFocus()
    {
        DateOnly? committed = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.Min, new DateOnly(2026, 1, 1))
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, value => committed = value)));

        // The value outside the range is held while the user may still be typing; leaving the field commits it raised.
        cut.Find("input").Change("2025-06-01");
        Assert.Null(committed);

        cut.Find("input").TriggerEvent("onblur", new Microsoft.AspNetCore.Components.Web.FocusEventArgs());

        Assert.Equal(new DateOnly(2026, 1, 1), committed);
        Assert.Equal("2026-01-01", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public void DateOutsideTheRangeIsClamped()
    {
        DateOnly? committed = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.Min, new DateOnly(2026, 1, 1))
            .Add(p => p.Max, new DateOnly(2026, 12, 31))
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, value => committed = value)));

        cut.Find("input").Change("2030-05-05");
        cut.Find("input").TriggerEvent("onblur", new Microsoft.AspNetCore.Components.Web.FocusEventArgs());

        Assert.Equal(new DateOnly(2026, 12, 31), committed);
    }

    [Fact]
    public void UnparseableTextCommitsNothing()
    {
        var commits = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.Value, new DateOnly(2026, 2, 2))
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, _ => commits++)));

        cut.Find("input").Change("not a date");

        Assert.Equal(0, commits);
    }

    [Fact]
    public void TimeFieldShowsHoursAndMinutesByDefault()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTimeOnlyField>(parameters => parameters
            .Add(p => p.Value, new TimeOnly(9, 5, 30)));

        var input = cut.Find("input");
        Assert.Equal("time", input.GetAttribute("type"));
        Assert.Equal("09:05", input.GetAttribute("value"));
        Assert.Null(input.GetAttribute("step"));
    }

    [Fact]
    public void TimeFieldWithASubMinuteStepKeepsSeconds()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTimeOnlyField>(parameters => parameters
            .Add(p => p.StepSeconds, 1)
            .Add(p => p.Value, new TimeOnly(9, 5, 30)));

        var input = cut.Find("input");
        Assert.Equal("09:05:30", input.GetAttribute("value"));
        Assert.Equal("1", input.GetAttribute("step"));
    }

    [Theory]
    [InlineData("13:45", 13, 45, 0)]
    [InlineData("13:45:20", 13, 45, 20)]
    public void TimeChangeCommitsTheParsedTime(string text, int hour, int minute, int second)
    {
        TimeOnly? committed = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTimeOnlyField>(parameters => parameters
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<TimeOnly?>(this, value => committed = value)));

        cut.Find("input").Change(text);

        Assert.Equal(new TimeOnly(hour, minute, second), committed);
    }

    [Fact]
    public void ClearEmptiesTheField()
    {
        DateOnly? committed = new DateOnly(2026, 1, 1);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.Clearable, true)
            .Add(p => p.Value, new DateOnly(2026, 1, 1))
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, value => committed = value)));

        cut.Find(".quasar-input-action.is-clear").Click();

        Assert.Null(committed);
    }

    [Fact]
    public void RequiredEmptyDateShowsTheMessage()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateOnlyField>(parameters => parameters
            .Add(p => p.Required, true));

        cut.Find("input").TriggerEvent("onblur", new Microsoft.AspNetCore.Components.Web.FocusEventArgs());

        cut.WaitForAssertion(() => Assert.Contains(
            "This field is required.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal));
    }

    [Fact]
    public void ANonPositiveStepDoesNotShowSeconds()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTimeOnlyField>(parameters => parameters
            .Add(p => p.StepSeconds, 0)
            .Add(p => p.Value, new TimeOnly(9, 5, 30)));

        var input = cut.Find("input");
        Assert.Equal("09:05", input.GetAttribute("value"));
        Assert.Null(input.GetAttribute("step"));
    }
}
