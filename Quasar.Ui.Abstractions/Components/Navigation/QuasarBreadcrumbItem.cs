namespace Quasar.Ui.Components;

/// <summary>One step of a breadcrumb trail.</summary>
/// <param name="Text">Visible text.</param>
/// <param name="Href">Link target. Leave it empty for a step that is not a link. Unsafe schemes are not rendered as links.</param>
public sealed record QuasarBreadcrumbItem(string Text, string? Href = null);
