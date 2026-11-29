using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Quasar.Client.Ui.Toasts;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarDRFixFTests
{
    private static Dictionary<string, object> Extras(params (string Name, object Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);

    [Fact]
    public void IconDrawsExtraAttributesAndKeepsItsOwn()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarIcon>(p => p
            .Add(x => x.Icon, "star")
            .Add(x => x.Class, "mine")
            .AddUnmatched("data-probe", "x")
            .AddUnmatched("aria-hidden", "false"));

        var icon = cut.Find("span.quasar-icon");
        Assert.Equal("x", icon.GetAttribute("data-probe"));
        Assert.Equal("true", icon.GetAttribute("aria-hidden"));
        Assert.Contains("mine", icon.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void TrustedSvgIconDrawsExtraAttributesAndKeepsItsOwn()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarIcon>(p => p
            .Add(x => x.Icon, "<path d=\"M0 0\"/>")
            .Add(x => x.TrustedMarkup, true)
            .AddUnmatched("data-probe", "x")
            .AddUnmatched("focusable", "true")
            .AddUnmatched("viewBox", "0 0 1 1"));

        var svg = cut.Find("svg.quasar-icon");
        Assert.Equal("x", svg.GetAttribute("data-probe"));
        Assert.Equal("false", svg.GetAttribute("focusable"));
        Assert.Equal("0 0 24 24", svg.GetAttribute("viewBox"));
    }

    [Fact]
    public void CopyablePathDrawsExtraAttributesOnTheWrapperAndKeepsItsClass()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarCopyablePath>(p => p
            .Add(x => x.Value, "/srv/one")
            .Add(x => x.Class, "mine")
            .AddUnmatched("data-probe", "x"));

        var root = cut.Find("span.quasar-copyable-path");
        Assert.Equal("x", root.GetAttribute("data-probe"));
        Assert.Contains("mine", root.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void CopyThatThrowsIsAFailedCopyAndNotACrash()
    {
        using var context = new QuasarBunitContext();
        context.JSInterop.Setup<bool>("quasarUi.copyText", "/srv/one").SetException(new JSException("missing"));
        var toasts = (QuasarToastService)context.Services.GetRequiredService<IQuasarToastService>();
        using var cut = context.Render<QuasarCopyablePath>(p => p.Add(x => x.Value, "/srv/one"));

        cut.Find("button").Click();

        cut.WaitForAssertion(() =>
        {
            var toast = Assert.Single(toasts.Snapshot);
            Assert.Equal(QuasarSeverity.Warning, toast.Severity);
            Assert.Equal(toast.Message, cut.Find("[role=status]").TextContent);
        });
    }

    [Fact]
    public void CopyResultIsAlsoWrittenInsideTheControlForAModalDialog()
    {
        using var context = new QuasarBunitContext();
        context.JSInterop.Setup<bool>("quasarUi.copyText", "/srv/one").SetResult(true);
        using var cut = context.Render<QuasarCopyablePath>(p => p.Add(x => x.Value, "/srv/one"));
        Assert.Equal(string.Empty, cut.Find("[role=status]").TextContent);

        cut.Find("button").Click();

        cut.WaitForAssertion(() => Assert.Equal("Path copied to clipboard.", cut.Find("[role=status]").TextContent));
    }

    [Fact]
    public void PagerDrawsExtraAttributesAndKeepsItsLabel()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTablePager>(p => p
            .Add(x => x.TotalItems, 25)
            .AddUnmatched("data-probe", "x")
            .AddUnmatched("aria-label", "other"));

        var nav = cut.Find("nav");
        Assert.Equal("x", nav.GetAttribute("data-probe"));
        Assert.Equal("Table pagination", nav.GetAttribute("aria-label"));
    }

    [Fact]
    public void OperationLoaderAnnouncesItsMessageWithoutRendererInfo()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarOperationLoader>(p => p
            .Add(x => x.Title, "Working")
            .Add(x => x.Message, "Downloading"));

        Assert.Equal("Downloading", cut.Find("[role=status]").TextContent);
    }

    [Fact]
    public void SkeletonTableAnnouncesItsLabelWithoutRendererInfo()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSkeletonTable>();

        Assert.Equal("Loading", cut.Find("[role=status] .quasar-sr-only").TextContent);
    }

    [Fact]
    public void InlineNoticeShowsItsContentWithoutRendererInfo()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarInlineNotice>(p => p.AddChildContent("Saved"));

        Assert.Contains("Saved", cut.Markup, StringComparison.Ordinal);
    }
}
