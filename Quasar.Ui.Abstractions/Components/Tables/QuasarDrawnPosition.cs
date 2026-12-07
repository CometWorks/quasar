namespace Quasar.Ui.Components;

/// <summary>
/// The key of a drawn row or record whose own key is missing or already used in the same drawn set: its position. Blazor
/// throws while drawing when two siblings have the same key, so such rows are matched by position for that render.
/// </summary>
internal readonly record struct QuasarDrawnPosition(int Index);
