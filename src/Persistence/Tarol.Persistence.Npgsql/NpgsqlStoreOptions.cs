using System.Text.Json;

namespace Tarol.Persistence.Npgsql;

/// <summary>How an <see cref="NpgsqlAggregateStore"/> stores; the defaults fit most applications.</summary>
public sealed record NpgsqlStoreOptions
{
    private readonly string _schema = NpgsqlSchema.DefaultSchema;

    /// <summary>The PostgreSQL schema of the tables (default <c>tarol</c>).</summary>
    /// <exception cref="ArgumentException">Not a plain identifier.</exception>
    public string Schema
    {
        get => _schema;
        init
        {
            NpgsqlSchema.Validate(value);
            _schema = value;
        }
    }

    /// <summary>JSON options of the stored state; <see langword="null"/> = the codec's options.</summary>
    public JsonSerializerOptions? StateOptions { get; init; }

    /// <summary>
    /// The reactions (the generated <c>GeneratedReactions.Set</c>, or <see cref="OutboxReactions.From"/>): one outbox row per
    /// (event, reaction) in the commit, due at the commit or at a scheduled reaction's time; <see langword="null"/> = no
    /// outbox rows. Claim them with <see cref="NpgsqlAggregateStore.Outbox"/>.
    /// </summary>
    public IOutboxReactions? Reactions { get; init; }

    /// <summary>
    /// Send a <c>NOTIFY</c> on <see cref="NpgsqlOutbox.Channel"/> with every commit that writes outbox rows, so waiting
    /// workers wake at once (≈ 7 ms instead of the poll interval). Off by default: PostgreSQL serializes notifications at
    /// commit, which cost 16 concurrent writers about 30 % of their commits/s in the step 9 measurements (S-10).
    /// </summary>
    public bool Notify { get; init; }

    /// <summary>
    /// Send a <c>NOTIFY</c> on <see cref="NpgsqlAggregateStore.FeedChannel"/> (<c>&lt;schema&gt;_feed</c>) with every commit, so
    /// projection hosts (<c>Tarol.Queries.Npgsql</c>) wake at once: lag p50 3.6 ms instead of 56 ms with the 100 ms poll
    /// (queries.md §4.3). Off by default, like <see cref="Notify"/> (S-10). The hosts keep polling (1 s) as the fallback:
    /// the feed holds a commit back while an older transaction runs, after its notification.
    /// </summary>
    public bool NotifyFeed { get; init; }

    /// <summary>
    /// What <see cref="NpgsqlAggregateStore.EnsureSchema(CancellationToken)"/> does: <see cref="SchemaMode.Upgrade"/> (default) runs
    /// the missing upgrade steps under an advisory lock; <see cref="SchemaMode.VerifyOnly"/> only checks the version, for
    /// applications whose migration tool runs <see cref="NpgsqlSchema.UpgradeScript"/>.
    /// </summary>
    public SchemaMode SchemaMode { get; init; } = SchemaMode.Upgrade;

    /// <summary>
    /// The <c>lock_timeout</c> of each upgrade step (default 2 s); a step that waits longer for a table lock gives up, so the
    /// commits do not queue behind it, and is retried up to 5 times.
    /// </summary>
    public TimeSpan SchemaLockTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Trace every Npgsql command of the data source that <c>UseNpgsqlStore(connectionString)</c> builds, also outside an
    /// activity (default <see langword="false"/>: only inside one, <see cref="NpgsqlTracing.TraceOnlyInActivities"/>; O-6).
    /// Ignored for a data source the application provides.
    /// </summary>
    public bool TraceRootCommands { get; init; }

    /// <summary>
    /// The clock of the outbox's and the job rows' leases and retry backoffs (N-24, <see cref="InfrastructureClock"/>);
    /// <see langword="null"/> = the store's clock. Due times of scheduled reactions and jobs stay on the store's clock.
    /// </summary>
    public TimeProvider? InfrastructureTime { get; init; }

    /// <summary>What packages write in each commit, in this order (<see cref="INpgsqlCommitPart"/>); <c>UseNpgsqlStore</c> adds the registered ones.</summary>
    public IReadOnlyList<INpgsqlCommitPart> Parts { get; init; } = [];

    /// <summary>The unique lookups; share one instance with the in-memory store of your tests.</summary>
    public StoreLookups Lookups { get; init; } = new();

    /// <summary>
    /// The key store (step 16, DP-1): with it, the <c>[PersonalData]</c> fields of events and state are sealed on
    /// <c>Append</c> and opened on every read (loads, the feed, the outbox), personal lookups keep blind indexes, and the
    /// store raises the schema's <c>compatible_from</c> to 3 on <c>EnsureSchema</c> so code from before sealing refuses the
    /// schema. Usually an <see cref="NpgsqlKeyStore"/> on the same database. Aggregates without personal data are unaffected.
    /// </summary>
    public IKeyStore? Keys { get; init; }
}
