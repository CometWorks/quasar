using Bunit;
using Microsoft.JSInterop;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>A multi-select's filter text is cleared when its panel closes, so the next open shows every option.</summary>
public sealed class QuasarMultiSelectFilterCloseTests
{
    private static readonly QuasarOption<string>[] Options =
    [
        new("a", "Alpha"),
        new("b", "Bravo"),
        new("c", "Charlie"),
    ];

    private static readonly string[] OnlyCharlie = ["Charlie"];
    private static readonly string[] Everything = ["Alpha", "Bravo", "Charlie"];

    private static string[] Shown(IRenderedComponent<QuasarMultiSelect<string>> cut) =>
        [.. cut.FindAll(".quasar-multiselect-options .quasar-choice-label").Select(label => label.TextContent.Trim())];

    private static DotNetObjectReference<QuasarOpenObserver> TheObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarOpenObserver>)context.JSInterop.Invocations
            .Single(call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is not null)
            .Arguments[1]!;

    [Fact]
    public async Task ClosingThePanelClearsTheFilter()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Label, "Letters")
            .Add(p => p.Items, Options)
            .Add(p => p.Filterable, true));

        await cut.InvokeAsync(() => TheObserver(context).Value.OnToggled(true));
        await cut.Find("input.quasar-multiselect-filter").InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "char" });
        await cut.WaitForAssertionAsync(() => Assert.Equal(OnlyCharlie, Shown(cut)));

        await cut.InvokeAsync(() => TheObserver(context).Value.OnToggled(false));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(Everything, Shown(cut));
            Assert.Equal(string.Empty, cut.Find("input.quasar-multiselect-filter").GetAttribute("value") ?? string.Empty);
        });
    }

    [Fact]
    public void AListWithoutAFilterDoesNotWatchItsPanel()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Label, "Letters")
            .Add(p => p.Items, Options));

        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.menuObserve");
    }
}
