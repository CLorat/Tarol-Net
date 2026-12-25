using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.Npgsql;

/// <summary>
/// The consumer's dead letters in its own database (M-9, DL-1): table <c>&lt;schema&gt;.messages_dead</c>, usually next to the
/// store's tables. Every transport buries into it the same way; <c>MessageConsumers.Redrive(id)</c> takes one out and runs it again.
/// </summary>
public sealed class NpgsqlMessageDeadLetters : IMessageDeadLetters, IDeadLetterRetention
{
    private readonly NpgsqlDataSource _db;
    private readonly TimeProvider _time;
    private readonly ILogger? _log;
    private readonly string _insert;
    private readonly string _list;
    private readonly string _take;
    private readonly string _page;
    private readonly string _discard;
    private readonly string _takeAudited;
    private readonly string _discardAudited;
    private readonly string _purge;

    /// <summary>Creates the store.</summary>
    /// <param name="dataSource">The consumer's database.</param>
    /// <param name="time">The clock of <see cref="DeadMessage.DeadAt"/>.</param>
    /// <param name="schema">The schema of the table (default <c>tarol</c>, the store's).</param>
    /// <param name="logger">Logs the schema upgrades (event ids 8001–8005); <see langword="null"/> = none.</param>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a plain identifier.</exception>
    public NpgsqlMessageDeadLetters(NpgsqlDataSource dataSource, TimeProvider time, string schema = "tarol", ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(time);
        NpgsqlBusSchema.Validate(schema);
        _db = dataSource;
        _time = time;
        _log = logger;
        Schema = schema;
        const string Columns = "id, subscription, topic, message_id, attempts, reason, headers::text, data, dead_at";
        _insert = $"INSERT INTO {schema}.messages_dead (subscription, topic, message_id, attempts, reason, headers, data, dead_at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)";
        _list = $"SELECT {Columns} FROM {schema}.messages_dead ORDER BY id LIMIT $1";
        _take = $"DELETE FROM {schema}.messages_dead WHERE id = $1 RETURNING {Columns}";
        _page = $"""
            SELECT {Columns} FROM {schema}.messages_dead
            WHERE id > $1 AND ($3::text IS NULL OR headers->>'{MessageHeaders.Tenant}' = $3) AND ($4::text IS NULL OR subscription = $4)
            ORDER BY id LIMIT $2
            """;
        _purge = $"""
            WITH d AS (DELETE FROM {schema}.messages_dead WHERE id IN (SELECT id FROM {schema}.messages_dead WHERE dead_at < $1 ORDER BY dead_at LIMIT $2) RETURNING id),
            a AS (INSERT INTO {schema}.operations_audit (at, actor, action, target, detail)
                  SELECT $3, $4, 'purge', 'messages', jsonb_build_object('rows', count(*), 'before', $1) FROM d HAVING count(*) > 0)
            SELECT count(*) FROM d
            """;
        _discard = $"WITH d AS (DELETE FROM {schema}.messages_dead WHERE id = $1 RETURNING id) SELECT count(*) FROM d";
        // the audit row in the same statement (O-3): DELETE … RETURNING feeds it
        var audit = $"""
            a AS (INSERT INTO {schema}.operations_audit (at, actor, action, target, detail)
                  SELECT $2, $3, $4, 'messages:' || d.id,
                         jsonb_build_object('subscription', d.subscription, 'topic', d.topic, 'message', d.message_id, 'tenant', d.headers->>'{MessageHeaders.Tenant}') FROM d)
            """;
        _takeAudited = $"""
            WITH d AS (DELETE FROM {schema}.messages_dead WHERE id = $1 RETURNING id, subscription, topic, message_id, attempts, reason, headers, data, dead_at),
            {audit}
            SELECT id, subscription, topic, message_id, attempts, reason, headers::text, data, dead_at FROM d
            """;
        _discardAudited = $"""
            WITH d AS (DELETE FROM {schema}.messages_dead WHERE id = $1 RETURNING id, subscription, topic, message_id, headers),
            {audit}
            SELECT count(*) FROM d
            """;
    }

    /// <summary>The schema of the table.</summary>
    public string Schema { get; }

    /// <summary>
    /// Creates or upgrades the table (<see cref="NpgsqlBusSchema.DeadLettersDefinition"/>, version table
    /// <c>messages_dead_version</c>) under a polled advisory lock (operations.md §4).
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException">The table's schema is compatible only from a newer version than this package's.</exception>
    public async Task EnsureSchema(CancellationToken cancellationToken)
    {
        _ = await EnsureSchema(SchemaMode.Upgrade, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates or upgrades the table, or only verifies it, as <paramref name="mode"/> says.</summary>
    /// <param name="mode">Upgrade or verify.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The version afterwards.</returns>
    /// <exception cref="InvalidOperationException">
    /// The schema is compatible only from a newer version; in <see cref="SchemaMode.VerifyOnly"/>, it is missing or older.
    /// </exception>
    public Task<SchemaState> EnsureSchema(SchemaMode mode, CancellationToken cancellationToken)
        => new NpgsqlSchemaUpgrader(_db, NpgsqlBusSchema.DeadLettersDefinition(Schema), _log).Ensure(mode, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Text PostgreSQL cannot store never keeps a message from being buried: U+0000 and lone surrogates are written as U+FFFD, and
    /// when the database still refuses a value (a character outside its encoding), every character that is not ASCII as <c>?</c>.
    /// The body is stored as it arrived.
    /// </remarks>
    public async Task Add(string subscription, Incoming incoming, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(reason);
        try
        {
            await Insert(subscription, incoming, reason, static text => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)).Replace('\0', '\uFFFD'), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState.StartsWith("22", StringComparison.Ordinal))               // data exception
        {
            await Insert(subscription, incoming, reason, static text => Encoding.ASCII.GetString(Encoding.ASCII.GetBytes(text)).Replace('\0', '?'), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task Insert(string subscription, Incoming incoming, string reason, Func<string, string> storable, CancellationToken cancellationToken)
    {
        var headers = incoming.Message is { } message ? message.Headers().ToDictionary(static h => h.Key, h => storable(h.Value)) : [];
        await using var command = _db.CreateCommand(_insert);
        command.Parameters.Add(new() { Value = subscription });
        command.Parameters.Add(new() { Value = storable(incoming.Topic) });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = incoming.Message is { } m ? m.Id : DBNull.Value });
        command.Parameters.Add(new() { Value = incoming.Attempt });
        command.Parameters.Add(new() { Value = storable(FailureReason.Storable(reason)) });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(headers, BusJson.Default.DictionaryStringString) });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Bytea, Value = incoming.Raw.ToArray() });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow() });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeadMessage>> List(int max, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        await using var command = _db.CreateCommand(_list);
        command.Parameters.Add(new() { Value = max });
        return await Read(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeadMessage>> List(DeadLetterQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var command = _db.CreateCommand(_page);
        command.Parameters.Add(new() { Value = query.After });
        command.Parameters.Add(new() { Value = query.Limit });
        command.Parameters.Add(new()
        {
            NpgsqlDbType = NpgsqlDbType.Text,
            Value = query.Tenant.TryGetValue(out Id<ITenant> tenant) ? tenant.Value.ToString("D", CultureInfo.InvariantCulture) : DBNull.Value
        });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)query.Name ?? DBNull.Value });
        return await Read(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Deletes the oldest first, on the <c>dead_at</c> index of schema version 2, with one audit row per call.</remarks>
    public async Task<int> Purge(DateTimeOffset olderThan, int max, string actor, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await using var command = _db.CreateCommand(_purge);
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = olderThan.UtcDateTime });
        command.Parameters.Add(new() { Value = max });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
        command.Parameters.Add(new() { Value = actor });
        return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long? ?? 0);
    }

    /// <inheritdoc />
    string IDeadLetterRetention.Kind => DeadLetterKinds.Messages;

    /// <summary>How many dead letters the table holds (the snapshot signal <c>tarol.messages.dead</c>).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The count.</returns>
    public async Task<long> Count(CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand($"SELECT count(*) FROM {Schema}.messages_dead");
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long n ? n : 0;
    }

    /// <inheritdoc />
    public async Task<bool> Discard(long id, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand(_discard);
        command.Parameters.Add(new() { Value = id });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is 1L;
    }

    /// <inheritdoc />
    /// <remarks>Writes the <c>operations_audit</c> row (action <c>redrive</c>) in the same statement.</remarks>
    public async Task<DeadMessage?> Take(long id, string actor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await using var command = Audited(_takeAudited, id, actor, "redrive");
        return await Read(command, cancellationToken).ConfigureAwait(false) is [var one] ? one : null;
    }

    /// <inheritdoc />
    /// <remarks>Writes the <c>operations_audit</c> row (action <c>discard</c>) in the same statement.</remarks>
    public async Task<bool> Discard(long id, string actor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await using var command = Audited(_discardAudited, id, actor, "discard");
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is 1L;
    }

    private NpgsqlCommand Audited(string sql, long id, string actor, string action)
    {
        var command = _db.CreateCommand(sql);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
        command.Parameters.Add(new() { Value = actor });
        command.Parameters.Add(new() { Value = action });
        return command;
    }

    /// <inheritdoc />
    public async Task<DeadMessage?> Take(long id, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand(_take);
        command.Parameters.Add(new() { Value = id });
        return await Read(command, cancellationToken).ConfigureAwait(false) is [var one] ? one : null;
    }

    private static async Task<List<DeadMessage>> Read(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var list = new List<DeadMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(new DeadMessage(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetInt32(4), reader.GetString(5), JsonSerializer.Deserialize(reader.GetString(6), BusJson.Default.DictionaryStringString) ?? [],
                reader.GetFieldValue<byte[]>(7), reader.GetFieldValue<DateTimeOffset>(8)));
        return list;
    }
}
