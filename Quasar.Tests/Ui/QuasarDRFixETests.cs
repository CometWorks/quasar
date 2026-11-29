using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Tests of the shared readers the text-pin tests use after the deep review: a pin that sits only in a comment must not count,
/// and a reformat must not break one.
/// </summary>
public sealed class QuasarDRFixETests
{
    [Fact]
    public void ACodeReadDropsBlockAndWholeLineCommentsAndCollapsesWhiteSpace()
    {
        var text = "/* fitGroupedTable(table); */\n// fitGroupedTable(table);\nconst a =\n    1;   // kept: not a whole-line comment\n";

        var code = QuasarSourceText.Code(text);

        Assert.DoesNotContain("fitGroupedTable", code, StringComparison.Ordinal);
        Assert.Contains("const a = 1;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void AStrippedReadKeepsItsLinesButDropsBlockAndXmlComments()
    {
        var text = "a {\r\n  color: red;\r\n}\r\n/* b { color: blue; } */\r\n<!-- <IsPackable>true</IsPackable> -->\r\n<IsPackable>false</IsPackable>";

        var stripped = QuasarSourceText.Stripped(text);

        Assert.Equal(["a {", "  color: red;", "}", string.Empty, string.Empty, "<IsPackable>false</IsPackable>"], stripped.Split('\n'));
    }

    [Fact]
    public async Task TheRepositoryReadersFindTheStylesheetWithoutItsComments()
    {
        var code = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");
        var stripped = await QuasarSourceText.ReadStrippedAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains(".quasar-grid {", code, StringComparison.Ordinal);
        Assert.DoesNotContain("/*", code, StringComparison.Ordinal);
        Assert.Contains('\n', stripped);
    }
}
