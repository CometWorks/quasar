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
        // The filter's pause runs on a fake clock; the input event lasts through it, so its task is kept, the clock is moved
        // past the pause, and only then is the task awaited.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarMultiSelect<string>>(parameters => parameters
            .Add(p => p.Label, "Letters")
            .Add(p => p.Items, Options)
            .Add(p => p.Filterable, true));

        await cut.InvokeAsync(() => TheObserver(context).Value.OnToggled(true));
        var typing = cut.Find("input.quasar-multiselect-filter").InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "char" });
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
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
