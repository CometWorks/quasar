using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the problems the code review found in the form pipeline.</summary>
public sealed class QuasarFormReviewFixTests
{
    private sealed class ErrorTextHost : ComponentBase
    {
        [Parameter] public string? Error { get; set; }

        [Parameter] public Action<bool>? Validity { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarForm>(0);
            builder.AddComponentParameter(1, nameof(QuasarForm.IsValidChanged), EventCallback.Factory.Create<bool>(this, valid => Validity?.Invoke(valid)));
            builder.AddComponentParameter(2, nameof(QuasarForm.ChildContent), (RenderFragment)(child =>
            {
                child.OpenComponent<QuasarTextField>(0);
                child.AddComponentParameter(1, nameof(QuasarTextField.ErrorText), Error);
                child.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task APageSettingErrorTextTellsTheFormItIsInvalid()
    {
        var reported = new QuasarSyncList<bool>();
        await using var context = new BunitContext();
        using var cut = context.Render<ErrorTextHost>(parameters => parameters.Add(p => p.Validity, reported.Add));

        cut.Render(parameters => parameters.Add(p => p.Error, "Name is taken."));
        await cut.WaitForAssertionAsync(() => Assert.Contains(false, reported.Snapshot()));

        cut.Render(parameters => parameters.Add(p => p.Error, null));
        await cut.WaitForAssertionAsync(() => Assert.True(reported[^1]));
    }

    [Theory]
    [InlineData("{0}")]
    [InlineData("   ")]
    public async Task ARequiredMessageThatResolvesToNothingFallsBackToTheDefault(string template)
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true)
            .Add(p => p.RequiredMessage, template));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("This field is required.", cut.Find(".quasar-message-text").TextContent));
        Assert.False(cut.Instance.IsValid);
    }

    private sealed class Person
    {
        public string Name { get; set; } = string.Empty;
    }

    [Fact]
    public async Task TheScopeCountsAnEditContextMessageNoFieldShows()
    {
        var model = new Person();
        var editContext = new EditContext(model);
        var store = new ValidationMessageStore(editContext);
        editContext.OnValidationRequested += (_, _) => store.Add(editContext.Field("Elsewhere"), "Rejected by the model.");
        var scope = new QuasarFormScope();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .AddCascadingValue(scope)
            .Add(p => p.EditContext, editContext));

        Assert.Same(cut.Instance, await cut.InvokeAsync(() => scope.ValidateAsync().AsTask()));

    }

    [Fact]
    // An overlapping ValidateAsync shares the settled pass already running (it no longer cancels the form rule of the first
    // pass, which made both give up). The tasks are kept, the gate is released, and only then are they awaited: awaiting the
    // second call first would wait on the gated pass itself.
    public async Task AValidationThatOverlapsASettledPassSharesItAndRunsTheRuleOnce()
    {
        var calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        QuasarFormValidator rule = async _ =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task.WaitAsync(QuasarTestWait.Gate, CancellationToken.None);
            return QuasarValidationResult.Valid;
        };
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters.Add(p => p.Validation, rule));

        Task<bool?>? first = null;
        Task? second = null;
        await cut.InvokeAsync(() =>
        {
            first = cut.Instance.ValidateSettledAsync();
            second = cut.Instance.ValidateAsync();
        });
        gate.SetResult();

        await second!.WaitAsync(QuasarTestWait.Gate);
        Assert.True(await first!.WaitAsync(QuasarTestWait.Gate));
        Assert.Equal(1, calls);
    }
}
