using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Fix JX1 after the complete run C3: resizing a column under a group heading. The behaviour is proved in a real browser
/// (the plugin-check run, ui-extras-deep-check.mjs); these tests pin the script and stylesheet rules it depends on.
/// </summary>
public sealed class QuasarC3FixJX1Tests
{
    private static async Task<string> RepositoryTextAsync(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return (await File.ReadAllTextAsync(Path.Combine([directory.FullName, .. parts]))).ReplaceLineEndings("\n");
    }

    [Fact]
    public async Task AResizedHeadingIsAsWideAsItsWholeBoxSoThePinnedWidthDoesNotAddItsPadding()
    {
        var css = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains(".quasar-table.is-resized th { box-sizing: border-box; }", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGroupedTableIsGivenTheWidthItsColumnsAddUpToAndEveryWidthIsMeasuredBeforeAnyIsSet()
    {
        var script = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.js");

        // The automatic layout of a table with group headings scales columns to the table width, so the table gets the sum.
        Assert.Contains("const fitGroupedTable = (table) =>", script, StringComparison.Ordinal);
        Assert.Contains("table.style.width = `${Math.round(total)}px`;", script, StringComparison.Ordinal);
        // Pinning one heading moves the others, so the freeze measures them all first.
        Assert.Contains("measured.push([cell, cell.getBoundingClientRect().width]);", script, StringComparison.Ordinal);
        Assert.Contains("measured.forEach(([cell, width]) => pinWidth(cell, width));", script, StringComparison.Ordinal);
        // A drag or a key press keeps the table width in step with the column.
        var setWidth = script[script.IndexOf("const setWidth = (heading, width) =>", StringComparison.Ordinal)..];
        Assert.Contains("fitGroupedTable(table);", setWidth[..300], StringComparison.Ordinal);
    }
}
