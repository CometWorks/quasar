using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarFieldExtrasTests
{
    [Fact]
    public void CounterShowsLengthAndLimit()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Value, "abc")
            .Add(x => x.MaxLength, 10)
            .Add(x => x.ShowCounter, true));

        Assert.Equal("3 / 10", cut.Find(".quasar-input-counter").TextContent);
    }

    [Fact]
    public async Task CounterFollowsTheTextWhileTypingBeforeItIsCommitted()
    {
        // An Immediate field commits after a short pause. On a fake clock the pause does not pass until the test moves it, so the
        // counter below can only come from the uncommitted text.
        var committed = new QuasarSyncList<string>();
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Immediate, true)
            .Add(x => x.MaxLength, 10)
            .Add(x => x.ShowCounter, true)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, committed.Add)));

        await cut.Find("input").InputAsync("abcd");

        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal("4 / 10", cut.Find(".quasar-input-counter").TextContent);
        Assert.Equal(0, committed.Count);

        // The positive control: once the pause passes, the same text is committed, so the zero above was the pause.
        time.Advance(TimeSpan.FromMinutes(1));
        await cut.WaitForAssertionAsync(() => Assert.Equal(["abcd"], committed.Snapshot()));
    }

    [Fact]
    public void CounterIsAbsentByDefault()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(p => p.Add(x => x.Value, "abc"));

        Assert.Empty(cut.FindAll(".quasar-input-counter"));
    }

    [Fact]
    public void AutoGrowMarksTheTextareaAndLimitsItsLines()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Multiline, true)
            .Add(x => x.AutoGrow, true)
            .Add(x => x.MaxLines, 6));

        var area = cut.Find("textarea");
        Assert.Contains("quasar-input-autogrow", area.ClassList, StringComparer.Ordinal);
        Assert.Contains("--quasar-input-max-lines:6", area.GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DebounceMillisecondsSetsThePauseBeforeAnImmediateCommit()
    {
        // On a fake clock: the commit comes exactly when the set pause has passed, not at the default 300 ms.
        var values = new List<string>();
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Immediate, true)
            .Add(x => x.DebounceMilliseconds, 1000)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, values.Add)));

        await cut.Find("input").InputAsync("slow");
        time.Advance(TimeSpan.FromMilliseconds(999));
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Empty(values);

        time.Advance(TimeSpan.FromMilliseconds(1));
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Equal(["slow"], values);
    }

    [Fact]
    public async Task ADebounceOfZeroCommitsWithoutWaitingForTheClock()
    {
        var values = new List<string>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarTextField>(p => p
            .Add(x => x.Immediate, true)
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(this, values.Add)));

        await cut.Find("input").InputAsync("fast");
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Equal(["fast"], values);
    }

    [Fact]
    public async Task NumberInCultureModeReadsAndShowsThatCulture()
    {
        var german = QuasarTestCultures.Get("de-DE");
        double value = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarNumberField<double>>(p => p
            .Add(x => x.Value, 1234.5)
            .Add(x => x.Culture, german)
            .Add(x => x.Format, "N2")
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<double>(this, next => value = next)));

        var input = cut.Find("input");
        Assert.Equal("text", input.GetAttribute("type"));
        Assert.Equal("1.234,50", input.GetAttribute("value"));

        await input.ChangeAsync("2.000,25");

        Assert.Equal(2000.25, value);
    }

    [Fact]
    public void NumberWithoutACultureStaysANativeNumberInput()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarNumberField<int>>(p => p.Add(x => x.Value, 5));

        Assert.Equal("number", cut.Find("input").GetAttribute("type"));
    }

    [Fact]
    public async Task SelectGroupsOptionsUnderTheirHeading()
    {
        QuasarOption<int>[] items =
        [
            new(1, "Alpha") { Group = "Letters" },
            new(2, "One"),
            new(3, "Beta") { Group = "Letters" },
        ];

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarSelect<int>>(p => p.Add(x => x.Items, items));

        var group = Assert.Single(cut.FindAll("optgroup"));
        Assert.Equal("Letters", group.GetAttribute("label"));
        Assert.Equal(2, group.QuerySelectorAll("option").Length);
        Assert.Equal(3, cut.FindAll("option").Count);
    }

    [Fact]
    public async Task ClearableSelectOffersAnEmptyChoiceThatClearsTheValue()
    {
        int? value = 2;
        QuasarOption<int?>[] items = [new(1, "One"), new(2, "Two")];

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarSelect<int?>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.Value, value)
            .Add(x => x.Clearable, true)
            .Add(x => x.EmptyText, "Nothing")
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, next => value = next)));

        Assert.Equal("Nothing", cut.Find("option[value='']").TextContent);

        await cut.Find("select").ChangeAsync(string.Empty);

        Assert.Null(value);
    }

    [Fact]
    public async Task ComboboxPicksAnOptionByItsText()
    {
        int? value = null;
        QuasarOption<int?>[] items = [new(1, "Alpha"), new(2, "Beta")];

        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarCombobox<int?>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, next => value = next)));

        await TypeThroughTheSearchPauseAsync(cut, time, "beta");
        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, value));
    }

    [Fact]
    public async Task ComboboxRejectsTextThatMatchesNoOption()
    {
        QuasarOption<int?>[] items = [new(1, "Alpha")];

        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarCombobox<int?>>(p => p.Add(x => x.Items, items));

        await TypeThroughTheSearchPauseAsync(cut, time, "zzz");
        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());

        await cut.WaitForAssertionAsync(() =>
            Assert.Contains("Choose one of the options.", cut.Markup, StringComparison.Ordinal));
    }

    // The combobox's search pause (150 ms by default) runs on the fake clock and the typing event lasts through it, so the
    // event's task is kept, the clock is moved past the pause, and only then is the task awaited. The commit pause is longer
    // and is not reached, so only the blur commits.
    private static async Task TypeThroughTheSearchPauseAsync<T>(IRenderedComponent<T> cut, FakeTimeProvider time, string text)
        where T : IComponent
    {
        var typing = cut.Find("input").InputAsync(text);
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    [Fact]
    public async Task IndeterminateCheckboxReportsMixedAndClearsOnChange()
    {
        var cleared = 0;
        var value = false;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Indeterminate, true)
            .Add(x => x.IndeterminateChanged, EventCallback.Factory.Create<bool>(this, _ => cleared++))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<bool>(this, next => value = next)));

        // The mixed state is the input's indeterminate property, set by the script; a native checkbox gets no aria-checked.
        Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.setIndeterminate" && Equals(call.Arguments[1], true));
        Assert.Null(cut.Find("input").GetAttribute("aria-checked"));

        await cut.Find("input").ChangeAsync(true);

        Assert.Equal(1, cleared);
        Assert.True(value);
        Assert.Null(cut.Find("input").GetAttribute("aria-checked"));
        await cut.WaitForAssertionAsync(() => Assert.Contains(
            context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.setIndeterminate" && Equals(call.Arguments[1], false)));
    }

    [Fact]
    public async Task FormSummaryListsFieldsWithErrorsAndFocusesTheOneChosen()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.ShowSummary, true)
            .Add(x => x.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Label), "Name");
                builder.AddComponentParameter(2, nameof(QuasarTextField.Id), "name-box");
                builder.AddComponentParameter(3, nameof(QuasarTextField.Required), true);
                builder.CloseComponent();
            }));

        Assert.Empty(cut.FindAll(".quasar-form-summary"));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("Name: This field is required.", cut.Find(".quasar-form-summary-link").TextContent.Trim()));

        await cut.Find(".quasar-form-summary-link").ClickAsync();

        Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus" && (string?)call.Arguments[0] == "name-box");
    }
}
