using System.Globalization;
using System.Runtime.InteropServices;

namespace Quasar.Ui;

/// <summary>
/// An RGBA color that reads and writes the CSS color text Quasar stores in
/// branding settings and plugin configuration.
/// </summary>
/// <remarks>
/// <see cref="TryParse"/> accepts <c language="text">#rgb</c>, <c language="text">#rgba</c>, <c language="text">#rrggbb</c>,
/// <c language="text">#rrggbbaa</c>, and <c language="text">rgb()</c> or <c language="text">rgba()</c> with comma or space
/// separated numbers, percentages, and an alpha given as a number from 0 to 1 or
/// as a percentage. Components outside their range are clamped, as CSS does.
/// Output is lower-case <c language="text">#rrggbb</c>, or <c language="text">#rrggbbaa</c> when the color is not fully
/// opaque. Text already in that form round-trips unchanged; a short form such as <c language="text">#abc</c> comes back as
/// <c language="text">#aabbcc</c>, and an alpha of <c language="text">ff</c> is left out.
/// The parser is lenient about the parts around the numbers: <c language="text">rgb()</c> and <c language="text">rgba()</c> are
/// interchangeable (three or four numbers are read in either), commas, spaces and a slash may be mixed, and empty entries
/// (a trailing comma) are skipped, so some text that CSS itself would refuse is read. The color it gives is the one the
/// numbers name. <c language="csharp">default(QuasarColor)</c> is fully transparent black (alpha 0), not opaque black; use
/// <c language="csharp">new QuasarColor(0, 0, 0)</c> for black.
/// </remarks>
/// <param name="R">Red, 0 to 255.</param>
/// <param name="G">Green, 0 to 255.</param>
/// <param name="B">Blue, 0 to 255.</param>
/// <param name="A">Alpha, 0 (transparent) to 255 (opaque).</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct QuasarColor(byte R, byte G, byte B, byte A = 255)
{
    /// <summary>True when the color is not fully opaque.</summary>
    public bool HasAlpha => A != 255;

    /// <summary>Returns this color with another alpha.</summary>
    public QuasarColor WithAlpha(byte alpha) => this with { A = alpha };

    /// <summary>The opaque form, for example <c language="text">#00c0fd</c>. Alpha is not included.</summary>
    public string ToHex() => "#" + Hex(R) + Hex(G) + Hex(B);

    /// <summary>The form that includes alpha, for example <c language="text">#00c0fd33</c>.</summary>
    public string ToHexA() => ToHex() + Hex(A);

    private static string Hex(byte value) => value.ToString("x2", CultureInfo.InvariantCulture);

    /// <summary>
    /// The shortest form that keeps every channel: <see cref="ToHex"/> for an
    /// opaque color, otherwise <see cref="ToHexA"/>.
    /// </summary>
    public string ToCss() => HasAlpha ? ToHexA() : ToHex();

    /// <inheritdoc />
    public override string ToString() => ToCss();

    /// <summary>Parses CSS color text, or throws <see cref="FormatException"/>.</summary>
    public static QuasarColor Parse(string text) =>
        TryParse(text, out var color)
            ? color
            : throw new FormatException($"'{text}' is not a color Quasar understands.");

    /// <summary>Parses CSS color text. Returns false when it is not a supported color.</summary>
    public static bool TryParse(string? text, out QuasarColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var value = text.Trim();
        if (value[0] == '#')
            return TryParseHex(value.AsSpan(1), out color);

        var open = value.IndexOf('(', StringComparison.Ordinal);
        if (open < 0 || value[^1] != ')')
            return false;

        var function = value[..open].Trim();
        var hasAlphaFunction = function.Equals("rgba", StringComparison.OrdinalIgnoreCase);
        if (!hasAlphaFunction && !function.Equals("rgb", StringComparison.OrdinalIgnoreCase))
            return false;

        var parts = value[(open + 1)..^1]
            .Split([',', ' ', '/', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is not (3 or 4))
            return false;

        if (!TryChannel(parts[0], out var red)
            || !TryChannel(parts[1], out var green)
            || !TryChannel(parts[2], out var blue))
        {
            return false;
        }

        byte alpha = 255;
        if (parts.Length == 4 && !TryAlpha(parts[3], out alpha))
            return false;

        color = new QuasarColor(red, green, blue, alpha);
        return true;
    }

    private static bool TryParseHex(ReadOnlySpan<char> digits, out QuasarColor color)
    {
        color = default;
        if (digits.Length is not (3 or 4 or 6 or 8))
            return false;

        foreach (var digit in digits)
        {
            if (!Uri.IsHexDigit(digit))
                return false;
        }

        var shortForm = digits.Length is 3 or 4;
        var hasAlpha = digits.Length is 4 or 8;
        color = new QuasarColor(
            HexChannel(digits, 0, shortForm),
            HexChannel(digits, 1, shortForm),
            HexChannel(digits, 2, shortForm),
            hasAlpha ? HexChannel(digits, 3, shortForm) : (byte)255);
        return true;
    }

    private static byte HexChannel(ReadOnlySpan<char> digits, int index, bool shortForm)
    {
        var step = shortForm ? 1 : 2;
        var number = byte.Parse(digits.Slice(index * step, step), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return shortForm ? (byte)(number * 17) : number;
    }

    private static bool TryChannel(string text, out byte value)
    {
        value = 0;
        if (text.EndsWith('%'))
        {
            if (!double.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) || !double.IsFinite(percent))
                return false;
            value = ToByte(percent / 100 * 255);
            return true;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            return false;

        value = ToByte(number);
        return true;
    }

    private static bool TryAlpha(string text, out byte value)
    {
        value = 255;
        if (text.EndsWith('%'))
        {
            if (!double.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) || !double.IsFinite(percent))
                return false;
            value = ToByte(percent / 100 * 255);
            return true;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction) || !double.IsFinite(fraction))
            return false;

        value = ToByte(fraction * 255);
        return true;
    }

    private static byte ToByte(double number)
    {
        if (double.IsNaN(number))
            return 0;
        return (byte)Math.Clamp(Math.Round(number, MidpointRounding.AwayFromZero), 0, 255);
    }
}
