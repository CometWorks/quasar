using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the problems the fresh-eyes review found.</summary>
public sealed class QuasarFreshEyesFixTests
{
    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    [Fact]
    public void AFormWithASubmitHandlerEndsTheSubmitEventAtItsOwnFormSoAnOuterEditFormDoesNotRunToo()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => { })));

        // The form element's own submit handler carries the stop-propagation attribute (not some other part of its markup).
        Assert.Contains(cut.Find("form").Attributes, attribute =>
            attribute.Name.Contains("onsubmit", StringComparison.OrdinalIgnoreCase)
            && attribute.Name.Contains("stoppropagation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AMultiSelectThatTheListChangesInPlaceTogglesTheOptionNowAtThePosition()
    {
        IReadOnlyList<string>? committed = null;
        var options = new List<QuasarOption<string>> { new("a", "Alpha"), new("b", "Bravo"), new("d", "Delta") };
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Id, "ms")
            .Add(p => p.Label, "Letters")
            .Add(p => p.Items, options)
            .Add(p => p.ValueChanged, EventCallback.Factory.Create<IReadOnlyList<string>>(this, value => committed = value)));

        // The page sorts the same list in place: the same number of options, in another order.
        options.Reverse();
        cut.Render(parameters => parameters.Add(p => p.Items, options));
        Assert.Equal("Delta", cut.FindAll(".quasar-multiselect-options .quasar-choice-label")[0].TextContent.Trim());

        await cut.FindAll(".quasar-multiselect-options input[type=checkbox]")[0].ChangeAsync(true);

        await cut.WaitForAssertionAsync(() => Assert.Equal(["d"], committed));
    }

    [Fact]
    public async Task BackFromAnActiveIndexBeyondTheLastStepGivesAStepThatExists()
    {
        var picked = new List<int>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, [new QuasarStepItem("A"), new QuasarStepItem("B") { Content = Text("Panel") }, new QuasarStepItem("C")])
            .Add(x => x.ActiveIndex, 7)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.BackLabel, "Back")
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, picked.Add)));

        // The Back button must be there and usable, or the test proves nothing.
        var back = Assert.Single(cut.FindAll("button"), button => button.TextContent.Trim() == "Back");
        Assert.False(back.HasAttribute("disabled"));
        await back.ClickAsync();

        // The last step that exists is the one before an index past the end.
        Assert.Equal([2], picked);
    }

    [Fact]
    public void ATabThatWasRemovedAndAddedAgainIsNotDrawnAsAKeptHiddenPanel()
    {
        var a = new QuasarTabItem("a", "Alpha", Text("A"));
        var b = new QuasarTabItem("b", "Bravo", Text("B"));
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, [a, b])
            .Add(x => x.ActiveTab, "b")
            .Add(x => x.KeepAlive, true));

        cut.Render(p => p.Add(x => x.Tabs, [a]).Add(x => x.ActiveTab, "a"));
        cut.Render(p => p.Add(x => x.Tabs, [a, b]).Add(x => x.ActiveTab, "a"));

        Assert.Single(cut.FindAll("[role=tabpanel]"));
    }

    [Theory]
    [InlineData("field")]
    [InlineData("form")]
    public async Task AValidationThatThrowsShowsTheTextThePageChose(string where)
    {
        QuasarValidator<string> thrower = (_, _) => throw new InvalidOperationException("boom");
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters =>
        {
            if (where == "form")
                parameters.Add(p => p.ValidationFailedMessage, "Pruefung fehlgeschlagen.");

            parameters.Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Value), "x");
                builder.AddComponentParameter(2, nameof(QuasarTextField.Validation), thrower);
                if (where == "field")
                    builder.AddComponentParameter(3, nameof(QuasarTextField.ValidationFailedMessage), "Pruefung fehlgeschlagen.");

                builder.CloseComponent();
            });
        });

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("Pruefung fehlgeschlagen.", cut.Find(".quasar-message-text").TextContent));
    }

    [Fact]
    public async Task AVirtualizedListboxReleasesItsScriptListenerWhenItsIdChanges()
    {
        var items = Enumerable.Range(0, 1000).Select(number => $"Item {number.ToString(CultureInfo.InvariantCulture)}").ToArray();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarListbox<string>>(parameters => parameters
            .Add(p => p.Label, "Items")
            .Add(p => p.Items, items)
            .Add(p => p.Virtualize, true)
            .Add(p => p.AdditionalAttributes, new Dictionary<string, object>(StringComparer.Ordinal) { ["id"] = "first-list" }));

        cut.Render(parameters => parameters
            .Add(p => p.AdditionalAttributes, new Dictionary<string, object>(StringComparer.Ordinal) { ["id"] = "second-list" }));

        await cut.WaitForAssertionAsync(() => Assert.Contains(
            context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.windows.detach" && (string?)call.Arguments[0] == "first-list"));
    }
}
