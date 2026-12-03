namespace Quasar.Ui.Components;

/// <summary>
/// Constant class names for tones that do not belong to a <see cref="QuasarStyledComponent"/>. Every method is a
/// <c>switch</c> over string literals, so it allocates nothing.
/// </summary>
internal static class QuasarToneClasses
{
    /// <summary>
    /// The class that tones a whole section: it sets only <c language="css">--quasar-accent</c>, which controls without a
    /// colour of their own pick up. It never sets a text colour.
    /// </summary>
    internal static string? Section(QuasarTone? tone) => tone switch
    {
        QuasarTone.Primary => "quasar-section-tone-primary",
        QuasarTone.Secondary => "quasar-section-tone-secondary",
        QuasarTone.Info => "quasar-section-tone-info",
        QuasarTone.Success => "quasar-section-tone-success",
        QuasarTone.Warning => "quasar-section-tone-warning",
        QuasarTone.Error => "quasar-section-tone-error",
        _ => null,
    };

    /// <summary>The class that tones the icon of a list item.</summary>
    internal static string? ListItemIcon(QuasarTone? tone) => tone switch
    {
        QuasarTone.Primary => "quasar-list-item-icon-tone-primary",
        QuasarTone.Secondary => "quasar-list-item-icon-tone-secondary",
        QuasarTone.Info => "quasar-list-item-icon-tone-info",
        QuasarTone.Success => "quasar-list-item-icon-tone-success",
        QuasarTone.Warning => "quasar-list-item-icon-tone-warning",
        QuasarTone.Error => "quasar-list-item-icon-tone-error",
        _ => null,
    };
}
