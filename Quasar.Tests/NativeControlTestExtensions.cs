using AngleSharp.Dom;

namespace Quasar.Tests;

internal static class NativeControlTestExtensions
{
    /// <summary>
    /// Returns the menu a <c>QuasarMenu</c> trigger opens. The browser opens it through the
    /// Popover API without a Blazor handler, and bUnit always renders its items, so a test
    /// reads the menu instead of clicking the trigger.
    /// </summary>
    public static IElement OpenMenu(this IElement trigger)
    {
        var id = trigger.GetAttribute("popovertarget")
            ?? throw new InvalidOperationException("The element is not a menu trigger.");
        // bUnit renders each component into its own fragment, so search up from the trigger.
        for (INode? node = trigger.Parent; node is not null; node = node.Parent)
        {
            if (node is IParentNode parent && parent.QuerySelector($"[id='{id}']") is { } menu)
                return menu;
        }

        throw new InvalidOperationException($"Menu '{id}' is not rendered.");
    }

    /// <summary>
    /// The element's text without the text of <c>QuasarTooltip</c>s inside it. Native
    /// tooltips keep their text in the DOM, next to what they describe.
    /// </summary>
    public static string TextWithoutTooltips(this IElement element)
    {
        var copy = (IElement)element.Clone();
        foreach (var tip in copy.QuerySelectorAll(".quasar-tip-text").ToArray())
            tip.Remove();
        return copy.TextContent;
    }
}
