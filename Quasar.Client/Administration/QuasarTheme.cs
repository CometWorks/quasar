using System.Text;
using Quasar.Models;

namespace Quasar.Services;

/// <summary>Turns the persisted palette into the dashboard's native CSS tokens.</summary>
public static class QuasarTheme
{
    // Accepts the hex and rgb()/rgba() formats older themes stored. Normalize before
    // placing a value in a CSS declaration.
    public static string NormalizeColor(string value, string fallback) =>
        QuasarColor.TryParse(value, out var color)
            ? color.ToHexA()
            : QuasarColor.ParseOr(fallback, new QuasarColor(0, 0, 0)).ToHexA();

    public static string BuildCss(ThemePalette palette, bool isDark)
    {
        var fallback = isDark ? ThemePalette.QuasarDark() : ThemePalette.QuasarLight();
        var css = new StringBuilder();
        css.Append("--quasar-palette-primary:").Append(NormalizeColor(palette.Primary, fallback.Primary)).Append(';');
        css.Append("--quasar-palette-primary-contrast-text:").Append(NormalizeColor(palette.PrimaryContrastText, fallback.PrimaryContrastText)).Append(';');
        css.Append("--quasar-palette-secondary:").Append(NormalizeColor(palette.Secondary, fallback.Secondary)).Append(';');
        css.Append("--quasar-palette-secondary-contrast-text:").Append(NormalizeColor(palette.SecondaryContrastText, fallback.SecondaryContrastText)).Append(';');
        css.Append("--quasar-palette-hover-background:").Append(NormalizeColor(palette.HoverBackground, fallback.HoverBackground)).Append(';');
        css.Append("--quasar-palette-hover-contrast-text:").Append(NormalizeColor(palette.HoverContrastText, fallback.HoverContrastText)).Append(';');
        css.Append("--quasar-palette-background:").Append(NormalizeColor(palette.Background, fallback.Background)).Append(';');
        css.Append("--quasar-palette-background-gray:").Append(NormalizeColor(palette.BackgroundGray, fallback.BackgroundGray)).Append(';');
        css.Append("--quasar-palette-surface:").Append(NormalizeColor(palette.Surface, fallback.Surface)).Append(';');
        css.Append("--quasar-palette-drawer-background:").Append(NormalizeColor(palette.DrawerBackground, fallback.DrawerBackground)).Append(';');
        css.Append("--quasar-palette-drawer-text:").Append(NormalizeColor(palette.DrawerText, fallback.DrawerText)).Append(';');
        css.Append("--quasar-palette-drawer-icon:").Append(NormalizeColor(palette.DrawerIcon, fallback.DrawerIcon)).Append(';');
        css.Append("--quasar-palette-appbar-background:").Append(NormalizeColor(palette.AppbarBackground, fallback.AppbarBackground)).Append(';');
        css.Append("--quasar-palette-appbar-text:").Append(NormalizeColor(palette.AppbarText, fallback.AppbarText)).Append(';');
        css.Append("--quasar-palette-text-primary:").Append(NormalizeColor(palette.TextPrimary, fallback.TextPrimary)).Append(';');
        css.Append("--quasar-palette-text-secondary:").Append(NormalizeColor(palette.TextSecondary, fallback.TextSecondary)).Append(';');
        css.Append("--quasar-palette-lines-default:").Append(NormalizeColor(palette.LinesDefault, fallback.LinesDefault)).Append(';');
        css.Append("--quasar-palette-lines-inputs:").Append(NormalizeColor(palette.LinesInputs, fallback.LinesInputs)).Append(';');
        css.Append("--quasar-palette-table-lines:").Append(NormalizeColor(palette.TableLines, fallback.TableLines)).Append(';');
        css.Append("--quasar-palette-divider:").Append(NormalizeColor(palette.Divider, fallback.Divider)).Append(';');
        css.Append("--quasar-palette-divider-light:").Append(NormalizeColor(palette.DividerLight, fallback.DividerLight)).Append(';');
        css.Append("--quasar-palette-info:").Append(NormalizeColor(palette.Info, fallback.Info)).Append(';');
        css.Append("--quasar-palette-info-contrast-text:").Append(NormalizeColor(palette.InfoContrastText, fallback.InfoContrastText)).Append(';');
        css.Append("--quasar-palette-success:").Append(NormalizeColor(palette.Success, fallback.Success)).Append(';');
        css.Append("--quasar-palette-success-contrast-text:").Append(NormalizeColor(palette.SuccessContrastText, fallback.SuccessContrastText)).Append(';');
        css.Append("--quasar-palette-warning:").Append(NormalizeColor(palette.Warning, fallback.Warning)).Append(';');
        css.Append("--quasar-palette-warning-contrast-text:").Append(NormalizeColor(palette.WarningContrastText, fallback.WarningContrastText)).Append(';');
        css.Append("--quasar-palette-error:").Append(NormalizeColor(palette.Error, fallback.Error)).Append(';');
        css.Append("--quasar-palette-error-contrast-text:").Append(NormalizeColor(palette.ErrorContrastText, fallback.ErrorContrastText)).Append(';');
        css.Append("--quasar-hover-list-background:").Append(NormalizeColor(palette.HoverBackground, fallback.HoverBackground)).Append(';');
        css.Append("--quasar-hover-list-text:").Append(NormalizeColor(palette.HoverContrastText, fallback.HoverContrastText)).Append(';');
        return css.ToString();
    }
}
