using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// List items, popover triggers, tabs and the open-state observer: a class text built once, a blank Href on a disabled
/// item, a disconnected circuit against a missing script, a style that is not text, a blank disabled reason and a
/// repeated tab id.
/// </summary>
public sealed class QuasarFix6BTests
{
    private sealed class StyleText(string text)
    {
        public override string ToString() => text;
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

    // ---- kit-3-3: what a render keeps is built once, not on every render ----

    [Fact]
    public void AListItemsClassTextIsBuiltOnceForTheSameClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Class, "compact")
            .Add(x => x.ChildContent, builder => builder.AddContent(0, "Row")));

        var first = Member(cut.Instance, "_cssClass");
        cut.Render(p => p
            .Add(x => x.Class, "compact")
            .Add(x => x.ChildContent, builder => builder.AddContent(0, "Row")));

        Assert.Same(first, Member(cut.Instance, "_cssClass"));
        Assert.Equal("quasar-list-item compact", first);
    }

    // ---- kit-3-6: a blank Href never draws a link, disabled or not ----

    [Fact]
    public void ABlankHrefOnADisabledItemDrawsNoLink()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Href, " ")
            .Add(x => x.Disabled, true)
            .Add(x => x.ChildContent, builder => builder.AddContent(0, "Row")));

        Assert.Empty(cut.FindAll("a"));
        Assert.Equal("Row", cut.Find("span.quasar-list-item").TextContent.Trim());
    }

    [Fact]
    public void ABlankHrefOnADisabledItemWithAClickDrawsADisabledButton()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(p => p
            .Add(x => x.Href, "")
            .Add(x => x.Disabled, true)
            .Add(x => x.OnClick, EventCallback.Factory.Create(this, () => { }))
            .Add(x => x.ChildContent, builder => builder.AddContent(0, "Row")));

        Assert.Empty(cut.FindAll("a"));
        Assert.True(cut.Find("button.quasar-list-item").HasAttribute("disabled"));
    }

    // ---- kit-3-7: a disconnected circuit is not a missing page script ----

    [Fact]
    public async Task ADisconnectedCircuitDoesNotCountAsAMissingScript()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Strict;
        using var call = context.JSInterop.Setup<bool>("quasarUi.menuObserve", _ => true)
            .SetException(new JSDisconnectedException("gone"));
        await using var observer = new QuasarOpenObserver(context.Services.GetRequiredService<IJSRuntime>(), "popover-1", _ => Task.CompletedTask);

        await observer.ObserveAsync();

        Assert.False(observer.HasFailed);
        Assert.Null(observer.Failure);
        Assert.False(observer.IsObserving);
    }

    [Fact]
    public async Task AMissingScriptStillCountsAsANotStartedObserver()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Strict;
        using var call = context.JSInterop.Setup<bool>("quasarUi.menuObserve", _ => true)
            .SetException(new JSException("quasarUi.menuObserve is not defined"));
        await using var observer = new QuasarOpenObserver(context.Services.GetRequiredService<IJSRuntime>(), "popover-2", _ => Task.CompletedTask);

        await observer.ObserveAsync();

        Assert.True(observer.HasFailed);
        Assert.IsType<JSException>(observer.Failure);
    }

    // ---- kit-3-11: a style that is not text is drawn, as a menu trigger draws it ----

    [Fact]
    public void APopoverTriggerDrawsAStyleThatIsNotText()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Details")
            .Add(x => x.TriggerContent, builder => builder.AddContent(0, "Open"))
            .Add(x => x.ChildContent, builder => builder.AddContent(0, "Panel"))
            .AddUnmatched("style", new StyleText("color:red")));

        Assert.Contains("color:red", cut.Markup, StringComparison.Ordinal);
    }

    // ---- kit-4-10: a blank reason falls back to the tab's tooltip ----

    [Fact]
    public void ABlankDisabledReasonKeepsTheTabsTooltip()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, new[]
        {
            new QuasarTabItem("one", "One", builder => builder.AddContent(0, "First")),
            new QuasarTabItem("two", "Two", builder => builder.AddContent(0, "Second"))
            {
                Disabled = true,
                DisabledReason = " ",
                Tooltip = "Not ready",
            },
        }));

        var tooltip = cut.FindAll("[role='tooltip']").Select(tip => tip.TextContent.Trim()).ToArray();
        Assert.Contains("Not ready", tooltip, StringComparer.Ordinal);
    }

    // ---- kit-4-11: one repeated tab Id is one log line ----

    [Fact]
    public void OneRepeatedTabIdIsLoggedOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.KeepAlive, true)
            .Add(x => x.Tabs, new[]
            {
                new QuasarTabItem("same", "One", builder => builder.AddContent(0, "First")),
                new QuasarTabItem("same", "Two", builder => builder.AddContent(0, "Second")),
            }));

        Assert.Single(capture.Messages, message => message.Contains("same Id", StringComparison.Ordinal));
    }
}
