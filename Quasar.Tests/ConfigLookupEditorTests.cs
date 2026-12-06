using System.Text.Json;
using Bunit;
using Quasar.Client.Components;
using Quasar.Client.Fleet;
using Xunit;

namespace Quasar.Tests;

/// <summary>The plugin config editor's search box on fields a plugin marks with PluginSdk's [Lookup].</summary>
public sealed class ConfigLookupEditorTests
{
    private const string Config = """
        {"schema":{"layout":[],
          "properties":[
            {"name":"Limits","type":"list","elementType":"struct","elementStruct":"LimitRule"},
            {"name":"Default","type":"string","lookup":"blocks"}],
          "structs":{"LimitRule":{"captionMember":"Name","members":[
            {"name":"Name","type":"string"},
            {"name":"Limit","type":"int"},
            {"name":"BlockList","type":"list","elementType":"string","lookup":"blocks"}]}},
          "enums":{}},
         "defaults":{"limits":[],"default":""},
         "values":{"limits":[{"name":"Reactors","limit":4,"blockList":["LargeBlockSmallGenerator"]}],"default":""}}
        """;

    private static readonly PluginLookupItem[] Blocks =
    [
        new("LargeBlockLargeGenerator", "Large Reactor", "Reactor · Vanilla"),
        new("LargeBlockSmallGenerator", "Small Reactor", "Reactor · Vanilla"),
        new("ModdedFusionReactor", "Fusion Reactor", "Reactor · Fusion Mod"),
    ];

    private static QuasarBunitContext Context()
    {
        var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static Task<IReadOnlyList<PluginLookupItem>> Search(List<(string Source, string Query)> calls, string source, string query)
    {
        calls.Add((source, query));
        return Task.FromResult<IReadOnlyList<PluginLookupItem>>(Blocks
            .Where(b => b.Value.Contains(query, StringComparison.OrdinalIgnoreCase) || b.Caption!.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray());
    }

    [Theory]
    [InlineData(12)]
    [InlineData(0)]
    public async Task PickingASearchResultAddsItOnceAndPreservesTheEditedLimit(int limit)
    {
        await using var context = Context();
        var calls = new List<(string Source, string Query)>();
        string? saved = null;
        var editor = context.Render<SchemaConfigEditor>(c => c
            .Add(x => x.PluginId, "BlockLimits")
            .Add(x => x.DisplayName, "Block Limits")
            .Add(x => x.ConfigJson, Config)
            .Add(x => x.SaveValues, values => { saved = values; return Task.CompletedTask; })
            .Add(x => x.Lookup, (source, query, _) => Search(calls, source, query)));

        // One box for the list member, one for the top-level string.
        Assert.Equal(2, editor.FindAll("input[type=search]").Count);

        Assert.Equal("4", editor.Find("input[type=number]").GetAttribute("value"));
        var limitText = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        editor.Find("input[type=number]").Change(limitText);

        editor.FindAll("input[type=search]")[0].Change("reactor");
        Assert.Equal(("blocks", "reactor"), calls.Single());
        Assert.Contains("Fusion Reactor", editor.Markup);
        Assert.Contains("Fusion Mod", editor.Markup);

        // Already in the list: shown as added and not pickable again.
        var small = editor.FindAll("button").Single(b => b.TextContent.Contains("Small Reactor"));
        Assert.True(small.HasAttribute("disabled"));

        editor.FindAll("button").Single(b => b.TextContent.Contains("Fusion Reactor")).Click();
        Assert.True(editor.FindAll("button").Single(b => b.TextContent.Contains("Fusion Reactor")).HasAttribute("disabled"));
        Assert.Equal(limitText, editor.Find("input[type=number]").GetAttribute("value"));

        editor.FindAll("button").Single(b => b.TextContent.Contains("Apply changes")).Click();
        Assert.NotNull(saved);
        using var values = JsonDocument.Parse(saved);
        Assert.Equal(limit, values.RootElement.GetProperty("limits")[0].GetProperty("limit").GetInt32());
        Assert.Contains("\"blockList\":[\"LargeBlockSmallGenerator\",\"ModdedFusionReactor\"]", saved);
    }

    [Fact]
    public async Task PickingForAStringFieldSetsItsValue()
    {
        await using var context = Context();
        var calls = new List<(string Source, string Query)>();
        string? saved = null;
        var editor = context.Render<SchemaConfigEditor>(c => c
            .Add(x => x.PluginId, "BlockLimits")
            .Add(x => x.DisplayName, "Block Limits")
            .Add(x => x.ConfigJson, Config)
            .Add(x => x.SaveValues, values => { saved = values; return Task.CompletedTask; })
            .Add(x => x.Lookup, (source, query, _) => Search(calls, source, query)));

        editor.FindAll("input[type=search]")[1].Change("large");
        editor.FindAll("button").Single(b => b.TextContent.Contains("Large Reactor")).Click();
        editor.FindAll("button").Single(b => b.TextContent.Contains("Apply changes")).Click();
        Assert.Contains("\"default\":\"LargeBlockLargeGenerator\"", saved);
    }

    [Fact]
    public async Task SearchErrorsAreShownWithoutBreakingTheField()
    {
        await using var context = Context();
        var editor = context.Render<SchemaConfigEditor>(c => c
            .Add(x => x.PluginId, "BlockLimits")
            .Add(x => x.DisplayName, "Block Limits")
            .Add(x => x.ConfigJson, Config)
            .Add(x => x.SaveValues, _ => Task.CompletedTask)
            .Add(x => x.Lookup, (_, _, _) => Task.FromException<IReadOnlyList<PluginLookupItem>>(
                new InvalidOperationException("Plugin 'BlockLimits' has no configuration."))));

        editor.FindAll("input[type=search]")[0].Change("reactor");
        Assert.Contains("Search unavailable: Plugin 'BlockLimits' has no configuration.", editor.Markup);
    }

    [Fact]
    public async Task WithoutALookupTheFieldsStayPlainText()
    {
        await using var context = Context();
        var editor = context.Render<SchemaConfigEditor>(c => c
            .Add(x => x.PluginId, "BlockLimits")
            .Add(x => x.DisplayName, "Block Limits")
            .Add(x => x.ConfigJson, Config)
            .Add(x => x.SaveValues, _ => Task.CompletedTask));

        Assert.Empty(editor.FindAll("input[type=search]"));
        Assert.Contains("LargeBlockSmallGenerator", editor.Markup);
    }
}
