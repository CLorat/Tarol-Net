using Npgsql;

namespace Tarol.Persistence.Npgsql;

/// <summary>
/// The seed of an <see cref="NpgsqlAggregateStore"/> (<c>seeds</c>, schema version 7; review finding DATA-4): whether
/// <c>events</c> holds no row, read from the table and not through the feed, and a seed that runs once. <see cref="Fill"/>
/// holds a <b>session</b> advisory lock per PostgreSQL schema on a connection of its own while the seed's commands commit on
/// others, and writes one row per seed: its start before the first step, its end after the last, its error when it stopped.
/// </summary>
public sealed class NpgsqlStoreSeed : IStoreSeed
{
    private readonly NpgsqlDataSource _db;
    private readonly TimeProvider _time;
    private readonly string _lockKey;
    private readonly string _isEmpty;
    private readonly string _last;
    private readonly string _start;
    private readonly string _end;

    internal NpgsqlStoreSeed(NpgsqlDataSource dataSource, TimeProvider time, string schema)
    {
        _db = dataSource;
        _time = time;
        _lockKey = schema + ".seed";
        _isEmpty = $"SELECT NOT EXISTS (SELECT 1 FROM {schema}.events)";
        // an unfinished seed first: it is the one to refuse
        _last = $"SELECT name, started_at, completed_at, error FROM {schema}.seeds ORDER BY completed_at NULLS FIRST LIMIT 1";
        _start = $"INSERT INTO {schema}.seeds (name, started_at) VALUES ($1, $2)";
        _end = $"UPDATE {schema}.seeds SET completed_at = $2, error = $3 WHERE name = $1";
    }

    /// <inheritdoc />
    public async ValueTask<bool> IsEmpty(CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand(_isEmpty);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <inheritdoc />
    public async Task<bool> Fill(string name, Func<CancellationToken, Task> fill, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(fill);
        var connection = await _db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await Lock(connection, cancellationToken).ConfigureAwait(false);
            try
            {
                if (await Last(connection, cancellationToken).ConfigureAwait(false) is { } earlier)
                    return earlier.CompletedAt is null ? throw new SeedIncompleteException(earlier.Name, earlier.StartedAt, earlier.Error) : false;
                await using (var empty = new NpgsqlCommand(_isEmpty, connection))
                    if (await empty.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                        return false;
                await Write(connection, _start, cancellationToken, name, _time.GetUtcNow()).ConfigureAwait(false);
                try
                {
                    await fill(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    try
                    {
                        // why it stopped, for the refusal at the next start; without it the row still says "did not finish"
                        await Write(connection, _end, CancellationToken.None, name, DBNull.Value, e.Message).ConfigureAwait(false);
                    }
                    catch (NpgsqlException)
                    {
                    }
                    throw;
                }
                await Write(connection, _end, cancellationToken, name, _time.GetUtcNow(), DBNull.Value).ConfigureAwait(false);
                return true;
            }
            finally
            {
                // the pool resets the session as well; unlocking here frees a waiting instance at once
                if (connection.State == System.Data.ConnectionState.Open)
                    await Write(connection, "SELECT pg_advisory_unlock(hashtext($1))", CancellationToken.None, _lockKey).ConfigureAwait(false);
            }
        }
    }

    // poll, as the schema upgrader does: a session blocked in pg_advisory_lock is a running transaction, which holds the feed back
    private async Task Lock(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        while (true)
        {
            await using (var attempt = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtext($1))", connection))
            {
                attempt.Parameters.Add(new() { Value = _lockKey });
                if (await attempt.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
                    return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(string Name, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, string? Error)?> Last(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(_last, connection);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return null;
            return (reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1),
                await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3));
        }
    }

    private static async Task Write(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
            command.Parameters.Add(new() { Value = value });
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
