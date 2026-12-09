using System.Reflection;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quasar.Ui;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The navigation and popup controls: a blank list item address writes no warning, a trigger style that is not a string,
/// the menu ids and panel style, the trigger class for each tone, the popover panel style for each placement and the
/// submenu anchor.
/// </summary>
public sealed class QuasarFix5P3NavigationTests
{
    private sealed class StyleText(string text)
    {
        public override string ToString() => text;
    }

    private static (BunitContext Context, QuasarLogCapture Log) Logged()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var capture = new QuasarLogCapture();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        return (context, capture);
    }

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static object? Member(object instance, string name)
    {
        var property = instance.GetType().GetProperty(name, Any);
        if (property is not null)
            return property.GetValue(instance);
        var field = instance.GetType().GetField(name, Any);
        Assert.True(field is not null, $"{instance.GetType().Name} has no member {name}.");
        return field!.GetValue(instance);
    }

    // A value worked out for the render is built once and kept: reading it again gives the same object.
    private static void ReadAgainGivesTheSameObject(object instance, string name)
    {
        var first = Member(instance, name);
        Assert.NotNull(first);
        Assert.Same(first, Member(instance, name));
    }

    // ---- the list item ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankListItemAddressWritesNoWarning(string href)
    {
        var (context, log) = Logged();
        using var _ = context;

        using var cut = context.Render<QuasarListItem>(p => p.Add(x => x.Href, href));

        Assert.DoesNotContain(log.Entries, line => line.Level == LogLevel.Warning);
    }

    // ---- the menu and the popover ----

    [Fact]
    public void AStyleThatIsNotAStringStaysOnTheMenuTrigger()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .AddUnmatched("style", new StyleText("color:red")));

        var style = cut.Find("button[popovertarget]").GetAttribute("style");
        Assert.NotNull(style);
        Assert.Matches(@"^color:red;anchor-name:--quasar-menu-[0-9a-f]+$", style);
    }

    [Fact]
    public void TheMenuIdsStayTheSameAndThePanelStyleFollowsItsInputs()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Placement, QuasarPlacement.Bottom));
        var id = cut.Find("div[popover]").Id;
        var below = cut.Find("div[popover]").GetAttribute("style");

        cut.Render(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Placement, QuasarPlacement.Top)
            .Add(x => x.MaxHeight, "20rem"));

        var panel = cut.Find("div[popover]");
        Assert.Equal(id, panel.Id);
        Assert.Equal(id, cut.Find("button[popovertarget]").GetAttribute("aria-controls"));
        Assert.NotEqual(below, panel.GetAttribute("style"), StringComparer.Ordinal);
        Assert.Contains("--quasar-menu-own-max-height:20rem", panel.GetAttribute("style"), StringComparison.Ordinal);
        Assert.StartsWith("quasar-menu-", id, StringComparison.Ordinal);

        ReadAgainGivesTheSameObject(cut.Instance, "PopoverId");
        ReadAgainGivesTheSameObject(cut.Instance, "AnchorName");
        ReadAgainGivesTheSameObject(cut.Instance, "LabelId");
        var heldStyle = Member(cut.Instance, "_panelStyle");
        cut.Render(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Placement, QuasarPlacement.Top)
            .Add(x => x.MaxHeight, "20rem"));
        Assert.Same(heldStyle, Member(cut.Instance, "_panelStyle"));
    }

    [Fact]
    public void TheMenuTriggerClassFollowsTheTone()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Text, "Actions")
            .Add(x => x.TriggerClass, "first"));
        Assert.Contains("first", cut.Find("button[popovertarget]").ClassList, StringComparer.Ordinal);

        cut.Render(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Text, "Actions")
            .Add(x => x.TriggerClass, "second"));

        Assert.Contains("second", cut.Find("button[popovertarget]").ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("first", cut.Find("button[popovertarget]").ClassList, StringComparer.Ordinal);

        var heldClass = Member(cut.Instance, "_triggerCss");
        cut.Render(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Text, "Actions")
            .Add(x => x.TriggerClass, "second"));
        Assert.Same(heldClass, Member(cut.Instance, "_triggerCss"));
    }

    [Fact]
    public void ThePopoverPanelStyleFollowsThePlacement()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Details")
            .Add(x => x.Placement, QuasarPlacement.Bottom));
        var below = cut.Find("div[popover]").GetAttribute("style");

        cut.Render(p => p
            .Add(x => x.Label, "Details")
            .Add(x => x.Placement, QuasarPlacement.Top));

        Assert.NotEqual(below, cut.Find("div[popover]").GetAttribute("style"), StringComparer.Ordinal);
        Assert.StartsWith("position-anchor:--quasar-popover-", cut.Find("div[popover]").GetAttribute("style"), StringComparison.Ordinal);

        ReadAgainGivesTheSameObject(cut.Instance, "PanelStyle");
        ReadAgainGivesTheSameObject(cut.Instance, "PopoverId");
        ReadAgainGivesTheSameObject(cut.Instance, "AnchorName");
    }

    [Fact]
    public void ASubmenuKeepsItsAnchorAndFollowsTheStyleOfItsTrigger()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarSubmenu>(p => p
            .Add(x => x.Label, "More")
            .AddUnmatched("style", "color:red"));

        var trigger = cut.Find("button[data-quasar-submenu]");
        Assert.Matches(@"^color:red;anchor-name:--quasar-submenu-[0-9a-f]+$", trigger.GetAttribute("style"));
        Assert.StartsWith("position-anchor:--quasar-submenu-", cut.Find("div[popover]").GetAttribute("style"), StringComparison.Ordinal);

        cut.Render(p => p
            .Add(x => x.Label, "More")
            .AddUnmatched("style", "color:blue"));

        Assert.Matches(@"^color:blue;anchor-name:--quasar-submenu-[0-9a-f]+$", cut.Find("button[data-quasar-submenu]").GetAttribute("style"));

        ReadAgainGivesTheSameObject(cut.Instance, "TriggerStyle");
        ReadAgainGivesTheSameObject(cut.Instance, "PanelStyle");
        ReadAgainGivesTheSameObject(cut.Instance, "PopoverId");
        ReadAgainGivesTheSameObject(cut.Instance, "AnchorName");
    }
}
