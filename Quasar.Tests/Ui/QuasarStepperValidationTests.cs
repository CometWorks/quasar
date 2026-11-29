using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarStepperValidationTests
{
    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    // A step that holds a form with one required text field.
    private static RenderFragment RequiredFieldStep() => builder =>
    {
        builder.OpenComponent<QuasarForm>(0);
        builder.AddAttribute(1, nameof(QuasarForm.ChildContent), (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTextField>(0);
            inner.AddAttribute(1, nameof(QuasarTextField.Required), true);
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };

    [Fact]
    public void AStepperThatUsesNoNewParameterRendersNoExtraMarkup()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.Items, [new QuasarStepItem("A"), new QuasarStepItem("B") { Content = Text("Panel") }, new QuasarStepItem("C")]));

        Assert.Empty(cut.FindAll("[role=status]"));
        Assert.Empty(cut.FindAll(".is-done"));
        Assert.Empty(cut.FindAll("[title]"));
        Assert.Empty(cut.FindAll("[aria-disabled]"));
        Assert.Null(cut.Find(".quasar-step-panel").Id.NullIfEmpty());
        Assert.Equal("quasar-step is-complete", cut.FindAll("li.quasar-step")[0].ClassName);
        Assert.Equal("quasar-step is-current", cut.FindAll("li.quasar-step")[1].ClassName);
        Assert.Equal("quasar-step is-upcoming", cut.FindAll("li.quasar-step")[2].ClassName);
    }

    [Fact]
    public async Task NonLinearLetsTheUserPickALaterStepButOnlyWithAHandler()
    {
        await using var context = new QuasarUiTestContext();
        var picked = new List<int>();
        QuasarStepItem[] steps = [new("A"), new("B"), new("C")];

        using var linear = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, steps)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, picked.Add)));
        Assert.Empty(linear.FindAll("button.quasar-step-button"));

        using var nonLinear = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, steps)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.NonLinear, true)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, picked.Add)));
        var buttons = nonLinear.FindAll("button.quasar-step-button");
        Assert.Equal(2, buttons.Count);

        await buttons[1].ClickAsync();

        Assert.Equal([2], picked);

        using var noHandler = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, steps)
            .Add(x => x.NonLinear, true));
        Assert.Empty(noHandler.FindAll("button"));
    }

    [Fact]
    public async Task ADisabledStepIsAnnouncedExplainsWhyAndCannotBeOpened()
    {
        await using var context = new QuasarUiTestContext();
        var picked = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("A"), new QuasarStepItem("B") { Disabled = true, DisabledReason = "Connect a host first" }])
            .Add(x => x.NonLinear, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, picked.Add)));

        var button = cut.Find("button.quasar-step-button");
        Assert.Equal("true", button.GetAttribute("aria-disabled"));

        // The reason is a tooltip that shows on keyboard focus too, and the button points at it as its description: it is
        // said once, and it is not part of the name. A title would show on hover only.
        Assert.Null(button.GetAttribute("title"));
        var tip = Assert.Single(cut.FindAll("[role=tooltip]"));
        Assert.Equal("Connect a host first", tip.TextContent);
        Assert.Equal(tip.Id, button.GetAttribute("aria-describedby"));
        Assert.DoesNotContain(button.QuerySelectorAll(".quasar-sr-only"), span => span.TextContent == "Connect a host first");

        await button.ClickAsync();

        Assert.Empty(picked);
    }

    [Fact]
    public async Task BackAndNextSkipDisabledSteps()
    {
        await using var context = new QuasarUiTestContext();
        var picked = new List<int>();
        QuasarStepItem[] steps = [new("A"), new("B") { Disabled = true }, new("C")];

        using var forward = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, steps)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, picked.Add)));
        await forward.FindAll(".quasar-step-actions button")[1].ClickAsync();

        using var backward = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, steps)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndex, 2)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, picked.Add)));
        await backward.FindAll(".quasar-step-actions button")[0].ClickAsync();

        Assert.Equal([2, 0], picked);
    }

    [Fact]
    public void AnExplicitCompletedWinsOverThePosition()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.Items,
            [
                new QuasarStepItem("A") { Completed = false },
                new QuasarStepItem("B") { Completed = true },
                new QuasarStepItem("C") { Completed = true },
            ]));

        var steps = cut.FindAll("li.quasar-step");
        Assert.Contains("is-upcoming", steps[0].ClassName, StringComparison.Ordinal);
        Assert.Contains("is-current", steps[1].ClassName, StringComparison.Ordinal);
        Assert.Contains("is-done", steps[1].ClassName, StringComparison.Ordinal);
        Assert.Contains("current step, completed", steps[1].TextContent, StringComparison.Ordinal);
        Assert.Contains("is-complete", steps[2].ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateStepsKeepsTheUserOnAStepWhoseFormIsNotValid()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One") { Content = RequiredFieldStep() }, new QuasarStepItem("Two")])
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        await cut.FindAll(".quasar-step-actions button")[1].ClickAsync();

        Assert.Empty(changes);
        Assert.NotEmpty(cut.FindAll("[aria-invalid=true]"));
        Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focusFirstInvalid");
        Assert.NotNull(cut.Find(".quasar-step-panel").Id.NullIfEmpty());
    }

    [Fact]
    public async Task ValidateStepsLetsTheUserLeaveOnceTheFormIsValidAndMarksTheStepCompleted()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One") { Content = RequiredFieldStep() }, new QuasarStepItem("Two")])
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        await cut.Find("input").ChangeAsync("filled in");
        await cut.FindAll(".quasar-step-actions button")[1].ClickAsync();

        Assert.Equal([1], changes);
        Assert.Contains("is-done", cut.FindAll("li.quasar-step")[0].ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GoingBackIsNeverValidated()
    {
        await using var context = new QuasarUiTestContext();
        var changes = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One"), new QuasarStepItem("Two") { Content = RequiredFieldStep() }])
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        await cut.FindAll(".quasar-step-actions button")[0].ClickAsync();

        Assert.Equal([0], changes);
    }

    [Fact]
    public void TheChangeOfStepIsAnnouncedWhenTheUserCanJumpAround()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One"), new QuasarStepItem("Two")])
            .Add(x => x.NonLinear, true)
            .Add(x => x.ActiveIndex, 0));

        // The first draw is not announced.
        Assert.Equal(string.Empty, cut.Find("[role=status]").TextContent.Trim());

        cut.Render(p => p.Add(x => x.ActiveIndex, 1));

        Assert.Equal("Step 2 of 2: Two", cut.Find("[role=status]").TextContent.Trim());
    }

    [Fact]
    public void AnAnnouncementTemplateThatIsNotAValidFormatDoesNotTakeThePageDown()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One"), new QuasarStepItem("Two")])
            .Add(x => x.NonLinear, true)
            .Add(x => x.StepAnnouncement, "Step {0")
            .Add(x => x.ActiveIndex, 0));

        cut.Render(p => p.Add(x => x.ActiveIndex, 1));

        Assert.Equal("Step {0", cut.Find("[role=status]").TextContent.Trim());
    }

    // A step with a form whose one field validates slowly: the check ends when the test opens the gate.
    private static RenderFragment SlowStep(TaskCompletionSource gate, Action onCheck) => builder =>
    {
        builder.OpenComponent<QuasarForm>(0);
        builder.AddAttribute(1, nameof(QuasarForm.ChildContent), (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTextField>(0);
            inner.AddAttribute(1, nameof(QuasarTextField.Validation), (QuasarValidator<string>)(async (_, _) =>
            {
                onCheck();
                await gate.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None);
                return QuasarValidationResult.Valid;
            }));
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };

    [Fact]
    public async Task ASecondPickWhileTheCheckIsRunningIsIgnored()
    {
        await using var context = new QuasarUiTestContext();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var changes = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One") { Content = SlowStep(gate, () => checks++) }, new QuasarStepItem("Two"), new QuasarStepItem("Three")])
            .Add(x => x.NonLinear, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        var before = checks;
        var first = cut.FindAll("button.quasar-step-button")[0].ClickAsync();
        Task second;
        try
        {
            second = cut.FindAll("button.quasar-step-button")[1].ClickAsync();
        }
        finally
        {
            // Released even when the line above throws, so the held check never outlives the test.
            gate.TrySetResult();
        }

        await Task.WhenAll(first, second).WaitAsync(QuasarTestWait.Gate);

        await cut.WaitForAssertionAsync(() => Assert.Equal([1], changes));
        Assert.Equal(1, checks - before);
    }

    [Fact]
    public async Task NextIsBusyWhileTheCheckIsRunningAndTheCheckRunsOnce()
    {
        await using var context = new QuasarUiTestContext();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var changes = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One") { Content = SlowStep(gate, () => checks++) }, new QuasarStepItem("Two")])
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        var before = checks;
        var first = cut.FindAll(".quasar-step-actions button")[1].ClickAsync();
        try
        {
            await cut.WaitForAssertionAsync(() => Assert.Equal("true", cut.FindAll(".quasar-step-actions button")[1].GetAttribute("aria-busy")));
            Assert.True(cut.FindAll(".quasar-step-actions button")[0].HasAttribute("disabled"));
        }
        finally
        {
            // Released even when an assertion above fails, so the held check never outlives the test.
            gate.TrySetResult();
        }

        await first;

        await cut.WaitForAssertionAsync(() => Assert.Equal([1], changes));
        Assert.Equal(1, checks - before);
    }

    [Fact]
    public async Task AStepChangeByThePageWhileTheCheckRunsCancelsTheMove()
    {
        await using var context = new QuasarUiTestContext();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("One") { Content = SlowStep(gate, () => { }) }, new QuasarStepItem("Two"), new QuasarStepItem("Three")])
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        var first = cut.FindAll(".quasar-step-actions button")[1].ClickAsync();
        try
        {
            cut.Render(p => p.Add(x => x.ActiveIndex, 2));
        }
        finally
        {
            // Released even when the render above throws, so the held check never outlives the test.
            gate.TrySetResult();
        }

        await first;

        Assert.Empty(changes);
    }

    [Fact]
    public async Task NextFinishesWhenEveryLaterStepIsDisabled()
    {
        await using var context = new QuasarUiTestContext();
        var finished = 0;
        var changes = new List<int>();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("A"), new QuasarStepItem("B") { Disabled = true }, new QuasarStepItem("C") { Disabled = true }])
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.OnFinish, EventCallback.Factory.Create(this, () => finished++))
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, changes.Add)));

        var next = cut.FindAll(".quasar-step-actions button")[1];
        Assert.Contains("Finish", next.TextContent, StringComparison.Ordinal);
        Assert.False(next.HasAttribute("disabled"));

        await next.ClickAsync();

        Assert.Equal(1, finished);
        Assert.Empty(changes);
    }

    [Fact]
    public void NextIsOffOnTheLastReachableStepWithoutAFinishHandler()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("A"), new QuasarStepItem("B") { Disabled = true }])
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ActiveIndex, 0));

        Assert.True(cut.FindAll(".quasar-step-actions button")[1].HasAttribute("disabled"));
    }
}

internal static class StepperTestStrings
{
    // An empty id attribute reads as an empty string in the DOM; the panel has no id at all unless validation is on.
    public static string? NullIfEmpty(this string? value) => string.IsNullOrEmpty(value) ? null : value;
}
