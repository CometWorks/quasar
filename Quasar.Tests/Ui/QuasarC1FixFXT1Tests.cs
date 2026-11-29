using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Tests added by the round C1 test fixes (agent FXT1): the listbox and multi-select filter pauses follow the app's clock,
/// and a list item never draws a link to an unsafe address.
/// </summary>
public sealed class QuasarC1FixFXT1Tests
{
    private static readonly string[] Fruit = ["Apple", "Banana", "Cherry", "Damson"];
    private static readonly string[] OnlyBanana = ["Banana"];

    private static readonly QuasarOption<string>[] Letters =
    [
        new("a", "Alpha"),
        new("b", "Bravo"),
        new("c", "Charlie"),
    ];

    private static readonly string[] AllLetters = ["Alpha", "Bravo", "Charlie"];
    private static readonly string[] OnlyBravo = ["Bravo"];

    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    // Runs what the renderer has queued, and what that work queued in turn. Each call waits behind everything queued before
    // it, so no real time is involved.
    private static async Task FlushAsync<T>(IRenderedComponent<T> cut) where T : IComponent
    {
        for (var pass = 0; pass < 3; pass++)
            await QuasarFieldClock.SettleAsync(cut);
    }

    // The filter is applied when the app's clock passes its 150 ms pause, and not before, however much real time passes.
    // On the real clock the filter would wait 150 ms of real time, which the few queued calls below never take, so the list
    // would still be unfiltered after the fake clock passed the pause.
    [Fact]
    public async Task TheListboxFilterWaitsItsPauseOnTheAppClock()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Items, Fruit)
            .Add(x => x.Filterable, true));

        var typing = cut.Find("input[type=search]").InputAsync("an");
        await FlushAsync(cut);

        time.Advance(TimeSpan.FromMilliseconds(149));
        await FlushAsync(cut);
        Assert.Equal(Fruit, ShownFruit(cut));

        time.Advance(TimeSpan.FromMilliseconds(1));
        await FlushAsync(cut);
        Assert.Equal(OnlyBanana, ShownFruit(cut));
        Assert.Equal("Items shown: 1", cut.Find("div[role=status]").TextContent.Trim());

        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    [Fact]
    public async Task TheMultiSelectFilterWaitsItsPauseOnTheAppClock()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarMultiSelect<string>>(p => p
            .Add(x => x.Id, "letters")
            .Add(x => x.Label, "Letters")
            .Add(x => x.Items, Letters)
            .Add(x => x.Filterable, true));

        var typing = cut.Find("input.quasar-multiselect-filter").InputAsync("br");
        await FlushAsync(cut);

        time.Advance(TimeSpan.FromMilliseconds(149));
        await FlushAsync(cut);
        Assert.Equal(AllLetters, ShownLetters(cut));

        time.Advance(TimeSpan.FromMilliseconds(1));
        await FlushAsync(cut);
        Assert.Equal(OnlyBravo, ShownLetters(cut));
        Assert.Equal("Options shown: 1", cut.Find("div[role=status]").TextContent.Trim());

        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
    }

    // A list item checks its address like a button, icon button, avatar and breadcrumb do: an address that could run script
    // or leave the site without a scheme draws no link at all.
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("  JaVaScRiPt:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("//evil.example/x")]
    [InlineData("\\\\evil\\share")]
    public void AListItemWithAnUnsafeAddressDrawsNoLink(string href)
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Href, href)
            .Add(x => x.ChildContent, Text("Site")));

        Assert.Empty(cut.FindAll("a"));
        Assert.Empty(cut.FindAll("[href]"));
        Assert.Contains("Site", cut.Find(".quasar-list-row").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void AListItemWithASafeAddressDrawsItsLink()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Href, "/servers/1")
            .Add(x => x.ChildContent, Text("Site")));

        Assert.Equal("/servers/1", cut.Find("a").GetAttribute("href"));
    }

    private static string[] ShownFruit(IRenderedComponent<QuasarListbox<string>> cut) =>
        [.. cut.FindAll("li[role=option]").Select(item => item.TextContent.Trim())];

    private static string[] ShownLetters(IRenderedComponent<QuasarMultiSelect<string>> cut) =>
        [.. cut.FindAll(".quasar-multiselect-options .quasar-choice-label").Select(label => label.TextContent.Trim())];
}
