using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// A handler checks the state when it runs: Blazor keeps an earlier handler id working until the browser confirms a
/// render, which bUnit cannot hold open, so the handler is called directly. A list item's drawn handler raises nothing
/// while it is disabled.
/// </summary>
public sealed class QuasarStaleHandlerFixTests
{
    /// <summary>
    /// The click handler a control draws for itself (its private <c language="text">GuardedClick</c>), read while the control
    /// is enabled. Blazor keeps that handler's id working until the browser confirms the render that removed it, which
    /// bUnit cannot hold open, so a test calls the kept handler after disabling the control, the way a late click arrives.
    /// A renamed member fails in <see cref="TestMembers"/> with its name.
    /// </summary>
    internal static EventCallback GuardedClickOf(IComponent component) =>
        Assert.IsType<EventCallback>(TestMembers.Property(component.GetType(), "GuardedClick", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(component));

    [Fact]
    public async Task AListItemsDrawnHandlerRaisesNothingWhileDisabled()
    {
        var clicks = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(parameters => parameters
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => clicks++)));
        var earlier = GuardedClickOf(cut.Instance);

        // The positive control: the drawn handler raises while the item is enabled.
        await cut.InvokeAsync(() => earlier.InvokeAsync());
        Assert.Equal(1, clicks);

        cut.Render(parameters => parameters.Add(p => p.Disabled, true));
        await cut.InvokeAsync(() => earlier.InvokeAsync());

        Assert.Equal(1, clicks);
    }
}
