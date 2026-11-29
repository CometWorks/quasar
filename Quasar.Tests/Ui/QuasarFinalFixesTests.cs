using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// The last items of the second pass: a form told about a field that goes away, mirrored arrow keys,
// labels that can be translated, callbacks after a clamp, and the table and combobox options.
public sealed class QuasarFinalFixesTests
{
    private static readonly bool[] OnlyFalse = [false];
    private static readonly bool[] FalseThenTrue = [false, true];

    private sealed record Row(string Name);

    private static RenderFragment TwoFields(bool second, bool firstRequired = true) => builder =>
    {
        builder.OpenComponent<QuasarTextField>(0);
        builder.AddAttribute(1, "Label", "First");
        builder.AddAttribute(2, "Required", firstRequired);
        builder.CloseComponent();
        if (second)
        {
            builder.OpenComponent<QuasarTextField>(3);
            builder.AddAttribute(4, "Label", "Second");
            builder.AddAttribute(5, "Required", true);
            builder.CloseComponent();
        }
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFormIsToldWhenAnInvalidFieldGoesAway(bool firstRequired)
    {
        var validChanges = new QuasarSyncList<bool>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.IsValidChanged, EventCallback.Factory.Create<bool>(this, validChanges.Add))
            .Add(x => x.ChildContent, TwoFields(true, firstRequired)));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        await cut.WaitForAssertionAsync(() => Assert.False(cut.Instance.IsValid));
        Assert.Equal([false], validChanges.Snapshot());

        // The second field is removed. When the first is valid the form becomes valid and says so; when the first is
        // invalid too, validity does not change and nothing is raised.
        cut.Render(p => p.Add(x => x.ChildContent, TwoFields(false, firstRequired)));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("input")));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal(!firstRequired, cut.Instance.IsValid);
        Assert.Equal(firstRequired ? OnlyFalse : FalseThenTrue, validChanges.Snapshot());
    }

    [Fact]
    public async Task TheCarouselTellsTheBoundIndexWhenTheSlidesShrink()
    {
        var seen = new QuasarSyncList<int>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Items, ["a", "b", "c"])
            .Add(x => x.ActiveIndex, 2)
            .Add(x => x.Label, "Slides")
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, seen.Add)));

        cut.Render(p => p.Add(x => x.Items, ["a"]));

        await cut.WaitForAssertionAsync(() => Assert.Equal([0], seen.Snapshot()));
    }

    [Fact]
    public async Task PaginationTellsTheBoundPageWhenThePageCountShrinks()
    {
        var seen = new QuasarSyncList<int>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarPagination>(p => p
            .Add(x => x.PageCount, 5)
            .Add(x => x.Page, 5)
            .Add(x => x.PageChanged, EventCallback.Factory.Create<int>(this, seen.Add)));

        cut.Render(p => p.Add(x => x.PageCount, 2));

        await cut.WaitForAssertionAsync(() => Assert.Equal([2], seen.Snapshot()));
    }

    [Fact]
    public async Task ControlsThatMoveWithTheArrowKeysMarkTheirKeyRootForTheScript()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var carousel = context.Render<QuasarCarousel<string>>(p => p.Add(x => x.Items, ["a", "b"]).Add(x => x.Label, "Slides"));
        Assert.True(carousel.Find("section").HasAttribute("data-quasar-mirror-keys"));

        using var tabs = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, [new QuasarTabItem("a", "A", builder => { })]));
        Assert.True(tabs.Find("[role=tablist]").HasAttribute("data-quasar-mirror-keys"));

        using var calendar = context.Render<QuasarCalendar>();
        Assert.True(calendar.Find("table[role=grid]").HasAttribute("data-quasar-mirror-keys"));

        // The mirror mark is only a hint for the script, which decides from the page; the key itself moves the slide as before.
        await carousel.Find("section").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Contains("is-active", carousel.FindAll(".quasar-carousel-dot")[1].ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LabelsOfTheStepperAvatarsAndCarouselCanBeTranslated()
    {
        await using var context = new BunitContext();

        using var stepper = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One"), new QuasarStepItem("Two")])
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.CompleteLabel, "fertig")
            .Add(x => x.CurrentLabel, "aktuell"));
        Assert.Contains("fertig", stepper.Markup, StringComparison.Ordinal);
        Assert.Contains("aktuell", stepper.Markup, StringComparison.Ordinal);

        using var avatars = context.Render<QuasarAvatarGroup>(p => p
            .Add(x => x.Label, "Team")
            .Add(x => x.Extra, 3)
            .Add(x => x.ExtraLabel, "{0} weitere"));
        Assert.Equal("3 weitere", avatars.Find(".quasar-avatar-more").GetAttribute("aria-label"));

        using var carousel = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Items, ["a", "b"])
            .Add(x => x.Label, "Folien")
            .Add(x => x.GoToSlideLabel, "Folie {0} zeigen")
            .Add(x => x.SlideLabel, "{0} von {1}"));
        Assert.Equal("Folie 2 zeigen", carousel.FindAll(".quasar-carousel-dot")[1].GetAttribute("aria-label"));
        Assert.Equal("1 von 2", carousel.Find(".quasar-carousel-slide").GetAttribute("aria-label"));
    }

    [Fact]
    public async Task ReorderListButtonsCanBeTranslated()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Items, ["Alpha", "Bravo"])
            .Add(x => x.Label, "Liste")
            .Add(x => x.MoveUpLabel, "{0} nach oben")
            .Add(x => x.MoveDownLabel, "{0} nach unten"));

        Assert.Equal("Bravo nach oben", cut.FindAll(".quasar-reorder-actions button")[2].GetAttribute("aria-label"));
        Assert.Equal("Alpha nach unten", cut.FindAll(".quasar-reorder-actions button")[1].GetAttribute("aria-label"));
    }

    [Fact]
    public void ATableStateWithNoFiltersOrTieBreakersHasNullsForThem()
    {
        var state = new QuasarTableState(2, 25, "name", true, null, null);

        Assert.Equal(2, state.Page);
        Assert.Null(state.Filters);
        Assert.Null(state.AlsoSortBy);
    }

    [Fact]
    public async Task ATableThatFailsToLoadReportsTheException()
    {
        Exception? reported = null;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.LoadData, (_, _) => throw new InvalidOperationException("boom"))
            .Add(x => x.OnLoadError, EventCallback.Factory.Create<Exception>(this, error => reported = error)));

        await cut.WaitForAssertionAsync(() => Assert.IsType<InvalidOperationException>(reported));
        Assert.Contains("Could not load the table.", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FiltersAreNotSavedWhenRememberFiltersIsOff()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, [new Row("Alpha"), new Row("Bravo")])
            .Add(x => x.StateKey, "final-fixes")
            .Add(x => x.ShowFilters, true)
            .Add(x => x.RememberFilters, false)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "CellText", (Func<Row, string?>)(row => row.Name));
                builder.AddAttribute(3, "FilterBy", (Func<Row, string?>)(row => row.Name));
                builder.CloseComponent();
            })));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("input.quasar-table-filter, th input[type=search], th input")));
        await cut.Find("th input").ChangeAsync("secret");

        var writes = context.JSInterop.Invocations.Where(call => call.Identifier == "quasarUi.writeLocal").ToList();
        Assert.NotEmpty(writes);
        Assert.All(writes, call => Assert.DoesNotContain("secret", Assert.IsType<string>(call.Arguments[1]), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AComboboxShowsItsItemTemplate()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarCombobox<string>>(p => p
            .Add(x => x.Items, [new QuasarOption<string>("a", "Apple"), new QuasarOption<string>("b", "Banana")])
            .Add(x => x.Label, "Fruit")
            .Add(x => x.ItemTemplate, option => builder =>
            {
                builder.OpenElement(0, "b");
                builder.AddContent(1, "[" + option.Text + "]");
                builder.CloseElement();
            }));

        // The search pause (150 ms by default) runs on the fake clock and the input event lasts through it, so the event's
        // task is kept, the clock is moved past the pause, and only then is the task awaited.
        var typing = cut.Find("input").InputAsync(new ChangeEventArgs { Value = "an" });
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        await cut.WaitForAssertionAsync(() => Assert.Contains("[Banana]", cut.Markup, StringComparison.Ordinal));
    }

    [Fact]
    public void ADialogCloseButtonLabelDefaultsToEnglish() =>
        Assert.Equal("Close dialog", new QuasarDialogOptions().CloseLabel);
}
