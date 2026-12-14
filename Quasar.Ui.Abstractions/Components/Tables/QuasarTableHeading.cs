using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Quasar.Ui.Components;

// Holds one column heading, so the table can key the heading and Blazor moves it, with the width a drag gave it, when the
// column moves. Internal: only the tables use it.
internal sealed class QuasarTableHeading : ComponentBase
{
    // The heading markup supplied by the column.
    [Parameter] public RenderFragment? Content { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, Content);
}
