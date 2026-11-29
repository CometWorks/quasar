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
        "\"=1+1", "\"@SUM(A1)", "\"\"=cmd",
    ];

    // Sizes that the length pattern lets through and only the sanitizer's further rules refuse: a comment opener or closer,
    // a function other than calc(), and unbalanced brackets. Each would break out of the inline style if it got through.
    private static readonly string[] PastThePattern =
    [
        "calc(/*)", "calc(1px*/2)", "calc(var(--x))", "calc(url(x))", "calc(attr(x))", "calc((1px)", "calc(1px))", "calc(1px)/*)",
        "calc(1px + url(x))", "calc(1px + expression(x))", "calc(/**/)", "calc(1px /* x */ + 2px)", "calc(100% - var(--x))",
    ];

    [GeneratedRegex("^0$|^([0-9]+(\\.[0-9]+)?|\\.[0-9]+)(px|%|em|rem|ch|vw|vh|dvw|dvh|svw|svh|lvw|lvh|vmin|vmax)$|^calc\\([0-9a-z%.+\\-*/ ()]{1,60}\\)$", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SafeLength { get; }

    private const string Alphabet = "javascript:data;()#%.-+=@0123456789abcdefABCDEF /\\<>\"'";

    private static string Random(Random random)
    {
        var length = random.Next(0, 40);
        var text = new StringBuilder(length);
        for (var index = 0; index < length; index++)
            text.Append(random.Next(5) == 0 ? (char)random.Next(0x20, 0x2FF) : Alphabet[random.Next(Alphabet.Length)]);
        return text.ToString();
    }

    // Pieces the random single characters almost never put together: a number with a unit, calc(, a scheme, a separator, a
    // control character. Joined at random they reach the accepted lengths, the allowed addresses and the dangerous schemes.
    private static readonly string[] Tokens =
    [
        "0", "5", "12", "1.5", ".5", "100", "px", "%", "em", "rem", "ch", "vw", "vh", "dvh", "vmin", " ", " + ", " - ", " * ", "/", "(", ")",
        "calc(", "calc(100% - ", "url(", "var(--x", "/*", "*/", "javascript:", "JaVa\tScRiPt:", "vbscript:", "data:text/html,", "data:",
        "http://", "https://", "//", "\\", "mailto:", "tel:", "ftp:", "file:", "blob:", "about:", "a", "x.test", "?", "#", "&", "=", "@", "\t", "\n", "\0",
    ];

    private static string FromTokens(Random random)
    {
        var count = random.Next(1, 7);
        var text = new StringBuilder();
        for (var index = 0; index < count; index++)
            text.Append(Tokens[random.Next(Tokens.Length)]);
        return text.ToString();
    }

    private static IEnumerable<string> Inputs()
    {
        foreach (var text in Nasty)
            yield return text;

        foreach (var text in PastThePattern)
            yield return text;

        var random = new Random(20261127);
        for (var round = 0; round < Rounds; round++)
            yield return Random(random);

        var tokens = new Random(20261129);
        for (var round = 0; round < Rounds; round++)
            yield return FromTokens(tokens);
    }

    [Fact]
    public void TheRandomRoundsReachAcceptedLengthsAndAllowedAddressesAndDangerousSchemes()
    {
        // The positive control of the fuzz tests below: their random input does get past the length pattern, does produce
        // addresses the product allows, and does start with the schemes it refuses. Without this a generator that never gets
        // there would let every oracle pass for nothing.
        var tokens = new Random(20261129);
        int lengths = 0, allowed = 0, dangerous = 0;
        for (var round = 0; round < Rounds; round++)
        {
            var input = FromTokens(tokens);
            if (QuasarCssLength.Sanitize(input) is not null)
                lengths++;
            if (QuasarUrlSafety.IsSafeHref(input))
                allowed++;
            var collapsed = new string(input.Where(character => !char.IsWhiteSpace(character) && !char.IsControl(character)).ToArray());
            if (collapsed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || collapsed.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
                || collapsed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                dangerous++;
        }

        Assert.True(lengths > 20, $"Only {lengths} accepted lengths");
        Assert.True(allowed > 20, $"Only {allowed} allowed addresses");
        Assert.True(dangerous > 20, $"Only {dangerous} dangerous schemes");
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
                Assert.DoesNotContain("*/", result, StringComparison.Ordinal);
                Assert.True(OnlyCalc(result), $"A function other than calc() passed through: {result}");
                Assert.True(Balanced(result), $"Unbalanced brackets passed through: {result}");
            }
        }
    }

    [Fact]
    public void CssLengthRefusesWhatOnlyItsFurtherRulesCatch()
    {
        foreach (var input in PastThePattern)
        {
            // The input gets past the length pattern, so only the further rules can refuse it.
            Assert.Matches(SafeLength, input);
            Assert.Null(QuasarCssLength.Sanitize(input));
        }
    }

    [GeneratedRegex("[a-z]+\\(", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FunctionCall { get; }

    private static bool OnlyCalc(string length) =>
        FunctionCall.Matches(length).All(call => call.Value.Equals("calc(", StringComparison.OrdinalIgnoreCase));

    private static bool Balanced(string length)
    {
        var depth = 0;
        foreach (var character in length)
        {
            if (character == '(')
                depth++;
            else if (character == ')' && --depth < 0)
                return false;
        }

        return depth == 0;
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
            // An address that leaves this site without naming a scheme: protocol-relative (//host), a backslash (browsers
            // read it as a slash), or a control character (browsers drop tabs and line breaks, so a tab between two slashes
            // makes //host).
            var trimmed = input.Trim();
            var offSite = trimmed.StartsWith("//", StringComparison.Ordinal)
                || trimmed.Contains('\\', StringComparison.Ordinal)
                || trimmed.Any(character => character < ' ');
            if (dangerous || offSite)
            {
                Assert.False(QuasarUrlSafety.IsSafeHref(input), $"Href allowed: {input}");
                Assert.False(QuasarUrlSafety.IsSafeImageSource(input), $"Image allowed: {input}");
            }
            else
            {
                _ = QuasarUrlSafety.IsSafeImageSource(input);
            }

            // The product is an allow-list, so the oracle is too: an address with a scheme is allowed only for the schemes
            // Quasar uses, whatever else the text holds (the three schemes named above are only the likeliest attacks).
            if (QuasarUrlSafety.IsSafeHref(input))
                Assert.True(HasAllowedSchemeOrNone(trimmed), $"Href allowed with another scheme: {input}");
        }

        // Schemes the allow-list does not name are refused too, whatever they look like; the ones it names pass in any case.
        foreach (var other in new[] { "file:///c:/x", "blob:https://example.test/id", "ftp://example.test/x", "about:blank", "ws://example.test", "sms:123" })
            Assert.False(QuasarUrlSafety.IsSafeHref(other), $"Href allowed: {other}");
        foreach (var named in new[] { "TEL:+1", "Mailto:a@b.c", "HTTP://example.test" })
            Assert.True(QuasarUrlSafety.IsSafeHref(named), $"Href refused: {named}");

        // The addresses Quasar uses still pass, so the refusals above are not a check that refuses everything.
        foreach (var safe in new[] { "https://ok.example/a", "/relative/path", "./x", "#frag", "mailto:a@b.c" })
            Assert.True(QuasarUrlSafety.IsSafeHref(safe), $"Href refused: {safe}");
        Assert.True(QuasarUrlSafety.IsSafeImageSource("https://ok.example/a"));
        Assert.True(QuasarUrlSafety.IsSafeImageSource("/relative/path"));
        Assert.False(QuasarUrlSafety.IsSafeImageSource("mailto:a@b.c"));
    }

    private static bool HasAllowedSchemeOrNone(string trimmed)
    {
        if (trimmed.Length == 0 || trimmed[0] is '/' or '#' or '?')
            return true;

        var end = trimmed.IndexOfAny(['/', '?', '#']);
        var head = end < 0 ? trimmed : trimmed[..end];
        var colon = head.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 || head[..colon].ToUpperInvariant() is "HTTP" or "HTTPS" or "MAILTO" or "TEL";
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
        // Every input with each formula start in front of it, also behind quotes, which a spreadsheet that splits at a
        // semicolon reads past, and after a tab or a carriage return; plus the inputs that already start that way.
        string[] starts = ["=", "@", "\t", "\r", "\"=", "\"@"];
        var formulas = Inputs()
            .SelectMany(text => starts.Select(start => start + text))
            .Concat(Inputs().Where(text => text.Length > 0 && "=@".Contains(text[0], StringComparison.Ordinal)))
            .ToList();
        foreach (var input in formulas)
        {
            var cell = QuasarCsv.Cell(input).TrimStart('"');
            Assert.StartsWith("'", cell, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CsvCellsThatStartWithAPlusOrAMinusAreDefusedUnlessTheWholeTextIsANumber()
    {
        foreach (var input in Inputs().SelectMany(text => new[] { "+" + text, "-" + text }))
        {
            var cell = QuasarCsv.Cell(input).TrimStart('"');
            if (cell.StartsWith('\''))
                continue;

            // Not defused: the whole text has to be a number (a trailing quote or percent sign aside), as the rule says.
            var number = input.TrimEnd('"');
            number = number.EndsWith('%') ? number[..^1] : number;
            var style = System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands;
            Assert.True(
                decimal.TryParse(number, style, System.Globalization.CultureInfo.InvariantCulture, out _)
                || decimal.TryParse(number, style, System.Globalization.CultureInfo.CurrentCulture, out _),
                $"Not defused and not a number: {input}");
        }
    }

    [Theory]
    [InlineData("-5", "-5")]
    [InlineData("+1.5", "+1.5")]
    [InlineData("-5%", "-5%")]
    [InlineData("-x", "'-x")]
    [InlineData("+SUM(A1)", "'+SUM(A1)")]
    [InlineData("-1+1", "'-1+1")]
    public void APlusOrMinusCellIsLeftAloneOnlyWhenItIsAWholeNumber(string value, string expected)
    {
        Assert.Equal(expected, QuasarCsv.Cell(value));
        Assert.Equal(expected, QuasarCsv.TsvCell(value));
    }

    [Fact]
    public void ClipboardCellsThatLookLikeFormulasAreDefused()
    {
        string[] starts = ["=", "@", "\"=", "\"@"];
        foreach (var input in Inputs().SelectMany(text => starts.Select(start => start + text)))
        {
            var cell = QuasarCsv.TsvCell(input).TrimStart('"');
            Assert.StartsWith("'", cell, StringComparison.Ordinal);
        }
    }

    // A table of lengths written down without the product's pattern, so loosening the pattern and its copy above together is
    // still noticed.
    [Theory]
    [InlineData("0", "0")]
    [InlineData("10px", "10px")]
    [InlineData(" 50% ", "50%")]
    [InlineData("1.5rem", "1.5rem")]
    [InlineData(".5rem", ".5rem")]
    [InlineData("calc(100% - 4px)", "calc(100% - 4px)")]
    [InlineData("10", null)]
    [InlineData("px", null)]
    [InlineData("1e3px", null)]
    [InlineData("10 px", null)]
    [InlineData("-5px", null)]
    [InlineData("10px;color:red", null)]
    [InlineData("url(x)", null)]
    [InlineData("var(--x)", null)]
    [InlineData("", null)]
    public void ALengthIsAcceptedOnlyWhenItIsAPlainCssLength(string value, string? expected)
    {
        Assert.Equal(expected, QuasarCssLength.Sanitize(value));
    }
}
