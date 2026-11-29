using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Ratchet for the MudBlazor removal (Docs/Design/MudBlazorRemovalPlan.md). Production files may
/// only lose MudBlazor usage: any count above the checked-in baseline, or a new file that starts
/// using MudBlazor, fails. A count below the baseline fails too, so every migration PR records its
/// progress. Regenerate the baseline with <c>QUASAR_UPDATE_MUD_BASELINE=1</c>.
/// </summary>
public sealed partial class MudUsageRatchetTests
{
    private const string BaselineRelativePath = "Quasar.Tests/Ui/MudUsageBaseline.json";
    private const string UpdateVariable = "QUASAR_UPDATE_MUD_BASELINE";

    private static readonly HashSet<string> ExcludedTopLevelDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".idea", "artifacts", "graphify-out", "Quasar.Tests", "tests", "skills", "tools",
    };

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules",
    };

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    [Fact]
    public void ProductionCodeDoesNotGrowMudBlazorUsage()
    {
        var root = FindRepositoryRoot();
        var current = Measure(root);
        var baselinePath = Path.Combine(root, BaselineRelativePath);

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            File.WriteAllText(baselinePath, Serialize(current), new UTF8Encoding(false));
            return;
        }

        Assert.True(File.Exists(baselinePath), $"Missing {BaselineRelativePath}. Run the tests with {UpdateVariable}=1 to create it.");
        var baseline = JsonSerializer.Deserialize<SortedDictionary<string, SortedDictionary<string, int>>>(File.ReadAllText(baselinePath))
            ?? new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);

        var grown = new List<string>();
        var shrunk = new List<string>();
        foreach (var file in current.Keys.Union(baseline.Keys).Order(StringComparer.Ordinal))
        {
            current.TryGetValue(file, out var now);
            baseline.TryGetValue(file, out var allowed);
            foreach (var metric in Metrics.Select(m => m.Name))
            {
                var nowCount = now?.GetValueOrDefault(metric) ?? 0;
                var allowedCount = allowed?.GetValueOrDefault(metric) ?? 0;
                if (nowCount > allowedCount)
                    grown.Add($"{file}: {metric} {allowedCount} -> {nowCount}");
                else if (nowCount < allowedCount)
                    shrunk.Add($"{file}: {metric} {allowedCount} -> {nowCount}");
            }
        }

        Assert.True(grown.Count == 0,
            "MudBlazor usage grew. Use the native controls in Quasar.Ui.Components instead:" + Environment.NewLine +
            string.Join(Environment.NewLine, grown));
        Assert.True(shrunk.Count == 0,
            $"MudBlazor usage shrank. Lower the baseline by running the tests with {UpdateVariable}=1 and commit {BaselineRelativePath}:" +
            Environment.NewLine + string.Join(Environment.NewLine, shrunk));
    }

    [Fact]
    public void ControlLibraryDoesNotUseMudBlazor()
    {
        var root = FindRepositoryRoot();
        var offenders = Measure(root)
            .Where(entry => entry.Key.StartsWith("Quasar.Ui.Abstractions/", StringComparison.Ordinal))
            .Where(entry => entry.Value.Keys.Any(metric => metric != InlineStyles))
            .Select(entry => entry.Key)
            .ToList();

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
    [InlineData("<div style=\"width: 2px\"></div><MudPaper Style=\"x\" />", "inlineStyles", 2)]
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

    private const string InlineStyles = "inlineStyles";
    private const string StyleRules = "styleRules";

    private static readonly (string Name, bool Markup, Regex Pattern)[] Metrics =
    [
        ("tags", true, TagPattern),
        ("usings", true, UsingPattern),
        ("api", true, ApiPattern),
        ("utilityClasses", true, UtilityClassPattern),
        (InlineStyles, true, InlineStylePattern),
        (StyleRules, false, StyleRulePattern),
    ];

    private static SortedDictionary<string, SortedDictionary<string, int>> Measure(string root)
    {
        var result = new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
        foreach (var file in SourceFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            var counts = MeasureText(relative, File.ReadAllText(file));
            if (counts.Count > 0)
                result[relative] = counts;
        }

        return result;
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

    private static IEnumerable<string> SourceFiles(string root)
    {
        var pending = new Stack<string>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!ExcludedTopLevelDirectories.Contains(Path.GetFileName(directory)))
                pending.Push(directory);
        }

        foreach (var file in Directory.EnumerateFiles(root).Where(IsSourceFile))
            yield return file;

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (!ExcludedDirectories.Contains(Path.GetFileName(child)))
                    pending.Push(child);
            }

            foreach (var file in Directory.EnumerateFiles(directory).Where(IsSourceFile))
                yield return file;
        }
    }

    private static bool IsSourceFile(string file) =>
        Path.GetExtension(file).ToLowerInvariant() is ".razor" or ".cs" or ".css" or ".js";

    private static string Serialize(SortedDictionary<string, SortedDictionary<string, int>> counts) =>
        JsonSerializer.Serialize(counts, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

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

    // HTML style attributes and MudBlazor Style parameters.
    [GeneratedRegex(@"\s[Ss]tyle\s*=\s*""")]
    private static partial Regex InlineStylePattern { get; }

    // .mud-* selectors and --mud-* variables in stylesheets and scripts.
    [GeneratedRegex(@"(?<![\w-])(?:\.|--)mud-")]
    private static partial Regex StyleRulePattern { get; }
}
