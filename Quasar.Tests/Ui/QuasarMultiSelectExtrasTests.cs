using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarMultiSelectExtrasTests
{
    private static readonly string[] Expected1 = ["a", "b", "d"];
    private static readonly string[] Expected2 = ["a"];
    private static readonly string[] Expected3 = ["a", "b"];
    private static readonly string[] Expected4 = ["Alpha", "Bravo", "Charlie", "Delta"];
    private static readonly string[] Expected5 = ["Bravo"];
    private static readonly string[] Expected6 = ["Delta"];
    private static readonly string[] Expected7 = ["a", "d"];
    private static readonly string[] Expected8 = ["Alpha", "Delta"];
    private static readonly string[] Expected9 = ["zzz"];
    private static readonly string[] ValueA = ["a"];
    private static readonly string[] ValueAb = ["a", "b"];

    private static readonly QuasarOption<string>[] Options =
    [
        new("a", "Alpha"),
        new("b", "Bravo"),
        new("c", "Charlie") { Disabled = true },
        new("d", "Delta"),
    ];

    private static IRenderedComponent<QuasarMultiSelect<string>> Render(
        BunitContext context,
        Action<ComponentParameterCollectionBuilder<QuasarMultiSelect<string>>>? extra = null)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context.Render<QuasarMultiSelect<string>>(parameters =>
        {
            parameters
                .Add(p => p.Id, "ms")
                .Add(p => p.Label, "Letters")
                .Add(p => p.Items, Options);
            extra?.Invoke(parameters);
        });
    }

    private static EventCallback<IReadOnlyList<string>> Capture(object receiver, Action<IReadOnlyList<string>> take) =>
        EventCallback.Factory.Create<IReadOnlyList<string>>(receiver, take);

    private static string[] Shown(IRenderedComponent<QuasarMultiSelect<string>> cut) =>
        cut.FindAll(".quasar-multiselect-options .quasar-choice-label").Select(label => label.TextContent.Trim()).ToArray();

    // The filter waits a pause (150 ms) on the app's clock and the input event lasts through it, so the event's task is kept,
    // the fake clock is moved past the pause, and only then is the task awaited. The pause itself is checked in
    // QuasarC1FixFXT1Tests.
    private static async Task FilterAsync(IRenderedComponent<QuasarMultiSelect<string>> cut, FakeTimeProvider time, string text)
    {
        var typing = cut.Find("input.quasar-multiselect-filter").InputAsync(text);
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    [Fact]
    public void TheListOfOptionsIsNamedByTheLabelOrByTheTranslatedFallback()
    {
        using var context = new BunitContext();
        using var named = Render(context);
        Assert.Equal("Letters", named.Find("div.quasar-multiselect-options").GetAttribute("aria-label"));

        using var unnamed = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Id, "ms2")
            .Add(x => x.Label, " ")
            .Add(x => x.ChoicesLabel, "Auswahl")
            .Add(x => x.Items, Options));
        Assert.Equal("Auswahl", unnamed.Find("div.quasar-multiselect-options").GetAttribute("aria-label"));
    }

    [Fact]
    public void TheSelectionTheFragmentGetsIsNotChangedLaterByAnotherSelection()
    {
        IReadOnlyList<QuasarOption<string>>? first = null;
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.Value, ValueA)
            .Add(x => x.SummaryContent, selected => b =>
            {
                first ??= selected;
                b.AddContent(0, selected.Count);
            }));
        Assert.Single(first!);

        cut.Render(parameters => parameters.Add(x => x.Value, ValueAb));

        // The list the first render was given is a snapshot: it still holds one option, not two.
        Assert.Single(first!);
        Assert.Equal("2", cut.Find(".quasar-multiselect-summary").TextContent.Trim());
    }

    [Fact]
    public async Task SelectAllSelectsEveryOptionThatCanBeChangedAndSkipsDisabledOnes()
    {
        IReadOnlyList<string>? committed = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectAll, true)
            .Add(x => x.ValueChanged, Capture(this, value => committed = value)));

        await cut.Find("#ms-all").ChangeAsync(true);

        Assert.Equal(Expected1, committed);
    }

    [Fact]
    public async Task SelectAllClearsTheShownOptionsWhenAllOfThemAreSelected()
    {
        IReadOnlyList<string>? committed = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectAll, true)
            .Add(x => x.Value, Expected1)
            .Add(x => x.ValueChanged, Capture(this, value => committed = value)));

        Assert.True(cut.Find("#ms-all").HasAttribute("checked"));
        Assert.Null(cut.Find("#ms-all").GetAttribute("aria-checked"));

        await cut.Find("#ms-all").ChangeAsync(false);

        Assert.Empty(committed!);
    }

    [Fact]
    public void SelectAllShowsTheMixedStateAndTheCountWhenOnlySomeAreSelected()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectAll, true)
            .Add(x => x.Value, Expected2));

        // A native checkbox reports the mixed state through its indeterminate property, so it carries no aria-checked.
        Assert.Null(cut.Find("#ms-all").GetAttribute("aria-checked"));
        Assert.False(cut.Find("#ms-all").HasAttribute("checked"));
        Assert.Equal("1 of 3", cut.Find(".quasar-multiselect-count").TextContent.Trim());
        Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.setIndeterminate" && Equals(call.Arguments[0], "ms-all") && Equals(call.Arguments[1], true));
    }

    [Fact]
    public void SelectAllIsLeftOutByDefault()
    {
        using var context = new BunitContext();
        using var cut = Render(context);

        Assert.Empty(cut.FindAll(".quasar-multiselect-all"));
        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.setIndeterminate");
    }

    [Fact]
    public void SelectAllTextAndCountTextAreTranslatable()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectAll, true)
            .Add(x => x.SelectAllText, "Alle")
            .Add(x => x.SelectAllCountText, "{0} von {1}")
            .Add(x => x.Value, Expected3));

        Assert.Equal("Alle", cut.Find(".quasar-multiselect-all .quasar-choice-label").TextContent.Trim());
        Assert.Equal("2 von 3", cut.Find(".quasar-multiselect-count").TextContent.Trim());
    }

    [Fact]
    public async Task TheFilterShowsOnlyTheMatchingOptionsAndAnnouncesTheCount()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, p => p.Add(x => x.Filterable, true));

        Assert.Equal(Expected4, Shown(cut));
        await FilterAsync(cut, time, "br");

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(Expected5, Shown(cut));
            Assert.Equal("Options shown: 1", cut.Find("div[role=status]").TextContent.Trim());
        });
    }

    [Fact]
    public async Task TheFilterIgnoresCaseAndSurroundingSpaces()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, p => p.Add(x => x.Filterable, true));

        await FilterAsync(cut, time, "  DELT ");

        await cut.WaitForAssertionAsync(() => Assert.Equal(Expected6, Shown(cut)));
    }

    [Fact]
    public async Task AFilterWithNoMatchShowsTheNoMatchesText()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, p => p.Add(x => x.Filterable, true).Add(x => x.NoMatchesText, "Nichts gefunden"));

        await FilterAsync(cut, time, "zzz");

        await cut.WaitForAssertionAsync(() => Assert.Equal("Nichts gefunden", cut.Find("p.quasar-multiselect-empty").TextContent.Trim()));
        Assert.Empty(Shown(cut));
    }

    [Fact]
    public async Task SelectAllActsOnlyOnTheOptionsTheFilterShows()
    {
        IReadOnlyList<string>? committed = null;
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, p => p
            .Add(x => x.SelectAll, true)
            .Add(x => x.Filterable, true)
            .Add(x => x.Value, Expected2)
            .Add(x => x.ValueChanged, Capture(this, value => committed = value)));

        await FilterAsync(cut, time, "br");
        await cut.WaitForAssertionAsync(() => Assert.Equal(Expected5, Shown(cut)));
        await cut.Find("#ms-all").ChangeAsync(true);

        // Alpha stays selected although it is hidden, Bravo is added, and nothing else is touched.
        await cut.WaitForAssertionAsync(() => Assert.Equal(Expected3, committed));
    }

    [Fact]
    public void TheNoneTextAndTheCountTextAreParameters()
    {
        using var context = new BunitContext();
        using var empty = Render(context, p => p.Add(x => x.NoneText, "Nichts"));
        Assert.Equal("Nichts", empty.Find(".quasar-multiselect-summary").TextContent.Trim());

        using var many = Render(context, p => p
            .Add(x => x.CountText, "{0} gewählt")
            .Add(x => x.MaxSummaryItems, 2)
            .Add(x => x.Value, Expected1));
        Assert.Equal("3 gewählt", many.Find(".quasar-multiselect-summary").TextContent.Trim());
    }

    [Fact]
    public void ThePlaceholderStillWinsOverTheNoneText()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.Placeholder, "Pick some").Add(x => x.NoneText, "Nichts"));

        Assert.Equal("Pick some", cut.Find(".quasar-multiselect-summary").TextContent.Trim());
    }

    [Fact]
    public void TheDefaultSummaryTextIsUnchanged()
    {
        using var context = new BunitContext();
        using var none = Render(context);
        Assert.Equal("None selected", none.Find(".quasar-multiselect-summary").TextContent.Trim());

        using var some = Render(context, p => p.Add(x => x.Value, Expected7));
        Assert.Equal("Alpha, Delta", some.Find(".quasar-multiselect-summary").TextContent.Trim());

        using var many = Render(context, p => p.Add(x => x.MaxSummaryItems, 1).Add(x => x.Value, Expected7));
        Assert.Equal("2 selected", many.Find(".quasar-multiselect-summary").TextContent.Trim());
    }

    [Fact]
    public void SummaryContentReplacesTheTextWhileSomethingIsSelected()
    {
        using var context = new BunitContext();
        RenderFragment<IReadOnlyList<QuasarOption<string>>> chips = options => builder =>
        {
            foreach (var option in options)
            {
                builder.OpenElement(0, "b");
                builder.AddContent(1, option.Text);
                builder.CloseElement();
            }
        };

        using var cut = Render(context, p => p
            .Add(x => x.SummaryContent, chips)
            .Add(x => x.Value, Expected7));
        Assert.Equal(Expected8, cut.FindAll(".quasar-multiselect-summary b").Select(b => b.TextContent).ToArray());

        using var empty = Render(context, p => p.Add(x => x.SummaryContent, chips));
        Assert.Empty(empty.FindAll(".quasar-multiselect-summary b"));
        Assert.Equal("None selected", empty.Find(".quasar-multiselect-summary").TextContent.Trim());
    }

    [Fact]
    public void ASelectionThatMatchesNoOptionLooksLikeNothingSelected()
    {
        var drawn = 0;
        RenderFragment<IReadOnlyList<QuasarOption<string>>> chips = options => builder =>
        {
            drawn++;
            builder.AddContent(0, options.Count);
        };
        using var context = new BunitContext();

        // While the items load, the value can name options that are not there yet.
        using var cut = Render(context, p => p
            .Add(x => x.SummaryContent, chips)
            .Add(x => x.Value, Expected9));

        var summary = cut.Find(".quasar-multiselect-summary");
        Assert.Contains("is-placeholder", summary.ClassList, StringComparer.Ordinal);
        Assert.Equal("None selected", summary.TextContent.Trim());
        Assert.Equal(0, drawn);
    }

    [Fact]
    public void TheSelectAllCountFollowsTheSelectionAndAChangedFormat()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectAll, true)
            .Add(x => x.Value, Expected2));
        Assert.Equal("1 of 3", cut.Find(".quasar-multiselect-count").TextContent.Trim());

        cut.Render(p => p
            .Add(x => x.Id, "ms")
            .Add(x => x.Label, "Letters")
            .Add(x => x.Items, Options)
            .Add(x => x.SelectAll, true)
            .Add(x => x.Value, Expected3));
        Assert.Equal("2 of 3", cut.Find(".quasar-multiselect-count").TextContent.Trim());

        cut.Render(p => p
            .Add(x => x.Id, "ms")
            .Add(x => x.Label, "Letters")
            .Add(x => x.Items, Options)
            .Add(x => x.SelectAll, true)
            .Add(x => x.SelectAllCountText, "{0}/{1}")
            .Add(x => x.Value, Expected3));
        Assert.Equal("2/3", cut.Find(".quasar-multiselect-count").TextContent.Trim());
    }

    [Fact]
    public void ABadCountFormatDoesNotThrow()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.CountText, "{0 broken")
            .Add(x => x.MaxSummaryItems, 1)
            .Add(x => x.Value, Expected7));

        Assert.Equal("{0 broken", cut.Find(".quasar-multiselect-summary").TextContent.Trim());
    }
}
