using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Tests added by the round C3 test fixes (agent HXA): a disabled listbox takes no forged key or filter text. Each test
/// first shows with an enabled list that the same forged event does act, so a missing handler cannot pass it.
/// </summary>
public sealed class QuasarC3FixHXATests
{
    private static readonly string[] Fruit = ["Apple", "Banana", "Cherry", "Damson"];

    private static IRenderedComponent<QuasarListbox<string>> Render(
        BunitContext context,
        bool disabled,
        Action<ComponentParameterCollectionBuilder<QuasarListbox<string>>> extra) =>
        context.Render<QuasarListbox<string>>(parameters =>
        {
            parameters
                .Add(p => p.Label, "Fruit")
                .Add(p => p.Items, Fruit)
                .Add(p => p.Disabled, disabled);
            extra(parameters);
        });

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ACtrlAOnAMultipleListChoosesOnlyWhileTheListIsEnabled(bool disabled, int expectedReports)
    {
        var reports = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = Render(context, disabled, p => p
            .Add(x => x.SelectionMode, QuasarListSelectionMode.Multiple)
            .Add(x => x.SelectedValuesChanged, EventCallback.Factory.Create<IReadOnlyCollection<string>>(this, _ => reports++)));

        // The list's handler is still on the element when the list is disabled, so a forged key event reaches it.
        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("ul[role=listbox]"), "onkeydown", new KeyboardEventArgs { Key = "a", CtrlKey = true });

        Assert.Equal(expectedReports, reports);
        Assert.All(cut.FindAll("li[role=option]"), item => Assert.Equal(disabled ? "false" : "true", item.GetAttribute("aria-selected")));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 4)]
    public async Task AForgedFilterInputFiltersOnlyWhileTheListIsEnabled(bool disabled, int expectedOptions)
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = Render(context, disabled, p => p.Add(x => x.Filterable, true));

        // The filter box is disabled with the list, which a real browser would not type into; the event is forged on its handler.
        var typing = QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find("input[type=search]"), "oninput", new ChangeEventArgs { Value = "an" });
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);

        await cut.WaitForAssertionAsync(() => Assert.Equal(expectedOptions, cut.FindAll("li[role=option]").Count));
    }
}
