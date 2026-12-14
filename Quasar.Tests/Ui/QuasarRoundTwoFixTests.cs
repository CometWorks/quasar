using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// A disabled link item has no address and no handler, a guard that cannot work leaves the arrow keys opening tabs, and
/// a replaced tab item shows its new title.
/// </summary>
public sealed class QuasarRoundTwoFixTests
{
    [Fact]
    public void ADisabledLinkItemHasNoAddressAndNoHandler()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(parameters => parameters
            .Add(p => p.Href, "/servers")
            .Add(p => p.Disabled, true)
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));

        var item = cut.Find("a[role=link][aria-disabled=true]");
        Assert.False(item.HasAttribute("href"));
        Assert.DoesNotContain("blazor:onclick", item.OuterHtml, StringComparison.Ordinal);
    }

    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    [Fact]
    public async Task AGuardThatCannotWorkLeavesTheArrowKeysOpeningTabs()
    {
        var changes = new List<string?>();
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarTabItem[] tabs = [new("first", "First", Text("1")), new("second", "Second", Text("2"))];
        using var cut = context.Render<QuasarTabs>(parameters => parameters
            .Add(p => p.Tabs, tabs)
            .Add(p => p.GuardDirty, true)
            .Add(p => p.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, changes.Add)));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Contains("second", changes, StringComparer.Ordinal);
        Assert.Contains(capture.Messages, line => line.Contains("IQuasarDialogService, which is not registered", StringComparison.Ordinal));
    }

    [Fact]
    public void AReplacedTabItemShowsItsNewTitle()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        QuasarTabItem[] before = [new("only", "Old title", Text("x"))];
        QuasarTabItem[] after = [new("only", "New title", Text("x"))];
        using var cut = context.Render<QuasarTabs>(parameters => parameters.Add(p => p.Tabs, before));

        cut.Render(parameters => parameters.Add(p => p.Tabs, after));

        Assert.Contains("New title", cut.Find("[role=tab]").TextContent, StringComparison.Ordinal);
    }
}
