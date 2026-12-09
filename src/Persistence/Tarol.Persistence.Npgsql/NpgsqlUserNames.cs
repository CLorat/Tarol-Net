using Npgsql;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql;

/// <summary>
/// The users directory of an <see cref="NpgsqlAggregateStore"/> (<c>user_names</c>, schema version 6; S-15): one row per
/// (tenant, user id) with the display name and when it was written. A write that does not change the name changes nothing.
/// </summary>
public sealed class NpgsqlUserNames : IUserNames
{
    private readonly NpgsqlDataSource _db;
    private readonly TimeProvider _time;
    private readonly string _record;
    private readonly string _find;
    private readonly string _forget;

    internal NpgsqlUserNames(NpgsqlDataSource dataSource, TimeProvider time, string schema)
    {
        _db = dataSource;
        _time = time;
        _record = $"""
            INSERT INTO {schema}.user_names (tenant, id, name, updated_at) VALUES ($1, $2, $3, $4)
            ON CONFLICT (tenant, id) DO UPDATE SET name = excluded.name, updated_at = excluded.updated_at
            WHERE {schema}.user_names.name IS DISTINCT FROM excluded.name
            """;
        _find = $"SELECT id, name FROM {schema}.user_names WHERE tenant = $1 AND id = ANY($2)";
        _forget = $"DELETE FROM {schema}.user_names WHERE tenant = $1 AND id = $2";
    }

    /// <inheritdoc />
    public async ValueTask Record(Option<Id<ITenant>> tenant, string id, string name, CancellationToken cancellationToken)
    {
        UserNames.Validate(id, name);
        await using var command = _db.CreateCommand(_record);
        command.Parameters.Add(new NpgsqlParameter { Value = UserNames.Key(tenant) });
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = name });
        command.Parameters.Add(new NpgsqlParameter { Value = _time.GetUtcNow() });
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<UserName>> Find(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var asked = ids.Where(static i => i is not null).Distinct(StringComparer.Ordinal).ToArray();
        if (asked.Length == 0)
            return [];
        await using var command = _db.CreateCommand(_find);
        command.Parameters.Add(new NpgsqlParameter { Value = UserNames.Key(tenant) });
        command.Parameters.Add(new NpgsqlParameter { Value = asked });
        var found = new List<UserName>(asked.Length);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                found.Add(new UserName(reader.GetString(0), reader.GetString(1)));
        return found;
    }

    /// <inheritdoc />
    public async ValueTask<bool> Forget(Option<Id<ITenant>> tenant, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        await using var command = _db.CreateCommand(_forget);
        command.Parameters.Add(new NpgsqlParameter { Value = UserNames.Key(tenant) });
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }
}
