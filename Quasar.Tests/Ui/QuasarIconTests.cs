using Bunit;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarIconTests
{
    [Fact]
    public void UntrustedSvgIsEncoded()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIcon>(parameters => parameters
            .Add(p => p.Icon, "</svg><img src=x onerror=alert(1)>"));

        Assert.DoesNotContain("<img", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("&lt;/svg&gt;", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltInIconRendersMarkup()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIcon>(parameters => parameters
            .Add(p => p.Icon, QuasarIcons.Close));

        Assert.Contains("<svg", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("<path", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void UnlistedIconPathRequiresExplicitTrust()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIcon>(parameters => parameters
            .Add(p => p.Icon, "<path d=\"M0 0h24v24H0z\"/>"));

        Assert.DoesNotContain("<svg", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("&lt;path", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void TrustedIconPathRendersMarkup()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIcon>(parameters => parameters
            .Add(p => p.Icon, "<path d=\"M0 0h24v24H0z\"/>")
            .Add(p => p.TrustedMarkup, true));

        Assert.Contains("<svg", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("<path", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void DangerousAttributeNamesAreNotDrawn()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIcon>(parameters => parameters
            .Add(p => p.Icon, QuasarIcons.Close)
            .AddUnmatched("onmouseover", "alert(1)")
            .AddUnmatched("data-ok", "1"));

        var icon = cut.Find(".quasar-icon");
        Assert.False(icon.HasAttribute("onmouseover"));
        Assert.Equal("1", icon.GetAttribute("data-ok"));
    }

    [Fact]
    public void CustomSvgRequiresExplicitTrust()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIcon>(parameters => parameters
            .Add(p => p.Icon, "<path d=\"M0 0h24v24H0z\"/>")
            .Add(p => p.TrustedMarkup, true));

        Assert.Contains("<svg", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("<path", cut.Markup, StringComparison.Ordinal);
    }
}
