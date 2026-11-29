using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Fixes of the stage-1 review (round dr3) for the test helpers themselves: the reader the text pins use.</summary>
public sealed class QuasarS1FixTestsTests
{
    [Fact]
    public void ANameThatOnlyATrailingCommentHoldsIsGone()
    {
        var code = QuasarSourceText.Code("closeDrawer(); // closeOverlays() was here\nopenDrawer();");

        Assert.DoesNotContain("closeOverlays", code, StringComparison.Ordinal);
        Assert.Contains("closeDrawer(); openDrawer();", code, StringComparison.Ordinal);
    }

    [Fact]
    public void ABlockCommentMarkerInsideAStringDoesNotHideTheCodeAfterIt()
    {
        var code = QuasarSourceText.Code("const open = \"/*\"; const name = 'closeOverlays()'; const close = \"*/\";");

        Assert.Contains("const name = 'closeOverlays()';", code, StringComparison.Ordinal);
    }

    [Fact]
    public void ALineCommentMarkerInsideAStringOrAnAddressStaysCode()
    {
        var code = QuasarSourceText.Code("const a = 'http://example.test/x'; // gone\nbackground: url(http://example.test/y);");

        Assert.Contains("'http://example.test/x'", code, StringComparison.Ordinal);
        Assert.Contains("url(http://example.test/y)", code, StringComparison.Ordinal);
        Assert.DoesNotContain("gone", code, StringComparison.Ordinal);
    }

    [Fact]
    public void AQuoteInsideAPatternOrACommentDoesNotStartAString()
    {
        var code = QuasarSourceText.Code("const quote = /['\"]/; // it's a quote\nconst kept = 1; /* don't */ const also = 2;");

        Assert.Contains("const quote = /['\"]/;", code, StringComparison.Ordinal);
        Assert.Contains("const kept = 1; const also = 2;", code, StringComparison.Ordinal);
        Assert.DoesNotContain("it's", code, StringComparison.Ordinal);
    }

    [Fact]
    public void ATemplateLiteralHoleIsCodeAndItsTextIsKept()
    {
        var code = QuasarSourceText.Code("const t = `a // b ${x /* gone */ + `n`} c`; // gone too\nconst after = 1;");

        Assert.Contains("`a // b ${x + `n`} c`", code, StringComparison.Ordinal);
        Assert.Contains("const after = 1;", code, StringComparison.Ordinal);
        Assert.DoesNotContain("gone", code, StringComparison.Ordinal);
    }

    [Fact]
    public void ADivisionIsNotTakenForAPatternAndAStrayQuoteEndsAtTheLineBreak()
    {
        var code = QuasarSourceText.Code("const half = total / 2; const third = total / 3; // c\nconst broken = 'unclosed\nconst kept = 1;");

        Assert.Contains("const half = total / 2; const third = total / 3;", code, StringComparison.Ordinal);
        Assert.Contains("const kept = 1;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStrippedTextKeepsItsLinesAndDropsXmlComments()
    {
        var text = QuasarSourceText.Stripped("<A>1</A><!-- gone -->\r\n// whole line\r\n.rule { color: red; } /* tail */\r\n");

        Assert.Equal("<A>1</A>\n\n.rule { color: red; } \n", text);
    }
}
