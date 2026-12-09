using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The tab bar's Label names its tab list; without one the list has no name.
/// </summary>
public sealed class QuasarDecisionControlsTests
{
    private static QuasarTabItem Tab() => new("a", "General", builder => { });

    // ---- Label on QuasarTabs ----

    [Fact]
    public void ATabsLabelNamesTheTabList()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Label, "Server settings")
            .Add(x => x.Tabs, [Tab()]));

        Assert.Equal("Server settings", cut.Find("[role=tablist]").GetAttribute("aria-label"));
    }

    [Fact]
    public void ATabsWithoutALabelDrawsNoName()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, [Tab()]));

        Assert.Null(cut.Find("[role=tablist]").GetAttribute("aria-label"));
    }
}
