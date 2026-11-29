using Bunit;
using Microsoft.AspNetCore.Components;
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
/// Round-five fixes: a locked field resets the browser's text with one script call and no second render, nested disabled
/// submenus, buttons without OnClick send nothing, a toast action runs once and never for a gone toast, a rating, an inline
/// notice and a stepper check what they allow when the click arrives.
/// </summary>
public sealed class QuasarRoundFiveControlTests
{
    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    [Fact]
    public async Task LockingATextFieldResetsTheBrowsersTextOnceWithoutASecondRender()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Id, "r5-text")
            .Add(p => p.Value, "r5-kept"));
        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.resetInputValue");
        var before = cut.RenderCount;

        cut.Render(parameters => parameters.Add(p => p.ReadOnly, true));

        // The value is drawn as it is, in one render; the script then puts it back only where the browser holds other text.
        Assert.Equal("r5-kept", cut.Find("input").GetAttribute("value"));
        var reset = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.resetInputValue");
        Assert.Equal("r5-text", reset.Arguments[0]);
        Assert.Equal("r5-kept", reset.Arguments[1]);
        Assert.Equal(before + 1, cut.RenderCount);
    }

    [Fact]
    public async Task LockingANumberFieldThatHoldsTypedTextResetsItToTheModelsValue()
    {
        // The commit pause runs on a fake clock that is never moved, so the typed text is still held when the field is locked.
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarNumberField<int>>(parameters => parameters
            .Add(p => p.Id, "r5-number")
            .Add(p => p.Value, 42)
            .Add(p => p.Max, "100")
            .Add(p => p.Immediate, true));
        await cut.Find("input").InputAsync(new ChangeEventArgs { Value = "150" });

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));

        Assert.Equal("42", cut.Find("input").GetAttribute("value"));
        var reset = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.resetInputValue");
        Assert.Equal("r5-number", reset.Arguments[0]);
        Assert.Equal("42", reset.Arguments[1]);
    }

    [Fact]
    public async Task ASubmenuInsideADisabledSubmenuIsDisabledAndItsItemsRefuseClicks()
    {
        var clicks = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        RenderFragment inner = builder =>
        {
            builder.OpenComponent<QuasarSubmenu>(0);
            builder.AddComponentParameter(1, nameof(QuasarSubmenu.Label), "r5-inner");
            builder.AddComponentParameter(2, nameof(QuasarSubmenu.Class), "r5-inner-trigger");
            builder.AddComponentParameter(3, nameof(QuasarSubmenu.ChildContent), (RenderFragment)(items =>
            {
                items.OpenComponent<QuasarMenuItem>(0);
                items.AddComponentParameter(1, nameof(QuasarMenuItem.OnClick), EventCallback.Factory.Create(this, () => clicks++));
                items.AddComponentParameter(2, nameof(QuasarMenuItem.Class), "r5-deep-item");
                items.CloseComponent();
            }));
            builder.CloseComponent();
        };
        using var cut = context.Render<QuasarSubmenu>(parameters => parameters
            .Add(p => p.Label, "r5-outer")
            .Add(p => p.Disabled, true)
            .Add(p => p.ChildContent, inner));

        Assert.True(cut.Find(".r5-inner-trigger").HasAttribute("disabled"));
        Assert.True(cut.Find(".r5-deep-item").HasAttribute("disabled"));
        Assert.DoesNotContain("blazor:onclick", cut.Find(".r5-deep-item").OuterHtml, StringComparison.Ordinal);

        cut.Render(parameters => parameters.Add(p => p.Disabled, false));

        Assert.False(cut.Find(".r5-inner-trigger").HasAttribute("disabled"));
        Assert.Contains("blazor:onclick", cut.Find(".r5-deep-item").OuterHtml, StringComparison.Ordinal);
        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find(".r5-deep-item"), "onclick", EventArgs.Empty);
        Assert.Equal(1, clicks);

        // The outer submenu is disabled again: a late click on the handler the deep item drew while enabled raises nothing.
        var earlier = QuasarStaleHandlerFixTests.GuardedClickOf(cut.FindComponent<QuasarMenuItem>().Instance);
        cut.Render(parameters => parameters.Add(p => p.Disabled, true));

        Assert.True(cut.Find(".r5-deep-item").HasAttribute("disabled"));
        await cut.InvokeAsync(() => earlier.InvokeAsync());
        Assert.Equal(1, clicks);
    }

    [Fact]
    public void ButtonsAndMenuItemsWithoutOnClickSendNoServerEvent()
    {
        using var context = new BunitContext();
        using var button = context.Render<QuasarButton>(parameters => parameters.Add(p => p.ChildContent, Text("r5 save")));
        using var iconButton = context.Render<QuasarIconButton>(parameters => parameters.Add(p => p.Label, "r5 close").Add(p => p.Icon, QuasarIcons.Close));
        using var item = context.Render<QuasarMenuItem>(parameters => parameters.Add(p => p.ChildContent, Text("r5 item")));

        Assert.DoesNotContain("blazor:onclick", button.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onclick", iconButton.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onclick", item.Markup, StringComparison.Ordinal);

        button.Render(parameters => parameters.Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));
        Assert.Contains("blazor:onclick", button.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AToastActionRunsOnceAndNotForAToastThatIsAlreadyGone()
    {
        var runs = 0;
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        await using var context = new QuasarBunitContext();
        context.Services.AddLogging();
        service.Add("r5 undo", QuasarSeverity.Normal, options =>
        {
            options.ActionText = "Undo";
            options.OnAction = () =>
            {
                runs++;
                return Task.CompletedTask;
            };
        });
        var toast = Assert.Single(service.Snapshot);
        context.Services.Replace(ServiceDescriptor.Singleton(service));
        context.Services.Replace(ServiceDescriptor.Singleton<IQuasarToastService>(service));
        using var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, toast));
        var action = cut.Find(".quasar-toast-action");

        Assert.True(service.Remove(toast.Id));
        await action.ClickAsync();

        Assert.Equal(0, runs);
    }

    [Fact]
    public async Task AToastActionRunsWhenTheToastIsStillShown()
    {
        var runs = 0;
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        await using var context = new QuasarBunitContext();
        context.Services.AddLogging();
        service.Add("r5 retry", QuasarSeverity.Normal, options =>
        {
            options.ActionText = "Retry";
            options.OnAction = () =>
            {
                runs++;
                return Task.CompletedTask;
            };
        });
        var toast = Assert.Single(service.Snapshot);
        context.Services.Replace(ServiceDescriptor.Singleton(service));
        context.Services.Replace(ServiceDescriptor.Singleton<IQuasarToastService>(service));
        using var cut = context.Render<QuasarToastItem>(parameters => parameters.Add(p => p.Toast, toast));

        await cut.Find(".quasar-toast-action").ClickAsync();

        Assert.Equal(1, runs);
        Assert.Empty(service.Snapshot);
    }

    [Fact]
    public async Task ARatingRefusesAStarAboveItsCurrentMaxAndAClearWhenClearingIsOff()
    {
        var committed = new List<int>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarRating>(parameters => parameters
            .Add(p => p.Max, 10)
            .Add(p => p.Value, 3)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<int>(this, committed.Add)));

        cut.Render(parameters => parameters.Add(p => p.Max, 5));
        await cut.InvokeAsync(() => cut.Instance.PickAsync(8));
        await cut.InvokeAsync(() => cut.Instance.PickAsync(0));
        Assert.Empty(committed);

        await cut.InvokeAsync(() => cut.Instance.PickAsync(4));
        Assert.Equal([4], committed);

        cut.Render(parameters => parameters.Add(p => p.AllowClear, true));
        await cut.InvokeAsync(() => cut.Instance.PickAsync(0));
        Assert.Equal([4, 0], committed);
    }

    [Fact]
    public async Task AnInlineNoticeRunsOnlyTheOnCloseItHasWhenTheClickArrives()
    {
        var closed = 0;
        await using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("Static", false));
        using var cut = context.Render<QuasarInlineNotice>(parameters => parameters
            .Add(p => p.ChildContent, Text("r5 notice"))
            .Add(p => p.OnClose, EventCallback.Factory.Create(this, () => closed++)));

        await cut.Find(".quasar-notice-close").ClickAsync();
        Assert.Equal(1, closed);

        cut.Render(parameters => parameters.Add(p => p.OnClose, default(EventCallback)));
        await cut.InvokeAsync(() => cut.Instance.CloseWhenAllowedAsync());
        Assert.Equal(1, closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStepThePageDisablesWhileTheCheckRunsIsNotOpened(bool disableTheStep)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = new List<int>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var slow = SlowStep(gate);
        using var cut = context.Render<QuasarStepper>(parameters => parameters
            .Add(p => p.Items, [new QuasarStepItem("r5 one") { Content = slow }, new QuasarStepItem("r5 two"), new QuasarStepItem("r5 three")])
            .Add(p => p.NonLinear, true)
            .Add(p => p.ValidateSteps, true)
            .Add(p => p.ActiveIndex, 0)
            .Add(p => p.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        // Keep the click's task, change the steps, release the check, then wait: the handler waits on the gate.
        // The active step is not a button, so the last button is the third step.
        var pick = cut.FindAll("button.quasar-step-button")[^1].ClickAsync();
        try
        {
            cut.Render(parameters => parameters.Add(
                p => p.Items,
                [new QuasarStepItem("r5 one") { Content = slow }, new QuasarStepItem("r5 two"), new QuasarStepItem("r5 three") { Disabled = disableTheStep }]));
        }
        finally
        {
            // Released even when the render above throws, so the held check never outlives the test.
            gate.TrySetResult();
        }

        await pick.WaitAsync(QuasarTestWait.Gate);

        // Positive control (the step is not disabled): the same click with the same check does open the step.
        if (disableTheStep)
            Assert.Empty(changes);
        else
            Assert.Equal([2], changes);
    }

    private static RenderFragment SlowStep(TaskCompletionSource gate) => builder =>
    {
        builder.OpenComponent<QuasarForm>(0);
        builder.AddAttribute(1, nameof(QuasarForm.ChildContent), (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTextField>(0);
            inner.AddAttribute(1, nameof(QuasarTextField.Validation), (QuasarValidator<string>)(async (_, _) =>
            {
                await gate.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None);
                return QuasarValidationResult.Valid;
            }));
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };
}
