using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// A tab that was removed and added again is not drawn as a kept hidden panel.
/// </summary>
public sealed class QuasarFreshEyesFixTests
{
    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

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

        // KeepAlive keeps the inactive tab as a hidden panel, so the removal below has one to drop.
        cut.Render(p => p.Add(x => x.Tabs, [a, b]).Add(x => x.ActiveTab, "a"));
        Assert.Equal(2, cut.FindAll("[role=tabpanel]").Count);

        cut.Render(p => p.Add(x => x.Tabs, [a]).Add(x => x.ActiveTab, "a"));
        Assert.Single(cut.FindAll("[role=tabpanel]"));

        cut.Render(p => p.Add(x => x.Tabs, [a, b]).Add(x => x.ActiveTab, "a"));
        Assert.Single(cut.FindAll("[role=tabpanel]"));
    }
}
