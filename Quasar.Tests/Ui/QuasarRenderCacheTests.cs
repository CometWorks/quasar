using System.Globalization;
using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The tab bar and the stepper build what they draw for each tab or step when the list or what it shows changes, not
/// on every render. A handler made once keeps its event handler id when the parent draws again; a handler made on
/// every render would get a new id each time.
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
    public void AStepKeepsItsClickHandlerWhenThePageDrawsAgainWithTheSameSteps()
    {
        IReadOnlyList<QuasarStepItem> steps = [new("One"), new("Two"), new("Three")];
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarStepper>(parameters => parameters
            .Add(p => p.Items, steps)
            .Add(p => p.NonLinear, true)
            .Add(p => p.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => { })));
        var before = HandlerId(cut.FindAll("button.quasar-step-button")[0]);

        cut.Render(parameters => parameters.Add(p => p.Items, steps));

        Assert.Equal(before, HandlerId(cut.FindAll("button.quasar-step-button")[0]));
        Assert.Equal("2", cut.FindAll(".quasar-step-marker")[1].TextContent.Trim());
        Assert.Equal(3.ToString(CultureInfo.CurrentCulture), cut.FindAll(".quasar-step-marker")[2].TextContent.Trim());
    }
}
