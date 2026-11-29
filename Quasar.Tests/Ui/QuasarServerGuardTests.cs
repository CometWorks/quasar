using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The server enforces what the markup only shows: a disabled or read-only field, a disabled option, a disabled button
/// and a length limit. On Blazor Server any rendered handler can be called with a forged event, so these tests call the
/// handler directly through the renderer, the way a forged event arrives, instead of through bUnit's helpers, which
/// refuse to fire on a disabled element.
/// </summary>
public sealed partial class QuasarServerGuardTests
{
    private static readonly QuasarOption<string>[] Options =
    [
        new("a", "Alpha"),
        new("b", "Bravo") { Disabled = true },
        new("c", "Charlie"),
    ];

    [GeneratedRegex("blazor:(?<event>on[a-z]+)=\"(?<id>[0-9]+)\"", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HandlerAttribute { get; }

    // Calls the element's handler for the event with the given arguments, as a forged event from the browser would.
    internal static Task ForgeAsync<TComponent>(BunitContext context, IRenderedComponent<TComponent> cut, IElement element, string eventName, EventArgs args)
        where TComponent : IComponent
    {
        foreach (Match match in HandlerAttribute.Matches(element.OuterHtml))
        {
            if (!string.Equals(match.Groups["event"].Value, eventName, StringComparison.Ordinal))
                continue;

            var id = ulong.Parse(match.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
            return cut.InvokeAsync(() => context.Renderer.DispatchEventAsync(id, new EventFieldInfo(), args));
        }

        throw new InvalidOperationException($"The element has no {eventName} handler.");
    }

    [Fact]
    public async Task ADisabledTextFieldTakesNoValueFromAForgedChange()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "start")
            .Add(p => p.Disabled, true)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, _ => raised++)));

        await ForgeAsync(context, cut, cut.Find("input"), "onchange", new ChangeEventArgs { Value = "forged" });

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task AReadOnlyTextFieldTakesNoValueFromAChange()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "start")
            .Add(p => p.ReadOnly, true)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, _ => raised++)));

        await ForgeAsync(context, cut, cut.Find("input"), "onchange", new ChangeEventArgs { Value = "forged" });

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task AnEnabledTextFieldStillTakesTheValue()
    {
        string? value = null;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "start")
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, text => value = text)));

        await ForgeAsync(context, cut, cut.Find("input"), "onchange", new ChangeEventArgs { Value = "typed" });

        Assert.Equal("typed", value);
    }

    [Fact]
    public async Task MaxLengthHoldsForAValueLongerThanTheBrowserWouldAllow()
    {
        string? value = null;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.MaxLength, 5)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, text => value = text)));

        await ForgeAsync(context, cut, cut.Find("input"), "onchange", new ChangeEventArgs { Value = "abcdefgh" });

        Assert.Equal("abcde", value);
    }

    [Fact]
    public async Task ASelectRefusesADisabledOption()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarSelect<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.Value, "a")
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, _ => raised++)));

        await ForgeAsync(context, cut, cut.Find("select"), "onchange", new ChangeEventArgs { Value = "1" });
        Assert.Equal(0, raised);

        await ForgeAsync(context, cut, cut.Find("select"), "onchange", new ChangeEventArgs { Value = "2" });
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task ARadioGroupRefusesADisabledOption()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarRadioGroup<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.Value, "a")
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<string>(this, _ => raised++)));

        await ForgeAsync(context, cut, cut.FindAll("input[type=radio]")[1], "onchange", new ChangeEventArgs { Value = "on" });

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task AMultiSelectRefusesADisabledOption()
    {
        var raised = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Items, Options)
            .Add(p => p.Value, (IReadOnlyList<string>)["a"])
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<string>>(this, _ => raised++)));

        await ForgeAsync(context, cut, cut.FindAll(".quasar-multiselect-options input[type=checkbox]")[1], "onchange", new ChangeEventArgs { Value = true });

        Assert.Equal(0, raised);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ADisabledOrBusyButtonHasNoClickHandler(bool disabled, bool loading)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Disabled, disabled)
            .Add(p => p.Loading, loading)
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));

        Assert.DoesNotContain("blazor:onclick=", cut.Find("button").OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEnabledButtonKeepsItsClickHandler()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));

        Assert.Contains("blazor:onclick", cut.Find("button").OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledListItemHasNoClickHandler()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(parameters => parameters
            .Add(p => p.Disabled, true)
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));

        Assert.DoesNotContain("blazor:onclick", cut.Find("button").OuterHtml, StringComparison.Ordinal);
    }

    private sealed record Row(string Name);

    private static readonly Row[] Rows = [.. Enumerable.Range(1, 60).Select(index => new Row("Row" + index.ToString(CultureInfo.InvariantCulture)))];

    // A page that binds RowsPerPage both ways, as @bind-RowsPerPage does.
    private sealed class BindingHost : ComponentBase
    {
        public int Size { get; private set; } = 10;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarTable<Row>>(0);
            builder.AddComponentParameter(1, nameof(QuasarTable<Row>.Items), Rows);
            builder.AddComponentParameter(2, nameof(QuasarTable<Row>.RowsPerPage), Size);
            builder.AddComponentParameter(3, nameof(QuasarTable<Row>.RowsPerPageChanged), EventCallback.Factory.Create<int>(this, size => Size = size));
            builder.AddComponentParameter(4, nameof(QuasarTable<Row>.HeaderContent), (RenderFragment)(header =>
            {
                header.OpenComponent<QuasarTableColumn<Row>>(0);
                header.AddAttribute(1, "Title", "Name");
                header.CloseComponent();
            }));
            builder.AddComponentParameter(5, nameof(QuasarTable<Row>.RowTemplate), (RenderFragment<Row>)(row => cell =>
            {
                cell.OpenElement(0, "td");
                cell.AddContent(1, row.Name);
                cell.CloseElement();
            }));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task RowsPerPageBindsBothWays()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<BindingHost>();
        Assert.Equal(10, cut.FindAll("tbody tr").Count);

        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync("25");

        Assert.Equal(25, cut.Instance.Size);
        Assert.Equal(25, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public void ACompareTableLogsAndIgnoresTheParametersItDoesNotUse()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        var exception = Record.Exception(() =>
        {
            using var rendered = context.Render<QuasarCompareTable<Row>>(parameters => parameters
                .Add(p => p.Items, Rows)
                .Add(p => p.RowClass, _ => "x"));
        });

        Assert.Null(exception);
        Assert.Contains(capture.Messages, line => line.Contains("QuasarCompareTable does not use", StringComparison.Ordinal)
            && line.Contains("RowClass", StringComparison.Ordinal));
    }
}
