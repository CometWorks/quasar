using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Reads the real <c>quasar-ui.css</c>. A stray character outside a comment makes a browser drop the rule that follows it,
/// and nothing else notices: no component test renders the stylesheet. The tests that pin a selector or a rule prove the text
/// is present, not that the rule wins in a browser; only a browser run proves that, not these tests.
/// </summary>
public sealed partial class QuasarStylesheetTests
{
    [GeneratedRegex("\"[^\"\\n]*\"|'[^'\\n]*'", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex StringLiteral { get; }

    // The stylesheet without its comments and with its lines kept, for the checks that read it line by line.
    private static Task<string> WithoutCommentsAsync() => QuasarSourceText.ReadStrippedAsync("Quasar", "wwwroot", "quasar-ui.css");

    // The stylesheet without its comments and with white space collapsed, so a pin does not break on a reformat.
    private static Task<string> CodeAsync() => QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

    [Fact]
    public async Task BracesBalanceOutsideCommentsAndStrings()
    {
        var css = StringLiteral.Replace(await WithoutCommentsAsync(), "\"\"");

        var depth = 0;
        var line = 1;
        foreach (var character in css)
        {
            if (character == '\n')
                line++;
            else if (character == '{')
                depth++;
            else if (character == '}')
                depth--;

            Assert.True(depth >= 0, $"A closing brace has no opening brace (line {line.ToString(CultureInfo.InvariantCulture)} after comments are removed).");
        }

        Assert.Equal(0, depth);
    }

    [Fact]
    public async Task NoLineOutsideACommentStartsWithAQuote()
    {
        var offenders = (await WithoutCommentsAsync()).Split('\n')
            .Select((text, index) => (text: text.TrimStart(), line: index + 1))
            .Where(entry => entry.text.StartsWith('"') || entry.text.StartsWith('\''))
            .Select(entry => entry.line.ToString(CultureInfo.InvariantCulture) + ": " + entry.text)
            .ToArray();

        Assert.Empty(offenders);
    }

    [GeneratedRegex(@"(?:^|[{};])\s*(?<selector>[^{};]+?)\s*\{", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 5000)]
    private static partial Regex RulePrelude { get; }

    [Fact]
    public async Task TheGridRuleIsReachableAsItsOwnSelector()
    {
        // The text before an opening brace is the rule's selector. Stray text before it would make the whole rule invalid.
        var selectors = RulePrelude.Matches(await WithoutCommentsAsync()).Select(match => match.Groups["selector"].Value).ToArray();

        Assert.Contains(".quasar-grid", selectors, StringComparer.Ordinal);
        Assert.Contains(selectors, selector => selector.Contains(".quasar-grid-viewport", StringComparison.Ordinal));
        Assert.Contains(selectors, selector => selector.Contains(".quasar-grid-auto", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheClickOnlyTooltipSelectorsStillExist()
    {
        var css = await CodeAsync();
        Assert.Contains(".quasar-tip[data-quasar-tip-click]:not([data-quasar-tip-open])", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-tip[data-quasar-tip-click][data-quasar-tip-open] > .quasar-tip-text", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheGridIsANamedContainerAndItsBreakpointsQueryItByName()
    {
        var css = await CodeAsync();

        Assert.Contains("container: quasar-grid / inline-size;", css, StringComparison.Ordinal);
        foreach (var width in new[] { "600px", "960px", "1280px", "1920px", "2560px" })
            Assert.Contains("@container quasar-grid (min-width: " + width + ")", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoContainerQueryOfTheKitIsUnnamedSoTheGridContainerNeverAnswersIt()
    {
        var css = await CodeAsync();

        Assert.DoesNotContain("@container (", css, StringComparison.Ordinal);
        Assert.Contains("container: quasar-activity / inline-size", css, StringComparison.Ordinal);
        Assert.Contains("container: quasar-card-cell / inline-size", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BreakpointColumnsApplyOnlyToTheGridsOwnItemsSoANestedGridUsesItsOwnWidth()
    {
        var css = await CodeAsync();

        // A grid that follows its own box inside a grid that follows the window must not take the outer grid's window
        // breakpoints, so both rule sets reach only the grid's direct children (grid items are direct children anyway).
        Assert.Contains(":where(.quasar-grid:not(.quasar-grid-viewport)) > .quasar-col-md-6", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-grid-viewport > .quasar-col-md-6", css, StringComparison.Ordinal);
        Assert.DoesNotContain(":where(.quasar-grid:not(.quasar-grid-viewport)) .quasar-col-", css, StringComparison.Ordinal);
        Assert.DoesNotContain(".quasar-grid-viewport .quasar-col-", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMessageIconForcedColoursRuleStillExists()
    {
        var css = await CodeAsync();

        Assert.Contains(".quasar-message-icon { forced-color-adjust: none; background-color: CanvasText; }", css, StringComparison.Ordinal);
    }
}
