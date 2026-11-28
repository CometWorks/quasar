using System.Text;

namespace Quasar.Ui.Components;

/// <summary>
/// Formats text to a fixed pattern such as a phone number or a code, the same way
/// <see cref="QuasarMaskedField"/> does while the user types.
/// </summary>
/// <remarks>
/// In a mask, <c language="text">0</c> stands for a digit, <c language="text">a</c> for a
/// letter and <c language="text">*</c> for a letter or digit. Any other character is a
/// literal that is inserted for the user. Characters that do not fit the next slot
/// are skipped. Literals appear only when more input follows them, so deleting
/// back to a literal never leaves it stranded at the end.
/// </remarks>
public static class QuasarMask
{
    /// <summary>The number of slots, the places the user fills, in <paramref name="mask"/>.</summary>
    public static int SlotCount(string? mask) => mask?.Count(IsSlot) ?? 0;

    /// <summary>Formats <paramref name="text"/> to <paramref name="mask"/>.</summary>
    /// <param name="mask">The pattern.</param>
    /// <param name="text">Text typed or pasted. It may already contain some of the mask's literals.</param>
    public static string Apply(string? mask, string? text)
    {
        if (string.IsNullOrEmpty(mask))
            return text ?? string.Empty;
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var result = new StringBuilder(mask.Length);
        var input = 0;
        var pendingLiterals = new StringBuilder();

        for (var position = 0; position < mask.Length; position++)
        {
            var token = mask[position];
            if (!IsSlot(token))
            {
                // Hold the literal until a character that needs it arrives.
                pendingLiterals.Append(token);
                if (input < text.Length && text[input] == token)
                    input++;
                continue;
            }

            while (input < text.Length && !Fits(token, text[input]))
                input++;

            if (input >= text.Length)
                break;

            result.Append(pendingLiterals).Append(text[input]);
            pendingLiterals.Clear();
            input++;
        }

        return result.ToString();
    }

    /// <summary>True when <paramref name="text"/> fills every slot of <paramref name="mask"/>.</summary>
    public static bool IsComplete(string? mask, string? text)
    {
        if (string.IsNullOrEmpty(mask))
            return !string.IsNullOrEmpty(text);

        var lastSlot = mask.AsSpan().LastIndexOfAny('0', 'a', '*');
        // A formatted value lines up with the mask character for character, so the
        // last slot is filled exactly when the value reaches past it.
        return lastSlot >= 0 && Apply(mask, text).Length > lastSlot;
    }

    private static bool IsSlot(char token) => token is '0' or 'a' or '*';

    private static bool Fits(char token, char value) => token switch
    {
        '0' => char.IsAsciiDigit(value),
        'a' => char.IsAsciiLetter(value),
        '*' => char.IsAsciiLetterOrDigit(value),
        _ => false,
    };
}
