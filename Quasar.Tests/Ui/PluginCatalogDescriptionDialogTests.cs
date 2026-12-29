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

    [Fact]
    public void RendersTheEmptyDescriptionFallbackAsText()
    {
        using var context = new QuasarBunitContext();

        var dialog = context.Render<PluginCatalogDescriptionDialog>(parameters => parameters
            .Add(p => p.Description, "-"));

        Assert.Equal("-", dialog.Find(".plugin-catalog-description p").TextContent);
    }
}
