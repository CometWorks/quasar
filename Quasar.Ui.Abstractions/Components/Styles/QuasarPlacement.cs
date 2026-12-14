using Quasar.Ui.Components;

namespace Quasar.Ui;

/// <summary>
/// The side of its trigger on which a floating panel, such as a menu or a tooltip, opens. It also gives the side on which
/// the bar of a <see cref="Quasar.Ui.Components.QuasarTabs"/> sits, where <see cref="Top"/> and <see cref="Bottom"/> put the
/// bar above or below the panels and <see cref="Start"/> and <see cref="End"/> give a side bar.
/// </summary>
/// <remarks>
/// <see cref="Start"/> and <see cref="End"/> follow the reading direction, so a panel that opens
/// at the start sits on the left in English and on the right in Arabic. A panel that would leave the
/// window flips to the other side.
/// </remarks>
public enum QuasarPlacement
{
    /// <summary>Below the trigger, or below the panels for a tab bar.</summary>
    Bottom = 0,

    /// <summary>Above the trigger, or above the panels for a tab bar.</summary>
    Top = 1,

    /// <summary>Before the trigger, in the reading direction, or at that side for a tab bar.</summary>
    Start = 2,

    /// <summary>After the trigger, in the reading direction, or at that side for a tab bar.</summary>
    End = 3,
}

/// <summary>Turns a placement and an alignment into the CSS anchor position of a floating panel.</summary>
internal static class QuasarPlacementCss
{
    /// <summary>
    /// The value of <c language="text">position-area</c>. The alignment says which edge of the trigger
    /// the panel lines up with: start, centered, or end.
    /// </summary>
    public static string Area(QuasarPlacement placement, QuasarAlign align)
    {
        // One keyword family, so a browser reads the whole value: block and inline, never top and inline together.
        var side = placement switch
        {
            QuasarPlacement.Top => "block-start",
            QuasarPlacement.Start => "inline-start",
            QuasarPlacement.End => "inline-end",
            _ => "block-end",
        };

        var vertical = placement is QuasarPlacement.Start or QuasarPlacement.End;
        return align switch
        {
            QuasarAlign.Center => side,
            QuasarAlign.End => side + (vertical ? " span-block-start" : " span-inline-start"),
            _ => side + (vertical ? " span-block-end" : " span-inline-end"),
        };
    }

    /// <summary>The inline style that applies a non-default placement, or null for the default.</summary>
    public static string? Style(QuasarPlacement placement, QuasarAlign align) =>
        placement == QuasarPlacement.Bottom && align == QuasarAlign.Start
            ? null
            : ";--quasar-pos-area:" + Area(placement, align);
}
