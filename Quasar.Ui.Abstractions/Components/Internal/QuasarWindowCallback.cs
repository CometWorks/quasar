using Microsoft.JSInterop;

namespace Quasar.Ui.Components;

/// <summary>What the browser calls when a windowed table scrolls or is resized.</summary>
/// <typeparam name="T">Row type.</typeparam>
internal sealed class QuasarWindowCallback<T>(QuasarDataGrid<T> grid)
{
    /// <summary>Reports the scroll position and the size of the scroll container, along the table's axis.</summary>
    /// <param name="offset">How far the container has scrolled.</param>
    /// <param name="size">The size of the container.</param>
    [JSInvokable]
    public Task OnWindowScroll(double offset, double size) => grid.HandleScrollAsync(offset, size);
}
