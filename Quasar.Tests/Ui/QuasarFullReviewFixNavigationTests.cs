using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Tab focus after a tab is added or closed, a disclosure the browser opened inside an accordion, a list item link that
/// opens elsewhere, and the menu's popover id cascade.
/// </summary>
public sealed class QuasarFullReviewFixNavigationTests
{
    private const string FocusCall = "Blazor._internal.domWrapper.focus";

    private static QuasarTabItem[] Tabs(params string[] ids) =>
        [.. ids.Select(id => new QuasarTabItem(id, id.ToUpperInvariant(), b => b.AddContent(0, id + " body")))];

    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    // The element reference ids that FocusAsync was called with, in order.
    private static List<string?> FocusedReferences(BunitContext context) =>
        [.. context.JSInterop.Invocations.Where(call => call.Identifier == FocusCall).Select(call => ((ElementReference)call.Arguments[0]!).Id)];

    // The arrow keys throw after the number of tabs changes.
    [Fact]
    public async Task ArrowKeyAfterATabIsAddedMovesToTheNextTabAndFocusesItsButton()
    {
        string? active = "a";
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, Tabs("a", "b"))
            .Add(x => x.ActiveTab, active)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, id => active = id)));

        // The markup names a button's reference only when the button is inserted, so it is read before the change.
        var second = cut.FindAll("[role=tab]")[1].GetAttribute("blazor:elementReference");
        Assert.False(string.IsNullOrEmpty(second));

        cut.Render(p => p.Add(x => x.Tabs, Tabs("a", "b", "c")));

        await cut.FindAll("[role=tab]")[0].KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Equal("b", active);
        Assert.Equal([second], FocusedReferences(context));
    }

    // After a tab closes, focus goes to the tab that took its place.
    [Fact]
    public async Task DeleteFocusesTheTabThatTookTheClosedTabsPlace()
    {
        await using var context = new QuasarUiTestContext();
        Action<Action<ComponentParameterCollectionBuilder<QuasarTabs>>>? rerender = null;
        var tabs = Tabs("a", "b", "c");
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.ActiveTab, "a")
            .Add(x => x.OnClose, EventCallback.Factory.Create<string>(this, id =>
            {
                tabs = [.. tabs.Where(tab => tab.Id != id)];
                rerender!(p => p.Add(x => x.Tabs, tabs));
            })));
        rerender = update => cut.Render(update);

        // The first button is kept by the diff and shows the tab that takes the closed one's place.
        var first = cut.FindAll("[role=tab]")[0].GetAttribute("blazor:elementReference");
        Assert.False(string.IsNullOrEmpty(first));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Delete" });

        var buttons = cut.FindAll("[role=tab]");
        Assert.Equal(2, buttons.Count);
        Assert.Equal("B", buttons[0].TextContent.Trim());
        Assert.Equal([first], FocusedReferences(context));
    }

    // A disclosure the browser opened tells its accordion, which closes the open sibling.
    [Fact]
    public async Task ADisclosureTheBrowserOpenedFollowsAndClosesItsAccordionSibling()
    {
        var opened = new List<bool>();
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarAccordion>(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.OpenComponent<QuasarDisclosure>(0);
            builder.AddAttribute(1, nameof(QuasarDisclosure.Summary), "First");
            builder.AddAttribute(2, nameof(QuasarDisclosure.Open), true);
            builder.CloseComponent();
            builder.OpenComponent<QuasarDisclosure>(3);
            builder.AddAttribute(4, nameof(QuasarDisclosure.Summary), "Second");
            builder.AddAttribute(5, nameof(QuasarDisclosure.OpenChanged), EventCallback.Factory.Create<bool>(this, opened.Add));
            builder.CloseComponent();
        }));

        var details = cut.FindAll("details");
        Assert.Equal("true", details[0].GetAttribute("data-quasar-open"));
        Assert.Equal("false", details[1].GetAttribute("data-quasar-open"));

        await cut.FindAll("summary")[1].TriggerEventAsync("onquasardisclosureopen", EventArgs.Empty);

        Assert.Equal([true], opened);
        details = cut.FindAll("details");
        Assert.True(details[1].HasAttribute("open"));
        Assert.Equal("true", details[1].GetAttribute("data-quasar-open"));
        Assert.False(details[0].HasAttribute("open"));

        // The next toggle request from the script closes it instead of looking dead.
        await cut.FindAll("summary")[1].TriggerEventAsync("onquasardisclosuretoggle", EventArgs.Empty);
        Assert.Equal([true, false], opened);
    }

    // A list item link that opens in another window or frame gets noopener and noreferrer added to its rel.
    [Theory]
    [InlineData("_blank", null, null, "noopener noreferrer")]
    [InlineData(null, "panel-window", null, "noopener noreferrer")]
    [InlineData("_blank", null, "external", "external noopener noreferrer")]
    [InlineData("_SELF", null, null, null)]
    [InlineData("_self", null, null, null)]
    [InlineData(null, null, null, null)]
    [InlineData("_blank", null, "noopener", "noopener noreferrer")]
    [InlineData("_blank", null, "noreferrer", "noreferrer noopener")]
    [InlineData("_blank", null, "noopener noreferrer", "noopener noreferrer")]
    public void AListItemLinkThatOpensElsewhereGetsNoOpener(string? target, string? attributeTarget, string? rel, string? expected)
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListItem>(p =>
        {
            p.Add(x => x.Href, "https://example.org/server");
            p.Add(x => x.Target, target);
            p.Add(x => x.ChildContent, Text("Site"));
            if (attributeTarget is not null)
                p.AddUnmatched("target", attributeTarget);
            if (rel is not null)
                p.AddUnmatched("rel", rel);
        });

        var link = cut.Find("a");
        Assert.Equal(expected, link.GetAttribute("rel"));
        Assert.Equal(target ?? attributeTarget, link.GetAttribute("target"));
    }

    [Fact]
    public void ADifferentlyCasedTargetExtraCannotReplaceTheParameterTargetOnALaterRender()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListItem>(p => Menu(p, "_self"));
        Assert.Equal("_self", cut.Find("a").GetAttribute("target"));

        // The extra changes; the component's own target is unchanged and must not be replaced by the extra's new value.
        cut.Render(p => Menu(p, "_blank"));
        Assert.Equal("_self", cut.Find("a").GetAttribute("target"));

        static void Menu(ComponentParameterCollectionBuilder<QuasarListItem> p, string extraTarget)
        {
            p.Add(x => x.Href, "https://example.org/server");
            p.Add(x => x.Target, "_self");
            p.Add(x => x.ChildContent, Text("Site"));
            p.Add(x => x.AdditionalAttributes,
                new Dictionary<string, object>(StringComparer.Ordinal) { ["TARGET"] = extraTarget });
        }
    }

    [Fact]
    public void AnEnabledListItemForwardsRoleButNotAriaDisabled()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListItem>(p =>
        {
            p.Add(x => x.Href, "https://example.org/server");
            p.Add(x => x.ChildContent, Text("Site"));
            p.AddUnmatched("role", "menuitem");
            p.AddUnmatched("aria-disabled", "true");
        });

        var link = cut.Find("a");
        Assert.Equal("menuitem", link.GetAttribute("role"));
        Assert.Null(link.GetAttribute("aria-disabled"));
    }

    [Fact]
    public void ADisabledListItemLinkKeepsItsMenuRole()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListItem>(p =>
        {
            p.Add(x => x.Href, "https://example.org/server");
            p.Add(x => x.Disabled, true);
            p.Add(x => x.ChildContent, Text("Site"));
            p.AddUnmatched("role", "menuitem");
        });

        var link = cut.Find("a");
        Assert.Equal("menuitem", link.GetAttribute("role"));
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
    }

    [Fact]
    public void ADisabledListItemLinkDefaultsABlankRoleToLink()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListItem>(p =>
        {
            p.Add(x => x.Href, "https://example.org/server");
            p.Add(x => x.Disabled, true);
            p.Add(x => x.ChildContent, Text("Site"));
            p.AddUnmatched("role", " ");
        });

        Assert.Equal("link", cut.Find("a").GetAttribute("role"));
    }

    // A probe that takes any unnamed string cascading value.
    private sealed class StringProbe : ComponentBase
    {
        [CascadingParameter] public string? Value { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, "probe:" + (Value ?? "none"));
    }

    // Minor: the menu's popover id cascades under a name, so a page's own unnamed string cascading parameter does not get it.
    [Fact]
    public void TheMenusPopoverIdDoesNotReachAnUnnamedStringCascadingParameter()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarMenuItem>(0);
                builder.AddAttribute(1, nameof(QuasarMenuItem.ChildContent), Text("Edit"));
                builder.CloseComponent();
                builder.OpenComponent<StringProbe>(2);
                builder.CloseComponent();
            }));

        Assert.Contains("probe:none", cut.Find("[popover]").TextContent, StringComparison.Ordinal);
        Assert.Equal(cut.Find("[popover]").Id, cut.Find(".quasar-menu-item").GetAttribute("popovertarget"));
    }
}
