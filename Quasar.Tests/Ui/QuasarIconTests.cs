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
    public void RawSvgMarkupRequiresExplicitTrust()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIcon>(parameters => parameters
            .Add(p => p.Icon, RawSvgPath));

        Assert.DoesNotContain("<svg", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("&lt;path", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void TrustedRawSvgMarkupRenders()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIcon>(parameters => parameters
            .Add(p => p.Icon, RawSvgPath)
            .Add(p => p.TrustedMarkup, true));

        Assert.Contains("<svg", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("<path", cut.Markup, StringComparison.Ordinal);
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

    // Raw SVG content that is not one of the QuasarIcons constants.
    private const string RawSvgPath = "<path d=\"M0 0h24v24H0z\" fill=\"none\"/><path d=\"M12 2a10 10 0 1 0 0 20\"/>";
}
