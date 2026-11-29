using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Regression tests for the third review round: handlers that check the state when they run (Blazor keeps an earlier handler
/// id working until the browser confirms a render, which bUnit cannot hold open, so the handler is called directly), the
/// pager and table selection guards, the number field that holds text outside its limits, and a lock that drops an edit.
/// </summary>
public sealed class QuasarStaleHandlerFixTests
{
    private sealed record Row(string Name);

    private static readonly Row[] Rows = [new("alpha"), new("beta"), new("gamma")];

    /// <summary>
    /// The click handler a control draws for itself (its private <c language="text">GuardedClick</c>), read while the control
    /// is enabled. Blazor keeps that handler's id working until the browser confirms the render that removed it, which
    /// bUnit cannot hold open, so a test calls the kept handler after disabling the control, the way a late click arrives.
    /// </summary>
    internal static EventCallback GuardedClickOf(IComponent component)
    {
        var property = component.GetType().GetProperty("GuardedClick", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(property is not null, component.GetType().Name + " no longer has a GuardedClick handler; update this test helper.");
        return Assert.IsType<EventCallback>(property.GetValue(component));
    }

    /// <summary>
    /// A handler a control draws for itself, read by the name of its private member (a property or a field) while the control is
    /// enabled; the same idea as <see cref="GuardedClickOf"/> for the controls that name theirs differently.
    /// </summary>
    internal static EventCallback GuardedHandlerOf(IComponent component, string name)
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        for (var type = component.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetProperty(name, Flags) is { } property)
                return Assert.IsType<EventCallback>(property.GetValue(component));
            if (type.GetField(name, Flags) is { } field)
                return Assert.IsType<EventCallback>(field.GetValue(component));
        }

        Assert.Fail(component.GetType().Name + " no longer has a " + name + " handler; update this test helper.");
        return default;
    }

    // The handler the markup draws is read while the control is enabled and called after the control turned disabled, the way a
    // late click on an earlier handler id arrives. Calling the guard method instead would stay green even if the markup bound
    // another callback. The same handler raises the click while the control is enabled (the positive control).
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AButtonsDrawnHandlerRaisesNothingWhileDisabledOrBusy(bool disabled, bool loading)
    {
        var clicks = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => clicks++)));
        var earlier = GuardedClickOf(cut.Instance);
        await cut.Find("button").ClickAsync(new MouseEventArgs());
        Assert.Equal(1, clicks);

        cut.Render(parameters => parameters.Add(p => p.Disabled, disabled).Add(p => p.Loading, loading));
        await cut.InvokeAsync(() => earlier.InvokeAsync());

        Assert.Equal(1, clicks);
    }

    [Fact]
    public async Task AButtonsDrawnHandlerRaisesTheClickWhileEnabled()
    {
        var clicks = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => clicks++)));

        await cut.Find("button").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => GuardedClickOf(cut.Instance).InvokeAsync());

        Assert.Equal(2, clicks);
    }

    [Fact]
    public async Task AChipsDrawnHandlersRaiseNothingWhileDisabled()
    {
        int clicks = 0, closes = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarChip>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => clicks++))
            .Add(p => p.OnClose, EventCallback.Factory.Create(this, () => closes++)));
        var earlierClick = GuardedClickOf(cut.Instance);
        var earlierClose = GuardedHandlerOf(cut.Instance, "GuardedClose");

        // The positive control: both handlers raise while the chip is enabled.
        await cut.InvokeAsync(() => earlierClick.InvokeAsync());
        await cut.InvokeAsync(() => earlierClose.InvokeAsync());
        Assert.Equal(1, clicks);
        Assert.Equal(1, closes);

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));
        await cut.InvokeAsync(() => earlierClick.InvokeAsync());
        await cut.InvokeAsync(() => earlierClose.InvokeAsync());

        Assert.Equal(1, clicks);
        Assert.Equal(1, closes);
    }

    [Fact]
    public async Task AListItemsDrawnHandlerRaisesNothingWhileDisabled()
    {
        var clicks = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => clicks++)));
        var earlier = GuardedClickOf(cut.Instance);

        // The positive control: the drawn handler raises while the item is enabled.
        await cut.InvokeAsync(() => earlier.InvokeAsync());
        Assert.Equal(1, clicks);

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));
        await cut.InvokeAsync(() => earlier.InvokeAsync());

        Assert.Equal(1, clicks);
    }

    [Fact]
    public async Task TheEndIconsDrawnHandlerRaisesNothingWhileTheFieldIsDisabled()
    {
        var clicks = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.EndIcon, QuasarIcons.Close)
            .Add(p => p.OnEndIconClick, EventCallback.Factory.Create(this, () => clicks++)));
        var earlier = GuardedHandlerOf(cut.Instance, "_endIconClick");

        // The positive control: the drawn handler raises while the field is enabled.
        await cut.InvokeAsync(() => earlier.InvokeAsync());
        Assert.Equal(1, clicks);

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));
        await cut.InvokeAsync(() => earlier.InvokeAsync());

        Assert.Equal(1, clicks);
    }

    [Fact]
    public async Task ADisabledPagerIgnoresAForgedPageClick()
    {
        var changes = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarPagination>(parameters => parameters
            .Add(p => p.Page, 1)
            .Add(p => p.PageCount, 5)
            .Add(p => p.Disabled, true)
            .Add(p => p.PageChanged, EventCallback.Factory.Create<int>(this, _ => changes++)));

        var pageTwo = cut.FindAll("button").First(button => string.Equals(button.TextContent.Trim(), "2", StringComparison.Ordinal));
        await QuasarServerGuardTests.ForgeAsync(context, cut, pageTwo, "onclick", new MouseEventArgs());

        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task SelectAllDoesNothingOutsideMultipleSelection()
    {
        var raised = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderTable(context, QuasarTableSelectionMode.Single, () => raised++);

        await cut.InvokeAsync(() => cut.Instance.SelectPageAsync(selected: true));

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task ARowTheTableNoLongerShowsCannotBeSelected()
    {
        var raised = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderTable(context, QuasarTableSelectionMode.Multiple, () => raised++);

        await cut.InvokeAsync(() => cut.Instance.SelectRowAsync(new Row("removed-row-7f3"), selected: true));
        Assert.Equal(0, raised);

        await cut.InvokeAsync(() => cut.Instance.SelectRowAsync(Rows[1], selected: true));
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task ARowCannotBeSelectedOnceSelectionIsOff()
    {
        var raised = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderTable(context, QuasarTableSelectionMode.None, () => raised++);

        await cut.InvokeAsync(() => cut.Instance.SelectRowAsync(Rows[0], selected: true));

        Assert.Equal(0, raised);
    }

    private sealed class BoundNumber : ComponentBase
    {
        public List<int> Committed { get; } = [];

        public int Value { get; private set; } = 5;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarNumberField<int>>(0);
            builder.AddComponentParameter(1, nameof(QuasarNumberField<int>.Value), Value);
            builder.AddComponentParameter(2, nameof(QuasarNumberField<int>.ValueChanged), EventCallback.Factory.Create<int>(this, value =>
            {
                Committed.Add(value);
                Value = value;
            }));
            builder.AddComponentParameter(3, nameof(QuasarNumberField<int>.Immediate), true);
            builder.AddComponentParameter(4, nameof(QuasarNumberField<int>.Max), "100");
            builder.AddComponentParameter(5, nameof(QuasarNumberField<int>.DebounceMilliseconds), 40);
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task TypingPastMaxNeverCommitsTheShorterNumberTypedOnTheWay()
    {
        // The pause runs on a fake clock, so the "15" typed on the way can only be committed when the test moves the clock.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<BoundNumber>();

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "1" });
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "15" });
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "150" });

        Assert.Equal("150", cut.Find("input").GetAttribute("value"));

        // Far more than the pause passes, and the field loses focus (which commits an edit still waiting): the "15" was
        // dropped when "150" went past Max, so nothing is committed.
        time.Advance(TimeSpan.FromMinutes(1));
        await QuasarFieldClock.SettleAsync(cut);
        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());
        Assert.Empty(cut.Instance.Committed);

        // The change that ends the edit clamps the typed text.
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "150" });

        Assert.Equal([100], cut.Instance.Committed);
        Assert.Equal(100, cut.Instance.Value);
    }

    private sealed class LockHost : ComponentBase
    {
        public List<bool> Dirty { get; } = [];

        public bool Locked { get; set; }

        public string Value { get; private set; } = "saved";

        public Task LockAsync() => InvokeAsync(() =>
        {
            Locked = true;
            StateHasChanged();
        });

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarForm>(0);
            builder.AddComponentParameter(1, nameof(QuasarForm.IsDirtyChanged), EventCallback.Factory.Create<bool>(this, Dirty.Add));
            builder.AddComponentParameter(2, nameof(QuasarForm.ChildContent), (RenderFragment)(child =>
            {
                child.OpenComponent<QuasarTextField>(0);
                child.AddComponentParameter(1, nameof(QuasarTextField.Value), Value);
                child.AddComponentParameter(2, nameof(QuasarTextField.ValueChanged), EventCallback.Factory.Create<string>(this, value => Value = value));
                child.AddComponentParameter(3, nameof(QuasarTextField.Immediate), true);
                child.AddComponentParameter(4, nameof(QuasarTextField.DebounceMilliseconds), 5_000);
                child.AddComponentParameter(5, nameof(QuasarTextField.ReadOnly), Locked);
                child.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task LockingAFieldWithAnUncommittedEditTellsTheFormItIsCleanAgain()
    {
        // The commit pause runs on a fake clock that is never moved, so the edit is still uncommitted when the lock comes,
        // however long the machine takes between the typing and the lock.
        await using var context = QuasarFieldClock.Context(out _);
        using var resetCall = context.JSInterop.SetupVoid("quasarUi.resetInputValue", _ => true).SetVoidResult();
        using var cut = context.Render<LockHost>();

        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "typed-d41" });
        await cut.WaitForAssertionAsync(() => Assert.True(cut.Instance.Dirty.LastOrDefault()));

        await cut.Instance.LockAsync();

        await cut.WaitForAssertionAsync(() => Assert.False(cut.Instance.Dirty[^1]));
        Assert.Equal("saved", cut.Instance.Value);
    }

    private IRenderedComponent<QuasarTable<Row>> RenderTable(BunitContext context, QuasarTableSelectionMode mode, Action changed) =>
        context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.RowKey, row => row.Name)
            .Add(p => p.SelectionMode, mode)
            .Add(p => p.SelectedItemsChanged, EventCallback.Factory.Create<IReadOnlyCollection<Row>>(this, _ => changed()))
            .Add(p => p.RowTemplate, row => builder =>
            {
                builder.OpenElement(0, "td");
                builder.AddContent(1, row.Name);
                builder.CloseElement();
            }));
}
