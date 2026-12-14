using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Quasar.Ui.Components;

/// <summary>
/// Draws its content when this component renders, not when its parent builds its tree. A parent that
/// lists children whose parameters change in the same pass uses it so the content reads their new values.
/// </summary>
internal sealed class QuasarDeferred : ComponentBase
{
    /// <summary>What to draw.</summary>
    [Parameter] public RenderFragment? Content { get; set; }

    /// <inheritdoc />
    protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, Content);
}
