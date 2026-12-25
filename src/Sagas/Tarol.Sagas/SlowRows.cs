namespace Tarol.Sagas;

/// <summary>
/// The rows of one process that run beside its workers. A row that takes longer than <see cref="ReactionOptions.SlowAfter"/>
/// steps beside its worker, which is free for the others. Its reaction, publication or effect is <b>slow</b> from then on, until
/// one of its rows is quick again: it is not claimed with the rest, and more of its rows start only while fewer than
/// <paramref name="each"/> of them run, so a service that does not answer costs only itself.
/// </summary>
/// <param name="each">How many rows of a slow name run at once.</param>
/// <param name="all">The most rows beside the workers altogether.</param>
internal sealed class SlowRows(int each, int all)
{
    private sealed class Entry
    {
        public int Running;
        public int Beside;
        public bool Slow;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _names = new(StringComparer.Ordinal);
    private TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _beside;

    /// <summary>Completes when a row beside the workers ends after this was read.</summary>
    public Task Left => Volatile.Read(ref _left).Task;

    /// <summary>What a worker does not claim with the rest: the slow names, and those with enough rows beside the workers.</summary>
    public string[] Apart()
    {
        lock (_gate)
            return _names.Count == 0 ? [] : [.. _names.Where(n => IsApart(n.Value)).Select(static n => n.Key)];
    }

    private bool IsApart(Entry entry) => entry.Slow || entry.Beside >= each;

    /// <summary>
    /// The slow names of which more rows may start, those with the fewest running first: when more names are slow than there are
    /// places, each gets its turn.
    /// </summary>
    public string[] Slow()
    {
        lock (_gate)
            return _names.Count == 0 || _beside >= all ? [] : [.. _names.Where(n => n.Value.Slow && n.Value.Running < each).OrderBy(static n => n.Value.Running).Select(static n => n.Key)];
    }

    /// <summary>A worker starts a row and stays with it, unless <paramref name="name"/> is apart.</summary>
    /// <returns><see langword="false"/>: it is apart; start it beside (<see cref="StartBeside"/>) or not at all.</returns>
    public bool Start(string name)
    {
        lock (_gate)
        {
            var entry = Of(name);
            if (IsApart(entry))
                return false;
            entry.Running++;
            return true;
        }
    }

    /// <summary>Takes places for up to <paramref name="wanted"/> rows of <paramref name="name"/> that start beside the workers.</summary>
    /// <returns>How many it got.</returns>
    public int StartBeside(string name, int wanted)
    {
        lock (_gate)
        {
            var entry = Of(name);
            var got = Math.Max(0, Math.Min(wanted, Math.Min(each - entry.Running, all - _beside)));
            entry.Running += got;
            entry.Beside += got;
            _beside += got;
            Tidy(name, entry);
            return got;
        }
    }

    /// <summary>A row that a worker started takes long: its name is slow, and the row steps beside the worker.</summary>
    /// <returns><see langword="false"/>: too many rows of too many names run there already; the worker stays with it.</returns>
    public bool StepBeside(string name)
    {
        lock (_gate)
        {
            var entry = Of(name);
            entry.Slow = true;
            if (_beside >= all)
                return false;
            entry.Beside++;
            _beside++;
            return true;
        }
    }

    /// <summary>Gives back the places of <see cref="StartBeside"/> that no row took: when none of its rows runs or waits, the name is like any other again.</summary>
    public void GiveBack(string name, int places)
    {
        lock (_gate)
        {
            var entry = Of(name);
            entry.Running -= places;
            entry.Beside -= places;
            _beside -= places;
            if (places > 0 && entry.Running == 0)
                entry.Slow = false;
            Tidy(name, entry);
        }
    }

    /// <summary>A row has ended; one that was quick says that its name is not slow (any more).</summary>
    public void End(string name, bool beside, bool slow)
    {
        lock (_gate)
        {
            var entry = Of(name);
            entry.Running--;
            if (beside)
            {
                entry.Beside--;
                _beside--;
            }
            if (!slow)
                entry.Slow = false;
            Tidy(name, entry);
        }
        if (beside)
            Interlocked.Exchange(ref _left, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private void Tidy(string name, Entry entry)
    {
        if (entry is { Running: 0, Slow: false })
            _ = _names.Remove(name);
    }

    private Entry Of(string name)
    {
        if (!_names.TryGetValue(name, out var entry))
            _names.Add(name, entry = new Entry());
        return entry;
    }
}
