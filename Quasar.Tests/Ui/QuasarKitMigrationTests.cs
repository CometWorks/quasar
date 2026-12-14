using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Control features added for the MudBlazor page migration.</summary>
public sealed class QuasarKitMigrationTests
{
    private sealed record Row(string Name);

    [Fact]
    public void SelectListsDeclaredItemsAfterItemsAndSelectsTheBoundValue()
    {
        var value = "b";
        using var context = new BunitContext();
        var changed = EventCallback.Factory.Create<string>(this, next => value = next);

        using var cut = context.Render<QuasarSelect<string>>(parameters => parameters
            .Add(p => p.Value, value)
            .Add(p => p.ValueChanged, changed)
            .Add(p => p.Items, new[] { new QuasarOption<string>("first", "First") })
            .Add(p => p.ChildContent, (RenderFragment)(builder =>
            {
                builder.AddContent(0, Item("a", "Alpha", disabled: false));
                builder.AddContent(10, Item("b", null, disabled: false));
                builder.AddContent(20, Item("c", "Charlie", disabled: true));
            })));

        var options = cut.FindAll("option");
        Assert.Equal(["First", "Alpha", "b", "Charlie"], options.Select(option => option.TextContent));
        Assert.True(options[3].HasAttribute("disabled"));
        Assert.Equal(options[2].GetAttribute("value"), cut.Find("select").GetAttribute("value"));

        cut.Find("select").Change(options[1].GetAttribute("value")!);
        Assert.Equal("a", value);

        cut.Find("select").Change(options[3].GetAttribute("value")!);
        Assert.Equal("a", value);

        cut.Find("select").Change("0");
        Assert.Equal("first", value);
    }

    [Fact]
    public void ErrorTextShowsBeforeTouchAndMakesTheFieldInvalid()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Label, "Name")
            .Add(p => p.Value, string.Empty)
            .Add(p => p.ErrorText, "Name is taken."));

        Assert.Contains("Name is taken.", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
        Assert.False(cut.Instance.IsValid);

        cut.Render(parameters => parameters.Add(p => p.ErrorText, (string?)null));
        Assert.DoesNotContain("Name is taken.", cut.Markup, StringComparison.Ordinal);
        Assert.True(cut.Instance.IsValid);
    }

    [Fact]
    public void StartIconDecoratesASingleLineField()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Label, "Search")
            .Add(p => p.StartIcon, QuasarIcons.Search));

        var wrapper = cut.Find(".quasar-input-control");
        Assert.NotNull(wrapper.QuerySelector(".quasar-input-adornment[aria-hidden='true'] svg"));
        Assert.NotNull(wrapper.QuerySelector("input"));
    }

    [Fact]
    public void TableWithoutPagerShowsEveryRow()
    {
        var rows = Enumerable.Range(1, 25).Select(index => new Row("Row " + index)).ToList();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.ShowPager, false)
            .Add(p => p.RowTemplate, row => builder => Cell(builder, row.Name)));

        Assert.Equal(25, cut.FindAll("tbody tr").Count);
        Assert.Empty(cut.FindAll("button[aria-label='Next page']"));
    }

    [Fact]
    public void TurningThePagerBackOnPagesTheRowsAgain()
    {
        var rows = Enumerable.Range(1, 25).Select(index => new Row("Row " + index.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.ShowPager, false)
            .Add(p => p.RowTemplate, row => builder => Cell(builder, row.Name)));

        Assert.Equal(25, cut.FindAll("tbody tr").Count);

        cut.Render(p => p.Add(x => x.ShowPager, true));
        Assert.Equal(10, cut.FindAll("tbody tr").Count);
        Assert.NotEmpty(cut.FindAll("button[aria-label='Next page']"));

        cut.Render(p => p.Add(x => x.ShowPager, false));
        Assert.Equal(25, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public void ColumnRendersCustomHeadingAndClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, [new Row("Alpha")])
            .Add(p => p.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, nameof(QuasarTableColumn<Row>.Title), "Select");
                builder.AddAttribute(2, nameof(QuasarTableColumn<Row>.Class), "narrow");
                builder.AddAttribute(3, nameof(QuasarTableColumn<Row>.ChildContent),
                    (RenderFragment)(inner => inner.AddMarkupContent(0, "<input type=\"checkbox\" aria-label=\"Select all\" />")));
                builder.CloseComponent();
            }))
            .Add(p => p.RowTemplate, row => builder => Cell(builder, row.Name)));

        var heading = cut.Find("th");
        Assert.Contains("narrow", heading.ClassList);
        Assert.NotNull(heading.QuerySelector("input[aria-label='Select all']"));
        Assert.DoesNotContain("Select<", heading.InnerHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void TabsListDeclaredPanelsAndHonourAnInitialIndexForALaterPanel()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(parameters => parameters
            .Add(p => p.ActiveIndex, 1)
            .Add(p => p.ChildContent, (RenderFragment)(builder =>
            {
                builder.AddContent(0, Panel("First", "first body", disabled: false));
                builder.AddContent(10, Panel("Second", "second body", disabled: false));
                builder.AddContent(20, Panel("Third", "third body", disabled: true));
            })));

        var tabs = cut.FindAll("[role=tab]");
        Assert.Equal(["First", "Second", "Third"], tabs.Select(tab => tab.TextContent.Trim()));
        Assert.Equal("true", tabs[1].GetAttribute("aria-selected"));
        Assert.Equal("true", tabs[2].GetAttribute("aria-disabled"));
        Assert.False(tabs[2].HasAttribute("disabled"));
        Assert.Contains("second body", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("first body", cut.Markup, StringComparison.Ordinal);

        cut.FindAll("[role=tab]")[0].Click();
        Assert.Contains("first body", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("second body", cut.Markup, StringComparison.Ordinal);

        // The first arrow moves focus to the disabled tab; the next one moves on from there and selects.
        cut.Find("[role=tablist]").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowLeft" });
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));
        cut.Find("[role=tablist]").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowLeft" });
        Assert.Equal("true", cut.FindAll("[role=tab]")[1].GetAttribute("aria-selected"));
    }

    [Fact]
    public void TableSortsByItsInitialSortKeyOnceTheColumnRegisters()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, [new Row("Alpha"), new Row("Charlie"), new Row("Bravo")])
            .Add(p => p.ShowPager, false)
            .Add(p => p.InitialSortKey, "Name")
            .Add(p => p.InitialSortDescending, true)
            .Add(p => p.RowClass, (row, index) => index == 0 ? "first" : null)
            .Add(p => p.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, nameof(QuasarTableColumn<Row>.Title), "Name");
                builder.AddAttribute(2, nameof(QuasarTableColumn<Row>.SortBy), (Func<Row, object?>)(row => row.Name));
                builder.CloseComponent();
            }))
            .Add(p => p.RowTemplate, row => builder => Cell(builder, row.Name)));

        cut.WaitForAssertion(() =>
            Assert.Equal(["Charlie", "Bravo", "Alpha"], cut.FindAll("tbody tr").Select(row => row.TextContent)));
        Assert.Equal(["Charlie", "Bravo", "Alpha"], cut.Instance.SortedItems.Select(row => row.Name));
        Assert.Contains("first", cut.FindAll("tbody tr")[0].ClassList);
        Assert.Equal("descending", cut.Find("th").GetAttribute("aria-sort"));
    }

    [Fact]
    public async Task RowMouseClickReportsModifierKeys()
    {
        QuasarTableRowClickEventArgs<Row>? clicked = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, [new Row("Alpha"), new Row("Bravo")])
            .Add(p => p.OnRowMouseClick, args => clicked = args)
            .Add(p => p.RowTemplate, row => builder => Cell(builder, row.Name)));

        await cut.FindAll("tbody tr")[1].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { CtrlKey = true });

        Assert.NotNull(clicked);
        Assert.Equal("Bravo", clicked.Item.Name);
        Assert.Equal(1, clicked.Index);
        Assert.True(clicked.Mouse.CtrlKey);
        Assert.Contains("quasar-table-row-clickable", cut.FindAll("tbody tr")[0].ClassList);
    }

    [Fact]
    public async Task RowMouseClickWithRowKeyUsesTheCurrentRowAndIndex()
    {
        QuasarTableRowClickEventArgs<Row>? clicked = null;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, [new Row("Alpha"), new Row("Bravo"), new Row("Charlie")])
            .Add(p => p.RowKey, row => row.Name)
            .Add(p => p.OnRowMouseClick, args => clicked = args)
            .Add(p => p.RowTemplate, row => builder => Cell(builder, row.Name)));

        await cut.FindAll("tbody tr")[1].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { ShiftKey = true });

        Assert.NotNull(clicked);
        Assert.Equal("Bravo", clicked.Item.Name);
        Assert.Equal(1, clicked.Index);
        Assert.True(clicked.Mouse.ShiftKey);

        cut.Render(p => p.Add(x => x.Items, (IReadOnlyList<Row>)[new Row("Charlie"), new Row("Bravo"), new Row("Alpha")]));
        await cut.FindAll("tbody tr")[0].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { CtrlKey = true });

        Assert.NotNull(clicked);
        Assert.Equal("Charlie", clicked.Item.Name);
        Assert.Equal(0, clicked.Index);
        Assert.True(clicked.Mouse.CtrlKey);
    }

    [Theory]
    [InlineData("13:45", 13, 45)]
    [InlineData("", null, null)]
    public void TimeFieldParsesTheNativeValue(string text, int? hours, int? minutes)
    {
        TimeSpan? value = TimeSpan.FromHours(1);
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTimeField>(parameters => parameters
            .Add(p => p.Label, "Time of day")
            .Add(p => p.Value, value)
            .Add(p => p.ValueChanged, next => value = next));

        Assert.Equal("01:00", cut.Find("input[type=time]").GetAttribute("value"));
        cut.Find("input").Change(text);
        Assert.Equal(hours is null ? null : new TimeSpan(hours.Value, minutes!.Value, 0), value);
    }

    [Fact]
    public void DateFieldParsesTheNativeValue()
    {
        DateTime? value = new DateTime(2026, 1, 2);
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDateField>(parameters => parameters
            .Add(p => p.Label, "From date")
            .Add(p => p.Value, value)
            .Add(p => p.ValueChanged, next => value = next));

        Assert.Equal("2026-01-02", cut.Find("input[type=date]").GetAttribute("value"));
        cut.Find("input").Change("2026-11-29");
        Assert.Equal(new DateTime(2026, 11, 29), value);
    }

    [Fact]
    public async Task ImmediateTextFieldCommitsTypedTextBeforeReportingEnter()
    {
        var value = "";
        string? seenOnEnter = null;
        using var context = new BunitContext();
        IRenderedComponent<QuasarTextField>? cut = null;
        cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Label, "Message")
            .Add(p => p.Value, value)
            .Add(p => p.Immediate, true)
            .Add(p => p.ValueChanged, next => value = next)
            .Add(p => p.OnKeyDown, args => { if (args.Key == "Enter") seenOnEnter = value; }));

        cut.Find("input").Input("hello");
        await cut.Find("input").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });

        Assert.Equal("hello", seenOnEnter);
    }

    [Fact]
    public async Task ValidatorFromWrapsASynchronousCheck()
    {
        var validator = QuasarValidators.From<string>(text => text.Length < 3 ? "Too short." : null);
        Assert.Equal(["Too short."], (await validator("ab", default)).Errors);
        Assert.True((await validator("abc", default)).IsValid);
    }

    private static void Cell(RenderTreeBuilder builder, string text)
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, text);
        builder.CloseElement();
    }

    // Each panel and each item is a fragment of its own; the caller places it with AddContent and a literal sequence number.
    private static RenderFragment Panel(string title, string body, bool disabled) => builder =>
    {
        builder.OpenComponent<QuasarTabPanel>(0);
        builder.AddAttribute(1, nameof(QuasarTabPanel.Title), title);
        builder.AddAttribute(2, nameof(QuasarTabPanel.Disabled), disabled);
        builder.AddAttribute(3, nameof(QuasarTabPanel.ChildContent), (RenderFragment)(inner => inner.AddContent(0, body)));
        builder.CloseComponent();
    };

    private static RenderFragment Item(string value, string? text, bool disabled) => builder =>
    {
        builder.OpenComponent<QuasarSelectItem<string>>(0);
        builder.AddAttribute(1, nameof(QuasarSelectItem<string>.Value), value);
        if (text is not null)
            builder.AddAttribute(2, nameof(QuasarSelectItem<string>.Text), text);
        builder.AddAttribute(3, nameof(QuasarSelectItem<string>.Disabled), disabled);
        builder.CloseComponent();
    };
}
