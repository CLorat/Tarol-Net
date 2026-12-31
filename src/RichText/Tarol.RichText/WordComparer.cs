using System.Globalization;
using System.Text;

namespace Tarol.RichText;

/// <summary>Compares lines word by word, for one comparison of two texts: they share one budget.</summary>
internal sealed class WordComparer
{
    /// <summary>The word pairs of one comparison. The table for them takes 8 MB at most.</summary>
    private const int Budget = 4_000_000;

    private int _budget = Budget;

    /// <summary>Whether something was too long.</summary>
    public bool Rough { get; private set; }

    /// <param name="Text">What must be equal.</param>
    /// <param name="Look">The run it stands in, without its text.</param>
    /// <param name="Shown">What is shown of it; none for a target or an own inline.</param>
    private readonly record struct Word(string Text, TextRun Look, string? Shown = null);

    public IReadOnlyList<TextRunChange> Compare(IReadOnlyList<TextRun> before, IReadOnlyList<TextRun> after)
    {
        List<Word> a = Split(before), b = Split(after);
        int start = 0, end = 0;
        while (start < a.Count && start < b.Count && a[start].Text == b[start].Text)
            start++;
        while (end < a.Count - start && end < b.Count - start && a[^(end + 1)].Text == b[^(end + 1)].Text)
            end++;

        var pieces = new Pieces();
        for (var i = 0; i < start; i++)
            Both(a[i], b[i]);
        Middle(a.GetRange(start, a.Count - start - end), b.GetRange(start, b.Count - start - end));
        for (var i = end; i > 0; i--)
            Both(a[^i], b[^i]);
        return Tidy(pieces.ToList());

        void Both(Word x, Word y) => pieces.Add(TextForm.SameLook(x.Look, y.Look) ? TextChange.Same : TextChange.Look, y.Look, y.Shown);

        void Middle(List<Word> old, List<Word> @new)
        {
            var (n, m) = (old.Count, @new.Count);
            if (n == 0 || m == 0 || (long)n * m > _budget)
            {
                Rough |= n > 0 && m > 0;
                old.ForEach(w => pieces.Add(TextChange.Removed, w.Look, w.Shown));
                @new.ForEach(w => pieces.Add(TextChange.Added, w.Look, w.Shown));
                return;
            }

            // common[i, j]: how many words old from i and new from j have in common, in order. 16 bits are enough: n × m is at most the budget
            _budget -= n * m;
            var common = new ushort[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    common[i, j] = old[i].Text == @new[j].Text ? (ushort)(common[i + 1, j + 1] + 1) : Math.Max(common[i + 1, j], common[i, j + 1]);
            for (int i = 0, j = 0; i < n || j < m;)
            {
                if (i < n && j < m && old[i].Text == @new[j].Text)
                    Both(old[i++], @new[j++]);
                else if (i < n && (j == m || common[i + 1, j] >= common[i, j + 1]))
                    pieces.Add(TextChange.Removed, old[i].Look, old[i++].Shown);
                else
                    pieces.Add(TextChange.Added, @new[j].Look, @new[j++].Shown);
            }
        }
    }

    /// <summary>"old thing" → "new item" is easier to read than word by word: a single blank between two changes belongs to both.</summary>
    private static List<TextRunChange> Tidy(List<TextRunChange> changes)
    {
        var result = new Pieces();
        for (var i = 0; i < changes.Count;)
        {
            if (changes[i].Op is not (TextChange.Added or TextChange.Removed))
            {
                result.Add(changes[i].Op, changes[i].Run);
                i++;
                continue;
            }

            List<TextRun> old = [], @new = [];
            for (; i < changes.Count; i++)
            {
                var (op, run) = changes[i];
                var between = op == TextChange.Same && run.Text is " " && old.Count > 0 && @new.Count > 0
                    && i + 1 < changes.Count && changes[i + 1].Op is TextChange.Added or TextChange.Removed;
                if (!between && op is not (TextChange.Added or TextChange.Removed))
                    break;
                if (between || op == TextChange.Removed)
                    old.Add(run);
                if (between || op == TextChange.Added)
                    @new.Add(run);
            }

            old.ForEach(r => result.Add(TextChange.Removed, r));
            @new.ForEach(r => result.Add(TextChange.Added, r));
        }

        return result.ToList();
    }

    /// <summary>Words, blanks and signs, each with its look. A target or an own inline is one word.</summary>
    private static List<Word> Split(IReadOnlyList<TextRun> runs)
    {
        var words = new List<Word>();
        foreach (var run in runs)
        {
            if (run.Text is not { } text)
            {
                words.Add(new Word($"\ufffc{TextJsonWriter.Of(run with { Bold = false, Italic = false, Style = null })}", run));
                continue;
            }

            var look = run with { Text = "" };
            // the address is part of the word: who approves must see where it leads now
            var to = run.Link is { } link ? $"\ufffc{link}" : "";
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

                words.Add(new Word(text[from..i] + to, look, text[from..i]));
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

    /// <summary>Pieces of one line; neighbours that are alike become one.</summary>
    private sealed class Pieces
    {
        private readonly List<(TextChange Op, TextRun Look, StringBuilder? Text)> _all = [];

        public void Add(TextChange op, TextRun run) => Add(op, run.Text is null ? run : run with { Text = "" }, run.Text);

        public void Add(TextChange op, TextRun look, string? text)
        {
            if (text is not null && _all.Count > 0 && _all[^1] is { Text: { } last } piece && piece.Op == op && TextForm.SameLook(piece.Look, look))
                last.Append(text);
            else
                _all.Add((op, look, text is null ? null : new StringBuilder(text)));
        }

        public List<TextRunChange> ToList() => [.. _all.Select(p => new TextRunChange(p.Op, p.Text is null ? p.Look : p.Look with { Text = p.Text.ToString() }))];
    }
}
