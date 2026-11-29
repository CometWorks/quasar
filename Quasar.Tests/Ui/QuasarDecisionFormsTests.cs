using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The user's decisions of 2026-11-29, part F: the form controls (6, 8, 9, 15).</summary>
public sealed class QuasarDecisionFormsTests
{
    private sealed class Choice
    {
        public string? Pick { get; set; }
    }

    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static IEnumerable<QuasarOption<string>> Options() =>
        [new QuasarOption<string>("a", "Alpha"), new QuasarOption<string>("b", "Beta")];

    // Decision 6: the combobox joins the edit context.
    [Fact]
    public async Task AComboboxWithAValueExpressionShowsTheModelsMessageAndStopsTheSubmit()
    {
        using var capture = new QuasarTraceCapture();
        var model = new Choice();
        var editContext = new EditContext(model);
        var store = new ValidationMessageStore(editContext);
        editContext.OnValidationRequested += (_, _) =>
        {
            store.Clear();
            store.Add(editContext.Field(nameof(Choice.Pick)), "Pick is needed.");
            editContext.NotifyValidationStateChanged();
        };
        var rejected = 0;

        await using var context = Loose();
        using var cut = context.Render<QuasarForm>(p => p
            .Add(x => x.EditContext, editContext)
            .Add(x => x.OnSubmit, EventCallback.Factory.Create(context, () => { }))
            .Add(x => x.OnInvalidSubmit, EventCallback.Factory.Create(context, () => rejected++))
            .Add(x => x.ChildContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarCombobox<string>>(0);
                builder.AddComponentParameter(1, nameof(QuasarCombobox<string>.Label), "Pick");
                builder.AddComponentParameter(2, nameof(QuasarCombobox<string>.Items), Options());
                builder.AddComponentParameter(3, nameof(QuasarCombobox<string>.Value), model.Pick);
                builder.AddComponentParameter(4, nameof(QuasarCombobox<string>.ValueExpression),
                    (System.Linq.Expressions.Expression<Func<string?>>)(() => model.Pick));
                builder.CloseComponent();
            })));

        await cut.Find("form").SubmitAsync();

        Assert.Equal(1, rejected);
        Assert.Contains("Pick is needed.", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("true", cut.Find("input[role=combobox]").GetAttribute("aria-invalid"));
        Assert.DoesNotContain(capture.Messages, message => message.Contains("no field of the form shows", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AComboboxWithoutAValueExpressionStillWorks()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarCombobox<string>>(p => p
            .Add(x => x.Label, "Pick")
            .Add(x => x.Items, Options()));

        Assert.Equal("Pick", cut.Find("label").TextContent.Trim());
    }

    // Decision 8: ValidateAsync answers.
    [Fact]
    public async Task ValidateAsyncAnswersTrueForAValidFormAndFalseForAnInvalidOne()
    {
        await using var context = Loose();
        using var valid = context.Render<QuasarForm>(p => p.Add(x => x.ChildContent, (RenderFragment)(builder =>
        {
            builder.OpenComponent<QuasarTextField>(0);
            builder.AddComponentParameter(1, nameof(QuasarTextField.Label), "Name");
            builder.CloseComponent();
        })));
        Assert.True(await valid.InvokeAsync(() => valid.Instance.ValidateAsync()));

        using var invalid = context.Render<QuasarForm>(p => p.Add(x => x.ChildContent, (RenderFragment)(builder =>
        {
            builder.OpenComponent<QuasarTextField>(0);
            builder.AddComponentParameter(1, nameof(QuasarTextField.Label), "Name");
            builder.AddComponentParameter(2, nameof(QuasarTextField.Required), true);
            builder.CloseComponent();
        })));
        Assert.False(await invalid.InvokeAsync(() => invalid.Instance.ValidateAsync()));
        Assert.False(invalid.Instance.IsValid);
    }

    // Decision 9: the inner date inputs are marked invalid with the range.
    [Fact]
    public void TheInnerDateInputsAreMarkedInvalidWhileTheRangeIsInvalid()
    {
        using var context = Loose();
        using var cut = context.Render<QuasarDateRangeField>(p => p
            .Add(x => x.Label, "Stay")
            .Add(x => x.ErrorText, "Not available."));

        var inputs = cut.FindAll("input[type=date]");
        Assert.Equal(2, inputs.Count);
        Assert.All(inputs, input => Assert.Equal("true", input.GetAttribute("aria-invalid")));

        cut.Render(p => p.Add(x => x.Label, "Stay").Add(x => x.ErrorText, null));
        Assert.All(cut.FindAll("input[type=date]"), input => Assert.Null(input.GetAttribute("aria-invalid")));
    }

    // Decision 15: Required on a slider fails only on the dev-set invalid value.
    [Fact]
    public async Task ARequiredSliderWithoutAnInvalidValueChecksNothing()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarSlider>(p => p.Add(x => x.Label, "Level").Add(x => x.Required, true).Add(x => x.ErrorText, null));
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        Assert.True(cut.Instance.IsValid);
        Assert.DoesNotContain(cut.FindAll(".quasar-sr-only"), word => word.TextContent.Contains("required", StringComparison.OrdinalIgnoreCase));
        Assert.Null(cut.Find("input[type=range]").GetAttribute("aria-required"));
    }

    [Fact]
    public async Task ARequiredSliderIsInvalidOnlyWhileItStandsOnTheInvalidValue()
    {
        await using var context = Loose();
        var value = 0.0;
        using var cut = context.Render<QuasarSlider>(p => p
            .Add(x => x.Label, "Level")
            .Add(x => x.Required, true)
            .Add(x => x.InvalidValue, 0.0)
            .Add(x => x.Value, value));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.False(cut.Instance.IsValid);
        Assert.Contains("required", cut.Find("label").TextContent, StringComparison.Ordinal);
        Assert.Null(cut.Find("input[type=range]").GetAttribute("aria-required"));

        cut.Render(p => p
            .Add(x => x.Label, "Level")
            .Add(x => x.Required, true)
            .Add(x => x.InvalidValue, 0.0)
            .Add(x => x.Value, 40.0));
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.True(cut.Instance.IsValid);
    }

    [Fact]
    public async Task AnInvalidValueOutsideTheLimitsCountsAsTheValueTheThumbShows()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarSlider>(p => p
            .Add(x => x.Required, true)
            .Add(x => x.Min, 10)
            .Add(x => x.Max, 20)
            .Add(x => x.InvalidValue, 5.0)
            .Add(x => x.Value, 10.0));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.False(cut.Instance.IsValid);
    }

    [Theory]
    [InlineData(0.30000000000000004, false)] // 0.1 + 0.2: the same stop as 0.3, moved by rounding only
    [InlineData(0.4, true)] // the next stop
    public async Task AValueOnTheSameStepAsTheInvalidValueCountsAsIt(double value, bool valid)
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarSlider>(p => p
            .Add(x => x.Label, "Level")
            .Add(x => x.Required, true)
            .Add(x => x.Max, 1.0)
            .Add(x => x.Step, 0.1)
            .Add(x => x.InvalidValue, 0.3)
            .Add(x => x.Value, value));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.Equal(valid, cut.Instance.IsValid);
    }

    [Fact]
    public async Task ASliderThatIsNotRequiredIgnoresItsInvalidValue()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarSlider>(p => p.Add(x => x.InvalidValue, 0.0).Add(x => x.Value, 0.0));
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.True(cut.Instance.IsValid);
    }

    [Fact]
    public async Task ARequiredRangeSliderIsInvalidOnlyOnTheInvalidRange()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarRangeSlider>(p => p
            .Add(x => x.Label, "Band")
            .Add(x => x.Required, true)
            .Add(x => x.InvalidValue, new QuasarRange(20, 80))
            .Add(x => x.Value, new QuasarRange(20, 80)));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.False(cut.Instance.IsValid);
        Assert.Contains("required", cut.Find("span.quasar-input-label").TextContent, StringComparison.Ordinal);

        cut.Render(p => p
            .Add(x => x.Label, "Band")
            .Add(x => x.Required, true)
            .Add(x => x.InvalidValue, new QuasarRange(20, 80))
            .Add(x => x.Value, new QuasarRange(20, 70)));
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.True(cut.Instance.IsValid);
    }

    [Fact]
    public async Task ARequiredRangeSliderWithoutAnInvalidValueChecksNothing()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarRangeSlider>(p => p.Add(x => x.Required, true).Add(x => x.Value, new QuasarRange(0, 0)));
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        Assert.True(cut.Instance.IsValid);
    }
}
