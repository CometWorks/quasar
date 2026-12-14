using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// A submenu inside a disabled submenu is disabled and its items refuse clicks, and buttons and menu items without
/// OnClick send no server event.
/// </summary>
public sealed class QuasarRoundFiveControlTests
{
    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    [Fact]
    public async Task ASubmenuInsideADisabledSubmenuIsDisabledAndItsItemsRefuseClicks()
    {
        var clicks = 0;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        RenderFragment inner = builder =>
        {
            builder.OpenComponent<QuasarSubmenu>(0);
            builder.AddComponentParameter(1, nameof(QuasarSubmenu.Label), "r5-inner");
            builder.AddComponentParameter(2, nameof(QuasarSubmenu.Class), "r5-inner-trigger");
            builder.AddComponentParameter(3, nameof(QuasarSubmenu.ChildContent), (RenderFragment)(items =>
            {
                items.OpenComponent<QuasarMenuItem>(0);
                items.AddComponentParameter(1, nameof(QuasarMenuItem.OnClick), EventCallback.Factory.Create(this, () => clicks++));
                items.AddComponentParameter(2, nameof(QuasarMenuItem.Class), "r5-deep-item");
                items.CloseComponent();
            }));
            builder.CloseComponent();
        };
        using var cut = context.Render<QuasarSubmenu>(parameters => parameters
            .Add(p => p.Label, "r5-outer")
            .Add(p => p.Disabled, true)
            .Add(p => p.ChildContent, inner));

        Assert.True(cut.Find(".r5-inner-trigger").HasAttribute("disabled"));
        Assert.True(cut.Find(".r5-deep-item").HasAttribute("disabled"));
        Assert.DoesNotContain("blazor:onclick", cut.Find(".r5-deep-item").OuterHtml, StringComparison.Ordinal);

        cut.Render(parameters => parameters.Add(p => p.Disabled, false));

        Assert.False(cut.Find(".r5-inner-trigger").HasAttribute("disabled"));
        Assert.Contains("blazor:onclick", cut.Find(".r5-deep-item").OuterHtml, StringComparison.Ordinal);
        await QuasarServerGuardTests.ForgeAsync(context, cut, cut.Find(".r5-deep-item"), "onclick", EventArgs.Empty);
        Assert.Equal(1, clicks);

        // The outer submenu is disabled again: a late click on the handler the deep item drew while enabled raises nothing.
        var earlier = QuasarStaleHandlerFixTests.GuardedClickOf(cut.FindComponent<QuasarMenuItem>().Instance);
        cut.Render(parameters => parameters.Add(p => p.Disabled, true));

        Assert.True(cut.Find(".r5-deep-item").HasAttribute("disabled"));
        await cut.InvokeAsync(() => earlier.InvokeAsync());
        Assert.Equal(1, clicks);
    }

    [Fact]
    public void ButtonsAndMenuItemsWithoutOnClickSendNoServerEvent()
    {
        using var context = new BunitContext();
        using var button = context.Render<QuasarButton>(parameters => parameters.Add(p => p.ChildContent, Text("r5 save")));
        using var iconButton = context.Render<QuasarIconButton>(parameters => parameters.Add(p => p.Label, "r5 close").Add(p => p.Icon, QuasarIcons.Close));
        using var item = context.Render<QuasarMenuItem>(parameters => parameters.Add(p => p.ChildContent, Text("r5 item")));

        Assert.DoesNotContain("blazor:onclick", button.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onclick", iconButton.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onclick", item.Markup, StringComparison.Ordinal);

        // The same render with OnClick draws the handler for each of the three, so the absences above are the missing parameter.
        button.Render(parameters => parameters.Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));
        Assert.Contains("blazor:onclick", button.Markup, StringComparison.Ordinal);

        iconButton.Render(parameters => parameters.Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));
        Assert.Contains("blazor:onclick", iconButton.Markup, StringComparison.Ordinal);

        item.Render(parameters => parameters.Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));
        Assert.Contains("blazor:onclick", item.Markup, StringComparison.Ordinal);
    }
}
