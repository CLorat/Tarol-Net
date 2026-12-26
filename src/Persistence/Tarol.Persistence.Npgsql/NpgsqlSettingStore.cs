using Npgsql;
using NpgsqlTypes;

namespace Tarol.Persistence.Npgsql;

/// <summary>The settings of an <see cref="NpgsqlAggregateStore"/> (<c>settings</c>, schema version 10). Each change writes <c>operations_audit</c> in the same transaction.</summary>
public sealed class NpgsqlSettingStore : ISettingStore
{
    private readonly NpgsqlDataSource _db;
    private readonly TimeProvider _time;
    private readonly string _all;
    private readonly string _lock;
    private readonly string _set;
    private readonly string _remove;

    internal NpgsqlSettingStore(NpgsqlDataSource dataSource, TimeProvider time, string schema)
    {
        _db = dataSource;
        _time = time;
        _all = $"SELECT key, value, changed_by, changed_at FROM {schema}.settings";
        _lock = $"LOCK TABLE {schema}.settings IN SHARE ROW EXCLUSIVE MODE";                      // one change after the other; reading goes on
        // an unchanged value keeps who set it, and leaves no audit row
        _set = $"""
            WITH o AS (SELECT value FROM {schema}.settings WHERE key = $1),
            s AS (INSERT INTO {schema}.settings (key, value, changed_by, changed_at) SELECT $1, $2, $3, $4 WHERE NOT EXISTS (SELECT 1 FROM o WHERE value = $2)
                  ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, changed_by = EXCLUDED.changed_by, changed_at = EXCLUDED.changed_at RETURNING 1)
            INSERT INTO {schema}.operations_audit (at, actor, action, target, detail)
            SELECT $4, $3, 'setting', $1, CASE WHEN $5 THEN NULL ELSE jsonb_build_object('from', (SELECT value FROM o), 'to', $2) END FROM s
            """;
        _remove = $"""
            WITH o AS (DELETE FROM {schema}.settings WHERE key = $1 RETURNING value)
            INSERT INTO {schema}.operations_audit (at, actor, action, target, detail)
            SELECT $3, $2, 'setting', $1, CASE WHEN $4 THEN NULL ELSE jsonb_build_object('from', value, 'to', NULL) END FROM o
            """;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<StoredSetting>> All(CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand(_all);
        var found = new List<StoredSetting>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                found.Add(new StoredSetting(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3)));
        return found;
    }

    /// <inheritdoc />
    public async ValueTask Save(IReadOnlyDictionary<string, string?> values, IReadOnlySet<string> secrets, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var now = _time.GetUtcNow();
        await using var connection = await _db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var gate = new NpgsqlCommand(_lock, connection, transaction))
            await gate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (key, value) in values)
        {
            await using var command = new NpgsqlCommand(value is null ? _remove : _set, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = key, NpgsqlDbType = NpgsqlDbType.Text });
            if (value is not null)
                command.Parameters.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = actor, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            command.Parameters.Add(new NpgsqlParameter { Value = secrets.Contains(key), NpgsqlDbType = NpgsqlDbType.Boolean });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
