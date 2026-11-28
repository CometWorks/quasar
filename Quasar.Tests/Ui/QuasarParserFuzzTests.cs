using System.Text;
using System.Text.RegularExpressions;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Throws random and hostile text at the parsers that turn caller or user text into markup,
/// CSS or files. The seed is fixed, so a failure repeats.
/// </summary>
public sealed partial class QuasarParserFuzzTests
{
    private const int Rounds = 4000;

    private static readonly string[] Nasty =
    [
        "=1+1", "@x", "+x", "-x", "=cmd|' /C calc'!A0",
        "javascript:alert(1)", "  JaVaScRiPt:alert(1)", "java\tscript:alert(1)", "java\nscript:alert(1)", "data:text/html,<script>",
        "vbscript:x", "//evil.example/x", "\\\\evil\\share", "https://ok.example/a", "/relative/path", "./x", "#frag", "mailto:a@b.c",
        "10px", "calc(100% - 4px)", "100vh; background:url(//x)", "1e999px", "-5px", "expression(alert(1))", "url(x)", "10px}body{x:y",
        "#fff", "#12345", "rgb(1,2,3)", "rgba(999,-5,3,2)", "rgb(", "))))", "\0", "‮", new string('(', 5000), new string('9', 5000),
    ];

    [GeneratedRegex("^0$|^[0-9]+(\\.[0-9]+)?(px|%|em|rem|ch|vw|vh|dvw|dvh|svw|svh|lvw|lvh|vmin|vmax)$|^calc\\([0-9a-z%.+\\-*/ ()]{1,60}\\)$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SafeLength { get; }

    private const string Alphabet = "javascript:data;()#%.-+0123456789abcdefABCDEF /\\<>\"'";

    private static string Random(Random random)
    {
        var length = random.Next(0, 40);
        var text = new StringBuilder(length);
        for (var index = 0; index < length; index++)
            text.Append(random.Next(5) == 0 ? (char)random.Next(0x20, 0x2FF) : Alphabet[random.Next(Alphabet.Length)]);
        return text.ToString();
    }

    private static IEnumerable<string> Inputs()
    {
        foreach (var text in Nasty)
            yield return text;

        var random = new Random(20261127);
        for (var round = 0; round < Rounds; round++)
            yield return Random(random);
    }

    [Fact]
    public void CssLengthNeverPassesThroughAnythingButALength()
    {
        foreach (var input in Inputs())
        {
            var result = QuasarCssLength.Sanitize(input);
            Assert.True(result is null || SafeLength.IsMatch(result), $"Passed through: {result}");
            if (result is not null)
            {
                Assert.DoesNotContain("url(", result, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("var(", result, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("/*", result, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void UrlChecksRefuseScriptAndDataSchemes()
    {
        foreach (var input in Inputs())
        {
            var collapsed = new string(input.Where(character => !char.IsWhiteSpace(character) && !char.IsControl(character)).ToArray());
            var dangerous = collapsed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || collapsed.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                || collapsed.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
            if (dangerous)
            {
                Assert.False(QuasarUrlSafety.IsSafeHref(input), $"Href allowed: {input}");
                Assert.False(QuasarUrlSafety.IsSafeImageSource(input), $"Image allowed: {input}");
            }
            else
            {
                _ = QuasarUrlSafety.IsSafeHref(input);
                _ = QuasarUrlSafety.IsSafeImageSource(input);
            }
        }
    }

    [Fact]
    public void ColourParsingNeverThrowsAndAcceptsOnlyWhatItCanWrite()
    {
        foreach (var input in Inputs())
        {
            if (QuasarColor.TryParse(input, out var color))
                Assert.True(QuasarColor.TryParse(color.ToCss(), out var again) && again == color, $"Did not round trip: {input}");
        }
    }

    [Fact]
    public void MaskingIsStableAndNeverLongerThanItsPattern()
    {
        string[] masks = ["(000) 000-0000", "aaa-000", "**** ****", "00/00/0000", "#00", string.Empty];
        foreach (var input in Inputs())
        {
            foreach (var mask in masks)
            {
                var once = QuasarMask.Apply(mask, input);
                if (mask.Length > 0)
                    Assert.True(once.Length <= mask.Length, $"Longer than the mask: {mask} / {input}");
                Assert.Equal(once, QuasarMask.Apply(mask, once));
                _ = QuasarMask.IsComplete(mask, once);
            }
        }
    }

    [Fact]
    public void TableFiltersAndCsvCellsNeverThrow()
    {
        foreach (var input in Inputs())
        {
            _ = QuasarTableFilter.Matches(input, input);
            _ = QuasarTableFilter.Matches(input, ">" + input);
            _ = QuasarTableFilter.Matches(input, "=" + input);
            _ = QuasarCsv.Cell(input);
            Assert.EndsWith(".csv", QuasarCsv.FileName(input), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain('/', QuasarCsv.FileName(input));
        }
    }

    [Fact]
    public void CsvCellsThatLookLikeFormulasAreDefused()
    {
        var formulas = Inputs().Where(text => text.Length > 0 && "=@".Contains(text[0], StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(formulas);
        foreach (var input in formulas)
        {
            var cell = QuasarCsv.Cell(input).TrimStart('"');
            Assert.StartsWith("'", cell, StringComparison.Ordinal);
        }
    }
}
