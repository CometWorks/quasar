using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarListboxTests
{
    private static readonly string?[] Expected1 = ["false", "true", "false", "false"];
    private static readonly string?[] Expected2 = ["false", "false", "true", "false"];
    private static readonly string[] Expected3 = ["Apple", "Cherry"];
    private static readonly string[] Expected4 = ["Apple"];
    private static readonly string[] Expected5 = ["Apple", "Banana", "Cherry"];
    private static readonly string?[] Expected6 = ["Banana", "Cherry"];
    private static readonly string[] Expected7 = ["Apple", "Cherry", "Damson"];
    private static readonly string[] Expected8 = ["Banana"];
    private static readonly string[] Expected9 = ["Elsewhere"];
    private static readonly string[] Expected10 = ["Apple", "Elsewhere"];
    private static readonly string[] Expected11 = ["Apple", "Banana"];
    private static readonly string[] Expected12 = ["Apple", "Banana", "Cherry", "Damson"];
    private static readonly string[] Expected13 = ["D", "A", "B", "C", "E"];
    private static readonly string[] Expected14 = ["Cherry"];
    private static readonly string?[] Expected15 = ["true", "false", "false", "false"];

    private static readonly string[] ExpectedDamsonRange = ["Apple", "Banana", "Damson"];
    private static readonly string[] Fruit = ["Apple", "Banana", "Cherry", "Damson"];

    private sealed record Server(int Id, string Name, bool Locked = false);

    private static IRenderedComponent<QuasarListbox<string>> Render(
        BunitContext context,
        Action<ComponentParameterCollectionBuilder<QuasarListbox<string>>>? extra = null,
        IEnumerable<string>? items = null)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context.Render<QuasarListbox<string>>(parameters =>
        {
            parameters
                .Add(p => p.Label, "Fruit")
                .Add(p => p.Items, items ?? Fruit);
            extra?.Invoke(parameters);
        });
    }

    private static Task Focus(IRenderedComponent<QuasarListbox<string>> cut) =>
        cut.Find("ul[role=listbox]").TriggerEventAsync("onfocus", new FocusEventArgs());

    private static Task Press(IRenderedComponent<QuasarListbox<string>> cut, string key, bool shift = false, bool ctrl = false) =>
        cut.Find("ul[role=listbox]").KeyDownAsync(new KeyboardEventArgs { Key = key, ShiftKey = shift, CtrlKey = ctrl });

    private static string?[] Selected(IRenderedComponent<QuasarListbox<string>> cut) =>
        cut.FindAll("li[role=option]").Select(li => li.GetAttribute("aria-selected")).ToArray();

    [Fact]
    public void RendersAListboxWithOneOptionPerItem()
    {
        using var context = new BunitContext();
        using var cut = Render(context);

        var list = cut.Find("ul");
        Assert.Equal("listbox", list.GetAttribute("role"));
        Assert.Equal("Fruit", list.GetAttribute("aria-label"));
        Assert.Equal("0", list.GetAttribute("tabindex"));
        Assert.Null(list.GetAttribute("aria-multiselectable"));
        Assert.Equal(Fruit, cut.FindAll("li[role=option]").Select(li => li.TextContent.Trim()).ToArray());
        Assert.All(cut.FindAll("li[role=option]"), li => Assert.Equal("false", li.GetAttribute("aria-selected")));
    }

    [Fact]
    public void AMultipleListSaysSoToAssistiveTechnology()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple));

        Assert.Equal("true", cut.Find("ul").GetAttribute("aria-multiselectable"));
    }

    [Fact]
    public async Task ClickingAnItemInSingleModeSelectsItAndRaisesTheValue()
    {
        string? chosen = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectedValueChanged, EventCallback.Factory.Create<string?>(this, value => chosen = value)));

        await cut.FindAll("li[role=option]")[1].ClickAsync();

        Assert.Equal("Banana", chosen);
        Assert.Equal(Expected1, Selected(cut));
    }

    [Fact]
    public async Task ChoosingTheSelectedItemAgainKeepsItAndRaisesNothing()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectedValue, "Banana")
            .Add(x => x.SelectedValueChanged, EventCallback.Factory.Create<string?>(this, _ => raised++)));

        await cut.FindAll("li[role=option]")[1].ClickAsync();

        Assert.Equal(0, raised);
        Assert.Equal("true", cut.FindAll("li[role=option]")[1].GetAttribute("aria-selected"));
    }

    [Fact]
    public void TheSelectedValueParameterShowsTheSelection()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.SelectedValue, "Cherry"));

        Assert.Equal(Expected2, Selected(cut));
    }

    [Fact]
    public async Task AMultipleListTogglesItemsAndReturnsThemInTheOrderOfTheItems()
    {
        IReadOnlyCollection<string>? values = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, value => values = value)));

        await cut.FindAll("li[role=option]")[2].ClickAsync();
        await cut.FindAll("li[role=option]")[0].ClickAsync();

        Assert.Equal(Expected3, values);

        await cut.FindAll("li[role=option]")[2].ClickAsync();
        Assert.Equal(Expected4, values);
    }

    [Fact]
    public async Task ShiftClickSelectsTheRangeFromTheLastClick()
    {
        IReadOnlyCollection<string>? values = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, value => values = value)));

        await cut.FindAll("li[role=option]")[0].ClickAsync();
        await cut.FindAll("li[role=option]")[2].ClickAsync(new MouseEventArgs { ShiftKey = true });

        Assert.Equal(Expected5, values);
    }

    [Fact]
    public async Task FocusLandsOnTheFirstItemAndTheArrowKeysMoveTheActiveOne()
    {
        await using var context = new BunitContext();
        using var cut = Render(context);

        await Focus(cut);
        var options = cut.FindAll("li[role=option]");
        Assert.Equal(options[0].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));

        await Press(cut, "ArrowDown");
        Assert.Equal(cut.FindAll("li[role=option]")[1].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));

        await Press(cut, "End");
        Assert.Equal(cut.FindAll("li[role=option]")[3].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));

        await Press(cut, "Home");
        Assert.Equal(cut.FindAll("li[role=option]")[0].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));
    }

    [Fact]
    public async Task FocusLandsOnTheSelectedItem()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.SelectedValue, "Cherry"));

        await Focus(cut);

        Assert.Equal(cut.FindAll("li[role=option]")[2].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));
    }

    [Fact]
    public async Task EnterAndSpaceChooseTheActiveItem()
    {
        var chosen = new List<string?>();
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectedValueChanged, EventCallback.Factory.Create<string?>(this, value => chosen.Add(value))));

        await Focus(cut);
        await Press(cut, "ArrowDown");
        await Press(cut, "Enter");
        await Press(cut, "ArrowDown");
        await Press(cut, " ");

        Assert.Equal(Expected6, chosen, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ShiftArrowExtendsTheSelectionInAMultipleList()
    {
        IReadOnlyCollection<string>? values = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, value => values = value)));

        await Focus(cut);
        await Press(cut, "ArrowDown", shift: true);
        await Press(cut, "ArrowDown", shift: true);

        Assert.Equal(Expected5, values);
    }

    [Fact]
    public async Task ShiftArrowBackTowardsTheAnchorTakesTheItemsThatLeftTheRangeOut()
    {
        IReadOnlyCollection<string>? values = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, value => values = value)));

        await Focus(cut);
        await Press(cut, "ArrowDown", shift: true);
        await Press(cut, "ArrowDown", shift: true);
        Assert.Equal(Expected5, values);

        await Press(cut, "ArrowUp", shift: true);

        Assert.Equal(Expected11, values);
    }

    [Fact]
    public async Task ARangeKeepsWhatWasSelectedBeforeItBegan()
    {
        IReadOnlyCollection<string>? values = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, value => values = value)));

        // Damson is chosen on its own, then a range is started from Apple and taken back again: Damson stays chosen.
        await cut.FindAll("li[role=option]")[3].ClickAsync(new MouseEventArgs());
        await cut.FindAll("li[role=option]")[0].ClickAsync(new MouseEventArgs());
        await Press(cut, "ArrowDown", shift: true);
        await Press(cut, "ArrowDown", shift: true);
        await Press(cut, "ArrowUp", shift: true);

        Assert.Equal(ExpectedDamsonRange, values);
    }

    [Fact]
    public async Task ACallerIdIsTheIdOfTheListAndTheOptionsFollowIt()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.AdditionalAttributes, new Dictionary<string, object>(StringComparer.Ordinal) { ["id"] = "servers" }));

        var list = cut.Find("ul[role=listbox]");
        Assert.Equal("servers", list.Id);
        Assert.All(cut.FindAll("li[role=option]"), option => Assert.StartsWith("servers-option-", option.Id, StringComparison.Ordinal));
        await Focus(cut);
        Assert.Equal("servers-option-0", cut.Find("ul[role=listbox]").GetAttribute("aria-activedescendant"));
    }

    [Fact]
    public void ACallerCannotReplaceTheAttributesTheKeyboardContractRestsOn()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.AdditionalAttributes, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["role"] = "menu",
            ["tabindex"] = "-1",
            ["data-quasar-listbox"] = "no",
            ["data-test"] = "kept",
        }));

        var list = cut.Find("ul");
        Assert.Equal("listbox", list.GetAttribute("role"));
        Assert.Equal("0", list.GetAttribute("tabindex"));
        Assert.Equal(string.Empty, list.GetAttribute("data-quasar-listbox"));
        Assert.Equal("kept", list.GetAttribute("data-test"));
    }

    [Fact]
    public void AVirtualizedListTellsAssistiveTechnologyTheWholeSizeAndThePositionOfEachOption()
    {
        using var context = new BunitContext();
        var items = Enumerable.Range(1, 50).Select(number => "Item " + number.ToString(CultureInfo.InvariantCulture)).ToArray();
        using var cut = Render(context, p => p.Add(x => x.Virtualize, true), items);

        var first = cut.FindAll("li[role=option]")[0];
        Assert.Equal("50", first.GetAttribute("aria-setsize"));
        Assert.Equal("1", first.GetAttribute("aria-posinset"));
    }

    [Fact]
    public void AListThatIsNotVirtualizedLeavesThePositionToTheBrowser()
    {
        using var context = new BunitContext();
        using var cut = Render(context);

        Assert.All(cut.FindAll("li[role=option]"), option =>
        {
            Assert.Null(option.GetAttribute("aria-setsize"));
            Assert.Null(option.GetAttribute("aria-posinset"));
        });
    }

    [Fact]
    public async Task CtrlASelectsEveryItemThatCanBeChosenInAMultipleList()
    {
        IReadOnlyCollection<string>? values = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.ItemDisabled, item => item == "Banana")
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, value => values = value)));

        await Focus(cut);
        await Press(cut, "a", ctrl: true);

        Assert.Equal(Expected7, values);
    }

    [Fact]
    public async Task CtrlADoesNothingInASingleList()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, _ => raised++)));

        await Focus(cut);
        await Press(cut, "a", ctrl: true);

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task TypingLettersJumpsToTheNextItemThatStartsWithThem()
    {
        // A stopped clock: the half-second word window cannot run out between the key presses on a busy machine.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var context = new BunitContext();
        context.Services.AddSingleton<TimeProvider>(clock);
        using var cut = Render(context, items: ["Apple", "Cabbage", "Cherry", "Chive"]);

        await Focus(cut);
        await Press(cut, "c");
        Assert.Equal(cut.FindAll("li[role=option]")[1].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));

        // "ch" is matched as a whole: Cabbage no longer fits, and nothing starts with "h" alone.
        await Press(cut, "h");
        Assert.Equal(cut.FindAll("li[role=option]")[2].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));

        await Press(cut, "i");
        Assert.Equal(cut.FindAll("li[role=option]")[3].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));

        // After the pause the word starts again: "a" alone goes to Apple.
        clock.Advance(TimeSpan.FromMilliseconds(600));
        await Press(cut, "a");
        Assert.Equal(cut.FindAll("li[role=option]")[0].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));
    }

    [Fact]
    public async Task ADisabledItemIsSkippedByTheArrowKeysAndCannotBeChosen()
    {
        string? chosen = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.ItemDisabled, item => item == "Banana")
            .Add(x => x.SelectedValueChanged, EventCallback.Factory.Create<string?>(this, value => chosen = value)));

        await Focus(cut);
        await Press(cut, "ArrowDown");

        Assert.Equal(cut.FindAll("li[role=option]")[2].Id, cut.Find("ul").GetAttribute("aria-activedescendant"));
        Assert.Equal("true", cut.FindAll("li[role=option]")[1].GetAttribute("aria-disabled"));

        await cut.FindAll("li[role=option]")[1].ClickAsync();
        Assert.Null(chosen);
    }

    [Fact]
    public async Task ADisabledListTakesNoFocusAndChoosesNothing()
    {
        string? chosen = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.Disabled, true)
            .Add(x => x.SelectedValueChanged, EventCallback.Factory.Create<string?>(this, value => chosen = value)));

        Assert.Null(cut.Find("ul").GetAttribute("tabindex"));
        Assert.Equal("true", cut.Find("ul").GetAttribute("aria-disabled"));
        await cut.FindAll("li[role=option]")[0].ClickAsync();

        Assert.Null(chosen);
    }

    [Fact]
    public async Task TheFilterShowsOnlyTheMatchingItemsAndAnnouncesTheCount()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, p => p.Add(x => x.Filterable, true));

        await FilterAsync(cut, time, "an");

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(Expected8, cut.FindAll("li[role=option]").Select(li => li.TextContent.Trim()).ToArray());
            Assert.Equal("Items shown: 1", cut.Find("div[role=status]").TextContent.Trim());
        });
    }

    [Fact]
    public async Task AFilterWithNoMatchShowsTheNoMatchesText()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, p => p.Add(x => x.Filterable, true).Add(x => x.NoMatchesText, "Nichts"));

        await FilterAsync(cut, time, "zzz");

        await cut.WaitForAssertionAsync(() => Assert.Equal("Nichts", cut.Find("p.quasar-listbox-empty").TextContent.Trim()));
        Assert.Empty(cut.FindAll("li[role=option]"));
    }

    // The filter waits a pause (150 ms) on the app's clock and the input event lasts through it, so the event's task is kept,
    // the fake clock is moved past the pause, and only then is the task awaited. The pause itself is checked in
    // QuasarC1FixFXT1Tests.
    private static async Task FilterAsync(IRenderedComponent<QuasarListbox<string>> cut, FakeTimeProvider time, string text)
    {
        var typing = cut.Find("input[type=search]").InputAsync(text);
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    [Fact]
    public void NoItemsShowTheEmptyText()
    {
        using var context = new BunitContext();
        using var cut = Render(context, items: Array.Empty<string>());

        Assert.Equal("No items", cut.Find("p.quasar-listbox-empty").TextContent.Trim());
    }

    [Fact]
    public void TheSelectionIsKeptByKeyWhenTheItemsAreLoadedAgain()
    {
        var first = new[] { new Server(1, "Alpha"), new Server(2, "Beta") };
        var second = new[] { new Server(1, "Alpha"), new Server(2, "Beta renamed"), new Server(3, "Gamma") };
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = context.Render<QuasarListbox<Server>>(p => p
            .Add(x => x.Label, "Servers")
            .Add(x => x.Items, first)
            .Add(x => x.ItemKey, server => server.Id)
            .Add(x => x.ItemText, server => server.Name)
            .Add(x => x.SelectedValue, first[1]));

        cut.Render(p => p
            .Add(x => x.Label, "Servers")
            .Add(x => x.Items, second)
            .Add(x => x.ItemKey, server => server.Id)
            .Add(x => x.ItemText, server => server.Name)
            .Add(x => x.SelectedValue, first[1]));

        var options = cut.FindAll("li[role=option]");
        Assert.Equal(3, options.Count);
        Assert.Equal("true", options[1].GetAttribute("aria-selected"));
        Assert.Equal("Beta renamed", options[1].TextContent.Trim());
        cut.Dispose();
    }

    [Fact]
    public async Task ASelectedItemThatIsNotAmongTheItemsIsKeptInTheResult()
    {
        IReadOnlyCollection<string>? values = null;
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValues, Expected9)
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, value => values = value)));

        await cut.FindAll("li[role=option]")[0].ClickAsync();

        Assert.Equal(Expected10, values);
    }

    [Fact]
    public void ALaterItemWithTheSameKeyIsLeftOutAndTheLogSaysWhy()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var cut = context.Render<QuasarListbox<Server>>(p => p
            .Add(x => x.Label, "Servers")
            .Add(x => x.Items, new[] { new Server(4711, "A"), new Server(4711, "B"), new Server(2, "C") })
            .Add(x => x.ItemKey, server => server.Id));

        var options = cut.FindAll("[role=option]");
        Assert.Equal(2, options.Count);
        Assert.Contains("A", options[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("C", options[1].TextContent, StringComparison.Ordinal);
        // The log names the position and the item type, never the key value (row data stays out of log lines).
        Assert.Contains(capture.Messages, message => message.Contains("the Server at position 1 has the key of an earlier item", StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Messages, message =>
            message.Contains("the Server at position 1", StringComparison.Ordinal) && message.Contains("4711", StringComparison.Ordinal));
    }

    [Fact]
    public void AnItemWithANullKeyIsLeftOutAndTheRestOfTheListWorks()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var cut = context.Render<QuasarListbox<string?>>(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Items, new string?[] { "Apple", null, "Cherry" }));

        var options = cut.FindAll("[role=option]");
        Assert.Equal(2, options.Count);
        Assert.Contains("Cherry", options[1].TextContent, StringComparison.Ordinal);
        Assert.Contains(capture.Messages, message => message.Contains("ItemKey result for it, is null", StringComparison.Ordinal));
    }

    [Fact]
    public void AListWithoutALabelStillDrawsAndTheLogSaysWhy()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var cut = context.Render<QuasarListbox<string>>(p => p.Add(x => x.Items, Fruit));

        Assert.Equal(Fruit.Length, cut.FindAll("[role=option]").Count);
        Assert.Contains(capture.Messages, message => message.Contains("QuasarListbox: Label is blank", StringComparison.Ordinal));
    }

    [Fact]
    public void AMultipleListIgnoresTheSingleValueCallbackAndTheLogSaysWhy()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Items, Fruit)
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValueChanged, EventCallback.Factory.Create<string?>(this, _ => { })));

        Assert.Equal(Fruit.Length, cut.FindAll("[role=option]").Count);
        Assert.Contains(capture.Messages, message => message.Contains("SelectionMode Multiple reports through SelectedValues", StringComparison.Ordinal));
    }

    [Fact]
    public void ASingleListKeepsOnlyTheFirstOfSeveralSelectedValues()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Items, Fruit)
            .Add(x => x.SelectedValues, Expected11));

        var selected = cut.FindAll("[role=option][aria-selected=true]");
        Assert.Single(selected);
        Assert.Contains(Expected11[0], selected[0].TextContent, StringComparison.Ordinal);
        Assert.Contains(capture.Messages, message => message.Contains("Only the first is used", StringComparison.Ordinal));
    }

    [Fact]
    public void AVirtualizedListDrawsOnlyTheItemsInViewBetweenSpacers()
    {
        var items = Enumerable.Range(0, 1000).Select(number => $"Item {number.ToString(CultureInfo.InvariantCulture)}").ToArray();
        using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.Virtualize, true), items);

        var drawn = cut.FindAll("li[role=option]").Count;
        Assert.InRange(drawn, 1, 80);
        Assert.NotEmpty(cut.FindAll("li.quasar-listbox-spacer"));
        Assert.Equal("Item 0", cut.FindAll("li[role=option]")[0].TextContent.Trim());
        Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.attach");
    }

    [Fact]
    public async Task ScrollingAVirtualizedListDrawsTheItemsThatAreNowInView()
    {
        var items = Enumerable.Range(0, 1000).Select(number => $"Item {number.ToString(CultureInfo.InvariantCulture)}").ToArray();
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.Virtualize, true), items);
        var attach = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.attach");
        var reference = Assert.IsType<DotNetObjectReference<QuasarListboxCallback>>(attach.Arguments[2]);

        await cut.InvokeAsync(() => reference.Value.OnWindowScroll(3200, 320));

        var drawn = cut.FindAll("li[role=option]").Select(li => li.TextContent.Trim()).ToArray();
        Assert.Contains("Item 100", drawn, StringComparer.Ordinal);
        Assert.DoesNotContain("Item 0", drawn, StringComparer.Ordinal);
        Assert.InRange(drawn.Length, 1, 80);
    }

    [Fact]
    public void ANonVirtualizedListNeverAsksForAWindow()
    {
        using var context = new BunitContext();
        using var cut = Render(context);

        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.attach");
        Assert.Empty(cut.FindAll("li.quasar-listbox-spacer"));
    }

    [Fact]
    public async Task TheActiveItemIsScrolledIntoViewByTheScript()
    {
        await using var context = new BunitContext();
        using var cut = Render(context);

        // Keyboard focus already asks for a reveal, so the arrow key's own call is the one after those.
        await Focus(cut);
        var before = Reveals(context).Length;

        await Press(cut, "ArrowDown");

        await cut.WaitForAssertionAsync(() =>
        {
            var calls = Reveals(context);
            Assert.Equal(before + 1, calls.Length);
            var active = cut.FindAll("li[role=option]")[1];
            Assert.Contains("is-active", active.ClassList, StringComparer.Ordinal);
            Assert.Equal(active.Id, calls[^1].Arguments[1] as string);
        });

        static JSRuntimeInvocation[] Reveals(BunitContext context) =>
            [.. context.JSInterop.Invocations.Where(call => call.Identifier == "quasarUi.listbox.reveal")];
    }

    [Fact]
    public async Task TheListIsNotBuiltAgainWhenThePageRendersWithTheSameItems()
    {
        var asked = 0;
        Func<string, object> key = item =>
        {
            asked++;
            return item;
        };
        await using var context = new BunitContext();
        using var cut = Render(context, p => p.Add(x => x.ItemKey, key));
        var built = asked;
        Assert.Equal(Fruit.Length, built);

        cut.Render(p => p.Add(x => x.Label, "Fruit").Add(x => x.Items, Fruit).Add(x => x.ItemKey, key));
        await cut.FindAll("li[role=option]")[1].ClickAsync();

        // Neither the page's render nor choosing an item asks for the keys of every item again.
        Assert.Equal(built, asked);
        Assert.Equal("true", cut.FindAll("li[role=option]")[1].GetAttribute("aria-selected"));

        // Another list is built again.
        cut.Render(p => p.Add(x => x.Label, "Fruit").Add(x => x.Items, Expected12).Add(x => x.ItemKey, key));
        Assert.Equal(built * 2, asked);

        // So is a list with another count, even when it is the same object.
        var grown = new List<string>(Fruit);
        cut.Render(p => p.Add(x => x.Label, "Fruit").Add(x => x.Items, grown).Add(x => x.ItemKey, key));
        var afterGrown = asked;
        grown.Add("Elder");
        cut.Render(p => p.Add(x => x.Label, "Fruit").Add(x => x.Items, grown).Add(x => x.ItemKey, key));
        Assert.Equal(afterGrown + grown.Count, asked);
        Assert.Equal(5, cut.FindAll("li[role=option]").Count);
    }

    [Fact]
    public void ALazySequenceOfItemsStillShowsAndIsReadAgainOnEveryRender()
    {
        using var context = new BunitContext();
        using var cut = Render(context, items: Fruit.Where(name => name.Length > 0));

        Assert.Equal(Fruit.Length, cut.FindAll("li[role=option]").Count);

        cut.Render(p => p.Add(x => x.Label, "Fruit").Add(x => x.Items, Fruit.Where(name => name != "Apple")));

        Assert.Equal(Fruit.Length - 1, cut.FindAll("li[role=option]").Count);
    }

    [Fact]
    public async Task TheAnchorOfARangeFollowsItsItemWhenTheItemsAreReordered()
    {
        IReadOnlyCollection<string>? values = null;
        var changed = EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, value => values = value);
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, changed), ["A", "B", "C", "D", "E"]);

        await cut.FindAll("li[role=option]")[3].ClickAsync();
        cut.Render(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Items, Expected13)
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, changed));

        // D is the first item now, so the range from D to E is everything. An anchor left at position 3 would stop at C.
        await cut.FindAll("li[role=option]")[4].ClickAsync(new MouseEventArgs { ShiftKey = true });

        Assert.Equal(Expected13, values);
    }

    [Fact]
    public async Task ACallbackAloneDoesNotHandTheSelectionToThePage()
    {
        var changed = EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, _ => { });
        await using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, changed));

        await cut.FindAll("li[role=option]")[1].ClickAsync();
        cut.Render(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Items, Fruit)
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, changed));

        Assert.Equal(Expected1, Selected(cut));
    }

    [Fact]
    public void ASelectionThePagePassesInIsFollowedWhenThePageChangesIt()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValues, Expected14));
        Assert.Equal(Expected2, Selected(cut));

        cut.Render(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Items, Fruit)
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValues, Expected4));

        Assert.Equal(Expected15, Selected(cut));
    }

    [Fact]
    public async Task FocusFromAMouseDownDoesNotScrollTheListButFocusFromTheKeyboardDoes()
    {
        await using var mouseContext = new BunitContext();
        using var mouse = Render(mouseContext, p => p.Add(x => x.SelectedValue, "Damson"));
        await mouse.Find("ul").TriggerEventAsync("onmousedown", new MouseEventArgs());
        await Focus(mouse);

        // The selected item is still the active one, but the list stays where it is under the pointer.
        Assert.Equal(mouse.FindAll("li[role=option]")[3].Id, mouse.Find("ul").GetAttribute("aria-activedescendant"));
        Assert.DoesNotContain(mouseContext.JSInterop.Invocations, call => call.Identifier == "quasarUi.listbox.reveal");

        await using var keyboardContext = new BunitContext();
        using var keyboard = Render(keyboardContext, p => p.Add(x => x.SelectedValue, "Damson"));
        await Focus(keyboard);

        Assert.Contains(keyboardContext.JSInterop.Invocations, call => call.Identifier == "quasarUi.listbox.reveal");
    }

    [Fact]
    public async Task LeavingTheListClearsTheActiveItemSoNoRingStaysDrawn()
    {
        await using var context = new BunitContext();
        using var cut = Render(context);
        await Focus(cut);
        Assert.NotEmpty(cut.FindAll("li.is-active"));

        await cut.Find("ul").TriggerEventAsync("onblur", new FocusEventArgs());

        Assert.Empty(cut.FindAll("li.is-active"));
        Assert.Null(cut.Find("ul").GetAttribute("aria-activedescendant"));
    }

    [Fact]
    public void ExtraAttributesAndTheClassReachTheListAndTheRoot()
    {
        using var context = new BunitContext();
        using var cut = Render(context, p => p
            .Add(x => x.Class, "mine")
            .AddUnmatched("data-test", "x"));

        Assert.Contains("mine", cut.Find("div.quasar-listbox").ClassList, StringComparer.Ordinal);
        Assert.Equal("x", cut.Find("ul").GetAttribute("data-test"));
    }
}
