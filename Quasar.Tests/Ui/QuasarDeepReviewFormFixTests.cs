using Bunit;
using System.Linq.Expressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for forms.</summary>
public sealed class QuasarDeepReviewFormFixTests
{
    [Fact]
    public async Task ADisabledFieldWithErrorTextIsNotMarkedInvalidAndNotListedInTheSummary()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.ShowSummary, true)
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Label), "Name");
                builder.AddComponentParameter(2, nameof(QuasarTextField.Disabled), true);
                builder.AddComponentParameter(3, nameof(QuasarTextField.ErrorText), "Name is taken.");
                builder.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        var field = cut.FindComponent<QuasarTextField>().Instance;
        Assert.True(field.IsValid);
        Assert.Empty(field.Errors);
        Assert.Null(cut.Find("input").GetAttribute("aria-invalid"));
        Assert.Empty(cut.FindAll(".quasar-form-summary"));
        Assert.Contains("Name is taken.", cut.Find(".quasar-message-text").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequiredTextWithTheLabelInTheMiddleFallsBackToTheDefaultWhenThereIsNoLabel()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true)
            .Add(p => p.RequiredMessage, "Enter {0}, please."));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("This field is required.", cut.Find(".quasar-message-text").TextContent));
    }

    [Fact]
    public async Task TheListsAFieldHandsOutCannotBeWrittenThroughACast()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true));
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        // A write through the list interfaces must be refused: an array or a List<T> handed out would take it.
        var errors = cut.Instance.Errors;
        var messages = cut.Instance.Messages;
        Assert.NotEmpty(errors);
        Assert.NotEmpty(messages);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)errors)[0] = "forged");
        Assert.Throws<NotSupportedException>(() => ((IList<QuasarValidationMessage>)messages)[0] = messages[0]);
        Assert.Throws<NotSupportedException>(() => ((ICollection<string>)errors).Add("forged"));
        Assert.Equal("This field is required.", cut.Instance.Errors[0]);

        // The scope hands out a copy of its forms: writing to that copy leaves the scope's own list as it was.
        var scope = new QuasarFormScope();
        using var scoped = context.Render<CascadingValue<QuasarFormScope>>(parameters => parameters
            .Add(p => p.Value, scope)
            .Add(p => p.IsFixed, true)
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarForm>(0);
                builder.CloseComponent();
            }));
        var form = scoped.FindComponent<QuasarForm>().Instance;
        var handedOut = scope.Forms;
        Assert.Same(form, Assert.Single(handedOut));

        // A copy takes the write, a read-only view refuses it; either way the scope's own list must not change.
        var write = Record.Exception(() => ((IList<QuasarForm>)handedOut)[0] = null!);
        Assert.True(write is null or NotSupportedException, $"Unexpected {write?.GetType().Name}");

        Assert.Same(form, Assert.Single(scope.Forms));
    }

    [Fact]
    public async Task ANullMessageLabelDoesNotCrashTheMessage()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.MessageLabels, QuasarMessageLabels.Default with { Warning = null! })
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.ErrorText), "Careful.");
                builder.AddComponentParameter(2, nameof(QuasarTextField.ErrorSeverity), QuasarSeverity.Warning);
                builder.CloseComponent();
            }));

        Assert.Equal("Careful.", cut.Find(".quasar-message-text").TextContent);
    }

    [Fact]
    public async Task ATakenAwayHandlerDoesNotDrawTheFormContentAgain()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => { }))
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.CloseComponent();
            }));
        var before = cut.FindComponent<QuasarTextField>().Instance;

        cut.Render(parameters => parameters.Add(p => p.OnSubmit, default(EventCallback)));

        Assert.Same(before, cut.FindComponent<QuasarTextField>().Instance);
        Assert.Single(cut.FindAll("form"));
    }

    [Fact]
    public async Task ASubmitWhoseValuesKeepChangingIsIgnoredNotReportedAsInvalid()
    {
        int submitted = 0, rejected = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        IRenderedComponent<QuasarForm>? form = null;

        // Every pass of the rule changes a value, as a user who keeps typing would.
        QuasarFormValidator rule = _ =>
        {
            form!.Instance.NotifyFieldEdited();
            return ValueTask.FromResult(QuasarValidationResult.Valid);
        };
        form = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Validation, rule)
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(p => p.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++)));

        var settled = await form.InvokeAsync(() => form.Instance.ValidateSettledAsync());
        await form.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        Assert.Null(settled);
        Assert.Equal(0, submitted);
        Assert.Equal(0, rejected);
        form.Dispose();
    }

    [Fact]
    public async Task AFormRemovedWhileItsFieldIsBeingCheckedRaisesNothing()
    {
        int submitted = 0, rejected = 0;
        var gate = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        QuasarValidator<string> slow = (_, _) =>
        {
            entered.TrySetResult();
            return new ValueTask<QuasarValidationResult>(gate.Task);
        };
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(p => p.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Value), "x");
                builder.AddComponentParameter(2, nameof(QuasarTextField.Validation), slow);
                builder.CloseComponent();
            }));

        var pending = cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        // The positive control: the field's rule is running (held open) when the form is removed.
        await entered.Task.WaitAsync(QuasarTestWait.Gate);
        await context.Renderer.DisposeComponents();
        gate.SetResult(QuasarValidationResult.Valid);
        // The submit ends quietly: no exception of any kind, and no callback.
        var settled = await Record.ExceptionAsync(async () => await pending.WaitAsync(QuasarTestWait.Gate));
        Assert.Null(settled);

        Assert.Equal(0, submitted);
        Assert.Equal(0, rejected);
    }

    [Fact]
    public void TheMessageStylesDependOnTheSeverityOrderSoItIsPinned()
    {
        // The message classes and the worst-severity rule index and compare the values, so inserting one between the others would
        // quietly give every later severity the wrong look.
        Assert.Equal(
            [QuasarSeverity.Normal, QuasarSeverity.Info, QuasarSeverity.Success, QuasarSeverity.Warning, QuasarSeverity.Error],
            Enum.GetValues<QuasarSeverity>());
    }

    private sealed class Person
    {
        public string Name { get; set; } = string.Empty;
    }

    [Fact]
    public async Task ABoundExpressionThatIsNotAPropertyIsLoggedWithTheFieldAndTheFieldStillDraws()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "x" };
        Expression<Func<string>> indexer = () => values.GetValueOrDefault("a")!.ToUpperInvariant();
        await using var context = new BunitContext();

        using var capture = new QuasarTraceCapture();

        using var rendered = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.Model, new Person())
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Id), "dictionary-box");
                builder.AddComponentParameter(2, nameof(QuasarTextField.Value), values["a"]);
                builder.AddComponentParameter(3, nameof(QuasarTextField.ValueExpression), indexer);
                builder.CloseComponent();
            }));

        // The field still draws; the log names it and says what to bind instead.
        Assert.Single(rendered.FindAll("#dictionary-box"));
        Assert.Contains(capture.Messages, message => message.Contains("dictionary-box", StringComparison.Ordinal)
            && message.Contains("not a property or field of a model", StringComparison.Ordinal));
    }

}
