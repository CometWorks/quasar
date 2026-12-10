using System.Text.RegularExpressions;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Quasar no longer ships MudBlazor (Docs/Design/MudBlazorRemovalPlan.md). Production code,
/// stylesheets, scripts, project files and release scripts must not reference it again.
/// </summary>
public sealed partial class MudBlazorRemovedTests
{
    private const string StyleRules = "styleRules";

    private static readonly HashSet<string> ExcludedTopLevelDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".idea", "artifacts", "Docs", "graphify-out", "Quasar.Tests", "tests", "skills", "tools",
    };

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules",
    };

    private static readonly (string Name, bool Markup, Regex Pattern)[] Metrics =
    [
        ("tags", true, TagPattern),
        ("usings", true, UsingPattern),
        ("api", true, ApiPattern),
        ("utilityClasses", true, UtilityClassPattern),
        (StyleRules, false, StyleRulePattern),
    ];

    [Fact]
    public void ProductionCodeDoesNotUseMudBlazor()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();
        foreach (var file in SourceFiles(root, ".razor", ".cs", ".css", ".js"))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            foreach (var (metric, count) in MeasureText(relative, File.ReadAllText(file)))
                offenders.Add($"{relative}: {count} {metric}");
        }

        Assert.True(offenders.Count == 0,
            "MudBlazor was removed. Use the native controls in Quasar.Ui.Components instead:" + Environment.NewLine +
            string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    public async Task ProjectsAndReleaseScriptsDoNotReferenceMudBlazor()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();
        foreach (var file in SourceFiles(root, ".csproj", ".props", ".targets", ".sh", ".ps1"))
        {
            var text = await File.ReadAllTextAsync(file);
            if (CompatibilityPlaceholderPattern.Replace(text, string.Empty)
                .Contains("MudBlazor", StringComparison.OrdinalIgnoreCase))
                offenders.Add(Path.GetRelativePath(root, file));
        }

        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("<MudButton Variant=\"Variant.Filled\">Go</MudButton>", "tags", 1)]
    [InlineData("@using MudBlazor\n@using MudBlazor.Utilities", "usings", 2)]
    [InlineData("@inject ISnackbar Snackbar\nSnackbar.Add(\"x\", Severity.Info);", "api", 2)]
    [InlineData("var options = new DialogOptions(); var quasar = new QuasarDialogOptions();", "api", 1)]
    [InlineData("MudColor color; IMudDialogInstance dialog; Icons.Material.Filled.Add", "api", 3)]
    [InlineData("<div class=\"pa-4 mb-2 d-flex quasar-stack quasar-gap-2 mud-typography\">", "utilityClasses", 4)]
    [InlineData("<span class=\"quasar-pa-4 text-danger\">", "utilityClasses", 0)]
    [InlineData("/// Replaces MudBlazor's ISnackbar.\n@* <MudButton /> *@\n<!-- <MudChip /> -->\n// Icons.Material.Filled.Add", "api", 0)]
    [InlineData("@* <MudButton />\n<MudChip /> *@<MudAlert />", "tags", 1)]
    [InlineData("// See MudBlazor.\n<MudAlert />\nvar url = \"https://example.com\"; <MudChip />", "tags", 2)]
    public void MarkupMetricsCountTheExpectedMatches(string text, string metric, int expected)
    {
        var counts = MeasureText("Sample.razor", text);
        Assert.Equal(expected, counts.GetValueOrDefault(metric));
    }

    [Fact]
    public void StylesheetMetricCountsMudSelectorsAndVariables()
    {
        var counts = MeasureText("site.css", ".mud-table-row:hover { color: var(--mud-palette-primary); } .quasar-mud-free {}");
        Assert.Equal(2, counts.GetValueOrDefault(StyleRules));
    }

    private static SortedDictionary<string, int> MeasureText(string path, string text)
    {
        var markup = path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) ||
                     path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        if (markup)
            text = CommentPattern.Replace(text, string.Empty);

        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, forMarkup, pattern) in Metrics)
        {
            if (forMarkup != markup)
                continue;

            var count = pattern.Count(text);
            if (count > 0)
                counts[name] = count;
        }

        return counts;
    }

    private static IEnumerable<string> SourceFiles(string root, params string[] extensions)
    {
        var pending = new Stack<string>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!ExcludedTopLevelDirectories.Contains(Path.GetFileName(directory)))
                pending.Push(directory);
        }

        foreach (var file in Directory.EnumerateFiles(root).Where(file => HasExtension(file, extensions)))
            yield return file;

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (!ExcludedDirectories.Contains(Path.GetFileName(child)))
                    pending.Push(child);
            }

            foreach (var file in Directory.EnumerateFiles(directory).Where(file => HasExtension(file, extensions)))
                yield return file;
        }
    }

    private static bool HasExtension(string file, string[] extensions) =>
        extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    // Razor comments, HTML comments and whole-line C# comments, so prose that mentions MudBlazor is not counted.
    [GeneratedRegex(@"@\*.*?\*@|<!--.*?-->|^[ \t]*//[^\n]*", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex CommentPattern { get; }

    // Opening tags of MudBlazor components, for example <MudButton.
    [GeneratedRegex(@"<Mud[A-Z]")]
    private static partial Regex TagPattern { get; }

    [GeneratedRegex(@"\busing\s+MudBlazor\b")]
    private static partial Regex UsingPattern { get; }

    // MudBlazor types, services and icons referenced outside markup tags.
    [GeneratedRegex(@"(?<![<\w/.])(?<!using\s)Mud[A-Z]\w*|\b(?:ISnackbar|IDialogService|IMudDialogInstance|IDialogReference|DialogParameters|DialogOptions|DialogResult)\b|\bSnackbar\.Add\b|\bIcons\.(?:Material|Custom)\.")]
    private static partial Regex ApiPattern { get; }

    // MudBlazor's global utility classes, which Quasar's stylesheets do not define.
    [GeneratedRegex(@"(?<=[""'\s])(?:[mp][atrblxy]?-n?\d+|[mp][atrblxy]?-auto|d-(?:flex|block|none|inline|inline-flex|inline-block)|align-(?:center|start|end|stretch|baseline)|justify-(?:center|start|end|space-between|space-around|space-evenly)|flex-(?:grow|shrink)-\d|flex-(?:wrap|nowrap|column|row)|gap-\d+|mud-[a-z0-9-]+)(?=[""'\s])")]
    private static partial Regex UtilityClassPattern { get; }

    // The empty files installed versions still require in update packages (QuasarWebReleaseLayout).
    [GeneratedRegex(@"wwwroot/_content/MudBlazor/MudBlazor\.min\.(?:css|js)", RegexOptions.None, 1000)]
    private static partial Regex CompatibilityPlaceholderPattern { get; }

    // .mud-* selectors and --mud-* variables in stylesheets and scripts.
    [GeneratedRegex(@"(?<![\w-])(?:\.|--)mud-")]
    private static partial Regex StyleRulePattern { get; }
}
