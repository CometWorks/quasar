namespace Quasar.Ui.Components;

/// <summary>
/// Allows relative links and the small set of absolute schemes Quasar uses.
/// </summary>
internal static class QuasarUrlSafety
{
    /// <summary>
    /// Writes <paramref name="message"/> as a warning once for the component instance that calls it: when its address is
    /// refused, and again only after the address was accepted in between. <paramref name="reported"/> is the instance's own flag, so
    /// two instances each write one line. The message never holds the address, which can carry a secret.
    /// </summary>
    internal static void WarnWhileRefused(bool refused, QuasarWarnings warnings, string message, ref bool reported)
    {
        if (!refused)
        {
            reported = false;
            return;
        }

        if (reported)
            return;

        reported = true;
        warnings.Warning(message);
    }

    public static bool IsSafeHref(string? href)
    {
        if (string.IsNullOrWhiteSpace(href))
            return false;

        var value = href.Trim();
        if (value.Length == 0 || value.Any(character => character < ' '))
            return false;
        if (value.StartsWith("//", StringComparison.Ordinal) ||
            value.Contains('\\', StringComparison.Ordinal))
            return false;
        if (value[0] is '/' or '#' or '?')
            return true;

        // A colon is a scheme separator only in the part before the first '/', '?' or '#': 'servers?filter=a:b' and
        // 'docs/a:b' are relative addresses, while 'javascript:alert(1)//x' has its scheme before the first '/'.
        var end = value.IndexOfAny(['/', '?', '#']);
        var head = end < 0 ? value : value[..end];
        if (!head.Contains(':', StringComparison.Ordinal))
            return true;

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals("tel", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>True for an absolute http(s) address, which the browser fetches from another site.</summary>
    public static bool IsRemote(string? source) =>
        Uri.TryCreate(source?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    /// <summary>An image source: a safe address that is a relative path or an http(s) address.</summary>
    public static bool IsSafeImageSource(string? source) =>
        IsSafeHref(source)
        && !source!.Trim().StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
        && !source.Trim().StartsWith("tel:", StringComparison.OrdinalIgnoreCase);
}
