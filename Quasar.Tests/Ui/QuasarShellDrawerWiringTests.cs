using System.Text.RegularExpressions;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The application shell is server-rendered HTML that has to work before the WebAssembly runtime
/// loads, so it cannot be rendered here with all its services. These tests read the real shell
/// files and check the wiring between them, which is what a rename or a refactor would break.
/// </summary>
public sealed partial class QuasarShellDrawerWiringTests
{
    private static async Task<string> ReadAsync(params string[] parts)
    {
        var root = Path.GetFullPath(FindRepositoryRoot()) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine([root, .. parts]));
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The path leaves the repository: " + path);

        return (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n");
    }

    [GeneratedRegex("<QuasarDrawer\\s+Id=\"(?<id>[^\"]+)\"", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DrawerTag { get; }

    [GeneratedRegex("<QuasarDrawerToggle[^>]*For=\"(?<for>[^\"]+)\"", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ToggleTag { get; }

    [Fact]
    public async Task TheShellToggleOpensTheShellDrawer()
    {
        var layout = await ReadAsync("Quasar", "Components", "Layout", "WasmPageLayout.razor");

        var drawer = DrawerTag.Match(layout);
        var toggle = ToggleTag.Match(layout);

        Assert.True(drawer.Success, "The shell must use QuasarDrawer.");
        Assert.True(toggle.Success, "The shell must use QuasarDrawerToggle.");
        Assert.Equal(drawer.Groups["id"].Value, toggle.Groups["for"].Value);
        // The static shell script and the SDK look the button up by this id.
        Assert.Contains("id=\"quasar-wasm-menu\"", layout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDrawerIsADirectChildOfTheShellGrid()
    {
        var layout = await ReadAsync("Quasar", "Components", "Layout", "WasmPageLayout.razor");

        var shell = layout.IndexOf("class=\"quasar-shell\"", StringComparison.Ordinal);
        var drawer = layout.IndexOf("<QuasarDrawer ", StringComparison.Ordinal);
        var body = layout.IndexOf("class=\"quasar-shell-body\"", StringComparison.Ordinal);

        // The grid rule that drops the sidebar column is `.quasar-shell > .quasar-drawer`.
        Assert.True(shell >= 0 && drawer > shell && body > drawer,
            "The drawer must sit between the shell opening tag and the shell body, not inside the body.");
        Assert.Contains("Class=\"quasar-sidebar\"", layout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoOldSidebarToggleCodeRemains()
    {
        var css = await ReadAsync("Quasar", "wwwroot", "quasar-ui.css");
        var dashboard = await ReadAsync("Quasar", "wwwroot", "_quasar", "sdk", "v1", "dashboard.js");
        var sdk = await ReadAsync("Quasar", "wwwroot", "quasar-sdk.js");

        foreach (var oldName in new[] { "quasar-nav-open", "quasar-nav-collapsed", "quasar-nav-scrim" })
        {
            Assert.DoesNotContain(oldName, css, StringComparison.Ordinal);
            Assert.DoesNotContain(oldName, dashboard, StringComparison.Ordinal);
            Assert.DoesNotContain(oldName, sdk, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("quasar-wasm-menu", dashboard, StringComparison.Ordinal);
        Assert.Contains("closeOverlays()", sdk, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheStylesheetStillDropsTheColumnOfAClosedDrawer()
    {
        var css = await ReadAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains(".quasar-shell:has(> .quasar-drawer:not([data-open]))", css, StringComparison.Ordinal);
        Assert.Contains("[data-overlay-open]", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryRethrowInTheScriptHasTheErrorItRethrows()
    {
        var script = await ReadAsync("Quasar", "wwwroot", "quasar-ui.js");

        // `throw error;` with no `catch (error)` before it would throw a ReferenceError and hide the real failure.
        var index = script.IndexOf("throw error;", StringComparison.Ordinal);
        while (index >= 0)
        {
            var before = script[Math.Max(0, index - 600)..index];
            Assert.Contains("catch (error)", before, StringComparison.Ordinal);
            index = script.IndexOf("throw error;", index + 1, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheScriptExposesWhatTheShellCalls()
    {
        var script = await ReadAsync("Quasar", "wwwroot", "quasar-ui.js");

        Assert.Contains("window.quasarUi.drawers", script, StringComparison.Ordinal);
        Assert.Contains("closeOverlays", script, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
