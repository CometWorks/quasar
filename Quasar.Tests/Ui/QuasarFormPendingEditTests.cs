using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Submitting while an edit is still pending, and fields that join a form that is already drawn.</summary>
public sealed class QuasarFormPendingEditTests
{
    private sealed class Person
    {
        public string Name { get; set; } = string.Empty;
    }

    private sealed class LateFieldHost : ComponentBase
    {
        [Parameter] public bool Show { get; set; }

        [Parameter] public Action<bool>? Dirty { get; set; }

        public QuasarForm? Form { get; private set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarForm>(0);
            builder.AddComponentParameter(1, nameof(QuasarForm.IsDirtyChanged), EventCallback.Factory.Create<bool>(this, dirty => Dirty?.Invoke(dirty)));
            builder.AddComponentParameter(2, nameof(QuasarForm.ChildContent), (RenderFragment)(child =>
            {
                if (!Show)
                    return;

                child.OpenComponent<QuasarTextField>(0);
                child.AddComponentParameter(1, nameof(QuasarTextField.Value), "Alpha");
                child.CloseComponent();
            }));
            builder.AddComponentReferenceCapture(3, form => Form = (QuasarForm)form);
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task SubmitChecksTheModelAgainstTheEditThatIsStillPending()
    {
        int submitted = 0, rejected = 0;
        var model = new Person();
        var editContext = new EditContext(model);
        var store = new ValidationMessageStore(editContext);
        editContext.OnValidationRequested += (_, _) =>
        {
            store.Clear();
            if (model.Name.Length == 0)
                store.Add(editContext.Field(nameof(Person.Name)), "Name is required.");
        };
        Expression<Func<string>> expression = () => model.Name;

        // The commit pause runs on a fake clock that is never moved, so the edit is still pending when the form submits.
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.EditContext, editContext)
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => submitted++))
            .Add(p => p.OnInvalidSubmit, EventCallback.Factory.Create(this, () => rejected++))
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Value), model.Name);
                builder.AddComponentParameter(2, nameof(QuasarTextField.ValueChanged), EventCallback.Factory.Create<string>(this, value => model.Name = value));
                builder.AddComponentParameter(3, nameof(QuasarTextField.ValueExpression), expression);
                builder.AddComponentParameter(4, nameof(QuasarTextField.Immediate), true);
                builder.CloseComponent();
            }));

        // The user types a valid name and presses Enter before the pause that commits the edit has passed.
        await cut.Find("input").InputAsync("Ada");
        Assert.Equal(string.Empty, model.Name);
        await cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        Assert.Equal(1, submitted);
        Assert.Equal(0, rejected);
        Assert.Equal("Ada", model.Name);
    }

    [Fact]
    public async Task AFieldThatJoinsADrawnFormStartsCleanWithTheValueItArrivesWith()
    {
        var reports = new QuasarSyncList<bool>();
        await using var context = new BunitContext();
        using var cut = context.Render<LateFieldHost>(parameters => parameters.Add(p => p.Dirty, reports.Add));

        cut.Render(parameters => parameters.Add(p => p.Show, true));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("input")));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.False(cut.Instance.Form!.IsDirty);
        Assert.DoesNotContain(true, reports.Snapshot());
    }
}
