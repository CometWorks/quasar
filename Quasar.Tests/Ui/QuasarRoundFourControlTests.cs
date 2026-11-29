using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Round-four guards: menu items, icon buttons and submenus refuse clicks while disabled, guarded handlers survive a subclass
/// that skips base OnInitialized, tables act only on rows they show now, and number and text fields after a lock.
/// </summary>
public sealed class QuasarRoundFourControlTests
{
    private sealed record Row(string Name, int Port);

    // A plugin's button that overrides OnInitialized without calling base: its clicks must still work.
    private sealed class ButtonWithoutBaseInitialized : QuasarButton
    {
        protected override void OnInitialized()
        {
        }
    }

    [Fact]
    public async Task AnIconButtonRaisesItsClickOnlyWhileEnabled()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Delete server")
            .Add(p => p.Icon, "delete")
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => raised++)));

        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("button"), "onclick", EventArgs.Empty);
        Assert.Equal(1, raised);
        var earlier = QuasarStaleHandlerFixTests.GuardedClickOf(cut.Instance);

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));

        // The disabled button draws no handler, and the handler it drew while enabled, which a late click can still reach,
        // checks Disabled when it runs.
        Assert.Throws<InvalidOperationException>(() => { _ = QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("button"), "onclick", EventArgs.Empty); });
        await cut.InvokeAsync(() => earlier.InvokeAsync());
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task AMenuItemRaisesItsClickOnlyWhileEnabled()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarMenuItem>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => raised++))
            .AddChildContent("Kill"));

        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("button"), "onclick", EventArgs.Empty);
        Assert.Equal(1, raised);
        var earlier = QuasarStaleHandlerFixTests.GuardedClickOf(cut.Instance);

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));

        Assert.True(cut.Find("button").HasAttribute("disabled"));
        Assert.Throws<InvalidOperationException>(() => { _ = QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("button"), "onclick", EventArgs.Empty); });
        await cut.InvokeAsync(() => earlier.InvokeAsync());
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task AnItemOfADisabledSubmenuIsDisabledToo()
    {
        var raised = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        RenderFragment items = builder =>
        {
            builder.OpenComponent<QuasarMenuItem>(0);
            builder.AddComponentParameter(1, nameof(QuasarMenuItem.OnClick), EventCallback.Factory.Create(this, () => raised++));
            builder.AddComponentParameter(2, nameof(QuasarMenuItem.Class), "inner-item");
            builder.CloseComponent();
        };
        using var cut = context.Render<QuasarSubmenu>(parameters => parameters
            .Add(p => p.Label, "Danger")
            .Add(p => p.Disabled, true)
            .Add(p => p.ChildContent, items));

        Assert.True(cut.Find(".inner-item").HasAttribute("disabled"));
        Assert.Throws<InvalidOperationException>(() => { _ = QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find(".inner-item"), "onclick", EventArgs.Empty); });

        cut.Render(parameters => parameters.Add(p => p.Disabled, false));

        Assert.False(cut.Find(".inner-item").HasAttribute("disabled"));
        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find(".inner-item"), "onclick", EventArgs.Empty);
        Assert.Equal(1, raised);

        // Disabled again: the handler the item drew while the submenu was enabled checks the submenu when a late click runs it.
        var earlier = QuasarStaleHandlerFixTests.GuardedClickOf(cut.FindComponent<QuasarMenuItem>().Instance);
        cut.Render(parameters => parameters.Add(p => p.Disabled, true));

        Assert.True(cut.Find(".inner-item").HasAttribute("disabled"));
        await cut.InvokeAsync(() => earlier.InvokeAsync());
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task AButtonSubclassThatSkipsBaseOnInitializedStillClicks()
    {
        var raised = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<ButtonWithoutBaseInitialized>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => raised++))
            .AddChildContent("Save"));

        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("button"), "onclick", EventArgs.Empty);

        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task AListItemLinkSendsAClickEventOnlyWhenThePageHandlesIt()
    {
        await using var context = new BunitContext();
        using var plain = context.Render<QuasarListItem>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .AddChildContent("Servers"));
        using var handled = context.Render<QuasarListItem>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { }))
            .AddChildContent("Servers"));

        Assert.DoesNotContain("blazor:onclick", plain.Find("a").OuterHtml, StringComparison.Ordinal);
        Assert.Contains("blazor:onclick", handled.Find("a").OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARowClickFromAnOlderRenderPassesTheRowTheTableShowsNow()
    {
        Row? clicked = null;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var older = new Row("alpha", 1);
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, new[] { older })
            .Add(p => p.RowKey, row => row.Name)
            .Add(p => p.OnRowClick, EventCallback.Factory.Create<Row>(this, row => clicked = row))
            .Add(p => p.RowTemplate, RowTemplate()));
        var handler = cut.Instance.RowClickHandler(older);

        cut.Render(parameters => parameters.Add(p => p.Items, new[] { new Row("alpha", 2) }));
        await cut.InvokeAsync(() => handler.InvokeAsync(EventArgs.Empty));

        Assert.Equal(2, clicked?.Port);
    }

    [Fact]
    public async Task ARowClickForARowTheTableNoLongerShowsIsRefused()
    {
        var raised = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var gone = new Row("gone", 1);
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, new[] { gone })
            .Add(p => p.RowKey, row => row.Name)
            .Add(p => p.OnRowClick, EventCallback.Factory.Create<Row>(this, _ => raised++))
            .Add(p => p.RowTemplate, RowTemplate()));
        var handler = cut.Instance.RowClickHandler(gone);

        cut.Render(parameters => parameters.Add(p => p.Items, new[] { new Row("other", 2) }));
        await cut.InvokeAsync(() => handler.InvokeAsync(EventArgs.Empty));

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task ASelectionFromAnOlderRenderKeepsTheRowTheTableShowsNow()
    {
        IReadOnlyCollection<Row>? selected = null;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var older = new Row("bravo", 1);
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, new[] { older })
            .Add(p => p.RowKey, row => row.Name)
            .Add(p => p.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(p => p.SelectedItemsChanged, EventCallback.Factory.Create<IReadOnlyCollection<Row>>(this, rows => selected = rows))
            .Add(p => p.RowTemplate, RowTemplate()));

        cut.Render(parameters => parameters.Add(p => p.Items, new[] { new Row("bravo", 7) }));
        await cut.InvokeAsync(() => cut.Instance.SelectRowAsync(older, true));

        Assert.Equal(7, Assert.Single(selected!).Port);
    }

    [Fact]
    public async Task ASortForAColumnThatDoesNotSortIsRefused()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderGrid(context, sortable: false, filterBy: true, parameters => { });

        await cut.InvokeAsync(() => cut.Instance.SortAsync("Name", initialDescending: false));

        Assert.Equal("none", cut.Instance.SortDirection("Name"));
    }

    [Fact]
    public async Task AFilterIsRefusedWhileTheTableShowsNoFilterBoxes()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderGrid(context, sortable: true, filterBy: true, parameters => parameters.Add(p => p.ShowFilters, false));

        await cut.InvokeAsync(() => cut.Instance.SetFilterAsync("Name", "forged-filter-1"));

        Assert.Equal(string.Empty, cut.Instance.FilterText("Name"));
    }

    [Fact]
    public async Task AFilterForAColumnWithoutAFilterBoxIsRefused()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderGrid(context, sortable: true, filterBy: false, parameters => parameters.Add(p => p.ShowFilters, true));

        await cut.InvokeAsync(() => cut.Instance.SetFilterAsync("Name", "forged-filter-2"));

        Assert.Equal(string.Empty, cut.Instance.FilterText("Name"));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task HidingAColumnNeedsTheChooserAndAColumnThatCanBeHidden(bool chooser, bool hideable, bool hidden)
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderGrid(context, sortable: true, filterBy: true, parameters => parameters.Add(p => p.ColumnChooser, chooser), hideable);

        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("Name", visible: false));

        Assert.Equal(hidden, cut.Instance.IsHidden("Name"));
    }

    [Fact]
    public async Task ANumberFieldShowsTheValueThePageSetsWhileTypedTextWasHeld()
    {
        // The commit pause runs on a fake clock that is never moved, so the typed text is still held when the page sets the value.
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Value, 5)
            .Add(p => p.Max, "100")
            .Add(p => p.Immediate, true));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "150" });
        Assert.Equal("150", cut.Find("input").GetAttribute("value"));

        cut.Render(parameters => parameters.Add(p => p.Value, 42));

        await cut.WaitForAssertionAsync(() => Assert.Equal("42", cut.Find("input").GetAttribute("value")));
    }

    [Fact]
    public async Task ALockedFieldShowsItsValueAgain()
    {
        // The user types (the commit pause runs on a fake clock that is never moved, so the edit is still pending), then the
        // page locks the field: the typed text goes, and the script is asked to put the value back into the browser's input.
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Id, "locked-4")
            .Add(p => p.Immediate, true)
            .Add(p => p.Value, "saved-value-4"));

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "typed-4" });
        Assert.Equal("typed-4", cut.Find("input").GetAttribute("value"));

        cut.Render(parameters => parameters.Add(p => p.ReadOnly, true));
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Equal("saved-value-4", cut.Find("input").GetAttribute("value"));
        Assert.True(cut.Find("input").HasAttribute("readonly"));
        Assert.Contains(
            context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.resetInputValue" && (string?)call.Arguments[0] == "locked-4" && (string?)call.Arguments[1] == "saved-value-4");
    }

    private static RenderFragment<Row> RowTemplate() => row => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };

    private static IRenderedComponent<QuasarDataGrid<Row>> RenderGrid(
        BunitContext context,
        bool sortable,
        bool filterBy,
        Action<ComponentParameterCollectionBuilder<QuasarDataGrid<Row>>> more,
        bool hideable = true) =>
        context.Render<QuasarDataGrid<Row>>(parameters =>
        {
            parameters
                .Add(p => p.Items, new[] { new Row("Alpha", 1), new Row("Bravo", 2) })
                .Add(p => p.HeaderContent, (RenderFragment)(builder =>
                {
                    builder.OpenComponent<QuasarTableColumn<Row>>(0);
                    builder.AddAttribute(1, "Title", "Name");
                    builder.AddAttribute(2, "CellText", (Func<Row, string?>)(row => row.Name));
                    builder.AddAttribute(3, "Sortable", sortable);
                    builder.AddAttribute(4, "Hideable", hideable);
                    if (filterBy)
                        builder.AddAttribute(5, "FilterBy", (Func<Row, string?>)(row => row.Name));
                    if (sortable)
                        builder.AddAttribute(6, "SortBy", (Func<Row, object?>)(row => row.Name));
                    builder.CloseComponent();
                }));
            more(parameters);
        });
}
