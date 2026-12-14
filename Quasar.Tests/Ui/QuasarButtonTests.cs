using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarButtonTests
{
    [Fact]
    public void RendersToneVariantAndSizeClasses()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Tone, QuasarTone.Primary)
            .Add(p => p.Variant, QuasarVariant.Filled)
            .Add(p => p.Size, QuasarSize.Large));

        var button = cut.Find("button");
        Assert.Contains("quasar-tone-primary", button.ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-variant-filled", button.ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-size-large", button.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void SafeHrefRendersAnAnchorWithoutAButtonRole()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "/servers"));

        var link = cut.Find("a");
        Assert.Equal("/servers", link.GetAttribute("href"));
        Assert.Null(link.GetAttribute("role"));
        Assert.Null(link.GetAttribute("aria-disabled"));
    }

    [Fact]
    public void AnEnabledLinkDropsACallerAriaDisabled()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .AddUnmatched("aria-disabled", "true"));

        Assert.Null(cut.Find("a").GetAttribute("aria-disabled"));
    }

    [Fact]
    public void AnEnabledButtonDropsACallerAriaDisabled()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .AddUnmatched("aria-disabled", "true"));

        Assert.Null(cut.Find("button").GetAttribute("aria-disabled"));
    }

    [Fact]
    public void UnsafeHrefRendersADisabledLinkWithoutHrefOrHandler()
    {
        var clicks = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "javascript:alert(1)")
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => clicks++))
            .Add(p => p.ChildContent, "Open"));

        var link = cut.Find("a");
        Assert.Null(link.GetAttribute("href"));
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
        Assert.Equal("link", link.GetAttribute("role"));
        Assert.Contains("Open", link.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onclick", cut.Markup, StringComparison.Ordinal);
        Assert.Equal(0, clicks);
    }

    [Fact]
    public void DisabledLinkHasNoHrefAndRaisesNothing()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .Add(p => p.Disabled, true)
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));

        var link = cut.Find("a");
        Assert.Null(link.GetAttribute("href"));
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
        Assert.DoesNotContain("blazor:onclick", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadingShowsASpinnerAndMakesTheButtonAriaDisabledWithoutTakingItsFocus()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Loading, true));

        var button = cut.Find("button");
        Assert.False(button.HasAttribute("disabled"));
        Assert.Equal("true", button.GetAttribute("aria-disabled"));
        Assert.Equal("true", button.GetAttribute("aria-busy"));
        Assert.NotNull(cut.Find(".quasar-button-spinner"));
    }

    [Fact]
    public void LoadingLinkIsNotFollowable()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .Add(p => p.Loading, true));

        var link = cut.Find("a");
        Assert.Null(link.GetAttribute("href"));
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
        Assert.Equal("true", link.GetAttribute("aria-busy"));
        Assert.Equal("link", link.GetAttribute("role"));
        Assert.NotNull(cut.Find(".quasar-button-spinner"));
    }

    [Fact]
    public void ALoadingSubmitButtonRendersThePreventedDefaultWithoutAClickHandler()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Type, QuasarButtonType.Submit)
            .Add(p => p.Loading, true));

        var button = cut.Find("button");
        Assert.Equal("submit", button.GetAttribute("type"));
        Assert.Null(button.GetAttribute("blazor:onclick"));
        Assert.Equal(string.Empty, button.GetAttribute("blazor:onclick:preventDefault"));
        Assert.Equal(string.Empty, button.GetAttribute("blazor:onclick:stopPropagation"));
    }

    [Fact]
    public void ClickRaisesOnClick()
    {
        var clicks = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => clicks++)));

        cut.Find("button").Click();

        Assert.Equal(1, clicks);
    }

    [Fact]
    public void SubmitTypeIsRendered()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Type, QuasarButtonType.Submit));

        Assert.Equal("submit", cut.Find("button").GetAttribute("type"));
    }

    [Theory]
    [InlineData("onmouseover")]
    [InlineData("formaction")]
    [InlineData("formmethod")]
    [InlineData("formtarget")]
    [InlineData("formenctype")]
    [InlineData("formnovalidate")]
    [InlineData("form")]
    [InlineData("srcdoc")]
    [InlineData("xlink:href")]
    [InlineData("__internal_onclick")]
    public void DangerousAttributeNamesAreNotDrawn(string name)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .AddUnmatched(name, "alert(1)")
            .AddUnmatched("data-ok", "1"));

        var button = cut.Find("button");
        Assert.False(button.HasAttribute(name));
        Assert.Equal("1", button.GetAttribute("data-ok"));
    }

    [Fact]
    public void DangerousAttributeNamesAreNotDrawnOnLinks()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .AddUnmatched("onmouseover", "alert(1)")
            .AddUnmatched("data-ok", "1"));

        var link = cut.Find("a");
        Assert.False(link.HasAttribute("onmouseover"));
        Assert.Equal("1", link.GetAttribute("data-ok"));
    }

    [Fact]
    public void ABusyLinkKeepsThePressFromAContainer()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .Add(p => p.Loading, true));

        var link = cut.Find("a");
        Assert.Equal("true", link.GetAttribute("aria-busy"));
        Assert.Equal(string.Empty, link.GetAttribute("blazor:onclick:preventDefault"));
        Assert.Equal(string.Empty, link.GetAttribute("blazor:onclick:stopPropagation"));
    }

    [Fact]
    public void RefusedHrefWarningsAreDeduplicatedPerConnection()
    {
        using var context = new BunitContext();
        using var capture = new QuasarLogCapture();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);

        using var first = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "javascript:alert(1)"));
        using var second = context.Render<QuasarButton>(parameters => parameters
            .Add(p => p.Href, "javascript:alert(2)"));

        var warnings = 0;
        foreach (var entry in capture.Entries)
        {
            if (entry.Message.Contains("Href is not an address", StringComparison.Ordinal))
                warnings++;
        }

        Assert.Equal(1, warnings);
    }
}
