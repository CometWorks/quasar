using System.Globalization;

namespace Quasar.Services;

/// <summary>
/// An RGBA color parsed from the formats Quasar accepts in themes and plugin settings:
/// <c>#rgb</c>, <c>#rgba</c>, <c>#rrggbb</c> and <c>#rrggbbaa</c> (the <c>#</c> is optional),
/// and <c>rgb(r, g, b)</c> or <c>rgba(r, g, b, a)</c> with an alpha from 0 to 1.
/// </summary>
public readonly record struct QuasarColor(byte R, byte G, byte B, byte A = 255)
{
    /// <summary>Parses <paramref name="text"/>, returning false when it is not a supported color.</summary>
    public static bool TryParse(string? text, out QuasarColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var value = text.Trim();
        if (value.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
            return TryParseFunction(value, out color);

        if (value.StartsWith('#'))
            value = value[1..];

        if (value.Length is 3 or 4)
            value = string.Concat(value.Select(digit => new string(digit, 2)));

        if (value.Length is not (6 or 8) || !value.All(Uri.IsHexDigit))
            return false;

        var r = Hex(value, 0);
        var g = Hex(value, 2);
        var b = Hex(value, 4);
        var a = value.Length == 8 ? Hex(value, 6) : (byte)255;
        color = new QuasarColor(r, g, b, a);
        return true;
    }

    /// <summary>Parses <paramref name="text"/>, or <paramref name="fallback"/> when it is invalid.</summary>
    public static QuasarColor ParseOr(string? text, QuasarColor fallback) =>
        TryParse(text, out var color) ? color : fallback;

    /// <summary>Lower-case <c>#rrggbb</c>, without alpha.</summary>
    public string ToHex() => $"#{R:x2}{G:x2}{B:x2}";

    /// <summary>Lower-case <c>#rrggbbaa</c>.</summary>
    public string ToHexA() => $"#{R:x2}{G:x2}{B:x2}{A:x2}";

    /// <summary><see cref="ToHex"/> when opaque, otherwise <see cref="ToHexA"/>.</summary>
    public string ToShortestHex() => A == 255 ? ToHex() : ToHexA();

    private static byte Hex(string value, int start) =>
        byte.Parse(value.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static bool TryParseFunction(string value, out QuasarColor color)
    {
        color = default;
        var open = value.IndexOf('(');
        if (open < 0 || !value.EndsWith(')'))
            return false;

        var name = value[..open].Trim().ToLowerInvariant();
        var parts = value[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries);
        if (!((name == "rgb" && parts.Length == 3) || (name == "rgba" && parts.Length == 4)))
            return false;

        var channels = new byte[3];
        for (var index = 0; index < 3; index++)
        {
            if (!int.TryParse(parts[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var channel)
                || channel is < 0 or > 255)
                return false;
            channels[index] = (byte)channel;
        }

        byte alpha = 255;
        if (parts.Length == 4)
        {
            if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction)
                || fraction is < 0 or > 1)
                return false;
            alpha = (byte)Math.Round(fraction * 255, MidpointRounding.AwayFromZero);
        }

        color = new QuasarColor(channels[0], channels[1], channels[2], alpha);
        return true;
    }
}
