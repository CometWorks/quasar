using Quasar.Ui.Components;

namespace Quasar.Ui;

/// <summary>The side of its trigger on which a floating panel, such as a menu or a tooltip, opens.</summary>
/// <remarks>
/// <see cref="Start"/> and <see cref="End"/> follow the reading direction, so a panel that opens
/// at the start sits on the left in English and on the right in Arabic. A panel that would leave the
/// window flips to the other side.
/// </remarks>
public enum QuasarPlacement
{
    /// <summary>Below the trigger.</summary>
    Bottom = 0,

    /// <summary>Above the trigger.</summary>
    Top = 1,

    /// <summary>Before the trigger, in the reading direction.</summary>
    Start = 2,

    /// <summary>After the trigger, in the reading direction.</summary>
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
