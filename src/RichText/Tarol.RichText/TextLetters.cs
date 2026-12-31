using System.Buffers;
using System.Globalization;
using System.Text;

namespace Tarol.RichText;

/// <summary>
/// Which characters may stand in a text: only what somebody who approves it can see. Refused are control characters (PostgreSQL's jsonb
/// takes no U+0000), half pairs, marks that turn the reading direction, and everything that shows nothing.
/// </summary>
internal static class TextLetters
{
    /// <summary>The first character that can't stay, as <c>U+200B</c>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="breaks">Whether <c>\n</c> and <c>\t</c> may stand in it.</param>
    /// <returns><see langword="null"/> when all are fine.</returns>
    public static string? Refused(string text, bool breaks)
    {
        var before = default(Rune);
        for (var i = 0; i < text.Length;)
        {
            var whole = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var length) == OperationStatus.Done;
            if (!whole || (!(breaks && rune.Value is '\n' or '\t') && Hidden(rune, before.Value)))
                return string.Create(CultureInfo.InvariantCulture, $"U+{(whole ? rune.Value : text[i]):X4}");
            before = rune;
            i += length;
        }

        return null;
    }

    private static bool Hidden(Rune rune, int before) => rune.Value switch
    {
        // these join letters or the parts of an emoji: they say something there, and nothing between Latin letters
        0x200c or 0x200d => before is < 0x0590 or 0x200c or 0x200d,
        // "as a sign" and "as a picture", behind a sign or a digit (as in 1 on a key)
        0xfe0e or 0xfe0f => !(before >= 0x2000 || before is '#' or '*' or '\u00a9' or '\u00ae' or (>= '0' and <= '9')) || before is 0xfe0e or 0xfe0f,
        // fillers that count as letters or signs, other variants, a picture's stand-in, and what is no character
        // (U+2065 and U+FFF0 to U+FFF8 are none yet, and reserved for ones that show nothing)
        0x034f or 0x115f or 0x1160 or 0x17b4 or 0x17b5 or (>= 0x180b and <= 0x180f) or 0x2065 or 0x2800 or 0x3164 or 0xffa0 or (>= 0xfe00 and <= 0xfe0d)
            or (>= 0xfff0 and <= 0xfff8) or 0xfffc or (>= 0xfdd0 and <= 0xfdef) or (>= 0xe0000 and <= 0xe0fff) => true,
        var c => (c & 0xfffe) == 0xfffe || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator,
    };
}
