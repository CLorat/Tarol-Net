using System.Globalization;
using System.Text;

namespace Tarol.Queries.Tests;

/// <summary>What a search by part of a text finds (queries.md §36): the same rows in memory and in PostgreSQL.</summary>
public static class TextCases
{
    /// <summary>The titles of the rows, each with the seller <c>Söder 1</c>, <c>Söder 2</c>, … .</summary>
    public static readonly string[] Titles =
    [
        "Blaue Übung", "übungsraum", "Ubung", "100 % Wolle", "100 Wolle", "a_b", "axb", @"C:\temp", "C:temp", "Café", "Cafe\u0301",
        "ΟΔΟΣ", "οδος", "οδοσ", "İstanbul", "istanbul", "STRASSE", "straße", "STRAẞE", "300 \u212a", "300 k", "ДОМ", "дом", "",
    ];

    /// <summary>A text and the titles that hold it.</summary>
    public static readonly (string Text, string[] Found)[] Searches =
    [
        ("übung", ["Blaue Übung", "übungsraum"]),
        ("ÜBUNG", ["Blaue Übung", "übungsraum"]),
        ("ubung", ["Ubung"]),                                       // an accent is a letter of its own
        ("ÜB", ["Blaue Übung", "übungsraum"]),
        ("0 % w", ["100 % Wolle"]),
        ("%", ["100 % Wolle"]),
        ("_", ["a_b"]),
        ("A_B", ["a_b"]),
        (@"\", [@"C:\temp"]),
        (@":\T", [@"C:\temp"]),
        ("CAFÉ", ["Café"]),                                          // composed and decomposed are not the same text
        ("cafe\u0301", ["Cafe\u0301"]),
        ("Σ", ["ΟΔΟΣ", "οδος", "οδοσ"]),
        ("οδος", ["ΟΔΟΣ", "οδος", "οδοσ"]),
        ("ΔΟΣ", ["ΟΔΟΣ", "οδος", "οδοσ"]),
        ("İ", ["İstanbul"]),
        ("stanbul", ["İstanbul", "istanbul"]),
        ("strasse", ["STRASSE"]),
        ("STRAẞE", ["straße", "STRAẞE"]),
        ("300 K", ["300 \u212a", "300 k"]),                          // the Kelvin sign
        ("ДО", ["ДОМ", "дом"]),
        ("e' OR 1=1 --", []),
        ("", Titles),                                                // nothing is searched
    ];

    /// <summary>Every letter with two cases below U+2C00 whatever the version of Unicode, sixteen to a text.</summary>
    public static IEnumerable<string> Alphabet()
    {
        var block = new StringBuilder();
        for (var c = '\u0041'; c < '\u2c00'; c++)
        {
            // Unicode added the two cases of these late
            if (char.GetUnicodeCategory(c) is not (UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter) || c is '\u0130' or >= '\u1c80' and <= '\u1c8a')
                continue;
            block.Append(c);
            if (block.Length < 16)
                continue;
            yield return block.ToString();
            block.Clear();
        }
        if (block.Length > 0)
            yield return block.ToString();
    }
}
