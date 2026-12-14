using System.Buffers;
using System.Globalization;
using System.Text;

namespace Quasar.Ui.Components;

/// <summary>Writes cells and file names for the table's CSV export.</summary>
internal static class QuasarCsv
{
    /// <summary>
    /// One cell, quoted when it needs it. A cell that a spreadsheet would run as a formula (it starts
    /// with <c language="text">=</c>, <c language="text">@</c>, a tab, a carriage return, or a plus or minus sign
    /// that does not begin a number) gets a leading apostrophe, so opening the file cannot run
    /// something the data put there. A part of the cell that follows a semicolon, a tab or a line break is checked the same
    /// way, and a cell that holds a comma, a semicolon, a tab, a quote or a line break is put in quotes.
    /// </summary>
    /// <remarks>
    /// A spreadsheet whose list separator is a semicolon (Excel in German or French, for example) reads this comma-separated
    /// file with the commas as text and splits each line at the semicolons, and at line breaks, without regard to the quotes
    /// (they only count at the start of what it sees as a cell). So the quotes alone do not keep such a part in one cell, and
    /// each part is defused where it could start a cell.
    /// </remarks>
    public static string Cell(string? value)
    {
        var text = Defuse(value ?? string.Empty);
        return text.AsSpan().IndexOfAny(QuotedCharacters) >= 0
            ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : text;
    }

    // A cell with one of these is quoted, so it stays one cell where the comma is the separator.
    private static readonly SearchValues<char> QuotedCharacters = SearchValues.Create(",;\"\t\r\n");

    // Where a spreadsheet with another list separator, or one that splits on tabs, can start a new cell inside this one.
    private static readonly SearchValues<char> PartBreaks = SearchValues.Create(";\t\r\n");

    private static string Defuse(string text)
    {
        var lead = StartsLikeFormula(text);
        var first = text.AsSpan().IndexOfAny(PartBreaks);
        if (first < 0)
            return lead ? "'" + text : text;

        var result = new StringBuilder(text.Length + 4);
        if (lead)
            result.Append('\'');

        result.Append(text, 0, first + 1);
        var start = first + 1;
        while (start <= text.Length)
        {
            var rest = text.AsSpan(start);
            var next = rest.IndexOfAny(PartBreaks);
            var part = next < 0 ? rest : rest[..(next + 1)];

            // The part up to the next break (the break itself cannot start a formula, and is not part of the check).
            if (StartsLikeFormula(next < 0 ? part : part[..^1]))
                result.Append('\'');

            result.Append(part);
            if (next < 0)
                break;

            start += next + 1;
        }

        return result.ToString();
    }

    /// <summary>One cell of tab-separated text for the clipboard. Tabs and line breaks become spaces, and a formula start is defused the same way as in a file, including after a semicolon: a spreadsheet that splits copied text at the list separator then cannot start a formula in a later part.</summary>
    public static string TsvCell(string? value)
    {
        var text = (value ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        var defused = Defuse(text);

        // A cell with a quote in it is quoted, or a spreadsheet would read the quote as the start of a long cell.
        return defused.Contains('"', StringComparison.Ordinal) ? "\"" + defused.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : defused;
    }

    // Both separators on every operating system.
    private static readonly char[] PathSeparators = ['/', '\\'];

    // The characters Windows refuses in a file name (control characters are checked separately), the strictest of the
    // systems a browser saves on.
    private static readonly SearchValues<char> ForbiddenInFileNames = SearchValues.Create("\"<>|:*?\\/");

    /// <summary>A safe file name ending in .csv. Folders, odd characters and empty names are replaced.</summary>
    public static string FileName(string? requested)
    {
        // The same rules on every operating system: Path.GetFileName and Path.GetInvalidFileNameChars follow the one the
        // code runs on (on Linux a backslash is not a separator and almost every character is allowed), but the name is
        // saved by a browser on any of them. So the name is the last part after a '/' or a '\', without a drive
        // designator, and the characters Windows forbids are replaced.
        var trimmed = (requested ?? string.Empty).Trim();
        var start = trimmed.LastIndexOfAny(PathSeparators) + 1;
        var name = trimmed.AsSpan(start);
        if (start == 0 && name.Length >= 2 && name[1] == ':' && char.IsAsciiLetter(name[0]))
            name = name[2..];

        // Control characters, line and paragraph separators and invisible format characters (text-direction overrides such
        // as U+202E among them, which can make "report<RLO>vsc.exe.csv" look like it ends in another extension; and the tag
        // characters above U+FFFF) are replaced too, as is half of a character made of two halves. The name is read one whole
        // character at a time, so a character made of two halves is judged as one.
        var clean = new StringBuilder(name.Length);
        while (!name.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(name, out var rune, out var used) != OperationStatus.Done || IsUnsafeInFileName(rune))
                clean.Append('_');
            else
                clean.Append(name[..used]);

            name = name[used..];
        }

        var result = clean.ToString().Trim('.', ' ');
        if (result.Length == 0 || string.Equals(clean.ToString(), ".csv", StringComparison.OrdinalIgnoreCase))
            result = "export";
        else if (IsReservedDeviceName(result))
            result = "_" + result;

        // Cut without splitting a character made of two halves.
        if (result.Length > 100)
            result = result[..(char.IsHighSurrogate(result[99]) ? 99 : 100)].TrimEnd('.', ' ');

        return result.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? result : result + ".csv";
    }

    // Windows refuses these names, with or without an extension (CON.csv too), so a browser would rename or refuse the download.
    private static bool IsReservedDeviceName(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        if (stem.Length is 3 && (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Console aliases are device names too, with or without an extension.
        if (stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase))
            return true;

        // Windows treats the superscript digits in COM¹ and LPT² as 1 and 2.
        var normalized = stem.Replace('¹', '1').Replace('²', '2').Replace('³', '3');
        return normalized.Length is 4 && normalized[3] is >= '1' and <= '9'
            && (normalized.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || normalized.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
    }

    // Control characters, line and paragraph separators, invisible format characters and the characters Windows refuses.
    private static bool IsUnsafeInFileName(Rune rune)
    {
        if (rune.IsBmp && ForbiddenInFileNames.Contains((char)rune.Value))
            return true;

        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format;
    }

    // Quotes before a formula do not stop it: a spreadsheet that splits at a semicolon without regard to the quotes reads a
    // part such as "=1+1 with the quotes still in front, so they are looked past.
    private static bool StartsLikeFormula(ReadOnlySpan<char> text)
    {
        text = text.TrimStart('"');
        if (text.Length == 0)
            return false;

        return text[0] switch
        {
            '=' or '@' or '\t' or '\r' => true,
            '+' or '-' => !IsNumber(text),
            _ => false,
        };
    }

    // A signed number is data, not a formula: in the invariant form (-1.5) or in the reader's own (-1,5 or -1.234,50, the
    // way the cells are written), and with a trailing percent sign (-5%).
    private static bool IsNumber(ReadOnlySpan<char> text)
    {
        var number = text.TrimEnd('"');
        if (number.EndsWith("%", StringComparison.Ordinal))
            number = number[..^1];

        const NumberStyles Style = NumberStyles.Float | NumberStyles.AllowThousands;
        return decimal.TryParse(number, Style, CultureInfo.InvariantCulture, out _)
            || decimal.TryParse(number, Style, CultureInfo.CurrentCulture, out _);
    }
}
