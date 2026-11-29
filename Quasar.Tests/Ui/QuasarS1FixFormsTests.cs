using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Fix pass after deep review round 3, agent S1-F (forms): the combobox choice by letter case, the autocomplete after a pick,
/// the checkbox's mixed state, the multi-select trigger name, a date year above 9999, the one-time-code input element and the
/// form's log text.
/// </summary>
public sealed class QuasarS1FixFormsTests
{
    // kit-1 CR-1: options that differ only in letter case can both be picked from the list.
    [Fact]
    public async Task ComboboxPicksTheOptionWhoseTextWasClickedWhenAnotherDiffersOnlyInCase()
    {
        var chosen = new List<int>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarCombobox<int>>(p => p
            .Add(x => x.Label, "Plan")
            .Add(x => x.Items, new[] { new QuasarOption<int>(1, "Ab"), new QuasarOption<int>(2, "ab") })
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, chosen.Add)));

        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
        await cut.FindAll("li[role=option]")[1].ClickAsync();

        await cut.WaitForAssertionAsync(() => Assert.Equal(new[] { 2 }, chosen));
    }

    // kit-1 CR-1: typed text that matches no option exactly still ignores the letter case (positive control).
    [Fact]
    public async Task ComboboxStillIgnoresCaseForTypedText()
    {
        var chosen = new List<int>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarCombobox<int>>(p => p
            .Add(x => x.Label, "Plan")
            .Add(x => x.Items, new[] { new QuasarOption<int>(1, "Basic"), new QuasarOption<int>(2, "Pro") })
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, chosen.Add)));

        var typing = cut.Find("input").InputAsync(new ChangeEventArgs { Value = "pro" });
        await cut.Find("input").BlurAsync(new FocusEventArgs());
        await typing;

        Assert.Equal(new[] { 2 }, chosen);
    }

    // kit-1 CR-2: after a pick, Down Arrow asks for the suggestions of the picked text instead of showing the old list.
    [Fact]
    public async Task AutocompleteSearchesAgainWhenDownArrowFollowsAPick()
    {
        var searched = new List<string>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        string[] words = ["alpha", "alpine", "beta"];
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.Label, "Word")
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchAsync, (text, _) =>
            {
                searched.Add(text);
                return Task.FromResult(words.Where(word => word.StartsWith(text, StringComparison.Ordinal)));
            }));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "al" });
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("li[role=option]").Count));
        await cut.FindAll("li[role=option]")[0].ClickAsync();
        var before = searched.Count;

        await cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });

        Assert.True(searched.Count > before, "Down Arrow after a pick must run a search.");
        Assert.Equal("alpha", searched[^1]);
    }

    // kit-1 CR-7 (documented behaviour): a page that passes Indeterminate without binding it gets the mixed state back on its next draw.
    [Fact]
    public async Task CheckboxMixedStateReturnsForAPageThatDoesNotClearItsFlag()
    {
        var cleared = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Label, "All")
            .Add(x => x.Indeterminate, true)
            .Add(x => x.IndeterminateChanged, EventCallback.Factory.Create<bool>(this, cleared.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.Equal(new[] { false }, cleared);

        // The page still says true on its next draw: the box is mixed again, as the XML documentation states.
        cut.Render(p => p.Add(x => x.Label, "All").Add(x => x.Indeterminate, true));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, context.JSInterop.Invocations.Count(
            call => call.Identifier == "quasarUi.setIndeterminate" && Equals(call.Arguments[1], true))));
    }

    // kit-2 KIT2-CR-1: a multi-select with no Label names its trigger button.
    [Fact]
    public void MultiSelectWithoutALabelNamesItsTriggerButton()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, new[] { new QuasarOption<string>("a", "Alpha") })
            .Add(x => x.Value, (IReadOnlyList<string>)Array.Empty<string>()));

        Assert.Equal("Choices", cut.Find("button.quasar-popover-trigger").GetAttribute("aria-label"));
    }

    // kit-2 KIT2-CR-1: the name follows ChoicesLabel, and a Label or the page's own aria-label is not replaced.
    [Fact]
    public void MultiSelectTriggerNameFollowsChoicesLabelAndYieldsToALabelOrAriaLabel()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        IReadOnlyList<string> none = Array.Empty<string>();
        var items = new[] { new QuasarOption<string>("a", "Alpha") };

        using var named = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, items).Add(x => x.Value, none).Add(x => x.ChoicesLabel, "Servers"));
        Assert.Equal("Servers", named.Find("button.quasar-popover-trigger").GetAttribute("aria-label"));

        using var labelled = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, items).Add(x => x.Value, none).Add(x => x.Label, "Servers"));
        Assert.Null(labelled.Find("button.quasar-popover-trigger").GetAttribute("aria-label"));

        using var labelledAndOwn = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, items).Add(x => x.Value, none).Add(x => x.Label, "Servers").AddUnmatched("aria-label", "Fleet"));
        Assert.Equal("Fleet", labelledAndOwn.Find("button.quasar-popover-trigger").GetAttribute("aria-label"));

        using var byReference = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, items).Add(x => x.Value, none).AddUnmatched("aria-labelledby", "heading"));
        Assert.Null(byReference.Find("button.quasar-popover-trigger").GetAttribute("aria-label"));
        Assert.Equal("heading", byReference.Find("button.quasar-popover-trigger").GetAttribute("aria-labelledby"));

        using var own = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Items, items).Add(x => x.Value, none).AddUnmatched("aria-label", "My servers"));
        Assert.Equal("My servers", own.Find("button.quasar-popover-trigger").GetAttribute("aria-label"));
    }

    // kit-2 KIT2-CR-2: a year the browser can produce but DateOnly cannot hold is said, and the field is not valid meanwhile.
    [Fact]
    public async Task ADateWithAYearAbove9999IsAnErrorNotSilentlyDropped()
    {
        var values = new List<DateOnly?>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarDateField>(p => p
            .Add(x => x.Label, "Day")
            .Add(x => x.Value, new DateOnly(2026, 5, 1))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, values.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "20260-05-01" });

        Assert.Contains("Enter a date with a year from 0001 to 9999.", cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal);
        Assert.False(cut.Instance.IsValid);
        Assert.Empty(values);

        // A date the field can take clears the message.
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "2027-01-02" });
        await cut.WaitForAssertionAsync(() => Assert.DoesNotContain("year from 0001", cut.Markup, StringComparison.Ordinal));
        Assert.True(cut.Instance.IsValid);
        Assert.Equal(new DateOnly?[] { new DateOnly(2027, 1, 2) }, values);
    }

    // kit-2 KIT2-CR-2: a new value from the page, and a cleared field, also end the message; a locked field never gets one.
    [Fact]
    public async Task TheDateErrorGoesWithANewPageValueOrAnEmptiedFieldAndALockedFieldHasNone()
    {
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarDateField>(p => p
            .Add(x => x.Label, "Day")
            .Add(x => x.Value, new DateOnly(2026, 5, 1)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "20260-05-01" });
        Assert.False(cut.Instance.IsValid);

        cut.Render(p => p.Add(x => x.Label, "Day").Add(x => x.Value, new DateOnly(2026, 6, 1)));
        await cut.WaitForAssertionAsync(() => Assert.True(cut.Instance.IsValid));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "20260-05-01" });
        Assert.False(cut.Instance.IsValid);
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        Assert.True(cut.Instance.IsValid);

        using var locked = context.Render<QuasarDateField>(p => p
            .Add(x => x.Label, "Day")
            .Add(x => x.ReadOnly, true)
            .Add(x => x.Value, new DateOnly(2026, 5, 1)));
        await locked.Find("input").ChangeAsync(new ChangeEventArgs { Value = "20260-05-01" });
        Assert.True(locked.Instance.IsValid);
    }

    // kit-2 KIT2-CR-3: a rejected key writes the cleaned text into the input through the script and does not recreate it (a
    // recreated input would be focused again; the focus call is the sign of that).
    [Fact]
    public async Task OtpKeepsItsInputElementWhenAKeyIsRejected()
    {
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarOtpField>(p => p
            .Add(x => x.Id, "code")
            .Add(x => x.Length, 4)
            .Add(x => x.Numeric, false));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "a" });

        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.resetInputValue" && Equals(call.Arguments[0], "code") && Equals(call.Arguments[1], "A")));
        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus");
    }

    // kit-2 KIT2-CR-3: text that is already clean needs no correction (positive control for the call above).
    [Fact]
    public async Task OtpWritesNothingIntoTheInputWhenTheTextIsAlreadyClean()
    {
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarOtpField>(p => p.Add(x => x.Id, "code").Add(x => x.Length, 4));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "12" });
        await QuasarFieldClock.DrainAsync(cut);

        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.resetInputValue");
    }
}
