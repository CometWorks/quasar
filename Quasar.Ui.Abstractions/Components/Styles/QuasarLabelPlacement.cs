namespace Quasar.Ui;

/// <summary>
/// Where a checkbox, switch or radio button puts its label relative to the control. The values are logical:
/// <see cref="Start"/> is the left in a left-to-right language and the right in a right-to-left one.
/// </summary>
public enum QuasarLabelPlacement
{
    /// <summary>The label follows the control. This is the default.</summary>
    End,

    /// <summary>The label comes before the control.</summary>
    Start,

    /// <summary>The label sits above the control.</summary>
    Top,

    /// <summary>The label sits below the control.</summary>
    Bottom,
}
