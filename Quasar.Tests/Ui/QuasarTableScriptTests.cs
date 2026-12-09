using Xunit;

namespace Quasar.Tests.Ui;

// The table family's browser helpers and styles, pinned by text. A browser run proves the behaviour; these pins keep a
// later edit from dropping a block the components call without saying so.
public sealed class QuasarTableScriptTests
{
    [Fact]
    public async Task TheTableScriptInstallsTheViewAndRowHelpers()
    {
        var script = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

        Assert.Contains("window.quasarUi.downloadText =", script, StringComparison.Ordinal);
        Assert.Contains("window.quasarUi.readLocal =", script, StringComparison.Ordinal);
        Assert.Contains("window.quasarUi.writeLocal =", script, StringComparison.Ordinal);
        Assert.Contains("window.quasarUi.windows = {", script, StringComparison.Ordinal);
        Assert.Contains("window.quasarUi.syncTableSpans =", script, StringComparison.Ordinal);
        Assert.Contains("data-quasar-span", script, StringComparison.Ordinal);
        Assert.Contains("data-quasar-editing", script, StringComparison.Ordinal);
        Assert.Contains("editingInFocus", script, StringComparison.Ordinal);
        Assert.Contains("attach(id, axis, reference)", script, StringComparison.Ordinal);
        Assert.Contains("detach,", script, StringComparison.Ordinal);
        Assert.Contains("measure(id, axis, changedOnly)", script, StringComparison.Ordinal);
        Assert.Contains("data-quasar-cellnav", script, StringComparison.Ordinal);
        Assert.Contains("quasarrowclick", script, StringComparison.Ordinal);
        Assert.Contains("installColumnMoveKeys", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTableStylesCoverTheGridAndCompareViews()
    {
        var css = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains(".quasar-table-toolbar { display: flex;", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-compare-table { border-collapse: separate;", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-table-pin-start", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-table-p3.quasar-table-filtered", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-table-viewport { overflow-anchor: none;", css, StringComparison.Ordinal);
        Assert.Contains("table.quasar-table tr.is-selected", css, StringComparison.Ordinal);
    }
}
