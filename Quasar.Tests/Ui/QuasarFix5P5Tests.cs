using Xunit;

namespace Quasar.Tests.Ui;

// Removal guards for the page script and the stylesheet. The files are read without their comments and with white space
// collapsed, so a pin proves a rule has not been removed; it cannot show what the rule does, since the script and the
// stylesheet only run in a browser.
/// <summary>
/// The script text that sends the disclosure's toggle request and cancels a summary click only outside its controls.
/// </summary>
public sealed class QuasarFix5P5Tests
{
    private static Task<string> ScriptAsync() => QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

    // ---- script ----

    [Fact]
    public async Task TheScriptTextPinsTheDisclosureSummaryClickCancelledOnlyOutsideItsControls()
    {
        var script = await ScriptAsync();
        var razor = await File.ReadAllTextAsync(QuasarSourceText.RepositoryPath("Quasar.Ui.Abstractions", "Components", "Navigation", "QuasarDisclosure.razor"));

        Assert.Contains("const summary = native(target).closest('summary.quasar-disclosure-summary');", script, StringComparison.Ordinal);
        Assert.Contains("if (!summary) return; const kind = summaryControlKind(target, summary);", script, StringComparison.Ordinal);
        Assert.Contains("summary.dispatchEvent(new CustomEvent('quasardisclosuretoggle', { bubbles: true }));", script, StringComparison.Ordinal);
        Assert.Contains("onquasardisclosuretoggle=", razor, StringComparison.Ordinal);
        Assert.DoesNotContain("@onclick", razor, StringComparison.Ordinal);
        Assert.DoesNotContain("preventDefault", razor, StringComparison.Ordinal);
    }
}
