using System.Data.Common;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.StronglyTypedId;

namespace Tarol.Queries.Npgsql;

/// <summary>
/// The quarantined streams of the projections (<see cref="ProjectionHost.Quarantine"/>) in <c>&lt;schema&gt;.projection_quarantine</c>,
/// next to the checkpoints. The hosts create the table with their read tables; until then nothing is quarantined. Never purged:
/// a record goes when its stream is applied again, deleted, or its projection version is dropped.
/// </summary>
public sealed class NpgsqlProjectionQuarantine : IProjectionQuarantine
{
    private const string Key = "name = $1 AND version = $2 AND tenant = $3 AND type = $4 AND stream_id = $5";

    private readonly NpgsqlDataSource _db;
    private readonly TimeProvider _time;

    /// <summary>Creates the quarantine.</summary>
    /// <param name="dataSource">The database of the read tables.</param>
    /// <param name="schema">Their schema.</param>
    /// <param name="time">The clock of the audit rows; default <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a plain identifier.</exception>
    public NpgsqlProjectionQuarantine(NpgsqlDataSource dataSource, string schema = NpgsqlReadModelSchema.DefaultSchema, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        NpgsqlReadModelSchema.Validate(schema);
        _db = dataSource;
        _time = time ?? TimeProvider.System;
        Schema = schema;
    }

    /// <summary>The schema of the table.</summary>
    public string Schema { get; }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<QuarantineEntry>> Load(string projection, int version, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand($"""
            SELECT id, name, version, tenant, type, stream_id, tx::text, pos, event_id, attempts, error, dead_at, retry
            FROM {Schema}.projection_quarantine WHERE name = $1 AND version = $2 ORDER BY id
            """);
        command.Parameters.Add(new() { Value = projection });
        command.Parameters.Add(new() { Value = version });
        return [.. (await Read(command, cancellationToken).ConfigureAwait(false)).Select(static r => r.Stream)];
    }

    /// <inheritdoc />
    public async ValueTask Save(QuarantineEntry stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            await Upsert(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // an engine's search index prepares no read table
            await using (var create = _db.CreateCommand(NpgsqlReadModelSchema.ProjectionsTable(Schema)))
                await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await Upsert(stream, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task Upsert(QuarantineEntry stream, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand($"""
            INSERT INTO {Schema}.projection_quarantine (name, version, tenant, type, stream_id, tx, pos, event_id, attempts, error, dead_at, retry)
            VALUES ($1, $2, $3, $4, $5, $6::text::xid8, $7, $8, $9, $10, $11, $12)
            ON CONFLICT (name, version, tenant, type, stream_id) DO UPDATE
            SET attempts = excluded.attempts, error = excluded.error, dead_at = excluded.dead_at, retry = excluded.retry
            """);
        AddKey(command, stream);
        command.Parameters.Add(new() { Value = stream.From.Transaction.ToString(CultureInfo.InvariantCulture) });
        command.Parameters.Add(new() { Value = stream.From.Position });
        command.Parameters.Add(new() { Value = stream.EventId });
        command.Parameters.Add(new() { Value = stream.Attempts });
        command.Parameters.Add(new() { Value = stream.Error });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = stream.At.UtcDateTime });
        command.Parameters.Add(new() { Value = stream.RetryRequested });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> Release(QuarantineEntry stream, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var sql = $"DELETE FROM {Schema}.projection_quarantine WHERE {Key}";
        await using var command = transaction switch
        {
            null => _db.CreateCommand(sql),
            NpgsqlTransaction batch => new NpgsqlCommand(sql, batch.Connection, batch),
            _ => throw new ArgumentException("The transaction is not Npgsql's.", nameof(transaction)),
        };
        AddKey(command, stream);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    /// <remarks>The checkpoint of a search index may be in another schema or engine, so the names of the records count too.</remarks>
    public async Task<IReadOnlyList<SignalValue>> Count(CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand($"""
            SELECT p.name, count(q.id)
            FROM (SELECT name, max(version) AS version FROM (SELECT name, version FROM {Schema}.projections
                  UNION ALL SELECT name, version FROM {Schema}.projection_quarantine) v GROUP BY name) p
            LEFT JOIN {Schema}.projection_quarantine q ON q.name = p.name AND q.version = p.version AND q.attempts > 0 AND q.discarded_at IS NULL
            GROUP BY p.name ORDER BY p.name
            """);
        var values = new List<SignalValue>();
        try
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    values.Add(new SignalValue(reader.GetInt64(1), "tarol.projection", reader.GetString(0)));
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];                                                                     // no projection prepared yet
        }
        return values;
    }

    /// <summary>The kind of these dead letters: <see cref="DeadLetterKinds.Projections"/>.</summary>
    string IDeadLetterSource.Kind => DeadLetterKinds.Projections;

    /// <inheritdoc />
    async Task<DeadLetterPage> IDeadLetterSource.List(DeadLetterQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var command = _db.CreateCommand($"""
            SELECT id, name, version, tenant, type, stream_id, tx::text, pos, event_id, attempts, error, dead_at, retry
            FROM {Schema}.projection_quarantine
            WHERE id > $1 AND attempts > 0 AND discarded_at IS NULL
              AND ($3::uuid IS NULL OR tenant = $3) AND ($4::text IS NULL OR name || ' v' || version = $4)
            ORDER BY id LIMIT $2
            """);
        command.Parameters.Add(new() { Value = query.After });
        command.Parameters.Add(new() { Value = query.Limit });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = query.Tenant.TryGetValue(out Id<ITenant> tenant) ? tenant.Value : DBNull.Value });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)query.Name ?? DBNull.Value });
        var rows = await Read(command, cancellationToken).ConfigureAwait(false);
        return new DeadLetterPage([.. rows.Select(static r => new DeadLetterItem(r.Id, DeadLetterKinds.Projections, r.Stream.Name,
            r.Stream.Stream.Tenant == Guid.Empty ? Option.None : (Id<ITenant>)r.Stream.Stream.Tenant,
            $"{r.Stream.Stream.StreamType}/{r.Stream.Stream.Id}/{r.Stream.EventId}", r.Stream.Attempts, r.Stream.Error, r.Stream.At))],
            rows.Count == query.Limit ? rows[^1].Id : null);
    }

    /// <inheritdoc />
    /// <remarks>Requests the retry; the projection's runner applies the stream before its next batch. Audited in the same statement.</remarks>
    Task<bool> IDeadLetterSource.Redrive(long id, string actor, CancellationToken cancellationToken)
        => Act("SET retry = true, discarded_at = NULL WHERE id = $1 AND (NOT retry OR discarded_at IS NOT NULL)", "redrive", id, actor, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The stream is no longer reported, but stays set aside: applying its later events would build a wrong row. Audited in the same statement.</remarks>
    Task<bool> IDeadLetterSource.Discard(long id, string actor, CancellationToken cancellationToken)
        => Act("SET discarded_at = $2 WHERE id = $1 AND discarded_at IS NULL", "discard", id, actor, cancellationToken);

    private async Task<bool> Act(string change, string action, long id, string actor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var sql = $"""
            WITH d AS (UPDATE {Schema}.projection_quarantine {change} RETURNING id, name, version, tenant, type, stream_id, event_id),
            a AS (INSERT INTO {Schema}.operations_audit (at, actor, action, target, detail)
                  SELECT $2, $3, $4, 'projections:' || d.id,
                         jsonb_build_object('projection', d.name, 'version', d.version, 'tenant', d.tenant, 'type', d.type, 'stream', d.stream_id, 'event', d.event_id) FROM d)
            SELECT count(*) FROM d
            """;
        try
        {
            return await Run().ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // read tables in a schema of their own, without the store's audit table
            await using (var create = _db.CreateCommand(NpgsqlReadModelSchema.LockIfMissing(Schema, ["operations_audit"])
                + NpgsqlReadModelSchema.ProjectionsTable(Schema) + NpgsqlSchema.AuditScript(Schema)))
                await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return await Run().ConfigureAwait(false);
        }

        async Task<bool> Run()
        {
            await using var command = _db.CreateCommand(sql);
            command.Parameters.Add(new() { Value = id });
            command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
            command.Parameters.Add(new() { Value = actor });
            command.Parameters.Add(new() { Value = action });
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is 1L;
        }
    }

    private static void AddKey(NpgsqlCommand command, QuarantineEntry stream)
    {
        command.Parameters.Add(new() { Value = stream.Projection });
        command.Parameters.Add(new() { Value = stream.Version });
        command.Parameters.Add(new() { Value = stream.Stream.Tenant });
        command.Parameters.Add(new() { Value = stream.Stream.StreamType });
        command.Parameters.Add(new() { Value = stream.Stream.Id });
    }

    private static async Task<List<(long Id, QuarantineEntry Stream)>> Read(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var list = new List<(long, QuarantineEntry)>();
        try
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var stream = new StreamRef(reader.GetGuid(3), reader.GetString(4), reader.GetGuid(5));
                    var from = new GlobalPosition(ulong.Parse(reader.GetString(6), CultureInfo.InvariantCulture), reader.GetInt64(7));
                    var entry = new QuarantineEntry(reader.GetString(1), reader.GetInt32(2), stream, from, reader.GetGuid(8), reader.GetInt32(9), reader.GetString(10), reader.GetFieldValue<DateTimeOffset>(11));
                    list.Add((reader.GetInt64(0), entry with { RetryRequested = reader.GetBoolean(12) }));
                }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];                                                                     // nothing was quarantined yet
        }
        return list;
    }
}
