using System.Globalization;
using System.Text;

namespace Tarol.RichText;

/// <summary>Compares lines word by word, for one comparison of two texts: they share one budget.</summary>
internal sealed class WordComparer
{
    /// <summary>The word pairs of one comparison. The table for them takes 8 MB at most.</summary>
    private const int Budget = 4_000_000;

    /// <summary>
    /// The characters of the looks a comparison says: each piece of a line has its own. With a large member of a newer version in it, many
    /// pieces would make an answer of gigabytes.
    /// </summary>
    private const long MaxLooks = 4_000_000;

    // each look, address and word is written once and is a number from then on: a line can have 60,000 words, and its look 100 kB
    private readonly Dictionary<string, int> _looks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _links = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Text, int Link), int> _words = [];

    private int _budget = Budget;
    private long _said = MaxLooks;

    /// <summary>Whether something was too long.</summary>
    public bool Rough { get; private set; }

    /// <summary>The run a word stands in, without its text.</summary>
    /// <param name="Number">The same for all runs that look alike.</param>
    /// <param name="Length">The characters of its JSON.</param>
    /// <param name="Run">The run.</param>
    private sealed record Look(int Number, int Length, TextRun Run);

    /// <param name="Number">What must be equal.</param>
    /// <param name="Look">Its look.</param>
    /// <param name="Shown">What is shown of it; none for a target or an own inline.</param>
    private readonly record struct Word(int Number, Look Look, string? Shown = null);

    private readonly record struct Piece(TextChange Op, Look Look, string? Text);

    public IReadOnlyList<TextRunChange> Compare(IReadOnlyList<TextRun> before, IReadOnlyList<TextRun> after)
    {
        List<Word> a = Split(before), b = Split(after);
        int start = 0, end = 0;
        while (start < a.Count && start < b.Count && a[start].Number == b[start].Number)
            start++;
        while (end < a.Count - start && end < b.Count - start && a[^(end + 1)].Number == b[^(end + 1)].Number)
            end++;

        var pieces = new Pieces();
        for (var i = 0; i < start; i++)
            Both(a[i], b[i]);
        Middle(a.GetRange(start, a.Count - start - end), b.GetRange(start, b.Count - start - end));
        for (var i = end; i > 0; i--)
            Both(a[^i], b[^i]);
        var changes = Tidy(pieces.ToList());
        _said -= changes.Sum(p => (long)p.Look.Length);
        if (_said < 0)
        {
            Rough = true;
            changes = Replaced(a, b);
        }

        return [.. changes.Select(p => new TextRunChange(p.Op, p.Text is null ? p.Look.Run : p.Look.Run with { Text = p.Text }))];

        void Both(Word x, Word y) => pieces.Add(x.Look.Number == y.Look.Number ? TextChange.Same : TextChange.Look, y.Look, y.Shown);

        void Middle(List<Word> old, List<Word> @new)
        {
            var (n, m) = (old.Count, @new.Count);
            if (n == 0 || m == 0 || (long)n * m > _budget)
            {
                Rough |= n > 0 && m > 0;
                Replaced(old, @new).ForEach(p => pieces.Add(p.Op, p.Look, p.Text));
                return;
            }

            // common[i, j]: how many words old from i and new from j have in common, in order. 16 bits are enough: n × m is at most the budget
            _budget -= n * m;
            var common = new ushort[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    common[i, j] = old[i].Number == @new[j].Number ? (ushort)(common[i + 1, j + 1] + 1) : Math.Max(common[i + 1, j], common[i, j + 1]);
            for (int i = 0, j = 0; i < n || j < m;)
            {
                if (i < n && j < m && old[i].Number == @new[j].Number)
                    Both(old[i++], @new[j++]);
                else if (i < n && (j == m || common[i + 1, j] >= common[i, j + 1]))
                    pieces.Add(TextChange.Removed, old[i].Look, old[i++].Shown);
                else
                    pieces.Add(TextChange.Added, @new[j].Look, @new[j++].Shown);
            }
        }
    }

    private static List<Piece> Replaced(List<Word> old, List<Word> @new)
    {
        var pieces = new Pieces();
        old.ForEach(w => pieces.Add(TextChange.Removed, w.Look, w.Shown));
        @new.ForEach(w => pieces.Add(TextChange.Added, w.Look, w.Shown));
        return pieces.ToList();
    }

    /// <summary>"old thing" → "new item" is easier to read than word by word: a single blank between two changes belongs to both.</summary>
    private static List<Piece> Tidy(List<Piece> changes)
    {
        var result = new Pieces();
        for (var i = 0; i < changes.Count;)
        {
            if (changes[i].Op is not (TextChange.Added or TextChange.Removed))
            {
                result.Add(changes[i].Op, changes[i].Look, changes[i].Text);
                i++;
                continue;
            }

            List<Piece> old = [], @new = [];
            for (; i < changes.Count; i++)
            {
                var piece = changes[i];
                var between = piece.Op == TextChange.Same && piece.Text is " " && old.Count > 0 && @new.Count > 0
                    && i + 1 < changes.Count && changes[i + 1].Op is TextChange.Added or TextChange.Removed;
                if (!between && piece.Op is not (TextChange.Added or TextChange.Removed))
                    break;
                if (between || piece.Op == TextChange.Removed)
                    old.Add(piece);
                if (between || piece.Op == TextChange.Added)
                    @new.Add(piece);
            }

            old.ForEach(p => result.Add(TextChange.Removed, p.Look, p.Text));
            @new.ForEach(p => result.Add(TextChange.Added, p.Look, p.Text));
        }

        return result.ToList();
    }

    /// <summary>Words, blanks and signs, each with its look. A target or an own inline is one word.</summary>
    private List<Word> Split(IReadOnlyList<TextRun> runs)
    {
        var words = new List<Word>();
        foreach (var run in runs)
        {
            var bare = run.Text is null ? run : run with { Text = "" };
            var written = TextJsonWriter.Of(bare);
            var look = new Look(NumberOf(_looks, written), written.Length, bare);
            if (run.Text is not { } text)
            {
                words.Add(new Word(NumberOf(_words, (TextJsonWriter.Of(run with { Bold = false, Italic = false, Style = null }), -1)), look));
                continue;
            }

            // the address is part of the word: who approves must see where it leads now
            var link = run.Link is null ? 0 : 1 + NumberOf(_links, run.Link);
            for (int i = 0, from = 0; i < text.Length; from = i)
            {
                var inWord = IsLetter(text, ref i);
                while (inWord && i < text.Length)
                {
                    var next = i;
                    if (!IsLetter(text, ref next))
                        break;
                    i = next;
                }

                var word = text[from..i];
                words.Add(new Word(NumberOf(_words, (word, link)), look, word));
            }
        }

        return words;

        static bool IsLetter(string text, ref int i)
        {
            _ = Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var length);
            i += length;
            return Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                || rune.Value is '-' or '_' or '\'' or '’' or 0x200c or 0x200d;
        }
    }

    private static int NumberOf<T>(Dictionary<T, int> numbers, T key)
        where T : notnull
    {
        if (!numbers.TryGetValue(key, out var number))
            numbers.Add(key, number = numbers.Count);
        return number;
    }

    /// <summary>Pieces of one line; neighbours that are alike become one.</summary>
    private sealed class Pieces
    {
        private readonly List<(TextChange Op, Look Look, StringBuilder? Text)> _all = [];

        public void Add(TextChange op, Look look, string? text)
        {
            if (text is not null && _all.Count > 0 && _all[^1] is { Text: { } last } piece && piece.Op == op && piece.Look.Number == look.Number)
                last.Append(text);
            else
                _all.Add((op, look, text is null ? null : new StringBuilder(text)));
        }

        public List<Piece> ToList() => [.. _all.Select(p => new Piece(p.Op, p.Look, p.Text?.ToString()))];
    }
}
