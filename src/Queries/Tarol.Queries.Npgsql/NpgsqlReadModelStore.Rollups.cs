using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Tarol.Queries.Npgsql;

/// <summary>A read table whose rows hold rollups (queries.md §23): recomputed in the transaction of a referencing projection's write.</summary>
internal interface INpgsqlRollups
{
    /// <summary>The qualified table name: the key of the rollup lock.</summary>
    string Table { get; }

    /// <summary>Recomputes the rollups of <paramref name="keys"/> (every row for <see langword="null"/>) in the caller's transaction.</summary>
    ValueTask RecomputeIn(IReadOnlySet<RowKey>? keys, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>The rollups (Tarol Atlas 07, queries.md §23) of a read table: as the referenced and as the referencing side.</summary>
public sealed partial class NpgsqlReadModelStore<TRow> : INpgsqlRollups
{
    private string[]? _rollupSql;
    private bool _exists;

    // the schema of the referencing tables: the read models' (a rebuild into another schema still reads the current rows)
    private string SourceSchema => (ReadModels as NpgsqlReadModels)?.Schema ?? _schema;

    private static bool Participates => ProjectionRollups<TRow>.Participates;

    /// <summary>
    /// The indexes the rollups of this row need on the referencing tables (tenant, reference) for a single reference; a list of ids
    /// has its GIN index already (an array column). The referencing tables are prepared first (the rollups are computed from them).
    /// </summary>
    private async ValueTask PrepareRollups(CancellationToken cancellationToken)
    {
        if (!ProjectionRollups<TRow>.Any)
            return;
        var models = Models();
        foreach (var rollup in TRow.Rollups)
        {
            await rollup.PrepareFrom(models, cancellationToken).ConfigureAwait(false);
            if (rollup.ReferenceIsArray)
                continue;
            var from = $"rm_{rollup.FromName.Replace('-', '_')}_v{rollup.FromVersion.ToString(CultureInfo.InvariantCulture)}";
            await using var index = Db.CreateCommand(
                $"CREATE INDEX IF NOT EXISTS {IndexName(from, "ref", rollup.ReferenceColumn)} ON {SourceSchema}.{from} (tenant, {NpgsqlReadModelSchema.Quote(rollup.ReferenceColumn)})");
            await index.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        // §27: the rows below a row are found by their parent column
        var own = $"rm_{TRow.Name.Replace('-', '_')}_v{TRow.Version.ToString(CultureInfo.InvariantCulture)}";
        foreach (var parent in ProjectionRollups<TRow>.Hierarchies.Select(static h => h.Within.Name).Distinct(StringComparer.Ordinal))
        {
            await using var index = Db.CreateCommand(
                $"CREATE INDEX IF NOT EXISTS {IndexName(own, "within", parent)} ON {Table} (tenant, {NpgsqlReadModelSchema.Quote(parent)})");
            await index.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // rm_<name>_v<n>_<kind>_<column>, at most 63 bytes (a hash of the column when longer)
    private static string IndexName(string table, string kind, string column)
    {
        var name = $"{table}_{kind}_{column}";
        return name.Length <= 63 ? name
            : $"{table}_{kind}_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(column)))[..8]}"[..Math.Min(63, table.Length + kind.Length + 10)];
    }

    /// <summary>
    /// The rollup lock (§23): every write of rows that take part in a rollup takes, after its checkpoint, a transaction lock per
    /// table holding rollups it writes or recomputes (this one when its rows hold rollups, those of the projections rolling up over
    /// it), in name order. So a row and the rows its rollup is computed from never change while it is computed: a referencing
    /// write that the computation does not see yet recomputes the row after it.
    /// </summary>
    private async ValueTask LockRollups(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var tables = new SortedSet<string>(StringComparer.Ordinal);
        if (ProjectionRollups<TRow>.Any)
            tables.Add(Table);
        if (ReadModels is { } models)
            foreach (var dependent in ProjectionRollups<TRow>.Dependents)
                if (dependent.Store(models) is INpgsqlRollups target)
                    tables.Add(target.Table);
        foreach (var table in tables)
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = "tarol.rollups:" + table });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The stored state of this projection's checkpoint, locked: a batch that makes it current recomputes every dependent rollup.</summary>
    private async ValueTask<bool> WasCurrent(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT state FROM {_schema}.projections WHERE name = $1 AND version = $2 FOR UPDATE", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = TRow.Name });
        command.Parameters.Add(new NpgsqlParameter { Value = TRow.Version });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is "current";
    }

    /// <summary>The stored rows of <paramref name="keys"/> (all rows for <see langword="null"/>), locked until the transaction ends.</summary>
    private async ValueTask<Dictionary<RowKey, Versioned<TRow>>> LoadIn(IReadOnlyCollection<RowKey>? keys, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<RowKey, Versioned<TRow>>();
        if (keys is { Count: 0 })
            return found;
        var columns = $"tenant, id, version, doc::text{(TRow.PerEntity ? ", stream_id" : "")}";
        await using var command = new NpgsqlCommand(keys is null
            ? $"SELECT {columns} FROM {Table} ORDER BY tenant, id FOR UPDATE"
            : $"SELECT {columns} FROM {Table} WHERE (tenant, id) IN (SELECT * FROM unnest($1::uuid[], $2::uuid[])) ORDER BY tenant, id FOR UPDATE", connection, transaction);
        if (keys is not null)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Tenant).ToArray() });
            command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Id).ToArray() });
        }
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = new RowKey(reader.GetGuid(0), reader.GetGuid(1));
            found[key] = new Versioned<TRow>(key, reader.GetInt64(2), Deserialize(reader.GetString(3))) { Stream = TRow.PerEntity ? reader.GetGuid(4) : key.Id };
        }
        return found;
    }

    /// <summary>
    /// The values of this row's rollups for <paramref name="keys"/>, computed in SQL from the referencing tables (one statement per
    /// rollup: <c>count(DISTINCT id)</c> or <c>max</c>/<c>min</c> grouped by the referenced id, or the distinct collected values).
    /// </summary>
    private async ValueTask<RollupValues[]> ComputeIn(IReadOnlyCollection<RowKey> keys, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var rollups = TRow.Rollups;
        var sql = _rollupSql ??= [.. rollups.Select(RollupSql)];
        var tenants = keys.Select(static k => k.Tenant).ToArray();
        var ids = keys.Select(static k => k.Id).ToArray();
        var values = new RollupValues[rollups.Count];
        for (var i = 0; i < rollups.Count; i++)
        {
            values[i] = new RollupValues();
            if (keys.Count == 0)
                continue;
            await using var command = new NpgsqlCommand(sql[i], connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = tenants });
            command.Parameters.Add(new NpgsqlParameter { Value = ids });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = new RowKey(reader.GetGuid(0), reader.GetGuid(1));
                switch (rollups[i].Kind)
                {
                    case RollupKind.Count:
                        values[i].SetCount(key, reader.GetInt64(2));
                        break;
                    case RollupKind.Max or RollupKind.Min:
                        values[i].Add(key, Stored(reader, 2, rollups[i].Column.Type));
                        break;
                    default:
                        values[i].Add(key, reader.GetValue(2));
                        break;
                }
            }
        }
        return values;
    }

    // a max or min in the form the column map stores: GetValue gives a DateTime for timestamptz (Npgsql 11; date already gives
    // a DateOnly, read explicitly all the same)
    private static object Stored(NpgsqlDataReader reader, int ordinal, ColumnType type) => type switch
    {
        ColumnType.Date => reader.GetFieldValue<DateOnly>(ordinal),
        ColumnType.TimestampTz => reader.GetFieldValue<DateTimeOffset>(ordinal),
        _ => reader.GetValue(ordinal),
    };

    private string RollupSql(ProjectionRollup<TRow> rollup)
    {
        var from = $"{SourceSchema}.rm_{rollup.FromName.Replace('-', '_')}_v{rollup.FromVersion.ToString(CultureInfo.InvariantCulture)}";
        var reference = NpgsqlReadModelSchema.Quote(rollup.ReferenceColumn);
        var sql = new StringBuilder();
        var joins = new StringBuilder();
        string referenced, filter;
        if (rollup.ReferenceIsArray)
        {
            // a list of ids: the GIN index finds the rows holding one of them, the lateral unnest names which
            joins.Append(CultureInfo.InvariantCulture, $" CROSS JOIN LATERAL unnest(c.{reference}) AS r(id)");
            referenced = "r.id";
            filter = $"c.{reference} && $2::uuid[] AND (c.tenant, r.id) IN (SELECT * FROM unnest($1::uuid[], $2::uuid[]))";
        }
        else
        {
            referenced = $"c.{reference}";
            filter = $"(c.tenant, c.{reference}) IN (SELECT * FROM unnest($1::uuid[], $2::uuid[]))";
        }
        if (rollup.WhereColumn is { } where)
            filter += $" AND c.{NpgsqlReadModelSchema.Quote(where)}";
        if (rollup.WithinColumn is { } within)
            return WithinSql(rollup, within, from, reference);
        if (rollup.Kind == RollupKind.Count)
        {
            sql.Append(CultureInfo.InvariantCulture, $"SELECT c.tenant, {referenced}, count(DISTINCT c.id) FROM {from} c{joins} WHERE {filter} GROUP BY 1, 2");
            return sql.ToString();
        }
        if (rollup.Kind is RollupKind.Max or RollupKind.Min)
        {
            // a scalar column (the generator checks it); nulls never win, a key without values gets no row (the member's null)
            var of = $"c.{NpgsqlReadModelSchema.Quote(rollup.OfColumn!)}";
            sql.Append(CultureInfo.InvariantCulture,
                $"SELECT c.tenant, {referenced}, {(rollup.Kind == RollupKind.Max ? "max" : "min")}({of}) FROM {from} c{joins} WHERE {filter} AND {of} IS NOT NULL GROUP BY 1, 2");
            return sql.ToString();
        }
        string value;
        if (rollup.OfColumn == "id")
        {
            value = "c.id";
        }
        else if (rollup.OfIsArray)
        {
            joins.Append(CultureInfo.InvariantCulture, $" CROSS JOIN LATERAL unnest(c.{NpgsqlReadModelSchema.Quote(rollup.OfColumn!)}) AS v(value)");
            value = "v.value";
            filter += " AND v.value IS NOT NULL";
        }
        else
        {
            value = $"c.{NpgsqlReadModelSchema.Quote(rollup.OfColumn!)}";
            filter += $" AND {value} IS NOT NULL";
        }
        sql.Append(CultureInfo.InvariantCulture, $"SELECT DISTINCT c.tenant, {referenced}, {value} FROM {from} c{joins} WHERE {filter}");
        return sql.ToString();
    }

    /// <summary>
    /// A max or min within a hierarchy (§27): a recursive walk from each wanted row down through this table's parent column (<c>UNION</c>
    /// keeps each (row, row below) once, so a loop ends), joined to the referencing rows of every row reached.
    /// </summary>
    private string WithinSql(ProjectionRollup<TRow> rollup, ProjectionColumn<TRow> within, string from, string reference)
    {
        if (rollup.Kind is not (RollupKind.Max or RollupKind.Min))
            throw new NotSupportedException($"The rollup '{rollup.Member}' of {typeof(TRow).Name} is a {rollup.Kind}; Within is offered for a max or min (TQRY008).");
        var enter = rollup.WithinWhereColumn is { } entered ? $" AND t.{NpgsqlReadModelSchema.Quote(entered.Name)}" : "";
        var on = rollup.ReferenceIsArray ? $"c.{reference} @> ARRAY[w.id]" : $"c.{reference} = w.id";
        var filter = rollup.WhereColumn is { } where ? $" AND c.{NpgsqlReadModelSchema.Quote(where)}" : "";
        var of = $"c.{NpgsqlReadModelSchema.Quote(rollup.OfColumn!)}";
        return "WITH RECURSIVE w(tenant, root, id) AS (SELECT k.tenant, k.id, k.id FROM unnest($1::uuid[], $2::uuid[]) AS k(tenant, id) "
            + $"UNION SELECT w.tenant, w.root, t.id FROM w JOIN {Table} t ON t.tenant = w.tenant AND t.{NpgsqlReadModelSchema.Quote(within.Name)} = w.id{enter}) "
            + $"SELECT w.tenant, w.root, {(rollup.Kind == RollupKind.Max ? "max" : "min")}({of}) FROM w JOIN {from} c ON c.tenant = w.tenant AND {on} "
            + $"WHERE {of} IS NOT NULL{filter} GROUP BY 1, 2";
    }

    /// <summary>
    /// <paramref name="keys"/> and the rows above them whose rollups within a hierarchy a change below may change (§27): up through
    /// the parent column while a row may be entered; <c>UNION</c> ends a loop.
    /// </summary>
    private async ValueTask<IReadOnlySet<RowKey>> AboveIn(IReadOnlySet<RowKey> keys, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var hierarchies = ProjectionRollups<TRow>.Hierarchies;
        if (hierarchies.Count == 0 || keys.Count == 0)
            return keys;
        var all = keys.ToHashSet();
        var tenants = keys.Select(static k => k.Tenant).ToArray();
        var ids = keys.Select(static k => k.Id).ToArray();
        foreach (var (within, where) in hierarchies)
        {
            var parent = NpgsqlReadModelSchema.Quote(within.Name);
            var enter = where is null ? "" : $" AND t.{NpgsqlReadModelSchema.Quote(where.Name)}";
            await using var command = new NpgsqlCommand(
                "WITH RECURSIVE a(tenant, id) AS (SELECT * FROM unnest($1::uuid[], $2::uuid[]) "
                + $"UNION SELECT t.tenant, t.{parent} FROM a JOIN {Table} t ON t.tenant = a.tenant AND t.id = a.id WHERE t.{parent} IS NOT NULL{enter}) "
                + "SELECT tenant, id FROM a", connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = tenants });
            command.Parameters.Add(new NpgsqlParameter { Value = ids });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                all.Add(new RowKey(reader.GetGuid(0), reader.GetGuid(1)));
        }
        return all;
    }

    /// <summary>The rows with this row's rollups computed from the referencing tables as they are now (under the rollup lock).</summary>
    private async ValueTask<IReadOnlyList<Versioned<TRow>>> FillIn(IReadOnlyList<Versioned<TRow>> rows, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (!ProjectionRollups<TRow>.Any || rows.Count == 0)
            return rows;
        var values = await ComputeIn([.. rows.Select(static r => r.Key).Distinct()], connection, transaction, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => ProjectionRollups<TRow>.Apply(r, values))];
    }

    /// <inheritdoc />
    async ValueTask INpgsqlRollups.RecomputeIn(IReadOnlySet<RowKey>? keys, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (!_exists)
        {
            // a referencing projection may write before any host prepared this table: no table, no rows to recompute
            await using var exists = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection, transaction);
            exists.Parameters.Add(new NpgsqlParameter { Value = Table });
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                return;
            _exists = true;
        }
        if (keys is not null)
            keys = await AboveIn(keys, connection, transaction, cancellationToken).ConfigureAwait(false);   // §27: and the rows above
        var rows = await LoadIn(keys, connection, transaction, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
            return;
        var values = await ComputeIn([.. rows.Keys], connection, transaction, cancellationToken).ConfigureAwait(false);
        var changed = rows.Values.Select(r => ProjectionRollups<TRow>.Apply(r, values)).Where(r => !ReferenceEquals(r, rows[r.Key])).ToList();
        await ReplaceIn(changed, connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Test hook (§23): a store that leaves the rollups of other projections stale, to show a test fails without the recompute.</summary>
    internal bool SkipDependents { get; set; }

    /// <summary>
    /// The rollups of other projections over this one (§23): recomputes the rows <paramref name="changes"/> referenced before and
    /// after, in this transaction; every row of theirs when <paramref name="all"/> (this projection has just become current).
    /// </summary>
    private async ValueTask Touch(List<(Guid Tenant, TRow? Before, TRow? After)> changes, bool all, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (ReadModels is not { } models || ProjectionRollups<TRow>.Dependents.Count == 0 || SkipDependents)
            return;
        if (all)
        {
            foreach (var dependent in ProjectionRollups<TRow>.Dependents)
                if (dependent.Store(models) is INpgsqlRollups target)
                    await target.RecomputeIn(null, connection, transaction, cancellationToken).ConfigureAwait(false);
            return;
        }
        foreach (var (dependent, touched) in ProjectionRollups<TRow>.Touched(changes))
            if (dependent.Store(models) is INpgsqlRollups target)
                await target.RecomputeIn(touched, connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Rewrites rows whatever their version (an erasure's re-fold) with the rollup lock, the rollups filled and the dependents recomputed.</summary>
    private async ValueTask ReplaceWithRollups(IReadOnlyList<Versioned<TRow>> rows, CancellationToken cancellationToken)
    {
        var connection = await Db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                try
                {
                    await LockRollups(connection, transaction, cancellationToken).ConfigureAwait(false);
                    var before = ProjectionRollups<TRow>.Dependents.Count > 0
                        ? await LoadIn([.. rows.Select(static r => r.Key)], connection, transaction, cancellationToken).ConfigureAwait(false)
                        : [];
                    var filled = await FillIn(rows, connection, transaction, cancellationToken).ConfigureAwait(false);
                    await ReplaceIn([.. filled], connection, transaction, cancellationToken).ConfigureAwait(false);
                    await Touch([.. filled.Select(r => (r.Key.Tenant, before.GetValueOrDefault(r.Key)?.Row, (TRow?)r.Row))], false, connection, transaction, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
                {
                    return;                                                           // TN-25: no table yet, it is built later
                }
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Deletes rows (<c>WHERE</c> over the key or the stream) with the rollup lock and recomputes the dependents' rows they referenced.</summary>
    private async ValueTask<int> RemoveWithRollups(string match, IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken)
    {
        var connection = await Db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var changes = new List<(Guid, TRow?, TRow?)>();
                try
                {
                    await LockRollups(connection, transaction, cancellationToken).ConfigureAwait(false);
                    await using (var command = new NpgsqlCommand(
                        $"DELETE FROM {Table} t USING unnest($1::uuid[], $2::uuid[]) AS k(tenant, id) WHERE t.tenant = k.tenant AND {match} RETURNING t.tenant, t.doc::text",
                        connection, transaction))
                    {
                        command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Tenant).ToArray() });
                        command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Id).ToArray() });
                        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            changes.Add((reader.GetGuid(0), Deserialize(reader.GetString(1)), null));
                    }
                    await Touch(changes, false, connection, transaction, cancellationToken).ConfigureAwait(false);
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
                {
                    return 0;                                                         // TN-25: no table, no rows
                }
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return changes.Count;
            }
        }
    }
}
