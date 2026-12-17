namespace Tarol.Queries;

/// <summary>
/// How many projection batches of this process run at once (Atlas: 96 projections held 97 of PostgreSQL's 100 connections).
/// Every <see cref="ProjectionHost"/> borrows a pooled connection only while a batch reads and writes, but one feed
/// <c>NOTIFY</c> wakes every idle host at the same moment, and the 1 s polls keep them in step: without a limit the pool grows
/// to one connection per projection. With it, at most <see cref="Max"/> batches (and so connections) run at once; the others
/// wait their turn in arrival order, and a host that catches up in full batches queues again after each one.
/// </summary>
/// <remarks>
/// <see cref="ProjectionsBuilder"/> registers one per process (<see cref="DefaultMax"/>; change it with
/// <see cref="ProjectionsBuilder.MaxConcurrentBatches"/>) and gives it to every host it adds, and to the search host. A host
/// created directly has none (<see cref="ProjectionHost.Concurrency"/> <see langword="null"/>: unlimited). Only the batch is
/// limited: the gate (one shared session) and the feed signal (one <c>LISTEN</c> connection) are per process already.
/// </remarks>
public sealed class ProjectionConcurrency
{
    /// <summary>The default limit (8): small apps (fewer projections) are not affected; large ones keep 8 connections for projections.</summary>
    public const int DefaultMax = 8;

    private readonly Lock _gate = new();
    private readonly LinkedList<TaskCompletionSource> _waiting = new();
    private int _running;

    /// <summary>Creates the limit.</summary>
    /// <param name="max">How many batches run at once (≥ 1).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="max"/> is less than 1.</exception>
    public ProjectionConcurrency(int max = DefaultMax)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        Max = max;
    }

    /// <summary>How many batches run at once at most.</summary>
    public int Max { get; }

    /// <summary>How many batches run now.</summary>
    public int Running
    {
        get
        {
            lock (_gate)
                return _running;
        }
    }

    /// <summary>How many hosts wait for a slot now.</summary>
    public int Waiting
    {
        get
        {
            lock (_gate)
                return _waiting.Count;
        }
    }

    /// <summary>Waits for a slot, in arrival order; dispose the result to give it back.</summary>
    internal async ValueTask<Slot> Enter(CancellationToken cancellationToken)
    {
        LinkedListNode<TaskCompletionSource> node;
        lock (_gate)
        {
            if (_running < Max && _waiting.Count == 0)
            {
                _running++;
                return new Slot(this);
            }
            node = _waiting.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        try
        {
            await node.Value.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (node.List is not null)
                {
                    _waiting.Remove(node);                                             // still waiting: never got a slot
                    throw;
                }
            }
            Leave();                                                                    // handed a slot while cancelled: pass it on
            throw;
        }
        return new Slot(this);
    }

    private void Leave()
    {
        TaskCompletionSource? next = null;
        lock (_gate)
        {
            if (_waiting.First is { } first)
            {
                _waiting.RemoveFirst();                                                 // the slot passes on: _running stays
                next = first.Value;
            }
            else
                _running--;
        }
        next?.TrySetResult();
    }

    internal readonly struct Slot(ProjectionConcurrency owner) : IDisposable
    {
        public void Dispose() => owner.Leave();
    }
}
