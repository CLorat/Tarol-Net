using System.Text.RegularExpressions;

namespace Tarol.Persistence.Npgsql;

/// <summary>
/// The store's SQL schema (docs/architecture/persistence.md §2, operations.md §4): the version 1 baseline <see cref="Script"/>
/// and the upgrade <see cref="Steps"/> after it. <see cref="NpgsqlAggregateStore.EnsureSchema(CancellationToken)"/> applies
/// them; a migration tool runs <see cref="UpgradeScript"/> and the application uses <see cref="SchemaMode.VerifyOnly"/>.
/// </summary>
public static partial class NpgsqlSchema
{
    /// <summary>The version this package knows; stored in <c>&lt;schema&gt;.schema_version</c> with <c>compatible_from</c>.</summary>
    public const int Version = 10;

    /// <summary>
    /// The version a store that seals personal data requires (step 16): <c>EnsureSchema</c> with a key store raises the
    /// schema's <c>compatible_from</c> to it, so code from before sealing refuses the schema instead of reading envelopes.
    /// </summary>
    public const int SealingVersion = 3;

    /// <summary>The default schema name.</summary>
    public const string DefaultSchema = "tarol";

    /// <summary>
    /// The version 1 baseline for <paramref name="schema"/>: creates what is missing, changes nothing that exists, and stores
    /// version 1. The current schema is this plus <see cref="Steps"/>: <see cref="UpgradeScript"/> with <c>from: 0</c>.
    /// </summary>
    /// <param name="schema">The PostgreSQL schema name: lowercase letters, digits and <c>_</c>, starting with a letter or <c>_</c>.</param>
    /// <returns>The SQL.</returns>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a plain identifier.</exception>
    public static string Script(string schema = DefaultSchema)
    {
        Validate(schema);
        var s = schema;
        return $"""
            CREATE SCHEMA IF NOT EXISTS {s};

            -- one row per stream: the concurrency guard (version) and the stored state
            CREATE TABLE IF NOT EXISTS {s}.streams (
                tenant      uuid        NOT NULL,          -- 00000000-0000-0000-0000-000000000000 = no tenant
                type        text        NOT NULL,          -- T.StreamType
                id          uuid        NOT NULL,
                version     bigint      NOT NULL,
                schema      integer     NOT NULL,          -- T.StateSchema; 0 = load by replay
                state       jsonb       NULL,
                updated_at  timestamptz NOT NULL,
                PRIMARY KEY (tenant, type, id));

            CREATE TABLE IF NOT EXISTS {s}.events (
                position       bigint      GENERATED ALWAYS AS IDENTITY,
                tenant         uuid        NOT NULL,
                type           text        NOT NULL,
                stream_id      uuid        NOT NULL,
                version        bigint      NOT NULL,
                event_id       uuid        NOT NULL,       -- UUIDv7 from the store's TimeProvider
                alias          text        NOT NULL,
                alias_version  integer     NOT NULL,
                entity_id      uuid        NOT NULL,
                parent_id      uuid        NULL,
                payload        jsonb       NOT NULL,
                recorded_at    timestamptz NOT NULL,       -- one value per commit
                actor_kind     text        NOT NULL,
                actor_id       text        NOT NULL,
                on_behalf_of   text        NULL,
                correlation_id uuid        NOT NULL,
                causation_id   uuid        NULL,
                traceparent    text        NULL,
                tx_id          xid8        NOT NULL DEFAULT pg_current_xact_id(),
                PRIMARY KEY (tenant, type, stream_id, version));
            CREATE UNIQUE INDEX IF NOT EXISTS events_event_id ON {s}.events (event_id);
            CREATE UNIQUE INDEX IF NOT EXISTS events_feed ON {s}.events (tx_id, position);

            CREATE TABLE IF NOT EXISTS {s}.lookups (
                tenant    uuid NOT NULL,
                type      text NOT NULL,
                lookup    text NOT NULL,
                key       text NOT NULL,
                stream_id uuid NOT NULL,
                PRIMARY KEY (tenant, type, lookup, key));
            CREATE UNIQUE INDEX IF NOT EXISTS lookups_stream ON {s}.lookups (tenant, type, lookup, stream_id);

            CREATE TABLE IF NOT EXISTS {s}.idempotency_keys (
                tenant     uuid        NOT NULL,
                scope      text        NOT NULL,
                key        text        NOT NULL,
                stream_id  uuid        NOT NULL,
                version    bigint      NOT NULL,
                events     integer     NOT NULL,
                stored_at  timestamptz NOT NULL,
                fingerprint text       NULL,               -- what the key was used for (e.g. method, path, body hash)
                PRIMARY KEY (tenant, scope, key));
            ALTER TABLE {s}.idempotency_keys ADD COLUMN IF NOT EXISTS fingerprint text NULL;   -- tables created before step 10
            CREATE INDEX IF NOT EXISTS idempotency_keys_stored_at ON {s}.idempotency_keys (stored_at);

            -- one row per (event, reaction), written in the event's commit; deleted when the reaction completed. Only a head is
            -- claimable: the oldest row of its (tenant, type, stream, reaction), or any row of a scheduled reaction (S-8, S-9).
            CREATE TABLE IF NOT EXISTS {s}.outbox (
                id           bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                tenant       uuid        NOT NULL,
                reaction     text        NOT NULL,
                type         text        NOT NULL,
                stream_id    uuid        NOT NULL,
                version      bigint      NOT NULL,
                event_id     uuid        NOT NULL,
                due_at       timestamptz NOT NULL,
                head         boolean     NOT NULL DEFAULT false,
                attempts     integer     NOT NULL DEFAULT 0,
                claim_id     uuid        NULL,             -- the current claim; Complete, Retry and Bury must present it
                lease_until  timestamptz NULL,
                last_error   text        NULL,
                UNIQUE (reaction, event_id));
            CREATE INDEX IF NOT EXISTS outbox_heads ON {s}.outbox (due_at, id) WHERE head;
            CREATE INDEX IF NOT EXISTS outbox_stream ON {s}.outbox (tenant, type, stream_id, reaction, id);

            -- rows given up after the delivery policy's attempts (S-5); a human reads and re-drives them
            CREATE TABLE IF NOT EXISTS {s}.outbox_dead (
                id           bigint      PRIMARY KEY,      -- the outbox row's id
                tenant       uuid        NOT NULL,
                reaction     text        NOT NULL,
                type         text        NOT NULL,
                stream_id    uuid        NOT NULL,
                version      bigint      NOT NULL,
                event_id     uuid        NOT NULL,
                attempts     integer     NOT NULL,
                last_error   text        NULL,
                dead_at      timestamptz NOT NULL);

            -- one row per (tenant, job): the cursor of the oldest occurrence not yet run, claimed one at a time with a lease
            -- (step 14, J-4); tenant-less jobs use the empty uuid
            CREATE TABLE IF NOT EXISTS {s}.jobs (
                tenant       uuid        NOT NULL,
                name         text        NOT NULL,
                schedule     text        NOT NULL,         -- cron and zone; a different text at startup recomputes the cursor
                enabled      boolean     NOT NULL DEFAULT true,
                next_at      timestamptz NOT NULL,         -- the cursor: whole seconds
                claim_id     uuid        NULL,             -- the current claim; every later call must present it
                lease_until  timestamptz NULL,             -- until when a claim, or a retry's backoff, holds the row
                attempts     integer     NOT NULL DEFAULT 0,
                last_error   text        NULL,
                PRIMARY KEY (tenant, name));
            CREATE INDEX IF NOT EXISTS jobs_due ON {s}.jobs (next_at) WHERE enabled;

            -- occurrences given up after the delivery policy's attempts (J-7); the cursor moved on, a human re-drives them
            CREATE TABLE IF NOT EXISTS {s}.jobs_dead (
                id           bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                tenant       uuid        NOT NULL,
                name         text        NOT NULL,
                occurrence   timestamptz NOT NULL,
                attempts     integer     NOT NULL,
                last_error   text        NULL,
                dead_at      timestamptz NOT NULL,
                redrive      boolean     NOT NULL DEFAULT false);   -- a re-drive is pending: the row's next claim runs it
            CREATE INDEX IF NOT EXISTS jobs_dead_redrive ON {s}.jobs_dead (tenant, name, id) WHERE redrive;

            CREATE TABLE IF NOT EXISTS {s}.schema_version (version integer NOT NULL);
            INSERT INTO {s}.schema_version SELECT 1 WHERE NOT EXISTS (SELECT 1 FROM {s}.schema_version);
            """;
    }

    /// <summary>
    /// The steps after version 1, additive only (no volatile defaults, no plain <c>CREATE INDEX</c>, no drops or renames within a
    /// major version). Version 2: <c>operations_audit</c>, and the <c>dead_at</c> indexes of <c>outbox_dead</c> and
    /// <c>jobs_dead</c> built concurrently (the retention of step 15). Version 3 (compatible from 1; a sealing store raises it to 3): <c>tenant_keys</c>,
    /// <c>subject_keys</c>, the nullable <c>subjects</c> columns of <c>events</c> and <c>streams</c>, and the GIN index
    /// <c>events_subjects</c> built concurrently (data protection, step 16). Version 4 (compatible from 1): the index
    /// <c>streams_retention</c> on <c>streams (type, updated_at)</c> built concurrently (the retention's scan). Version 5 (compatible
    /// from 1): the nullable <c>refusal</c> column of <c>idempotency_keys</c> (TN-46, a committing refusal replays as itself) and the nullable
    /// <c>device</c> and <c>captured_at</c> columns of <c>events</c> (TN-60b, the capture of an offline device). Version 6 (compatible
    /// from 1): the table <c>user_names</c> (S-15, the users directory: a display name per tenant and user id). Version 7
    /// (compatible from 1): the table <c>seeds</c> (DATA-4, the record of a seed: its start, its end, its error). Version 8
    /// (compatible from 1): the table <c>deleted_streams</c>, the streams a retention deleted whose derived data is not gone yet.
    /// Version 9 (compatible from 1): the nullable <c>client</c> column of <c>events</c>, the application a commit came through.
    /// Version 10 (compatible from 1): <c>user_names</c> holds a user's sealed profile and when they were last seen, and the table
    /// <c>sign_in_codes</c> the one-time codes sent for a change, and <c>settings</c> what administrators set.
    /// </summary>
    /// <param name="schema">The PostgreSQL schema name.</param>
    /// <returns>The steps, in order.</returns>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a plain identifier.</exception>
    public static IReadOnlyList<UpgradeStep> Steps(string schema = DefaultSchema)
    {
        Validate(schema);
        var s = schema;
        return
        [
            new(2, 1, AuditScript(s)),
            new(2, 1, $"CREATE INDEX CONCURRENTLY IF NOT EXISTS outbox_dead_at ON {s}.outbox_dead (dead_at)", Concurrently: true, Index: "outbox_dead_at"),
            new(2, 1, $"CREATE INDEX CONCURRENTLY IF NOT EXISTS jobs_dead_at ON {s}.jobs_dead (dead_at)", Concurrently: true, Index: "jobs_dead_at"),
            // version 3 (step 16, DP-1): the key tables and the subjects of every sealed row; additive, so older code still runs on it
            // until a store that seals raises compatible_from to SealingVersion
            new(3, 1, $"""
                CREATE TABLE IF NOT EXISTS {s}.tenant_keys (
                    tenant      uuid        PRIMARY KEY,
                    key_id      text        NULL,          -- the master key it is wrapped under; NULL once erased
                    wrapped     bytea       NULL,          -- NULL = erased (offboarded): no data key of the tenant opens
                    created_at  timestamptz NOT NULL,
                    erased_at   timestamptz NULL)
                """),
            new(3, 1, $"""
                CREATE TABLE IF NOT EXISTS {s}.subject_keys (
                    tenant      uuid        NOT NULL,
                    subject     uuid        NOT NULL,
                    version     integer     NOT NULL,
                    wrapped     bytea       NULL,          -- NULL = the tombstone of an erased subject
                    created_at  timestamptz NOT NULL,
                    erased_at   timestamptz NULL,
                    PRIMARY KEY (tenant, subject))
                """),
            new(3, 1, $"ALTER TABLE {s}.events ADD COLUMN IF NOT EXISTS subjects uuid[] NULL"),
            new(3, 1, $"ALTER TABLE {s}.streams ADD COLUMN IF NOT EXISTS subjects uuid[] NULL"),
            new(3, 1, $"CREATE INDEX CONCURRENTLY IF NOT EXISTS events_subjects ON {s}.events USING gin (subjects)", Concurrently: true, Index: "events_subjects"),
            // version 4: the retention's scan (DeleteStreams: one type, oldest updated_at first) without a sequential scan and sort
            new(4, 1, $"CREATE INDEX CONCURRENTLY IF NOT EXISTS streams_retention ON {s}.streams (type, updated_at)", Concurrently: true, Index: "streams_retention"),
            // version 5 (TN-46): the refusal a committing change answered, stored with its idempotency key; additive
            new(5, 1, $"ALTER TABLE {s}.idempotency_keys ADD COLUMN IF NOT EXISTS refusal jsonb NULL"),
            // version 5 (TN-60b): the device and time an offline outbox captured a commit at; additive
            new(5, 1, $"ALTER TABLE {s}.events ADD COLUMN IF NOT EXISTS device text NULL, ADD COLUMN IF NOT EXISTS captured_at timestamptz NULL"),
            // version 6 (S-15): the users directory, a display name per (tenant, user id) recorded from the token's claims; additive
            new(6, 1, $"""
                CREATE TABLE IF NOT EXISTS {s}.user_names (
                    tenant      uuid        NOT NULL,      -- the empty uuid for an application without tenants
                    id          text        NOT NULL,      -- the identity provider's subject (Actor.User)
                    name        text        NOT NULL,
                    updated_at  timestamptz NOT NULL,
                    PRIMARY KEY (tenant, id))
                """),
            // version 7 (DATA-4): the record of a seed, so one that stopped half-way is refused instead of taken for data in use; additive
            new(7, 1, $"""
                CREATE TABLE IF NOT EXISTS {s}.seeds (
                    name          text        PRIMARY KEY,   -- the seed's name, e.g. the context
                    started_at    timestamptz NOT NULL,
                    completed_at  timestamptz NULL,          -- NULL = it did not finish: the store holds a part of it
                    error         text        NULL)          -- why it stopped, when it said so
                """),
            // version 8: what a retention deleted until every participant dropped what it derived from it, so a failure is repaired by the next run; additive
            new(8, 1, $"""
                CREATE TABLE IF NOT EXISTS {s}.deleted_streams (
                    tenant      uuid        NOT NULL,
                    type        text        NOT NULL,
                    id          uuid        NOT NULL,
                    deleted_at  timestamptz NOT NULL,
                    PRIMARY KEY (tenant, type, id))
                """),
            // version 9: the application (the token's client id) a commit came through; additive
            new(9, 1, $"ALTER TABLE {s}.events ADD COLUMN IF NOT EXISTS client text NULL"),
            // version 10: profiles in the users directory, sealed with keys, and one-time codes, and settings; additive. A user known before counts as seen now
            new(10, 1, $"""
                ALTER TABLE {s}.user_names
                    ADD COLUMN IF NOT EXISTS profile text        NULL,   -- JSON, or its envelope under the key of subject
                    ADD COLUMN IF NOT EXISTS subject uuid        NULL,   -- whose key seals it; NULL = plain
                    ADD COLUMN IF NOT EXISTS seen_at timestamptz NOT NULL DEFAULT now();
                CREATE TABLE IF NOT EXISTS {s}.sign_in_codes (
                    tenant      uuid        NOT NULL,
                    user_id     text        NOT NULL,
                    id_hash     text        NOT NULL,
                    code_hash   text        NOT NULL,      -- SHA-256 with the id's 128 random bits, which are not stored
                    scope       text        NOT NULL,      -- the change and the aggregate it is for
                    wrong       integer     NOT NULL,
                    created_at  timestamptz NOT NULL,
                    expires_at  timestamptz NOT NULL,
                    PRIMARY KEY (tenant, user_id, id_hash));
                CREATE TABLE IF NOT EXISTS {s}.settings (
                    key         text        PRIMARY KEY,   -- the configuration key, e.g. Tarol:Mail:Host
                    value       text        NOT NULL,      -- a secret's envelope
                    changed_by  text        NOT NULL,
                    changed_at  timestamptz NOT NULL)
                """),
        ];
    }

    /// <summary>The store's schema as a definition for <see cref="NpgsqlSchemaUpgrader"/>.</summary>
    /// <param name="schema">The PostgreSQL schema name.</param>
    /// <returns>The definition (baseline <see cref="Script"/>, <see cref="Steps"/>, table <c>schema_version</c>).</returns>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a plain identifier.</exception>
    public static NpgsqlSchemaDefinition Definition(string schema = DefaultSchema)
        => new("Tarol.Persistence.Npgsql", schema, "schema_version", Script(schema), Steps(schema));

    /// <summary>
    /// The SQL that takes the store's schema from version <paramref name="from"/> to <see cref="Version"/> (0 = an empty
    /// database), for a migration tool; see <see cref="NpgsqlSchemaDefinition.UpgradeScript"/>.
    /// </summary>
    /// <param name="schema">The PostgreSQL schema name.</param>
    /// <param name="from">The stored version (0 = nothing yet).</param>
    /// <returns>The SQL.</returns>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a plain identifier.</exception>
    public static string UpgradeScript(string schema, int from) => Definition(schema).UpgradeScript(from);

    /// <summary>
    /// The audit of the operations entry (step 15, O-3): one row per re-drive, discard, drop or purge, written in the same
    /// statement as the act. The store's and <c>messages_dead</c>'s steps create it in their schema.
    /// </summary>
    /// <param name="schema">The PostgreSQL schema name.</param>
    /// <returns>The SQL.</returns>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a plain identifier.</exception>
    public static string AuditScript(string schema = DefaultSchema)
    {
        Validate(schema);
        return $"""
        CREATE TABLE IF NOT EXISTS {schema}.operations_audit (
            id      bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            at      timestamptz NOT NULL,
            actor   text        NOT NULL,          -- the principal's name
            action  text        NOT NULL,          -- redrive, discard, drop, purge, setting
            target  text        NOT NULL,          -- e.g. reactions:42
            detail  jsonb       NULL)
        """;
    }

    internal static void Validate(string schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!Identifier().IsMatch(schema))
            throw new ArgumentException($"'{schema}' is not a plain PostgreSQL identifier (lowercase letters, digits and _, at most 63 characters).", nameof(schema));
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Identifier();
}
