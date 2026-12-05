using System.Globalization;
using System.Text.RegularExpressions;
using CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Shared.Lobby;

/// <summary>Reads a lobby position typed or pasted by an administrator, in the dashboard and the CLI.</summary>
internal static partial class LobbyPositionText
{
    // Space Engineers copies a GPS marker as "GPS:Name:X:Y:Z:#AARRGGBB:" (older builds omit the colour).
    [GeneratedRegex(@"GPS:[^:\r\n]*:([^:]+):([^:]+):([^:\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Gps();

    /// <summary>Reads the first GPS marker in the text, or three numbers separated by commas, semicolons or spaces.</summary>
    internal static LobbyPosition? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var gps = Gps().Match(text);
        string[] parts = gps.Success ? [gps.Groups[1].Value, gps.Groups[2].Value, gps.Groups[3].Value]
            : text.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3) return null;
        var values = new double[3];
        for (var i = 0; i < 3; i++)
            if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
                return null;
        return new(values[0], values[1], values[2]);
    }
}
