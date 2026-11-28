using Microsoft.JSInterop;

namespace Quasar.Ui.Components;

/// <summary>What the browser calls when a windowed list box scrolls or is resized.</summary>
/// <param name="onScroll">Receives how far the list has scrolled and the size of the list, along its axis.</param>
internal sealed class QuasarListboxCallback(Func<double, double, Task> onScroll)
{
    /// <summary>Reports the scroll position and the size of the scrolling list.</summary>
    /// <param name="offset">How far the list has scrolled.</param>
    /// <param name="size">The size of the list.</param>
    [JSInvokable]
    public Task OnWindowScroll(double offset, double size) => onScroll(offset, size);
}
