using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The tab bar builds what it draws for each tab when the list or what it shows changes, not on every render. A handler
/// made once keeps its event handler id when the parent draws again; a handler made on every render would get a new id
/// each time.
/// </summary>
public sealed partial class QuasarRenderCacheTests
{
    [GeneratedRegex("blazor:onclick=\"(?<id>[0-9]+)\"", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ClickHandler { get; }

    private static string HandlerId(AngleSharp.Dom.IElement element)
    {
        var match = ClickHandler.Match(element.OuterHtml);
        Assert.True(match.Success, "the element has a click handler");
        return match.Groups["id"].Value;
    }

    private static readonly RenderFragment Empty = _ => { };

    [Fact]
    public void ATabKeepsItsClickHandlerWhenThePageDrawsAgainWithTheSameTabs()
    {
        IReadOnlyList<QuasarTabItem> tabs = [new("one", "One", Empty), new("two", "Two", Empty)];
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(parameters => parameters.Add(p => p.Tabs, tabs));
        var before = HandlerId(cut.FindAll("button[role=tab]")[1]);

        cut.Render(parameters => parameters.Add(p => p.Tabs, tabs));

        Assert.Equal(before, HandlerId(cut.FindAll("button[role=tab]")[1]));
    }

    [Fact]
    public void ANewListOfTabsIsDrawnFromNewViews()
    {
        IReadOnlyList<QuasarTabItem> tabs = [new("one", "One", Empty), new("two", "Two", Empty)];
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(parameters => parameters.Add(p => p.Tabs, tabs));

        cut.Render(parameters => parameters.Add(p => p.Tabs, (IReadOnlyList<QuasarTabItem>)[new("one", "One", Empty), new("two", "Renamed", Empty)]));

        Assert.Equal("Renamed", cut.FindAll("button[role=tab]")[1].TextContent.Trim());
    }

    [Fact]
    public void PanelsRegisteringInOneRenderCauseOneExtraTabRender()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.OpenComponent<QuasarTabPanel>(0);
            builder.AddAttribute(1, nameof(QuasarTabPanel.Title), "T0");
            builder.AddAttribute(2, nameof(QuasarTabPanel.ChildContent), (RenderFragment)(inner => inner.AddContent(0, "body")));
            builder.CloseComponent();
            builder.OpenComponent<QuasarTabPanel>(3);
            builder.AddAttribute(4, nameof(QuasarTabPanel.Title), "T1");
            builder.AddAttribute(5, nameof(QuasarTabPanel.ChildContent), (RenderFragment)(inner => inner.AddContent(0, "body")));
            builder.CloseComponent();
            builder.OpenComponent<QuasarTabPanel>(6);
            builder.AddAttribute(7, nameof(QuasarTabPanel.Title), "T2");
            builder.AddAttribute(8, nameof(QuasarTabPanel.ChildContent), (RenderFragment)(inner => inner.AddContent(0, "body")));
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() => Assert.Equal(2, cut.RenderCount));
    }
}
