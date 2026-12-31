namespace Tarol.RichText;

/// <summary>Which old item a new one comes from, and the fewest moves that explain the new order. For the parts of a text and for a table's rows and columns.</summary>
internal static class Pairs
{
    /// <summary>More open pairs than this aren't compared by their words: then everything is another text anyway.</summary>
    private const int MaxAlike = 40_000;

    /// <param name="Id">Its id.</param>
    /// <param name="Family">What it can be paired with.</param>
    /// <param name="Content">All it says, without its id.</param>
    /// <param name="Words">Its words.</param>
    public readonly record struct Item(string Id, string Family, string Content, string Words)
    {
        public bool Blank { get; } = string.IsNullOrWhiteSpace(Words);
    }

    /// <summary>For each new item the place of the old one it comes from, or -1.</summary>
    public static int[] Of<T>(IReadOnlyList<T> before, IReadOnlyList<T> after, Func<T, Item> item)
    {
        var pairs = new int[after.Count];
        Array.Fill(pairs, -1);
        List<Item> was = [.. before.Select(item)], now = [.. after.Select(item)];
        var free = new HashSet<int>(Enumerable.Range(0, was.Count));

        By(x => (x.Id, x.Content), _ => true);
        // what stands once in each text is the same thing, wherever it is and whatever its id says
        var once = Once(was);
        once.IntersectWith(Once(now));
        By(x => ("", x.Content), x => !x.Blank && once.Contains(x.Content));
        // the empty line that cutting leaves behind is not the old part
        var filled = was.Where(x => !x.Blank).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        By(x => (x.Id, x.Family), x => !x.Blank || !filled.Contains(x.Id));
        By(x => ("", x.Content), _ => true);
        Alike();
        By(x => (x.Id, x.Family), _ => true);
        return pairs;

        static HashSet<string> Once(List<Item> items) => items.CountBy(x => x.Content, StringComparer.Ordinal).Where(x => x.Value == 1).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);

        // pairs each open item with the first free one that has the same key
        void By(Func<Item, (string, string)> key, Func<Item, bool> counts)
        {
            var places = free.Order().GroupBy(i => key(was[i])).ToDictionary(g => g.Key, g => new Queue<int>(g));
            for (var i = 0; i < pairs.Length; i++)
                if (pairs[i] < 0 && counts(now[i]) && places.TryGetValue(key(now[i]), out var found) && found.TryDequeue(out var at))
                    Pair(i, at);
        }

        // what is left is little: a rewritten part, or everything when a program wrote the text. At least half of the words, in any order
        void Alike()
        {
            List<int> open = [.. Enumerable.Range(0, pairs.Length).Where(i => pairs[i] < 0 && !now[i].Blank)];
            if ((long)open.Count * free.Count > MaxAlike)
                return;
            // for each word the old items that have it: so a word costs something only where it is in both
            var holders = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            List<int> old = [.. free.Order()];
            var sizes = new int[was.Count];
            foreach (var at in old)
                foreach (var word in WordsOf(was[at].Words))
                {
                    (holders.TryGetValue(word, out var list) ? list : holders[word] = []).Add(at);
                    sizes[at]++;
                }

            var common = new int[was.Count];
            foreach (var i in open)
            {
                Array.Clear(common);
                var words = WordsOf(now[i].Words);
                foreach (var word in words)
                    if (holders.TryGetValue(word, out var list))
                        foreach (var at in list)
                            common[at]++;

                var (best, share) = (-1, 0.0);
                foreach (var at in old)
                {
                    if (common[at] == 0 || !free.Contains(at) || was[at].Family != now[i].Family)
                        continue;
                    var alike = 2.0 * common[at] / (words.Count + sizes[at]);
                    if (alike > share || (alike == share && Math.Abs(at - i) < Math.Abs(best - i)))
                        (best, share) = (at, alike);
                }

                if (share >= 0.5)
                    Pair(i, best);
            }
        }

        void Pair(int i, int at)
        {
            pairs[i] = at;
            free.Remove(at);
        }
    }

    private static HashSet<string> WordsOf(string words) => [.. words.Split([' ', '\n', '\t', '.', ',', ';', ':'], StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>All of the new ones in their order, with the removed ones behind what they stood behind.</summary>
    public static List<TChange> Merge<T, TChange>(IReadOnlyList<T> before, IReadOnlyList<T> after, int[] pairs, Func<T, string> id, Func<T?, T?, bool, TChange> change)
        where T : class
    {
        // the old places of those that stayed where they were
        var stayed = Longest(pairs, before.Count, i => id(after[i]) == id(before[pairs[i]]));
        var kept = new HashSet<int>(pairs);
        var gone = new Dictionary<int, List<int>>();
        for (int i = 0, last = -1; i < before.Count; i++)
        {
            if (stayed.Contains(i))
                last = i;
            else if (!kept.Contains(i))
                (gone.TryGetValue(last, out var list) ? list : gone[last] = []).Add(i);
        }

        var result = new List<TChange>(after.Count + gone.Count);
        Gone(-1);
        for (var i = 0; i < after.Count; i++)
        {
            var at = pairs[i];
            var moved = at >= 0 && !stayed.Contains(at);
            result.Add(change(at < 0 ? null : before[at], after[i], moved));
            if (at >= 0 && !moved)
                Gone(at);
        }

        return result;

        void Gone(int behind)
        {
            if (gone.TryGetValue(behind, out var list))
                result.AddRange(list.Select(i => change(before[i], null, false)));
        }
    }

    /// <summary>
    /// The longest rising run of old places. Of two that are as long, the one with more items that kept their id: what was cut and pasted
    /// has a new one, so that is what moved.
    /// </summary>
    private static HashSet<int> Longest(int[] pairs, int olds, Func<int, bool> keptId)
    {
        // best[i]: the weight of the best run that ends with i. A tree over the old places finds the best one so far below a place
        var best = new long[pairs.Length];
        var previous = new int[pairs.Length];
        var tree = new int[olds + 1];
        Array.Fill(tree, -1);
        var last = -1;
        for (var i = 0; i < pairs.Length; i++)
        {
            if (pairs[i] < 0)
                continue;
            previous[i] = -1;
            for (var place = pairs[i]; place > 0; place -= place & -place)
                previous[i] = Better(previous[i], tree[place]);
            best[i] = (previous[i] < 0 ? 0 : best[previous[i]]) + 1_000_000 + (keptId(i) ? 1 : 0);
            for (var place = pairs[i] + 1; place <= olds; place += place & -place)
                tree[place] = Better(tree[place], i);
            last = Better(last, i);
        }

        var places = new HashSet<int>();
        for (var i = last; i >= 0; i = previous[i])
            places.Add(pairs[i]);
        return places;

        // the heavier one; of two that are as heavy, the one that came first
        int Better(int a, int b) => a < 0 ? b : b < 0 || best[a] > best[b] || (best[a] == best[b] && a < b) ? a : b;
    }
}
