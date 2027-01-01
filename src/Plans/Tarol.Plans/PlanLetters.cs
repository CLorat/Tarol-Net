using System.Buffers;
using System.Globalization;
using System.Text;

namespace Tarol.Plans;

/// <summary>Which characters may stand in a name: what somebody can see.</summary>
internal static class PlanLetters
{
    /// <summary>Half a surrogate pair: JSON can write it (<c>"\ud800"</c>), no text can hold it.</summary>
    public static bool IsBroken(string text)
    {
        for (var rest = text.AsSpan(); !rest.IsEmpty;)
        {
            if (Rune.DecodeFromUtf16(rest, out _, out var length) != OperationStatus.Done)
                return true;
            rest = rest[length..];
        }

        return false;
    }

    /// <summary>The first character that can't stay, as <c>U+200B</c>: control characters (PostgreSQL's jsonb takes no U+0000), marks that turn the reading direction, what shows nothing.</summary>
    public static string? Hidden(string name)
    {
        foreach (var rune in name.EnumerateRunes())
            // two of them join letters of some scripts and the parts of an emoji
            if (rune.Value is not (0x200c or 0x200d) && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return string.Create(CultureInfo.InvariantCulture, $"U+{rune.Value:X4}");
        return null;
    }
}
