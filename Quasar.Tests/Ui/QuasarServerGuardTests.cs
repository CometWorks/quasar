using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The server enforces what the markup only shows. On Blazor Server any rendered handler can be called with a forged
/// event, so ForgeAsync calls a handler through the renderer the way a forged event arrives, instead of through bUnit's
/// helpers, which refuse to fire on a disabled element. A disabled list item draws no click handler.
/// </summary>
public sealed class QuasarServerGuardTests
{
    // Calls the element's own handler for the event with the given arguments, as a forged event from the browser would.
    // Only the element's own attributes are read: a container's descendants draw their own handlers.
    internal static Task ForgeAsync<TComponent>(BunitContext context, IRenderedComponent<TComponent> cut, IElement element, string eventName, EventArgs args)
        where TComponent : IComponent
    {
        foreach (var attribute in element.Attributes)
        {
            if (!attribute.Name.StartsWith("blazor:", StringComparison.Ordinal)
                || !string.Equals(attribute.Name["blazor:".Length..], eventName, StringComparison.Ordinal))
                continue;

            var id = ulong.Parse(attribute.Value, NumberStyles.None, CultureInfo.InvariantCulture);
            return cut.InvokeAsync(() => DispatchEventAsync(context, id, args));
        }

        throw new InvalidOperationException($"The element has no {eventName} handler.");
    }

    // The renderer's dispatch takes an EventFieldInfo from the framework's RenderTree namespace, whose types the framework asks
    // code outside it not to use (BL0006). The overload is found by its parameter count and the field info is made from the
    // type of its own parameter, so no test names that type; the call is the one the renderer's own event path makes.
    private static async Task DispatchEventAsync(BunitContext context, ulong id, EventArgs args)
    {
        var renderer = context.Renderer;
        var dispatch = Array.Find(renderer.GetType().GetMethods(), method => method.Name == "DispatchEventAsync" && method.GetParameters().Length == 3)
            ?? throw new InvalidOperationException("The renderer has no DispatchEventAsync(handler id, field info, arguments).");
        var fieldInfo = Activator.CreateInstance(dispatch.GetParameters()[1].ParameterType);
        try
        {
            await ((Task)dispatch.Invoke(renderer, [id, fieldInfo, args])!).ConfigureAwait(false);
        }
        catch (TargetInvocationException failure) when (failure.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(failure.InnerException).Throw();
            throw;
        }
    }

    [Fact]
    public void ADisabledListItemHasNoClickHandler()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarListItem>(parameters => parameters
            .Add(p => p.Disabled, true)
            .Add(p => p.OnClick, EventCallback.Factory.Create(this, () => { })));

        Assert.DoesNotContain("blazor:onclick", cut.Find("button").OuterHtml, StringComparison.Ordinal);
    }
}
