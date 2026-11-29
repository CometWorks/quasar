using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the second review round: locked controls, stale options, bindings and logged mistakes.</summary>
public sealed class QuasarRoundTwoFixTests
{
    private static readonly QuasarOption<string>[] Choices =
    [
        new("a", "Alpha"),
        new("b", "Bravo") { Disabled = true },
        new("c", "Charlie"),
    ];

    [Fact]
    public void ADisabledChipHasNoClickOrCloseHandler()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarChip>(parameters => parameters
            .Add(p => p.Disabled, true)
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { }))
            .Add(p => p.OnClose, EventCallback.Factory.Create(this, () => { }))
            .Add(p => p.ChildContent, "Chip"));

        // Both buttons (the chip's action and its close mark) are drawn, so the check below covers them.
        var buttons = cut.FindAll("button");
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, button => Assert.DoesNotContain("blazor:onclick", button.OuterHtml, StringComparison.Ordinal));
    }

    [Fact]
    public void AChipGroupDrawsNoHandlerForADisabledOption()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarChipGroup<string>>(parameters => parameters
            .Add(p => p.Items, Choices)
            .Add(p => p.Value, Array.Empty<string>()));

        var buttons = cut.FindAll("button.quasar-chip-action");
        Assert.Contains("blazor:onclick", buttons[0].OuterHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onclick", buttons[1].OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALockedCheckboxKeepsItsMixedStateOnAForgedChange()
    {
        var indeterminateReports = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCheckbox>(parameters => parameters
            .Add(p => p.Disabled, true)
            .Add(p => p.Indeterminate, true)
            .Add(p => p.IndeterminateChanged, EventCallback.Factory.Create<bool>(this, _ => indeterminateReports++)));

        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("input"), "onchange", new ChangeEventArgs { Value = true });

        Assert.Equal(0, indeterminateReports);
    }

    [Fact]
    public void ADisabledFieldsEndIconButtonHasNoHandler()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Disabled, true)
            .Add(p => p.EndIcon, "search")
            .Add(p => p.OnEndIconClick, EventCallback.Factory.Create(this, () => { })));

        Assert.DoesNotContain("blazor:onclick", cut.Find("button.quasar-input-action").OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledLinkItemHasNoAddressAndNoHandler()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .Add(p => p.Disabled, true)
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));

        var item = cut.Find("a[role=link][aria-disabled=true]");
        Assert.False(item.HasAttribute("href"));
        Assert.DoesNotContain("blazor:onclick", item.OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEditTypedBeforeTheFieldIsLockedIsNeverCommitted()
    {
        var raised = new List<string>();

        // On a fake clock: the pause passes only after the lock, when the test moves the clock well past it.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "start")
            .Add(p => p.Immediate, true)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, raised.Add)));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "typed" });
        cut.Render(parameters => parameters.Add(p => p.Disabled, true));
        time.Advance(TimeSpan.FromSeconds(10));
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Empty(raised);
        Assert.Equal("start", cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public async Task AnImmediateNumberFieldCommitsAValueInsideItsLimits()
    {
        var raised = new List<int>();

        // On a fake clock, moved well past the pause before the check.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 1)
            .Add(p => p.Max, "10")
            .Add(p => p.Immediate, true)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<int>(this, raised.Add)));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "500" });
        await cut.Find("input").BlurAsync(new FocusEventArgs());
        time.Advance(TimeSpan.FromSeconds(10));
        await QuasarFieldClock.SettleAsync(cut);

        Assert.DoesNotContain(500, raised);

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "500" });
        Assert.Equal(10, raised[^1]);

        // A value between the limits is committed as typed.
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "7" });
        Assert.Equal(7, raised[^1]);
    }

    [Fact]
    public async Task MaxLengthNeverSplitsACharacterOutsideTheBasicPlane()
    {
        var raised = new List<string>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.MaxLength, 3)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, raised.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "ab\U0001F600" });

        Assert.Equal("ab", Assert.Single(raised));
    }

    [Fact]
    public void ALockedMultiSelectDisablesEveryChoiceInItsPanel()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Items, Choices)
            .Add(p => p.Value, Array.Empty<string>())
            .Add(p => p.ReadOnly, true));

        var boxes = cut.FindAll(".quasar-multiselect-options input[type=checkbox]");
        Assert.NotEmpty(boxes);
        Assert.All(boxes, box => Assert.True(box.HasAttribute("disabled")));
    }

    private sealed record Thing(string Id);

    private static readonly Thing?[] ThingsWithANull = [new Thing("one"), null, new Thing("two")];

    [Fact]
    public void ANullItemNeverReachesItemKey()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        var exception = Record.Exception(() =>
        {
            using var rendered = context.Render<QuasarListbox<Thing?>>(parameters => parameters
                .Add(p => p.Label, "Things")
                .Add(p => p.Items, ThingsWithANull)
                .Add(p => p.ItemKey, thing => thing!.Id));
            Assert.Equal(2, rendered.FindAll("[role=option]").Count);
        });

        Assert.Null(exception);
        Assert.Contains(capture.Messages, line => line.Contains("an item, or the ItemKey result for it, is null", StringComparison.Ordinal));
    }

    private static readonly string[] Letters = ["x", "y", "z"];

    [Fact]
    public async Task AMultipleListKeepsItsTicksWhenAPageAlsoPassesASingleValue()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarListbox<string>>(parameters => parameters
            .Add(p => p.Label, "Letters")
            .Add(p => p.Items, Letters)
            .Add(p => p.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(p => p.SelectedValue, "z"));

        await cut.FindAll("[role=option]")[0].ClickAsync(new MouseEventArgs());
        cut.Render(parameters => parameters.Add(p => p.SelectedValue, "z"));

        Assert.Equal("true", cut.FindAll("[role=option]")[0].GetAttribute("aria-selected"));
    }

    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    [Fact]
    public async Task AGuardThatCannotWorkLeavesTheArrowKeysOpeningTabs()
    {
        var changes = new List<string?>();
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarTabItem[] tabs = [new("first", "First", Text("1")), new("second", "Second", Text("2"))];
        using var cut = context.Render<QuasarTabs>(parameters => parameters
            .Add(p => p.Tabs, tabs)
            .Add(p => p.GuardDirty, true)
            .Add(p => p.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Contains("second", changes, StringComparer.Ordinal);
        Assert.Contains(capture.Messages, line => line.Contains("IQuasarDialogService, which is not registered", StringComparison.Ordinal));
    }

    [Fact]
    public void AReplacedTabItemShowsItsNewTitle()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarTabItem[] before = [new("only", "Old title", Text("x"))];
        QuasarTabItem[] after = [new("only", "New title", Text("x"))];
        using var cut = context.Render<QuasarTabs>(parameters => parameters.Add(p => p.Tabs, before));

        cut.Render(parameters => parameters.Add(p => p.Tabs, after));

        Assert.Contains("New title", cut.Find("[role=tab]").TextContent, StringComparison.Ordinal);
    }

    private sealed record Row(string Name);

    private static readonly Row[] TwoRows = [new("one"), new("two")];

    [Fact]
    public void ARefusedColumnPropertyIsLoggedOnceAcrossRenders()
    {
        const string title = "round-two-column-title";
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        RenderFragment columns = builder =>
        {
            builder.OpenComponent<QuasarTableColumn<Row>>(0);
            builder.AddComponentParameter(1, nameof(QuasarTableColumn<Row>.Title), title);
            builder.AddComponentParameter(2, nameof(QuasarTableColumn<Row>.Property), (Expression<Func<Row, object?>>)(row => row.Name.ToUpperInvariant()));
            builder.CloseComponent();
        };
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, TwoRows)
            .Add(p => p.HeaderContent, columns));

        cut.Render(parameters => parameters.Add(p => p.Items, TwoRows));
        cut.Render(parameters => parameters.Add(p => p.Items, TwoRows));

        Assert.Single(capture.Messages, line => line.Contains(title, StringComparison.Ordinal));
    }

    private sealed class Person
    {
        public string Name { get; set; } = string.Empty;
    }

    private static string Lookup(string key) => key;

    [Fact]
    public void ARefusedBoundExpressionIsLoggedOnceAcrossRenders()
    {
        const string fieldId = "round-two-field-id";
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var model = new Person();
        RenderFragment content = builder =>
        {
            builder.OpenComponent<QuasarTextField>(0);
            builder.AddComponentParameter(1, nameof(QuasarTextField.Id), fieldId);
            builder.AddComponentParameter(2, nameof(QuasarTextField.Value), "v");
            builder.AddComponentParameter(3, nameof(QuasarTextField.ValueExpression), (Expression<Func<string>>)(() => Lookup("k")));
            builder.CloseComponent();
        };
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Model, model)
            .Add(p => p.ChildContent, content));

        cut.Render(parameters => parameters.Add(p => p.Model, model));
        cut.Render(parameters => parameters.Add(p => p.Model, model));

        Assert.Single(capture.Messages, line => line.Contains(fieldId, StringComparison.Ordinal));
    }

    private static readonly Row[] SixtyRows = [.. Enumerable.Range(1, 60).Select(index => new Row("Row" + index.ToString(CultureInfo.InvariantCulture)))];

    private sealed class BoundHost : ComponentBase
    {
        public int Size { get; private set; } = 10;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarTable<Row>>(0);
            builder.AddComponentParameter(1, nameof(QuasarTable<Row>.Items), SixtyRows);
            builder.AddComponentParameter(2, nameof(QuasarTable<Row>.RowsPerPage), Size);
            builder.AddComponentParameter(3, nameof(QuasarTable<Row>.RowsPerPageChanged), EventCallback.Factory.Create<int>(this, size => Size = size));
            builder.AddComponentParameter(4, nameof(QuasarTable<Row>.RowTemplate), (RenderFragment<Row>)(row => cell =>
            {
                cell.OpenElement(0, "td");
                cell.AddContent(1, row.Name);
                cell.CloseElement();
            }));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task ABoundRowsPerPageEchoKeepsTheUsersPickAndThePagesOwnValue()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<BoundHost>();

        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync(new ChangeEventArgs { Value = "25" });

        var table = cut.FindComponent<QuasarTable<Row>>().Instance;

        // What the page sees: the echo carries the pick, 25 rows are drawn, and the size select shows 25.
        Assert.Equal(25, cut.Instance.Size);
        Assert.Equal(25, cut.FindAll("tbody tr").Count);
        Assert.Equal("25", cut.Find("select.quasar-table-pagesize-select").GetAttribute("value"));

        // The two fields behind that (the user's pick and the page's own value) are kept as implementation pins.
        Assert.Equal(25, table._userPageSize);
        Assert.Equal(10, table._pageRowsPerPage);
    }
}
