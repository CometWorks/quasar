using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Submit handling, form-level rules, edit-context messages and the form scope.</summary>
public sealed class QuasarFormSubmitTests
{
    private sealed class Person
    {
        public string Name { get; set; } = string.Empty;
    }

    // A child that takes the edit context the form cascades, so a test can check it reaches the content.
    private sealed class ContextProbe : ComponentBase
    {
        [CascadingParameter] public EditContext? Context { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, Context is null ? "no context" : "context");
    }

    [Fact]
    public void WithoutSubmitHandlersTheFormStaysAPlainContainer()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.ChildContent, Field(required: false)));

        Assert.Empty(cut.FindAll("form"));
        Assert.Single(cut.FindAll("div.quasar-form"));
    }

    [Fact]
    public void ASubmitHandlerMakesItARealFormElement()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => { }))
            .Add(p => p.ChildContent, Field(required: false)));

        var form = Assert.Single(cut.FindAll("form.quasar-form"));
        Assert.True(form.HasAttribute("novalidate"));
        Assert.Empty(cut.FindAll("div.quasar-form"));
    }

    [Fact]
    public async Task AValidFormRaisesOnSubmitOnly()
    {
        int submitted = 0, rejected = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderSubmitForm(context, () => submitted++, () => rejected++, Field(required: true, value: "present"));

        await cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        await cut.WaitForAssertionAsync(() => Assert.Equal(1, submitted));
        Assert.Equal(0, rejected);
    }

    [Fact]
    public async Task AnInvalidFormRaisesOnInvalidSubmitAndMovesFocusToTheFirstBadField()
    {
        int submitted = 0, rejected = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = RenderSubmitForm(context, () => submitted++, () => rejected++, Field(required: true, id: "name-box"));

        await cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        await cut.WaitForAssertionAsync(() => Assert.Equal(1, rejected));
        Assert.Equal(0, submitted);
        Assert.Contains(
            context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.focus" && (string?)call.Arguments[0] == "name-box");
    }

    [Fact]
    public async Task SubmitWaitsForAFieldsAsynchronousRule()
    {
        var gate = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarValidator<string> slow = (_, _) => new ValueTask<QuasarValidationResult>(gate.Task);
        using var cut = RenderSubmitForm(context, () => submitted++, () => { }, builder =>
        {
            builder.OpenComponent<QuasarTextField>(0);
            builder.AddComponentParameter(1, nameof(QuasarTextField.Value), "x");
            builder.AddComponentParameter(2, nameof(QuasarTextField.Validation), slow);
            builder.CloseComponent();
        });

        // The rule cannot answer before the gate opens, so the submit is still waiting on it.
        var pending = cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, submitted);

        gate.SetResult(QuasarValidationResult.Valid);
        await pending.WaitAsync(QuasarTestWait.Gate);

        await cut.WaitForAssertionAsync(() => Assert.Equal(1, submitted));
    }

    [Fact]
    public async Task ASecondSubmitWhileTheFirstIsRunningIsIgnored()
    {
        var gate = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarValidator<string> slow = (_, _) => new ValueTask<QuasarValidationResult>(gate.Task);
        using var cut = RenderSubmitForm(context, () => submitted++, () => { }, builder =>
        {
            builder.OpenComponent<QuasarTextField>(0);
            builder.AddComponentParameter(1, nameof(QuasarTextField.Value), "x");
            builder.AddComponentParameter(2, nameof(QuasarTextField.Validation), slow);
            builder.CloseComponent();
        });

        var first = cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);
        var second = cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);
        gate.SetResult(QuasarValidationResult.Valid);
        await first.WaitAsync(QuasarTestWait.Gate);
        await second.WaitAsync(QuasarTestWait.Gate);

        await cut.WaitForAssertionAsync(() => Assert.Equal(1, submitted));
    }

    [Fact]
    public async Task AFormLevelErrorBlocksTheSubmitAndClearsWhenTheUserEdits()
    {
        int submitted = 0, rejected = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarFormValidator rule = _ => ValueTask.FromResult<QuasarValidationResult>("The end must come after the start.");
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Validation, rule)
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(p => p.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(p => p.ChildContent, Field(required: false, value: "start")));

        await cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(1, rejected);
            Assert.Equal("The end must come after the start.", cut.Find(".quasar-form-errors").TextContent.Trim());
            Assert.Equal("alert", cut.Find(".quasar-form-errors").GetAttribute("role"));
            Assert.False(cut.Instance.IsValid);
        });
        Assert.Equal(0, submitted);

        await cut.Find("input").ChangeAsync("edited");

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Empty(cut.FindAll(".quasar-form-errors"));
            Assert.True(cut.Instance.IsValid);
        });
    }

    [Fact]
    public async Task RemovingTheFormRuleClearsItsError()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarFormValidator rule = _ => ValueTask.FromResult<QuasarValidationResult>("The end must come after the start.");
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Validation, rule)
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => { }))
            .Add(p => p.OnInvalidSubmit, EventCallback.Factory.Create(this, () => { }))
            .Add(p => p.ChildContent, Field(required: false, value: "start")));

        await cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal("The end must come after the start.", cut.Find(".quasar-form-errors").TextContent.Trim());
            Assert.False(cut.Instance.IsValid);
        });

        cut.Render(parameters => parameters.Add(p => p.Validation, (QuasarFormValidator?)null));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Empty(cut.FindAll(".quasar-form-errors"));
            Assert.True(cut.Instance.IsValid);
        });
    }

    [Fact]
    public async Task DisposingAFormWithAThrowingCancellationCallbackDoesNotThrow()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        QuasarFormValidator rule = async token =>
        {
            token.Register(() => throw new InvalidOperationException("callback"));
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return QuasarValidationResult.Valid;
        };

        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Validation, rule)
            .Add(p => p.ChildContent, Field(required: false, value: "x")));
        _ = cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        await cut.WaitForAssertionAsync(() => Assert.True(started.Task.IsCompleted));

        Assert.Null(Record.Exception(() => cut.Dispose()));
        await context.DisposeAsync();
    }

    [Fact]
    public async Task AFormLevelWarningDoesNotBlockTheSubmit()
    {
        var submitted = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarFormValidator rule = _ => ValueTask.FromResult(QuasarValidationResult.Warning("Dates are close together."));
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Validation, rule)
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(p => p.ChildContent, Field(required: false, value: "start")));

        await cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(1, submitted);
            // The status region is always in the page; the message goes into it and is not an alert.
            Assert.Equal("status", cut.Find(".quasar-form-live").GetAttribute("role"));
            Assert.NotNull(cut.Find(".quasar-form-live .quasar-form-errors"));
            Assert.Null(cut.Find(".quasar-form-errors").GetAttribute("role"));
            Assert.Contains("is-warning", cut.Find(".quasar-form-errors p").ClassList, StringComparer.Ordinal);
        });
        Assert.True(cut.Instance.IsValid);
    }

    [Fact]
    public async Task ErrorsListsTheCallersErrorsAndTheRulesErrors()
    {
        await using var context = new BunitContext();
        QuasarFormValidator rule = _ => ValueTask.FromResult(QuasarValidationResult.FromMessages(
            new QuasarValidationMessage("Rule error."),
            new QuasarValidationMessage("Rule note.", QuasarSeverity.Info)));
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Validation, rule));

        cut.Instance.AddError("Save failed.");
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(["Save failed.", "Rule error."], cut.Instance.Errors);
            Assert.Equal(3, cut.Instance.Messages.Count);
        });

        cut.Instance.ClearErrors();
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.Instance.Errors));
    }

    [Fact]
    public void ModelAndEditContextTogetherUseTheEditContextAndSaySoInTheLog()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        var model = new Person();

        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Model, model)
            .Add(p => p.EditContext, new EditContext(model)));

        Assert.Single(cut.FindAll("form.quasar-form"));
        Assert.Contains(capture.Messages, message => message.Contains("Model and EditContext are both set", StringComparison.Ordinal));
    }

    [Fact]
    public void AModelMakesTheFormARealFormAndCascadesItsContext()
    {
        var model = new Person();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Model, model)
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<ContextProbe>(0);
                builder.CloseComponent();
            }));

        Assert.Single(cut.FindAll("form.quasar-form"));
        Assert.Same(model, cut.FindComponent<ContextProbe>().Instance.Context?.Model);
        Assert.Equal("context", cut.FindComponent<ContextProbe>().Markup.Trim());
    }

    [Fact]
    public async Task MessagesFromTheEditContextReachTheFieldThatEditsThatProperty()
    {
        var model = new Person { Name = "x" };
        var editContext = new EditContext(model);
        var store = new ValidationMessageStore(editContext);
        Expression<Func<string>> expression = () => model.Name;

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.EditContext, editContext)
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Value), model.Name);
                builder.AddComponentParameter(2, nameof(QuasarTextField.ValueExpression), expression);
                builder.CloseComponent();
            }));

        store.Add(editContext.Field(nameof(Person.Name)), "Name is too short.");
        await cut.InvokeAsync(editContext.NotifyValidationStateChanged);

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal("Name is too short.", cut.Find(".quasar-message-text").TextContent);
            Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
            Assert.False(cut.Instance.IsValid);
        });

        store.Clear();
        await cut.InvokeAsync(editContext.NotifyValidationStateChanged);

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Empty(cut.FindAll(".quasar-input-message"));
            Assert.True(cut.Instance.IsValid);
        });
    }

    [Fact]
    public async Task SubmitValidatesTheModelThroughTheContextAndRejectsIt()
    {
        int submitted = 0, rejected = 0;
        var model = new Person();
        var editContext = new EditContext(model);
        var store = new ValidationMessageStore(editContext);
        editContext.OnValidationRequested += (_, _) =>
        {
            store.Clear();
            store.Add(editContext.Field(nameof(Person.Name)), "Name is required.");
            editContext.NotifyValidationStateChanged();
        };
        Expression<Func<string>> expression = () => model.Name;

        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.EditContext, editContext)
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(p => p.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Value), model.Name);
                builder.AddComponentParameter(2, nameof(QuasarTextField.ValueExpression), expression);
                builder.CloseComponent();
            }));

        await cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(1, rejected);
            Assert.Equal("Name is required.", cut.Find(".quasar-message-text").TextContent);
        });
        Assert.Equal(0, submitted);
    }

    [Fact]
    public async Task AFormInsideANativeEditFormUsesItsContext()
    {
        var model = new Person { Name = "x" };
        var editContext = new EditContext(model);
        var store = new ValidationMessageStore(editContext);
        Expression<Func<string>> expression = () => model.Name;

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .AddCascadingValue(editContext)
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Value), model.Name);
                builder.AddComponentParameter(2, nameof(QuasarTextField.ValueExpression), expression);
                builder.CloseComponent();
            }));

        // It does not add a form element of its own, so it can sit inside the native one.
        Assert.Empty(cut.FindAll("form"));

        store.Add(editContext.Field(nameof(Person.Name)), "Rejected by the native context.");
        await cut.InvokeAsync(editContext.NotifyValidationStateChanged);

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("Rejected by the native context.", cut.Find(".quasar-message-text").TextContent));
    }

    [Fact]
    public void TheToneBecomesASectionClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Tone, QuasarTone.Warning)
            .Add(p => p.Class, "extra"));

        var form = cut.Find(".quasar-form");
        Assert.Contains("quasar-section-tone-warning", form.ClassList, StringComparer.Ordinal);
        Assert.Contains("extra", form.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public async Task AFormRegistersWithTheScopeAroundItAndLeavesItWhenRemoved()
    {
        var scope = new QuasarFormScope();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .AddCascadingValue(scope)
            .Add(p => p.ChildContent, Field(required: true)));

        Assert.Same(cut.Instance, Assert.Single(scope.Forms));

        Assert.Same(cut.Instance, await cut.InvokeAsync(() => scope.ValidateAsync().AsTask()));

        await context.DisposeAsync();
        Assert.Empty(scope.Forms);
    }

    private static IRenderedComponent<QuasarForm> RenderSubmitForm(
        BunitContext context,
        Action onSubmit,
        Action onInvalid,
        RenderFragment content) =>
        context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(context, onSubmit))
            .Add(p => p.OnInvalidSubmit, EventCallback.Factory.Create(context, onInvalid))
            .Add(p => p.ChildContent, content));

    private static RenderFragment Field(bool required, string? value = null, string? id = null) => builder =>
    {
        builder.OpenComponent<QuasarTextField>(0);
        if (required)
            builder.AddComponentParameter(1, nameof(QuasarTextField.Required), true);

        if (value is not null)
            builder.AddComponentParameter(2, nameof(QuasarTextField.Value), value);

        if (id is not null)
            builder.AddComponentParameter(3, nameof(QuasarTextField.Id), id);

        builder.CloseComponent();
    };
}
