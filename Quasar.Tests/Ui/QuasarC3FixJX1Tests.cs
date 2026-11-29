using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Fix JX1 after the complete run C3: resizing a column under a group heading. The behaviour is proved in a real browser
/// (the plugin-check run, ui-extras-deep-check.mjs); these tests pin the script and stylesheet rules it depends on.
/// </summary>
public sealed class QuasarC3FixJX1Tests
{
    private static Task<string> RepositoryTextAsync(params string[] parts) => QuasarSourceText.ReadCodeAsync(parts);

    [Fact]
    public async Task TheStylesheetTextPinsTheBorderBoxRuleThatKeepsAResizedHeadingAsWideAsItsWholeBox()
    {
        var css = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains(".quasar-table.is-resized th { box-sizing: border-box; }", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheScriptTextPinsTheGroupedTableWidthAndTheMeasureBeforeSetOrder()
    {
        var script = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.js");

        // The automatic layout of a table with group headings scales columns to the table width, so the table gets the sum.
        Assert.Contains("const fitGroupedTable = (table) =>", script, StringComparison.Ordinal);
        Assert.Contains("table.style.width = `${Math.round(total)}px`;", script, StringComparison.Ordinal);
        // Pinning one heading moves the others, so the freeze measures them all first.
        Assert.Contains("measured.push([cell, cell.getBoundingClientRect().width]);", script, StringComparison.Ordinal);
        Assert.Contains("measured.forEach(([cell, width]) => pinWidth(cell, width));", script, StringComparison.Ordinal);
        // A drag or a key press keeps the table width in step with the column.
        var start = script.IndexOf("const setWidth = (heading, width) =>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = script.IndexOf("const isRtl", start, StringComparison.Ordinal);
        Assert.True(end > start);
        Assert.Contains("fitGroupedTable(table);", script[start..end], StringComparison.Ordinal);
    }
}
