using Microsoft.AspNetCore.Components.Web;

namespace Quasar.Ui.Components;

/// <summary>A row click on a <see cref="QuasarTable{T}"/>.</summary>
/// <param name="Item">The clicked row.</param>
/// <param name="Index">The row's index on the current page.</param>
/// <param name="Mouse">The mouse details, including modifier keys.</param>
public sealed record QuasarTableRowClickEventArgs<T>(T Item, int Index, MouseEventArgs Mouse);
