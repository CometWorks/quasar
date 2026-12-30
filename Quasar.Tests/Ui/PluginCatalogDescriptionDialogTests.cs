using Bunit;
using Quasar.Components.Pages;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class PluginCatalogDescriptionDialogTests
{
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void RendersParagraphsAndBulletsAsPlainText(string newline)
    {
        using var context = new QuasarBunitContext();
        var description = string.Join(newline,
            "  A hard-wrapped",
            "  description.",
            "  ",
            "  Another paragraph.",
            "  - First item with",
            "    a continuation.",
            "  - <b>HTML</b> and **Markdown**",
            "",
            "  -standalone text");

        var dialog = context.Render<PluginCatalogDescriptionDialog>(parameters => parameters
            .Add(p => p.Description, description));

        var blocks = dialog.Find(".plugin-catalog-description").Children;
        Assert.Equal(new[] { "P", "P", "UL", "P" }, blocks.Select(block => block.TagName));
        Assert.Equal("A hard-wrapped description.", blocks[0].TextContent);
        Assert.Equal("Another paragraph.", blocks[1].TextContent);
        Assert.Equal("-standalone text", blocks[3].TextContent);
        Assert.Collection(dialog.FindAll(".plugin-catalog-description li"),
            item => Assert.Equal("First item with a continuation.", item.TextContent),
            item => Assert.Equal("<b>HTML</b> and **Markdown**", item.TextContent));
    }

    [Theory]
    [InlineData("See https://example.com/docs.", "https://example.com/docs")]
    [InlineData("- Wiki (http://example.com/a_(b)), more", "http://example.com/a_(b)")]
    [InlineData("[Guide](https://example.com/?a=1&b=2#top)", "https://example.com/?a=1&b=2#top")]
    [InlineData("<a href=\"https://example.com/x\">x</a>", "https://example.com/x")]
    [InlineData("https://example.com/1, https://example.com/2", "https://example.com/1", "https://example.com/2")]
    [InlineData("javascript:alert(1) ftp://example.com www.example.com https:// <b>x</b>")]
    public void LinksOnlyHttpUrls(string description, params string[] urls)
    {
        using var context = new QuasarBunitContext();

        var dialog = context.Render<PluginCatalogDescriptionDialog>(parameters => parameters
            .Add(p => p.Description, description));

        var links = dialog.FindAll(".plugin-catalog-description a");
        Assert.Equal(urls, links.Select(link => link.GetAttribute("href")));
        Assert.Equal(urls, links.Select(link => link.TextContent));
        Assert.All(links, link =>
        {
            Assert.Equal("_blank", link.GetAttribute("target"));
            Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        });
        Assert.Empty(dialog.FindAll(".plugin-catalog-description b"));
        Assert.Equal(description.StartsWith("- ") ? description[2..] : description,
            dialog.Find(".plugin-catalog-description p, .plugin-catalog-description li").TextContent);
    }

    [Fact]
    public void RendersTheEmptyDescriptionFallbackAsText()
    {
        using var context = new QuasarBunitContext();

        var dialog = context.Render<PluginCatalogDescriptionDialog>(parameters => parameters
            .Add(p => p.Description, "-"));

        Assert.Equal("-", dialog.Find(".plugin-catalog-description p").TextContent);
    }
}
