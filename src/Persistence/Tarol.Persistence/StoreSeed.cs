namespace Tarol.Persistence;

/// <summary>
/// The seed of a store (review finding DATA-4): whether the store holds no event, asked of the store itself and not of the
/// feed (whose horizon a long-running transaction holds back), and a seed that runs once, by one caller at a time, and is
/// recorded, so one that stopped half-way is refused at the next start instead of being taken for data in use.
/// <see cref="TarolStore.SeedIfEmpty"/> and <see cref="TarolStore.IsEmpty"/> use it; <c>UseInMemoryStore</c> and
/// <c>UseNpgsqlStore</c> register one (PostgreSQL: the table <c>seeds</c> and a session advisory lock).
/// </summary>
public interface IStoreSeed
{
    /// <summary>Whether the store holds no committed event.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns><see langword="true"/> when no event is stored.</returns>
    ValueTask<bool> IsEmpty(CancellationToken cancellationToken);

    /// <summary>
    /// Runs <paramref name="fill"/> if the store holds no event and no seed was recorded, and records its start, its end and
    /// its failure. A second caller waits for the first and then finds the seed recorded. A <paramref name="fill"/> that
    /// fails before it committed any event (a missing file, a malformed first step) leaves no record: the store is still
    /// empty, and the next call seeds again.
    /// </summary>
    /// <param name="name">The seed's name in the record and in the refusal, e.g. the context's name.</param>
    /// <param name="fill">Writes the seed through the application's commands.</param>
    /// <param name="cancellationToken">Cancels the wait and the seed.</param>
    /// <returns><see langword="true"/> when the seed ran to its end now; <see langword="false"/> when one ran before, or the
    /// store held events no seed recorded (data in use).</returns>
    /// <exception cref="SeedIncompleteException">An earlier seed started and did not finish: the store holds a part of it.</exception>
    Task<bool> Fill(string name, Func<CancellationToken, Task> fill, CancellationToken cancellationToken);
}

/// <summary>
/// A seed started in this store and did not finish (it was refused at a step, or the process stopped): the store holds a part
/// of it, and a seed cannot continue, because its later steps name items by ids only the stopped run knew. Start again on an
/// empty store; to keep the part as it is, remove the seed's record (PostgreSQL: its row in <c>&lt;schema&gt;.seeds</c>).
/// </summary>
public sealed class SeedIncompleteException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="seed">The seed's name.</param>
    /// <param name="startedAt">When it started.</param>
    /// <param name="error">Why it stopped, if it said so; <see langword="null"/> when the process stopped.</param>
    public SeedIncompleteException(string seed, DateTimeOffset startedAt, string? error)
        : base($"The seed '{seed}' started at {startedAt:O} and did not finish ({error ?? "the process stopped"}): the store holds a part of it. "
            + "Start again on an empty store; to keep the part as it is, remove the seed's record (PostgreSQL: its row in <schema>.seeds).")
    {
        Seed = seed;
        StartedAt = startedAt;
        Error = error;
    }

    /// <summary>Creates the exception.</summary>
    public SeedIncompleteException()
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message.</param>
    public SeedIncompleteException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public SeedIncompleteException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The seed's name.</summary>
    public string? Seed { get; }

    /// <summary>When it started.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>Why it stopped; <see langword="null"/> when it did not say (the process stopped).</summary>
    public string? Error { get; }
}

/// <summary>The seed of the in-memory store: one at a time, recorded in the process.</summary>
internal sealed class InMemoryStoreSeed(TimeProvider time, Func<bool> isEmpty) : IStoreSeed
{
    private readonly Lock _gate = new();
    private Task? _busy;
    private (string Name, DateTimeOffset StartedAt, bool Completed, string? Error)? _run;

    public ValueTask<bool> IsEmpty(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(isEmpty());
    }

    public async Task<bool> Fill(string name, Func<CancellationToken, Task> fill, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(fill);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            Task? busy;
            lock (_gate)
            {
                busy = _busy;
                _busy ??= done.Task;
            }
            if (busy is null)
                break;
            await busy.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        try
        {
            if (_run is { } earlier)
                return earlier.Completed ? false : throw new SeedIncompleteException(earlier.Name, earlier.StartedAt, earlier.Error);
            if (!isEmpty())
                return false;
            var run = (Name: name, StartedAt: time.GetUtcNow(), Completed: false, Error: (string?)null);
            _run = run;
            try
            {
                await fill(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // nothing committed (a missing file, a malformed first step): no part to refuse, the next call seeds again
                _run = isEmpty() ? null : run with { Error = FailureReason.Storable(e.Message) };
                throw;
            }
            _run = run with { Completed = true };
            return true;
        }
        finally
        {
            lock (_gate)
                _busy = null;
            done.SetResult();
        }
    }
}
