using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Kept tab panels with the same id are drawn without throwing.
/// </summary>
public sealed class QuasarRoundFiveDataTests
{
    [Fact]
    public void KeptTabPanelsWithTheSameIdAreDrawnWithoutThrowing()
    {
        IReadOnlyList<QuasarTabItem> tabs =
        [
            new("rf5-tab", "One", builder => builder.AddContent(0, "first")),
            new("rf5-tab", "Two", builder => builder.AddContent(0, "second")),
        ];
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.KeepAlive, true));

        cut.Render(p => p.Add(x => x.Tabs, [tabs[1], tabs[0]]));

        // Both kept panels are still drawn, although the two tabs share an id.
        Assert.Equal(2, cut.FindAll(".quasar-tabpanel").Count);
    }
}
