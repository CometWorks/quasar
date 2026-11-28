using System.Globalization;
using Bunit;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarCalendarWeekNumberTests
{
    private static readonly int[] Expected1 = [44, 45, 46, 47, 48, 49];
    private static readonly int[] Expected2 = [53, 1, 2, 3, 4];
    private static readonly int[] Expected3 = [45, 46, 47, 48, 49];
    private static readonly int[] Expected4 = [1, 2, 3, 4, 5, 6];
    private static readonly int[] Expected5 = [44, 45, 46, 47, 48];

    // A culture built from the invariant one, so the week rules do not depend on the machine's culture data.
    private static CultureInfo Culture(DayOfWeek first, CalendarWeekRule rule)
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.DateTimeFormat.FirstDayOfWeek = first;
        culture.DateTimeFormat.CalendarWeekRule = rule;
        return culture;
    }

    private static IRenderedComponent<QuasarCalendar> Render(
        BunitContext context,
        CultureInfo culture,
        DateOnly value,
        Action<ComponentParameterCollectionBuilder<QuasarCalendar>>? extra = null)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = culture;
        try
        {
            return context.Render<QuasarCalendar>(parameters =>
            {
                parameters.Add(p => p.Value, value).Add(p => p.ShowWeekNumbers, true);
                extra?.Invoke(parameters);
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static int[] Numbers(IRenderedComponent<QuasarCalendar> cut) =>
        cut.FindAll("tbody th[scope=row] span[aria-hidden=true]")
            .Select(span => int.Parse(span.TextContent.Trim(), CultureInfo.InvariantCulture))
            .ToArray();

    [Fact]
    public void AnIsoCultureNumbersTheWeeksByTheIsoRule()
    {
        // November 2026 starts on a Sunday, so the first row is the last ISO week of October.
        using var context = new BunitContext();
        using var cut = Render(context, Culture(DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek), new DateOnly(2026, 11, 15));

        Assert.Equal(Expected1, Numbers(cut));
    }

    [Fact]
    public void TheIsoWeekAcrossTheNewYearIsWeek53OfTheOldYear()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Culture(DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek), new DateOnly(2027, 1, 15));

        Assert.Equal(Expected2, Numbers(cut));
    }

    [Fact]
    public void ACultureThatCountsTheWeekWithJanuaryFirstNumbersByThatRule()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Culture(DayOfWeek.Sunday, CalendarWeekRule.FirstDay), new DateOnly(2026, 11, 15));

        Assert.Equal(Expected3, Numbers(cut));
    }

    [Fact]
    public void TheWeekWithJanuaryFirstIsWeek1WhateverDayItStartsOn()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Culture(DayOfWeek.Sunday, CalendarWeekRule.FirstDay), new DateOnly(2027, 1, 15));

        Assert.Equal(Expected4, Numbers(cut));
    }

    [Fact]
    public void TheFirstFullWeekRuleNumbersFromTheFirstFullWeek()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Culture(DayOfWeek.Sunday, CalendarWeekRule.FirstFullWeek), new DateOnly(2026, 11, 15));

        Assert.Equal(Expected5, Numbers(cut));
    }

    [Fact]
    public void ExplicitFirstDayOfWeekChangesTheRowsAndTheNumbers()
    {
        // The culture says Sunday, the page says Monday: the rows start on Monday, and a Monday week is numbered by the ISO rule
        // only when the culture also counts four-day weeks.
        using var context = new BunitContext();
        using var cut = Render(
            context,
            Culture(DayOfWeek.Sunday, CalendarWeekRule.FirstFourDayWeek),
            new DateOnly(2026, 11, 15),
            p => p.Add(x => x.FirstDayOfWeek, DayOfWeek.Monday));

        Assert.Equal(Expected1, Numbers(cut));
    }

    [Fact]
    public void EachRowHeaderCarriesTheSpokenWeekAndTheNumberIsHiddenFromTheScreenReader()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Culture(DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek), new DateOnly(2026, 11, 15));

        var header = cut.FindAll("tbody th[scope=row]")[1];
        Assert.Equal("45", header.QuerySelector("span[aria-hidden=true]")!.TextContent.Trim());
        Assert.Equal("Week 45", header.QuerySelector(".quasar-sr-only")!.TextContent.Trim());
        // The short heading is drawn; the full word is what a screen reader says for the column.
        Assert.Equal("Wk", cut.Find("thead th.quasar-calendar-week-head span[aria-hidden=true]").TextContent.Trim());
        Assert.Equal("Week", cut.Find("thead th.quasar-calendar-week-head .quasar-sr-only").TextContent.Trim());
        Assert.Contains("has-week-numbers", cut.Find("div.quasar-calendar").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void TheLabelAndTheHeadingAreTranslatable()
    {
        using var context = new BunitContext();
        using var cut = Render(
            context,
            Culture(DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek),
            new DateOnly(2026, 11, 15),
            p => p.Add(x => x.WeekLabel, "KW {0}").Add(x => x.WeekHeader, "KW").Add(x => x.WeekHeaderName, "Kalenderwoche"));

        Assert.Equal("KW 45", cut.FindAll("tbody th[scope=row] .quasar-sr-only")[1].TextContent.Trim());
        Assert.Equal("KW", cut.Find("thead th.quasar-calendar-week-head span[aria-hidden=true]").TextContent.Trim());
        Assert.Equal("Kalenderwoche", cut.Find("thead th.quasar-calendar-week-head .quasar-sr-only").TextContent.Trim());
    }

    [Fact]
    public void ABrokenLabelFormatDoesNotThrow()
    {
        using var context = new BunitContext();
        using var cut = Render(
            context,
            Culture(DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek),
            new DateOnly(2026, 11, 15),
            p => p.Add(x => x.WeekLabel, "{0 broken"));

        Assert.Equal("{0 broken", cut.FindAll("tbody th[scope=row] .quasar-sr-only")[0].TextContent.Trim());
    }

    [Fact]
    public void WithoutTheParameterThereIsNoWeekColumn()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, new DateOnly(2026, 11, 15)));

        Assert.Empty(cut.FindAll("th[scope=row]"));
        Assert.Empty(cut.FindAll("th.quasar-calendar-week-head"));
        Assert.Equal(7, cut.FindAll("thead th").Count);
        Assert.DoesNotContain("has-week-numbers", cut.Find("div.quasar-calendar").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void TheDayButtonsAreStillTheOnlyFocusableCells()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Culture(DayOfWeek.Monday, CalendarWeekRule.FirstFourDayWeek), new DateOnly(2026, 11, 15));

        Assert.Equal(30, cut.FindAll("button.quasar-calendar-day").Count);
        Assert.Empty(cut.FindAll("th button"));
    }
}
