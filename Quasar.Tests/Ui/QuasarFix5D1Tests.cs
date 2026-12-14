using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// A click on a disclosure summary is handled by the page script, which cancels the browser's toggle and raises
// quasardisclosuretoggle; the component only follows that event. These tests cover the component side; the script's own
// click rules are pinned as text here and run in a browser, where tests/Quasar.Wasm.PluginChecks/browser.test.mjs opens a
// disclosure by clicking its summary.
/// <summary>
/// The disclosure opens and closes only on the toggle request its script sends, not on a click event, and an accordion
/// member that opens closes the other.
/// </summary>
public sealed class QuasarFix5D1Tests
{
    [Fact]
    public async Task AClickEventOnTheSummaryDoesNotToggleTheComponent()
    {
        var changes = new List<bool>();
        await using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarDisclosure>(p => p
            .Add(x => x.Summary, "More")
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, changes.Add)));

        await Assert.ThrowsAsync<MissingEventHandlerException>(() => cut.Find("summary").ClickAsync());

        Assert.Empty(changes);
        Assert.False(cut.Find("details").HasAttribute("open"));
    }

    [Fact]
    public void EachToggleRequestFromTheScriptChangesTheStateOnceAndRaisesOpenChanged()
    {
        var changes = new List<bool>();
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarDisclosure>(p => p
            .Add(x => x.Summary, "More")
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, changes.Add)));

        cut.Find("summary").TriggerEvent("onquasardisclosuretoggle", EventArgs.Empty);
        Assert.Equal([true], changes);
        Assert.True(cut.Find("details").HasAttribute("open"));
        Assert.Equal("true", cut.Find("details").GetAttribute("data-quasar-open"));

        cut.Find("summary").TriggerEvent("onquasardisclosuretoggle", EventArgs.Empty);
        Assert.Equal([true, false], changes);
        Assert.False(cut.Find("details").HasAttribute("open"));
    }

    [Fact]
    public void AToggleRequestOnAnAccordionMemberClosesTheOtherAndBothReportTheirChange()
    {
        var first = new List<bool>();
        var second = new List<bool>();
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarAccordion>(p => p.AddChildContent(builder =>
        {
            builder.OpenComponent<QuasarDisclosure>(0);
            builder.AddComponentParameter(1, nameof(QuasarDisclosure.Summary), "One");
            builder.AddComponentParameter(2, nameof(QuasarDisclosure.OpenChanged), EventCallback.Factory.Create<bool>(this, first.Add));
            builder.CloseComponent();
            builder.OpenComponent<QuasarDisclosure>(3);
            builder.AddComponentParameter(4, nameof(QuasarDisclosure.Summary), "Two");
            builder.AddComponentParameter(5, nameof(QuasarDisclosure.OpenChanged), EventCallback.Factory.Create<bool>(this, second.Add));
            builder.CloseComponent();
        }));

        cut.FindAll("summary")[0].TriggerEvent("onquasardisclosuretoggle", EventArgs.Empty);
        cut.FindAll("summary")[1].TriggerEvent("onquasardisclosuretoggle", EventArgs.Empty);

        Assert.Equal([true, false], first);
        Assert.Equal([true], second);
        var details = cut.FindAll("details");
        Assert.False(details[0].HasAttribute("open"));
        Assert.True(details[1].HasAttribute("open"));
    }
}
