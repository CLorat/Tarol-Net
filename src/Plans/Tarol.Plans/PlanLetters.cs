using System.Buffers;
using System.Text;

namespace Tarol.Plans;

/// <summary>Whether a name is text at all. Which characters may stand in one is <c>TextLetters</c>' business, as for a formatted text.</summary>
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
}
