using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui.Toasts;
using Quasar.Components.Shared;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Tests added by the round C2 test fixes (agent GXQ): the tests the C2 reviews found missing. A search row that waits for
/// its delay, a toast action that cannot run twice, the tree's depth limit, the grid's export and copy defusing a formula,
/// and a forged change on every locked field.
/// </summary>
public sealed class QuasarC2FixGXQTests
{
    private sealed record Row(string Name, int Port);

    private sealed record Node(string Id, List<Node> Kids);

    // ---- R5 L2: the searching row waits for its delay ----

    [Fact]
    public async Task TheSearchingRowAppearsOnlyAfterItsDelayHasPassed()
    {
        var release = new TaskCompletionSource<IEnumerable<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new QuasarCountingClock();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<TimeProvider>(clock);
        using var cut = context.Render<QuasarAutocomplete>(p => p
            .Add(x => x.Id, "chat")
            .Add(x => x.Label, "Command")
            .Add(x => x.DebounceMilliseconds, 0)
            .Add(x => x.SearchingDelay, 400)
            .Add(x => x.SearchAsync, async (text, token) => await release.Task.WaitAsync(token)));

        // The handler runs as long as the search does, so the test goes on without waiting for it.
        var typing = cut.Find("input").InputAsync("/s");
        await cut.WaitForAssertionAsync(() => Assert.True(clock.Timers > 0));

        clock.Advance(TimeSpan.FromMilliseconds(399));
        await QuasarFieldClock.SettleAsync(cut);
        Assert.Empty(cut.FindAll("li.is-searching"));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await cut.WaitForAssertionAsync(() => Assert.Equal("Searching...", cut.Find("li.is-searching").TextContent.Trim()));

        release.SetResult(["/save"]);
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("li.is-searching")));
    }

    // ---- SY F2: a toast's action runs once, also when it is clicked twice ----

    [Fact]
    public async Task ASecondClickOnAToastActionWhileItRunsDoesNotRunItAgain()
    {
        var runs = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        await using var context = new QuasarBunitContext();
        context.Services.AddLogging();
        service.Add("gxq undo", QuasarSeverity.Normal, options =>
        {
            options.ActionText = "Undo";
            options.OnAction = async () =>
            {
                Interlocked.Increment(ref runs);
                await gate.Task.WaitAsync(QuasarTestWait.Gate);
            };
        });
        var toast = Assert.Single(service.Snapshot);
        context.Services.Replace(ServiceDescriptor.Singleton(service));
        context.Services.Replace(ServiceDescriptor.Singleton<IQuasarToastService>(service));
        using var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, toast));
        var action = cut.Find(".quasar-toast-action");

        // The first click is kept: its action waits on the gate. The button is now disabled, and a real browser sends no
        // click to it; bUnit also skips a disabled button, so the second click is forged on the button's own handler. That
        // way the component's own guards decide, not the disabled attribute.
        var first = action.ClickAsync();
        await cut.WaitForAssertionAsync(() => Assert.Equal(1, Volatile.Read(ref runs)));
        await cut.WaitForAssertionAsync(() => Assert.True(cut.Find(".quasar-toast-action").HasAttribute("disabled")));
        var second = QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find(".quasar-toast-action"), "onclick", new MouseEventArgs());
        await QuasarFieldClock.SettleAsync(cut);

        gate.SetResult();
        await first.WaitAsync(QuasarTestWait.Gate);
        await second.WaitAsync(QuasarTestWait.Gate);

        Assert.Equal(1, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task AToastActionClickedTwiceAfterItFinishedRunsOnce()
    {
        var runs = 0;
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        await using var context = new QuasarBunitContext();
        context.Services.AddLogging();
        service.Add("gxq retry", QuasarSeverity.Normal, options =>
        {
            options.ActionText = "Retry";
            options.OnAction = () =>
            {
                Interlocked.Increment(ref runs);
                return Task.CompletedTask;
            };
        });
        var toast = Assert.Single(service.Snapshot);
        context.Services.Replace(ServiceDescriptor.Singleton(service));
        context.Services.Replace(ServiceDescriptor.Singleton<IQuasarToastService>(service));
        using var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, toast));
        var action = cut.Find(".quasar-toast-action");

        await action.ClickAsync();
        Assert.True(cut.Find(".quasar-toast-action").HasAttribute("disabled"));

        // The button stays disabled once it has run, so the second click is forged on its handler (see the test above).
        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find(".quasar-toast-action"), "onclick", new MouseEventArgs());

        Assert.Equal(1, Volatile.Read(ref runs));
    }

    // ---- SY1 F1: the tree shows no more than 64 levels ----

    [Fact]
    public void ATreeOfUniqueKeysIsCutAtSixtyFourLevels()
    {
        // 100 levels, every key different, so only the depth limit can stop the chain (a loop check never fires).
        var nodes = Enumerable.Range(0, 100).Select(level => new Node("level-" + level.ToString(CultureInfo.InvariantCulture), [])).ToArray();
        for (var level = 0; level < nodes.Length - 1; level++)
            nodes[level].Kids.Add(nodes[level + 1]);

        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Deep")
            .Add(x => x.Items, [nodes[0]])
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Text, node => node.Id)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.InitiallyExpanded, nodes.Select(node => node.Id).ToArray()));

        var items = cut.FindAll("[role=treeitem]");
        Assert.Equal(64, items.Count);
        Assert.DoesNotContain("level-64", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("level-63", cut.Markup, StringComparison.Ordinal);
    }

    // ---- SY2 F1: the grid's export and copy defuse a cell that starts like a formula ----

    private static void FormulaHeader(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "=Title");
        builder.AddAttribute(2, "FilterBy", (Func<Row, string?>)(row => row.Name));
        builder.CloseComponent();
    }

    private static RenderFragment FormulaRow(Row row) => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };

    private static readonly QuasarOption<string>[] AlphaAndBravo = [new("a", "Alpha"), new("b", "Bravo")];

    private static readonly Row[] FormulaRows = [new("=1+1", 1), new("@cmd", 2), new("Plain", 3)];

    [Fact]
    public async Task TheGridExportDefusesAHeadingAndACellThatStartLikeAFormula()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, FormulaRows)
            .Add(x => x.ExportCsv, true)
            .Add(x => x.ExportFileName, "formulas.csv")
            .Add(x => x.HeaderContent, FormulaHeader)
            .Add(x => x.RowTemplate, FormulaRow));

        await cut.FindAll(".quasar-table-toolbar button").First(button => button.TextContent.Contains("Export CSV", StringComparison.Ordinal)).ClickAsync();

        var call = Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.downloadText");
        Assert.Equal("\uFEFF'=Title\r\n'=1+1\r\n'@cmd\r\nPlain\r\n", (string)call.Arguments[1]!);
    }

    [Fact]
    public async Task TheGridCopyDefusesAHeadingAndACellThatStartLikeAFormula()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var clipboard = context.JSInterop.Setup<bool>("quasarUi.copyText", _ => true);
        clipboard.SetResult(true);
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, FormulaRows)
            .Add(x => x.CopyRows, true)
            .Add(x => x.HeaderContent, FormulaHeader)
            .Add(x => x.RowTemplate, FormulaRow));

        await cut.FindAll("button").First(button => button.TextContent.Contains("Copy", StringComparison.Ordinal)).ClickAsync();

        var text = (string)Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.copyText").Arguments[0]!;
        Assert.Equal("'=Title\n'=1+1\n'@cmd\nPlain\n", text);
    }

    // ---- SY2 F2: a forged change on a locked field raises nothing ----

    // Forges the events on the field's input the way a browser could and lets every pause that could still commit a recorded
    // edit pass. Every forged event is started, the fake clock is moved past the pauses, and only then is the event awaited
    // (bounded), so a control that wrongly accepts the input fails the test instead of waiting on the clock for ever. A
    // control without a handler for an event cannot be forged with it.
    private static async Task<(int Raised, int Dispatched)> ForgeAsync<TComponent, TValue>(
        bool locked,
        Expression<Func<TComponent, bool>> lockParameter,
        Action<ComponentParameterCollectionBuilder<TComponent>>? extra,
        string selector,
        EventArgs args,
        string[] events)
        where TComponent : QuasarFieldBase<TValue>
    {
        var raised = 0;
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<TComponent>(p =>
        {
            p.Add(lockParameter, locked);
            p.Add(x => x.ValueChanged, EventCallback.Factory.Create<TValue>(new object(), (Action<TValue>)(_ => Interlocked.Increment(ref raised))));
            extra?.Invoke(p);
        });

        var dispatched = 0;
        foreach (var eventName in events)
        {
            Task forged;
            try
            {
                forged = QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find(selector), eventName, args);
                dispatched++;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("has no " + eventName + " handler", StringComparison.Ordinal))
            {
                // This control does not listen to that event.
                continue;
            }

            time.Advance(TimeSpan.FromSeconds(10));
            await QuasarFieldClock.SettleAsync(cut);
            await forged.WaitAsync(QuasarTestWait.Gate, CancellationToken.None);
        }

        time.Advance(TimeSpan.FromSeconds(10));
        await QuasarFieldClock.SettleAsync(cut);
        return (Volatile.Read(ref raised), dispatched);
    }

    // The same forged events are first sent to an unlocked field, which has to take them (the positive control: the payload
    // is one the control accepts), and then to the locked field, which must raise nothing.
    private static async Task AssertLockedAsync<TComponent, TValue>(
        Expression<Func<TComponent, bool>> lockParameter,
        Action<ComponentParameterCollectionBuilder<TComponent>>? extra,
        string selector,
        EventArgs args,
        params string[] events)
        where TComponent : QuasarFieldBase<TValue>
    {
        var open = await ForgeAsync<TComponent, TValue>(false, lockParameter, extra, selector, args, events);
        Assert.True(open.Dispatched > 0, "No handler took a forged event, so the test proved nothing.");
        Assert.True(open.Raised > 0, "The same forged events raised nothing on an unlocked field, so the payload proves nothing.");

        var locked = await ForgeAsync<TComponent, TValue>(true, lockParameter, extra, selector, args, events);
        Assert.True(locked.Dispatched > 0, "No handler took a forged event, so the test proved nothing.");
        Assert.Equal(0, locked.Raised);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedSwitchTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarSwitch, bool>(disabled ? p => p.Disabled : p => p.ReadOnly, null,
            "input[type=checkbox]", new ChangeEventArgs { Value = true }, "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedCheckboxTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarCheckbox, bool>(disabled ? p => p.Disabled : p => p.ReadOnly, null,
            "input[type=checkbox]", new ChangeEventArgs { Value = true }, "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedSliderTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarSlider, double>(disabled ? p => p.Disabled : p => p.ReadOnly, p => p.Add(x => x.Immediate, true),
            "input[type=range]", new ChangeEventArgs { Value = "40" }, "oninput", "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedRangeSliderTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarRangeSlider, QuasarRange>(disabled ? p => p.Disabled : p => p.ReadOnly, p => p.Add(x => x.Value, new QuasarRange(10, 90)),
            "input[type=range]", new ChangeEventArgs { Value = "30" }, "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedOtpFieldTakesNoForgedInput(bool disabled) =>
        AssertLockedAsync<QuasarOtpField, string>(disabled ? p => p.Disabled : p => p.ReadOnly, p => p.Add(x => x.Length, 3),
            "input", new ChangeEventArgs { Value = "123" }, "oninput", "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedMaskedFieldTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarMaskedField, string>(disabled ? p => p.Disabled : p => p.ReadOnly, p => p.Add(x => x.Mask, "000"),
            "input", new ChangeEventArgs { Value = "123" }, "oninput", "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedNumberFieldTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarNumberField<int>, int>(disabled ? p => p.Disabled : p => p.ReadOnly, p => p.Add(x => x.Immediate, true),
            "input", new ChangeEventArgs { Value = "5" }, "oninput", "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedDateFieldTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarDateField, DateOnly?>(disabled ? p => p.Disabled : p => p.ReadOnly, null,
            "input", new ChangeEventArgs { Value = "2026-01-02" }, "oninput", "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedColourPickerTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarColorPicker, QuasarColor>(disabled ? p => p.Disabled : p => p.ReadOnly, null,
            "input[type=color]", new ChangeEventArgs { Value = "#ff0000" }, "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALockedRatingDrawsNoInputAndNoHandlerToForge(bool disabled)
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarRating>(p => p
            .Add(x => x.Disabled, disabled)
            .Add(x => x.ReadOnly, !disabled)
            .Add(x => x.Value, 2));

        Assert.Empty(cut.FindAll("input"));
        Assert.Empty(cut.FindAll("button"));
        Assert.DoesNotContain("blazor:on", cut.Markup, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedToggleGroupTakesNoForgedClick(bool disabled)
    {
        QuasarOption<string>[] options = [new("a", "Alpha"), new("b", "Bravo")];
        return AssertLockedAsync<QuasarToggleGroup<string>, string>(disabled ? p => p.Disabled : p => p.ReadOnly,
            p => p.Add(x => x.Items, options),
            "button.quasar-toggle-option", new MouseEventArgs(), "onclick");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedAutocompleteTakesNoForgedInput(bool disabled) =>
        AssertLockedAsync<QuasarAutocomplete, string>(disabled ? p => p.Disabled : p => p.ReadOnly,
            p => p.Add(x => x.SearchAsync, (text, token) => Task.FromResult<IEnumerable<string>>(["/save"])),
            "input", new ChangeEventArgs { Value = "/s" }, "oninput", "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedSelectTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarSelect<string>, string>(disabled ? p => p.Disabled : p => p.ReadOnly, p => p.Add(x => x.Items, AlphaAndBravo),
            "select", new ChangeEventArgs { Value = "0" }, "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedRadioGroupTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarRadioGroup<string>, string>(disabled ? p => p.Disabled : p => p.ReadOnly, p => p.Add(x => x.Items, AlphaAndBravo),
            "input[type=radio]", new ChangeEventArgs { Value = "on" }, "onchange");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ALockedDateRangeFieldTakesNoForgedChange(bool disabled) =>
        AssertLockedAsync<QuasarDateRangeField, QuasarDateRange>(disabled ? p => p.Disabled : p => p.ReadOnly, null,
            "input", new ChangeEventArgs { Value = "2026-01-02" }, "oninput", "onchange");

    [Fact]
    public async Task ADisabledCheckboxRaisesNeitherItsValueNorItsIndeterminateStateFromAForgedChange()
    {
        var values = 0;
        var states = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarCheckbox>(p => p
            .Add(x => x.Disabled, true)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<bool>(this, _ => values++))
            .Add(x => x.IndeterminateChanged, EventCallback.Factory.Create<bool>(this, _ => states++)));

        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("input[type=checkbox]"), "onchange", new ChangeEventArgs { Value = true });
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Equal(0, values);
        Assert.Equal(0, states);
    }
}
