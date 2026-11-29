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
                Item(builder, 0, "a", "Alpha", disabled: false);
                Item(builder, 10, "b", null, disabled: false);
                Item(builder, 20, "c", "Charlie", disabled: true);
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

        var wrapper = cut.Find(".quasar-input-adorned");
        Assert.NotNull(wrapper.QuerySelector("svg.quasar-input-adornment[aria-hidden='true']"));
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
            .Add(p => p.RowTemplate, row => builder => builder.AddContent(0, row.Name)));

        Assert.Equal(25, cut.FindAll("tbody tr").Count);
        Assert.Empty(cut.FindAll("button[aria-label='Next page']"));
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
            .Add(p => p.RowTemplate, row => builder => builder.AddContent(0, row.Name)));

        var heading = cut.Find("th");
        Assert.Contains("narrow", heading.ClassList);
        Assert.NotNull(heading.QuerySelector("input[aria-label='Select all']"));
        Assert.DoesNotContain("Select<", heading.InnerHtml, StringComparison.Ordinal);
    }

    private static void Item(RenderTreeBuilder builder, int sequence, string value, string? text, bool disabled)
    {
        builder.OpenComponent<QuasarSelectItem<string>>(sequence);
        builder.AddAttribute(sequence + 1, nameof(QuasarSelectItem<string>.Value), value);
        if (text is not null)
            builder.AddAttribute(sequence + 2, nameof(QuasarSelectItem<string>.Text), text);
        builder.AddAttribute(sequence + 3, nameof(QuasarSelectItem<string>.Disabled), disabled);
        builder.CloseComponent();
    }
}
