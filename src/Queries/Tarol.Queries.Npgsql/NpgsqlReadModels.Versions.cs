using Npgsql;
using NpgsqlTypes;
using Tarol.Persistence;

namespace Tarol.Queries.Npgsql;

// An erasure in the versions this process does not run (docs/migration/data-protection.md §23).
public sealed partial class NpgsqlReadModels : IReadModelVersions
{
    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<(int Version, int Rows)>> RemoveStreams(string projection, IReadOnlyCollection<int> hosted, string streamType,
        IReadOnlyCollection<StreamRef> streams, IReadOnlyCollection<string> gathered, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(gathered);
        var removed = new List<(int, int)>();
        if (streams.Count == 0)
            return removed;
        foreach (var other in await Others(projection, hosted, cancellationToken).ConfigureAwait(false))
        {
            // the row's own id or stream, and every id it holds: a copied value ([From]) belongs to the stream a column names
            var own = "t.id = ANY($5) OR " + string.Join(" OR ", other.Ids.Select(static c => c.IsArray ? $"t.{c.Name} && $5" : $"t.{c.Name} = ANY($5)").DefaultIfEmpty("false"));
            foreach (var column in gathered.Intersect(other.Columns).Select(NpgsqlReadModelSchema.Quote))
                own += $" OR nullif(t.{column}::text, '{{}}') <> ''";
            var rows = 0;
            foreach (var tenant in streams.GroupBy(static s => s.Tenant))
                rows += await Remove(projection, streamType, other, own, tenant.Key, [.. tenant.Select(static s => s.Id).Distinct()], cancellationToken).ConfigureAwait(false);
            removed.Add((other.Version, rows));
        }
        return removed;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<(int Version, int Rows)>> RemoveTenant(string projection, IReadOnlyCollection<int> hosted, string streamType, Guid tenant,
        CancellationToken cancellationToken)
    {
        var removed = new List<(int, int)>();
        foreach (var other in await Others(projection, hosted, cancellationToken).ConfigureAwait(false))
            removed.Add((other.Version, await Remove(projection, streamType, other, "$5::uuid[] IS NOT NULL", tenant, [], cancellationToken).ConfigureAwait(false)));
        return removed;
    }

    private sealed record StoredVersion(int Version, string Table, bool PerEntity, string[] Columns, IReadOnlyList<(string Name, bool IsArray)> Ids);

    private async Task<List<StoredVersion>> Others(string projection, IReadOnlyCollection<int> hosted, CancellationToken cancellationToken)
    {
        ValidateName(projection);
        ArgumentNullException.ThrowIfNull(hosted);
        var others = new List<StoredVersion>();
        await using var command = _db.CreateCommand($"""
            SELECT p.version, t.oid::regclass::text, a.names, a.uuids, to_regclass('{Schema}.projection_quarantine') IS NOT NULL
            FROM {Schema}.projections p
            CROSS JOIN LATERAL (SELECT to_regclass('{Schema}.rm_' || replace(p.name, '-', '_') || '_v' || p.version) AS oid) t
            CROSS JOIN LATERAL (SELECT array_agg(attname::text) AS names, array_agg(CASE atttypid WHEN 'uuid'::regtype THEN 1 WHEN 'uuid[]'::regtype THEN 2 ELSE 0 END) AS uuids
                                FROM pg_attribute WHERE attrelid = t.oid AND attnum > 0 AND NOT attisdropped) a
            WHERE p.name = $1 AND p.version <> ALL ($2) AND t.oid IS NOT NULL ORDER BY p.version
            """);
        command.Parameters.Add(new() { Value = projection });
        command.Parameters.Add(new() { Value = hosted.ToArray() });
        var quarantines = true;
        try
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var (version, table) = (reader.GetInt32(0), reader.GetString(1));
                    var names = reader.GetFieldValue<string[]>(2);
                    var uuids = reader.GetFieldValue<int[]>(3);
                    if (Array.IndexOf(names, "tenant") is not (>= 0 and var tenant) || uuids[tenant] != 1 || Array.IndexOf(names, "id") is not (>= 0 and var id) || uuids[id] != 1)
                        throw new InvalidOperationException($"The table {table} of '{projection}' v{version} has no tenant and id columns, so an erasure cannot find the rows of a stream in it: "
                            + $"drop the version (DropVersion(\"{projection}\", {version})), then run the erasure again.");
                    others.Add(new StoredVersion(version, table, names.Contains("stream_id"), names,
                        [.. names.Select((n, i) => (Name: n, Kind: uuids[i])).Where(static c => c.Kind != 0 && c.Name is not ("tenant" or "id")).Select(static c => (NpgsqlReadModelSchema.Quote(c.Name), c.Kind == 2))]));
                    quarantines = reader.GetBoolean(4);
                }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];                                                                     // no projection prepared yet
        }
        if (others.Count > 0 && !quarantines)
            await using (var create = _db.CreateCommand(NpgsqlReadModelSchema.ProjectionsTable(Schema)))
                await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return others;
    }

    // one statement: the rows go and their runner, if any, is asked to build them again (attempts 0: nothing failed, it is no dead letter)
    private async Task<int> Remove(string projection, string streamType, StoredVersion other, string condition, Guid tenant, Guid[] ids, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand($"""
            WITH gone AS (DELETE FROM {other.Table} t WHERE t.tenant = $4 AND ({condition}) RETURNING t.{(other.PerEntity ? "stream_id" : "id")} AS stream),
            ask AS (INSERT INTO {Schema}.projection_quarantine (name, version, tenant, type, stream_id, tx, pos, event_id, attempts, error, dead_at, retry)
                    SELECT DISTINCT $1, $2::integer, $4::uuid, $3, stream, '0'::xid8, 0, '{Guid.Empty}'::uuid, 0, 'rows removed by an erasure', $6::timestamptz, true FROM gone
                    ON CONFLICT (name, version, tenant, type, stream_id) DO UPDATE SET retry = true)
            SELECT count(*) FROM gone
            """);
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Text, Value = projection });
        command.Parameters.Add(new() { Value = other.Version });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Text, Value = streamType });
        command.Parameters.Add(new() { Value = tenant });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = ids });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = _time.GetUtcNow().UtcDateTime });
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }
}
