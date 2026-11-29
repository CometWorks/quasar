using System.Text.RegularExpressions;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The application shell is server-rendered HTML that has to work before the WebAssembly runtime
/// loads, so it cannot be rendered here with all its services. These tests read the real shell
/// files and check the wiring between them, which is what a rename or a refactor would break.
/// The script and stylesheet checks are text pins: they show that a name or a selector is still there in code (comments are
/// removed first), not how the browser behaves. The browser harness is where the behaviour is checked.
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

    [GeneratedRegex("/\\*.*?\\*/", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BlockComment { get; }

    [GeneratedRegex("^\\s*//.*$", RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LineComment { get; }

    // A script or stylesheet without its block comments and its whole-line comments, so a name that only a comment holds
    // does not satisfy a pin.
    private static async Task<string> ReadCodeAsync(params string[] parts) =>
        LineComment.Replace(BlockComment.Replace(await ReadAsync(parts), string.Empty), string.Empty);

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

    // An opening, closing or self-closing tag, with quoted or unquoted attribute values (a quoted value may hold a '>').
    [GeneratedRegex("<(?<close>/?)(?<name>[A-Za-z][\\w.:-]*)(?:\\s+[^\\s=>/\"']+(?:\\s*=\\s*(?:\"[^\"]*\"|'[^']*'|[^\\s>\"']+))?)*\\s*(?<self>/?)>", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Tag { get; }

    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr",
    };

    /// <summary>
    /// How deep <paramref name="position"/> lies inside the element whose opening tag starts at <paramref name="openTag"/>:
    /// 0 for a direct child, 1 for a grandchild, and null when that element has already closed before the position.
    /// </summary>
    internal static int? ElementDepth(string markup, int openTag, int position)
    {
        var parent = Tag.Match(markup, openTag);
        if (!parent.Success || parent.Index != openTag)
            throw new InvalidOperationException("No opening tag starts at " + openTag.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");

        var depth = 0;
        for (var tag = Tag.Match(markup, parent.Index + parent.Length); tag.Success && tag.Index < position; tag = tag.NextMatch())
        {
            if (tag.Groups["close"].Length > 0)
            {
                if (--depth < 0)
                    return null;
            }
            else if (tag.Groups["self"].Length == 0 && !VoidElements.Contains(tag.Groups["name"].Value))
            {
                depth++;
            }
        }

        return depth;
    }

    [Fact]
    public async Task TheDrawerIsADirectChildOfTheShellGrid()
    {
        var layout = await ReadAsync("Quasar", "Components", "Layout", "WasmPageLayout.razor");

        var shellClass = layout.IndexOf("class=\"quasar-shell\"", StringComparison.Ordinal);
        Assert.True(shellClass >= 0, "The shell must have the quasar-shell class.");
        var shell = layout.LastIndexOf('<', shellClass);
        var drawer = layout.IndexOf("<QuasarDrawer ", StringComparison.Ordinal);
        Assert.True(drawer > shell, "The drawer must come after the shell's opening tag.");

        // The grid rule that drops the sidebar column is `.quasar-shell > .quasar-drawer`, which only matches a direct child:
        // no element may be open between the shell's opening tag and the drawer, and the shell may not have closed.
        Assert.Equal(0, ElementDepth(layout, shell, drawer));
        Assert.Contains("Class=\"quasar-sidebar\"", layout[drawer..layout.IndexOf('>', drawer)], StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoOldSidebarToggleCodeRemains()
    {
        var css = await ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");
        var dashboard = await ReadCodeAsync("Quasar", "wwwroot", "_quasar", "sdk", "v1", "dashboard.js");
        var sdk = await ReadCodeAsync("Quasar", "wwwroot", "quasar-sdk.js");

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
    public async Task TheStylesheetStillHasTheSelectorsThatDropTheColumnOfAClosedDrawer()
    {
        var css = await ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains(".quasar-shell:has(> .quasar-drawer:not([data-open]))", css, StringComparison.Ordinal);
        Assert.Contains("[data-overlay-open]", css, StringComparison.Ordinal);
    }

    [GeneratedRegex("\\bcatch\\s*\\((?<name>[^)]*)\\)\\s*$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CatchHeader { get; }

    /// <summary>
    /// For each <c language="text">throw error;</c> in the script, in order: whether the nearest catch block around it is
    /// <c language="text">catch (error)</c>. Blocks are followed by their braces, with strings and comments skipped.
    /// </summary>
    internal static List<bool> RethrowsInsideTheirCatch(string script)
    {
        const string Rethrow = "throw error;";
        var results = new List<bool>();

        // The text before each open brace (the block's header, such as "catch (error)"), innermost first.
        var headers = new Stack<string>();
        var boundary = 0;
        // Each branch sets how far the scan moves on; only the loop header changes the index.
        var step = 1;
        for (var index = 0; index < script.Length; index += step)
        {
            step = 1;
            var current = script[index];
            var next = index + 1 < script.Length ? script[index + 1] : '\0';
            if (current == '/' && next == '/')
            {
                var end = script.IndexOf('\n', index);
                step = (end < 0 ? script.Length : end) - index + 1;
            }
            else if (current == '/' && next == '*')
            {
                var end = script.IndexOf("*/", index + 2, StringComparison.Ordinal);
                step = (end < 0 ? script.Length : end + 1) - index + 1;
            }
            else if (current is '"' or '\'' or '`')
            {
                step = EndOfString(script, index) - index + 1;
            }
            else if (current == '{')
            {
                headers.Push(script[boundary..index]);
                boundary = index + 1;
            }
            else if (current == '}')
            {
                if (!headers.TryPop(out _))
                    throw new InvalidOperationException("The braces of the script do not balance as read; the rethrow check cannot be trusted.");
                boundary = index + 1;
            }
            else if (current == ';')
            {
                boundary = index + 1;
            }
            else if (string.CompareOrdinal(script, index, Rethrow, 0, Rethrow.Length) == 0
                     && (index == 0 || !(char.IsLetterOrDigit(script[index - 1]) || script[index - 1] is '_' or '$' or '.')))
            {
                var nearest = headers.Select(header => CatchHeader.Match(header)).FirstOrDefault(match => match.Success);
                results.Add(nearest is not null && string.Equals(nearest.Groups["name"].Value.Trim(), "error", StringComparison.Ordinal));
                step = Rethrow.Length;
                boundary = index + Rethrow.Length;
            }
        }

        // Braces left open mean the scan misread a string, a comment or a regular expression, so its answers mean nothing.
        if (headers.Count != 0)
            throw new InvalidOperationException("The braces of the script do not balance as read; the rethrow check cannot be trusted.");

        return results;
    }

    // The index of the quote that ends the string starting at start (or the end of the script).
    private static int EndOfString(string script, int start)
    {
        var quote = script[start];
        // A backslash escapes the next character, so the scan moves on two places from it.
        for (var index = start + 1; index < script.Length; index += script[index] == '\\' ? 2 : 1)
        {
            if (script[index] == quote)
                return index;
        }

        return script.Length;
    }

    [Fact]
    public async Task EveryRethrowInTheScriptHasTheErrorItRethrows()
    {
        var script = await ReadAsync("Quasar", "wwwroot", "quasar-ui.js");

        // `throw error;` outside a `catch (error)` block would throw a ReferenceError and hide the real failure.
        Assert.DoesNotContain(false, RethrowsInsideTheirCatch(script));
    }

    [Fact]
    public async Task TheScriptStillNamesWhatTheShellCalls()
    {
        var script = await ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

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
