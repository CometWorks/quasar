using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The fixes from the final review: each test exercises the real path of one item.</summary>
public sealed class QuasarFinalFixTests
{
    private static readonly string[] AThenB = ["a", "b"];
    private static readonly string[] OnlyB = ["b"];
    private static readonly int[] TwoSizes = [10, 25];

    private sealed class Person
    {
        public string Name { get; set; } = string.Empty;
    }

    // Records the edit context it receives, so a test can see which context the form gives its content.
    private sealed class ContextProbe : ComponentBase
    {
        [CascadingParameter] public EditContext? Context { get; set; }

        [Parameter] public Action<EditContext?>? Seen { get; set; }

        protected override void OnParametersSet() => Seen?.Invoke(Context);
    }

    private sealed class ModelHost : ComponentBase
    {
        [Parameter] public Person? Model { get; set; }

        [Parameter] public Action<EditContext?>? Seen { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarForm>(0);
            builder.AddComponentParameter(1, nameof(QuasarForm.Model), Model);
            builder.AddComponentParameter(2, nameof(QuasarForm.ChildContent), (RenderFragment)(child =>
            {
                child.OpenComponent<DataAnnotationsValidator>(0);
                child.CloseComponent();
                child.OpenComponent<ContextProbe>(1);
                child.AddComponentParameter(2, nameof(ContextProbe.Seen), Seen);
                child.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task ReplacingTheModelBuildsTheContentAgainSoAValidatorDoesNotThrow()
    {
        var seen = new QuasarSyncList<EditContext?>();
        await using var context = new BunitContext();
        using var cut = context.Render<ModelHost>(parameters => parameters
            .Add(p => p.Model, new Person())
            .Add(p => p.Seen, seen.Add));
        var first = seen[^1];

        var exception = Record.Exception(() => cut.Render(parameters => parameters.Add(p => p.Model, new Person { Name = "Loaded" })));

        Assert.Null(exception);
        Assert.NotNull(seen[^1]);
        Assert.NotSame(first, seen[^1]);
    }

    [Fact]
    public async Task AMultiSelectBoxActsOnTheOptionItWasDrawnForAfterTheListChangesInPlace()
    {
        IReadOnlyList<string>? committed = null;
        var items = new List<QuasarOption<string>> { new("a", "Alpha"), new("b", "Beta") };
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Label, "Pick")
            .Add(p => p.Items, items)
            .Add(p => p.Value, Array.Empty<string>())
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<string>>(this, value => committed = value)));

        // The page swaps the two options in the same list and draws again: the first box is now Beta.
        items.Reverse();
        cut.Render(parameters => parameters.Add(p => p.Items, items));
        await cut.FindAll("input.quasar-multiselect-option, .quasar-multiselect-option input")[0].ChangeAsync(new ChangeEventArgs { Value = true });

        Assert.NotNull(committed);
        Assert.Equal(OnlyB, committed);
    }

    [Fact]
    public async Task AFormInsideANestedScopeAlsoCountsInTheOuterScope()
    {
        var outer = new QuasarFormScope();
        var inner = new QuasarFormScope { Parent = outer };
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters.AddCascadingValue(inner));

        Assert.Same(cut.Instance, Assert.Single(inner.Forms));
        Assert.Same(cut.Instance, Assert.Single(outer.Forms));

        await context.DisposeAsync();
        Assert.Empty(outer.Forms);
    }

    [Fact]
    public async Task ClearingErrorsWhileTheFormRuleRunsMakesTheSettledPassCheckAgain()
    {
        var calls = 0;
        var gate = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        QuasarFormValidator rule = _ =>
        {
            calls++;
            return calls == 1 ? new ValueTask<QuasarValidationResult>(gate.Task) : ValueTask.FromResult(QuasarValidationResult.Valid);
        };
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters.Add(p => p.Validation, rule));

        Task<bool?>? settled = null;
        await cut.InvokeAsync(() => { settled = cut.Instance.ValidateSettledAsync(); });
        await cut.InvokeAsync(() => cut.Instance.ClearErrors());
        gate.SetResult(QuasarValidationResult.FromErrors("stale"));

        Assert.True(await settled!.WaitAsync(QuasarTestWait.Gate));
        Assert.True(calls >= 2);
    }

    [Fact]
    public async Task TwoOverlappingSettledValidationsShareOnePass()
    {
        var gate = new TaskCompletionSource<QuasarValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        QuasarFormValidator rule = _ =>
        {
            calls++;
            return new ValueTask<QuasarValidationResult>(gate.Task);
        };
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters.Add(p => p.Validation, rule));

        Task<bool?>? first = null;
        Task<bool?>? second = null;
        await cut.InvokeAsync(() =>
        {
            first = cut.Instance.ValidateSettledAsync();
            second = cut.Instance.ValidateSettledAsync();
        });
        gate.SetResult(QuasarValidationResult.Valid);

        Assert.Same(first, second);
        Assert.True(await first!.WaitAsync(QuasarTestWait.Gate));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task ABlankRowsPerPageLabelFallsBackToTheDefault(string? label)
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTablePager>(parameters => parameters
            .Add(p => p.TotalItems, 100)
            .Add(p => p.PageSizeOptions, TwoSizes)
            .Add(p => p.PageSizeLabel, label!)
            .Add(p => p.PageSizeChanged, EventCallback.Factory.Create<int>(this, _ => { })));

        Assert.Equal("Rows per page", cut.Find(".quasar-table-pagesize-label").TextContent);
    }

    [Fact]
    public async Task ALaterStepTheLinearStepperShowsAsCompletedCanBePicked()
    {
        var steps = new[] { new QuasarStepItem("One"), new QuasarStepItem("Two") { Completed = true }, new QuasarStepItem("Three") };
        var picked = new List<int>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarStepper>(parameters => parameters
            .Add(p => p.Items, steps)
            .Add(p => p.ActiveIndex, 0)
            .Add(p => p.OnStepClick, EventCallback.Factory.Create<int>(this, picked.Add)));

        var items = cut.FindAll("li");
        Assert.Empty(items[2].QuerySelectorAll("button.quasar-step-button"));

        // The later step shown as completed can be picked: clicking it raises the step click for its index.
        await Assert.Single(items[1].QuerySelectorAll("button.quasar-step-button")).ClickAsync();
        Assert.Equal([1], picked);
    }

    [Fact]
    public async Task ARefusedRowAttributeIsDroppedOnEveryRowAndTheOthersStay()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<string>>(parameters => parameters
            .Add(p => p.Items, AThenB)
            .Add(p => p.RowAttributes, row => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["onclick"] = "x",
                ["data-final-fix"] = row,
            })
            .Add(p => p.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<string>>(0);
                builder.AddComponentParameter(1, nameof(QuasarTableColumn<string>.Title), "Name");
                builder.AddComponentParameter(2, nameof(QuasarTableColumn<string>.CellText), (Func<string, string?>)(row => row));
                builder.CloseComponent();
            })));

        cut.Render();
        var rows = cut.FindAll("tbody tr");
        Assert.Equal("a", rows[0].GetAttribute("data-final-fix"));
        Assert.Equal("b", rows[1].GetAttribute("data-final-fix"));
        Assert.All(rows, row => Assert.Null(row.GetAttribute("onclick")));
    }
}
