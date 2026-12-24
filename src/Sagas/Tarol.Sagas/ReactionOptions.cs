namespace Tarol.Sagas;

/// <summary>How the reaction worker runs (S-10, S-13); the defaults fit most applications.</summary>
public sealed class ReactionOptions
{
    /// <summary>Worker loops in this process (default 4). Any number of processes may run them.</summary>
    public int Workers { get; set; } = 4;

    /// <summary>Rows claimed per round trip (default 32).</summary>
    public int Batch { get; set; } = 32;

    /// <summary>
    /// How long a claimed row stays with its worker before another may claim it (default 1 min). While a row runs the worker
    /// extends it every lease/3, so a reaction or effect may take longer than the lease; it is how long a row of a worker
    /// that died waits, and how long the rows of a batch wait behind a slow one. Keep it well above the clock skew between
    /// nodes and above three round trips to the store.
    /// </summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long an idle worker waits before it claims again (default 100 ms; with <c>Notify</c> a commit wakes it sooner).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Retries, backoff and dead letters.</summary>
    public DeliveryPolicy Policy { get; set; } = new();

    /// <summary>
    /// Deletes idempotency keys older than a time, in batches (P-11), e.g. <c>o.PurgeKeys = store.PurgeKeys;</c> for the
    /// Npgsql store; <see langword="null"/> = no purge. The host calls it every <see cref="PurgeEvery"/>. Registered through
    /// <c>AddReactionWorker</c>, it is the store's purge unless a job host (<c>Tarol.Jobs</c>) runs it as <c>tarol.purge-keys</c>.
    /// </summary>
    public Func<DateTimeOffset, int, CancellationToken, Task<int>>? PurgeKeys { get; set; }

    /// <summary>How long keys are kept (default 7 days): a redelivery after it commits again.</summary>
    public TimeSpan KeyRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How often the host purges keys (default 1 h).</summary>
    public TimeSpan PurgeEvery { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Keys deleted per purge statement (default 1,000).</summary>
    public int PurgeBatch { get; set; } = 1000;

    /// <summary>
    /// The clock of leases, retry backoffs and polling (N-24); <see langword="null"/> = the worker's business clock. Registered
    /// through <c>AddReactionWorker</c>, it is the container's <see cref="Tarol.Persistence.InfrastructureClock"/>
    /// (<c>UseInfrastructureTime</c>). Business time still decides when a scheduled reaction is due and what a reaction's
    /// <c>now</c> reads.
    /// </summary>
    public TimeProvider? InfrastructureTime { get; set; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(Workers, 1, nameof(Workers));
        ArgumentOutOfRangeException.ThrowIfLessThan(Batch, 1, nameof(Batch));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Lease, TimeSpan.Zero, nameof(Lease));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PollInterval, TimeSpan.Zero, nameof(PollInterval));
        ArgumentNullException.ThrowIfNull(Policy, nameof(Policy));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(KeyRetention, TimeSpan.Zero, nameof(KeyRetention));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PurgeEvery, TimeSpan.Zero, nameof(PurgeEvery));
        ArgumentOutOfRangeException.ThrowIfLessThan(PurgeBatch, 1, nameof(PurgeBatch));
    }
}
