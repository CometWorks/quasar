using Microsoft.AspNetCore.Components;

namespace Quasar.Ui.Components;

/// <summary>One tab rendered by <see cref="QuasarTabs"/>.</summary>
/// <param name="Id">Stable identifier used for the active tab and ARIA wiring.</param>
/// <param name="Title">Visible tab label.</param>
/// <param name="Content">Panel content.</param>
public sealed record QuasarTabItem(string Id, string Title, RenderFragment Content)
{
    /// <summary>Optional icon shown before the title, for example one of <see cref="QuasarIcons"/>.</summary>
    public string? Icon { get; init; }

    /// <summary>Optional short text shown after the title, such as a count of new items.</summary>
    public string? Badge { get; init; }

    /// <summary>
    /// Optional text shown in a tooltip on hover and on keyboard focus, and read as the tab's description.
    /// Only a tab that has tooltip text gets a tooltip element.
    /// </summary>
    public string? Tooltip { get; init; }

    /// <summary>
    /// Turns the tab off. A disabled tab stays in the keyboard order and is announced as disabled, so keyboard
    /// and screen reader users can find it and read why; it just cannot be opened or closed.
    /// </summary>
    public bool Disabled { get; init; }

    /// <summary>
    /// Why the tab is disabled, shown as its tooltip and read as its description while it is disabled.
    /// <see cref="Tooltip"/> is used when this is not set.
    /// </summary>
    public string? DisabledReason { get; init; }

    /// <summary>Extra CSS classes for this tab's panel.</summary>
    public string? Class { get; init; }

    /// <summary>Keeps this tab's content rendered, hidden, while another tab is active.</summary>
    public bool KeepAlive { get; init; }

    /// <summary>Set for a tab declared with <see cref="QuasarTabPanel"/>: the panel draws its own content.</summary>
    internal bool Panel { get; init; }
}
