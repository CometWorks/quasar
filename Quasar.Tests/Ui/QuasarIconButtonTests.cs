using Bunit;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarIconButtonTests
{
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("//evil.example/path")]
    [InlineData("/\\evil.example/path")]
    [InlineData("java\nscript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("  javascript:alert(1)")]
    [InlineData("\tjavascript:alert(1)")]
    [InlineData("file:///c:/windows/win.ini")]
    [InlineData("blob:https://example.test/id")]
    [InlineData("ftp://example.test/file")]
    [InlineData("about:blank")]
    public void UnsafeHrefIsNotRendered(string href)
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .Add(p => p.Href, href));

        // As QuasarButton: a link that cannot be followed, with no address and no handler.
        var link = cut.Find("a");
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
        Assert.Equal("Open", link.GetAttribute("aria-label"));
        Assert.DoesNotContain("<button", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("href", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onclick", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEnabledLinkDropsACallerAriaDisabled()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .Add(p => p.Href, "/servers")
            .AddUnmatched("aria-disabled", "true"));

        Assert.Null(cut.Find("a").GetAttribute("aria-disabled"));
    }

    [Fact]
    public void AnEnabledButtonDropsACallerAriaDisabled()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .AddUnmatched("aria-disabled", "true"));

        Assert.Null(cut.Find("button").GetAttribute("aria-disabled"));
    }

    [Fact]
    public void ADisabledLinkCannotBeFollowed()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .Add(p => p.Href, "/servers")
            .Add(p => p.Disabled, true));

        var link = cut.Find("a");
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
        Assert.False(link.HasAttribute("href"));
    }

    [Theory]
    [InlineData("/servers")]
    [InlineData("servers/alpha")]
    [InlineData("https://example.com/docs")]
    [InlineData("http://example.com/")]
    [InlineData("mailto:admin@example.com")]
    [InlineData("tel:+123456789")]
    public void SafeHrefIsRendered(string href)
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .Add(p => p.Href, href));

        Assert.Contains("<a", cut.Markup, StringComparison.Ordinal);
        Assert.Contains($"href=\"{href}\"", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("<button", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void TargetParameterOpensANewWindowWithoutOpener()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .Add(p => p.Href, "https://example.test/")
            .Add(p => p.Target, "_blank"));

        var link = cut.Find("a");
        Assert.Equal("_blank", link.GetAttribute("target"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
    }

    [Fact]
    public void DangerousAttributeNamesAreNotDrawn()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .AddUnmatched("onmouseover", "alert(1)")
            .AddUnmatched("data-ok", "1"));

        var button = cut.Find("button");
        Assert.False(button.HasAttribute("onmouseover"));
        Assert.Equal("1", button.GetAttribute("data-ok"));
    }

    [Fact]
    public void DangerousAttributeNamesAreNotDrawnOnLinks()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .Add(p => p.Href, "/servers")
            .AddUnmatched("onmouseover", "alert(1)")
            .AddUnmatched("formaction", "https://example.test/")
            .AddUnmatched("data-ok", "1"));

        var link = cut.Find("a");
        Assert.False(link.HasAttribute("onmouseover"));
        Assert.False(link.HasAttribute("formaction"));
        Assert.Equal("1", link.GetAttribute("data-ok"));
    }

    [Fact]
    public void ADisabledLinkKeepsItsOwnRoleAndState()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open")
            .Add(p => p.Icon, QuasarIcons.OpenInNew)
            .Add(p => p.Href, "javascript:alert(1)")
            .AddUnmatched("ROLE", "button")
            .AddUnmatched("ARIA-DISABLED", "false"));

        var link = cut.Find("a");
        Assert.Equal("link", link.GetAttribute("role"));
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
    }

    [Fact]
    public void PopoverTargetExtrasOpenAPopover()
    {
        using var context = new QuasarBunitContext();
        using var cut = context.Render<QuasarIconButton>(parameters => parameters
            .Add(p => p.Label, "Open menu")
            .Add(p => p.Icon, QuasarIcons.MoreVert)
            .AddUnmatched("popovertarget", "server-menu")
            .AddUnmatched("popovertargetaction", "toggle"));

        var button = cut.Find("button");
        Assert.Equal("server-menu", button.GetAttribute("popovertarget"));
        Assert.Equal("toggle", button.GetAttribute("popovertargetaction"));
    }
}
