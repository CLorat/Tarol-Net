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

    /// <summary>
    /// Recomputes the rollups of <paramref name="keys"/> (every row for <see langword="null"/>) in the caller's transaction; with
    /// <paramref name="on"/> the keys are values of that member's column (§29), resolved to the rows holding them. <paramref name="limited"/>
    /// (a batch of the feed) refuses a change too deep in a hierarchy (§32).
    /// </summary>
    ValueTask RecomputeIn(IReadOnlySet<RowKey>? keys, string? on, bool limited, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken);

    /// <summary>Adds this table and the tables of the rollups over its rows, to any depth (§29), to <paramref name="into"/>.</summary>
    void Tables(ISet<string> into, ISet<string> visited);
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
            if (rollup.ReferenceIsArray || rollup.ReferenceColumn == "id")         // §29: the row's own key has its index
                continue;
            var from = $"rm_{rollup.FromName.Replace('-', '_')}_v{rollup.FromVersion.ToString(CultureInfo.InvariantCulture)}";
            await CreateIndex(SourceSchema,
                $"CREATE INDEX IF NOT EXISTS {IndexName(from, "ref", rollup.ReferenceColumn)} ON {SourceSchema}.{from} (tenant, {NpgsqlReadModelSchema.Quote(rollup.ReferenceColumn)})", cancellationToken).ConfigureAwait(false);
        }
        // §27: the rows below a row are found by their parent column
        var own = $"rm_{TRow.Name.Replace('-', '_')}_v{TRow.Version.ToString(CultureInfo.InvariantCulture)}";
        // §29: a referencing row's change finds the rows matched by their own column On
        foreach (var on in TRow.Rollups.Select(static r => r.OnColumn?.Name).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            await CreateIndex(_schema,
                $"CREATE INDEX IF NOT EXISTS {IndexName(own, "on", on)} ON {Table} (tenant, {NpgsqlReadModelSchema.Quote(on)})", cancellationToken).ConfigureAwait(false);
        }
        foreach (var parent in ProjectionRollups<TRow>.Hierarchies.Select(static h => h.Within.Name).Distinct(StringComparer.Ordinal))
        {
            await CreateIndex(_schema,
                $"CREATE INDEX IF NOT EXISTS {IndexName(own, "within", parent)} ON {Table} (tenant, {NpgsqlReadModelSchema.Quote(parent)})", cancellationToken).ConfigureAwait(false);
        }
    }

    // parallel CREATE … IF NOT EXISTS race on the catalog: under the lock of PrepareIn. One transaction per index, so it never
    // holds the lock of one table while it waits for another.
    private async ValueTask CreateIndex(string schema, string sql, CancellationToken cancellationToken)
    {
        var connection = await Db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await LockPreparation(schema, connection, transaction, cancellationToken).ConfigureAwait(false);
                await using (var index = new NpgsqlCommand(sql, connection, transaction))
                    await index.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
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
        // §29: a recompute of a dependent recomputes the rollups over its rollups in turn: every table down the chain, up front
        var visited = new HashSet<string>(StringComparer.Ordinal) { Table };
        if (ReadModels is { } models)
            foreach (var dependent in ProjectionRollups<TRow>.Dependents)
                if (dependent.Store(models) is INpgsqlRollups target)
                    target.Tables(tables, visited);
        foreach (var table in tables)
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = "tarol.rollups:" + table });
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    void INpgsqlRollups.Tables(ISet<string> into, ISet<string> visited)
    {
        into.Add(Table);
        if (!visited.Add(Table) || ReadModels is not { } models)
            return;
        foreach (var dependent in ProjectionRollups<TRow>.Dependents)
            if (dependent.Store(models) is INpgsqlRollups target)
                target.Tables(into, visited);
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
    /// The values of this row's rollups for <paramref name="rows"/> (§29: with their own columns as written), computed in SQL from the referencing tables (one statement per
    /// rollup: <c>count(DISTINCT id)</c> or <c>max</c>/<c>min</c> grouped by the referenced id, or the distinct collected values).
    /// </summary>
    private async ValueTask<RollupValues[]> ComputeIn(IReadOnlyDictionary<RowKey, TRow> rows, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var rollups = TRow.Rollups;
        var sql = _rollupSql ??= [.. rollups.Select(RollupSql)];
        var keys = rows.Keys.ToArray();
        var tenants = keys.Select(static k => k.Tenant).ToArray();
        var ids = keys.Select(static k => k.Id).ToArray();
        var values = new RollupValues[rollups.Count];
        for (var i = 0; i < rollups.Count; i++)
        {
            values[i] = new RollupValues();
            if (keys.Length == 0)
                continue;
            await using var command = new NpgsqlCommand(sql[i], connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = tenants });
            command.Parameters.Add(new NpgsqlParameter { Value = ids });
            if (rollups[i].Matched)
            {
                // §29: the wanted rows' own On and AndOn as they are written (a write computes before it stores)
                var on = rollups[i].OnColumn;
                var andOn = rollups[i].AndOnColumn;
                command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(k => on is null ? k.Id : IdOf(on.Value(rows[k]))).ToArray() });
                command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(k => andOn is null ? null : IdOf(andOn.Value(rows[k]))).ToArray() });
            }
            var inside = new List<(RowKey Outer, RowKey Inner)>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = new RowKey(reader.GetGuid(0), reader.GetGuid(1));
                if (reader.FieldCount == 4 && !reader.IsDBNull(3))
                {
                    inside.Add((key, new RowKey(key.Tenant, reader.GetGuid(3))));                 // §32: a wanted row below this one
                    continue;
                }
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
            if (inside.Count > 0)
                values[i].Lift(inside, rollups[i].Column.Type, rollups[i].Kind);
        }
        return values;
    }

    // a stored id, or none for null and Guid.Empty
    private static Guid? IdOf(object? value) => value is Guid id && id != Guid.Empty ? id : null;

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
        if (rollup.Matched)
            return MatchedSql(rollup, from, reference);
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

    /// <summary>A max or min within a hierarchy (§27): the walk of <see cref="WalkSql"/>, joined to the referencing rows of every row reached.</summary>
    private string WithinSql(ProjectionRollup<TRow> rollup, ProjectionColumn<TRow> within, string from, string reference)
    {
        if (rollup.Kind is not (RollupKind.Max or RollupKind.Min))
            throw new NotSupportedException($"The rollup '{rollup.Member}' of {typeof(TRow).Name} is a {rollup.Kind}; Within is offered for a max or min (TQRY008).");
        var on = rollup.ReferenceIsArray ? $"c.{reference} @> ARRAY[w.id]" : $"c.{reference} = w.id";
        var filter = rollup.WhereColumn is { } where ? $" AND c.{NpgsqlReadModelSchema.Quote(where)}" : "";
        return WalkSql(within, rollup.WithinWhereColumn, "", "", "") + ExtremeSql(rollup, $"FROM w JOIN {from} c ON c.tenant = w.tenant AND {on}", filter);
    }

    /// <summary>
    /// The rows below the wanted rows (§32): a recursive walk from each of them down through this table's parent column that ends at the
    /// next wanted row (<c>inner</c>, the row itself in a loop). A row has one parent, so each row is reached once however deep the wanted
    /// rows lie in each other; <see cref="RollupValues.Lift"/> carries the values on up. <c>OFFSET 0</c> keeps one index lookup per row.
    /// </summary>
    private string WalkSql(ProjectionColumn<TRow> within, ProjectionColumn<TRow>? where, string seeds, string names, string values)
    {
        var parent = NpgsqlReadModelSchema.Quote(within.Name);
        var enter = where is null ? "" : $" AND t.{NpgsqlReadModelSchema.Quote(where.Name)}";
        return $"WITH RECURSIVE k AS (SELECT * FROM unnest($1::uuid[], $2::uuid[]{seeds}) AS k(tenant, id{names})), "
            + $"w(tenant, root, id, \"inner\"{names}) AS (SELECT k.tenant, k.id, k.id, false{names} FROM k "
            + $"UNION ALL SELECT w.tenant, w.root, t.id, (w.tenant, t.id) IN (SELECT k.tenant, k.id FROM k){names.Replace(", ", ", t.", StringComparison.Ordinal)} "
            + $"FROM w CROSS JOIN LATERAL (SELECT t.id{values} FROM {Table} t WHERE t.tenant = w.tenant AND t.{parent} = w.id{enter} OFFSET 0) t "
            + "WHERE NOT w.\"inner\") ";
    }

    // the best value per wanted row of its own part of the hierarchy, then the pairs of a wanted row and the next ones below it
    private static string ExtremeSql(ProjectionRollup<TRow> rollup, string source, string filter)
    {
        var of = $"c.{NpgsqlReadModelSchema.Quote(rollup.OfColumn!)}";
        return $"SELECT w.tenant, w.root, {(rollup.Kind == RollupKind.Max ? "max" : "min")}({of}), NULL::uuid {source} WHERE NOT w.\"inner\" AND {of} IS NOT NULL{filter} GROUP BY 1, 2 "
            + "UNION ALL SELECT w.tenant, w.root, NULL, w.id FROM w WHERE w.\"inner\"";
    }

    /// <summary>
    /// A rollup matched by this row's columns (§29): the wanted rows come as parameters with the values they are written with
    /// (<c>$3</c> On, or the id; <c>$4</c> AndOn); with Within the rows below them are walked (<see cref="WalkSql"/>), each with its stored
    /// values (a wanted row is not entered again, so its stored values do not come back). A referencing row counts for a reached
    /// row whose On its reference holds (equal, or in a list) and whose AndOn its second reference holds.
    /// </summary>
    private string MatchedSql(ProjectionRollup<TRow> rollup, string from, string reference)
    {
        const string Nil = "'00000000-0000-0000-0000-000000000000'::uuid";
        static string Match(string column, bool array, string value) => array ? $"c.{column} @> ARRAY[{value}]" : $"c.{column} = {value}";
        var on = Match(reference, rollup.ReferenceIsArray, "w.o");
        if (rollup.AndReferenceColumn is { } and)
            on += " AND " + Match(NpgsqlReadModelSchema.Quote(and), rollup.AndReferenceIsArray, "w.a");
        string walk;
        if (rollup.WithinColumn is { } within)
        {
            var o = rollup.OnColumn is { } onColumn ? $"NULLIF(t.{NpgsqlReadModelSchema.Quote(onColumn.Name)}, {Nil})" : "t.id";
            var a = rollup.AndOnColumn is { } andOn ? $"NULLIF(t.{NpgsqlReadModelSchema.Quote(andOn.Name)}, {Nil})" : "NULL::uuid";
            walk = WalkSql(within, rollup.WithinWhereColumn, ", $3::uuid[], $4::uuid[]", ", o, a", $", {o} AS o, {a} AS a");
        }
        else
        {
            walk = "WITH w(tenant, root, id, o, a) AS (SELECT k.tenant, k.id, k.id, k.o, k.a FROM unnest($1::uuid[], $2::uuid[], $3::uuid[], $4::uuid[]) AS k(tenant, id, o, a)) ";
        }
        var joins = new StringBuilder();
        var filter = rollup.WhereColumn is { } where ? $" AND c.{NpgsqlReadModelSchema.Quote(where)}" : "";
        var source = $"FROM w JOIN {from} c ON c.tenant = w.tenant AND {on}";
        switch (rollup.Kind)
        {
            case RollupKind.Count:
                return walk + $"SELECT w.tenant, w.root, count(DISTINCT c.id) {source} WHERE true{filter} GROUP BY 1, 2";
            case RollupKind.Max or RollupKind.Min when rollup.WithinColumn is not null:
                return walk + ExtremeSql(rollup, source, filter);
            case RollupKind.Max or RollupKind.Min:
                var of = $"c.{NpgsqlReadModelSchema.Quote(rollup.OfColumn!)}";
                return walk + $"SELECT w.tenant, w.root, {(rollup.Kind == RollupKind.Max ? "max" : "min")}({of}) {source} WHERE {of} IS NOT NULL{filter} GROUP BY 1, 2";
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
        }
        else
        {
            value = $"c.{NpgsqlReadModelSchema.Quote(rollup.OfColumn!)}";
        }
        return walk + $"SELECT DISTINCT w.tenant, w.root, {value} {source}{joins} WHERE {value} IS NOT NULL{filter}";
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
        var written = new Dictionary<RowKey, TRow>();
        foreach (var row in rows)
            written[row.Key] = row.Row;
        var values = await ComputeIn(written, connection, transaction, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => ProjectionRollups<TRow>.Apply(r, values))];
    }

    /// <inheritdoc />
    async ValueTask INpgsqlRollups.RecomputeIn(IReadOnlySet<RowKey>? keys, string? on, bool limited, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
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
        if (keys is not null && on is not null)
            keys = await MatchingIn(keys, on, connection, transaction, cancellationToken).ConfigureAwait(false);    // §29: the rows holding the values
        var all = keys is null ? null : await AboveIn(keys, connection, transaction, cancellationToken).ConfigureAwait(false);   // §27: and the rows above
        var rows = await LoadIn(all, connection, transaction, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
            return;
        if (limited && keys is not null && all!.Count - keys.Count > ProjectionRollups<TRow>.MaxDepth)
            ProjectionRollups<TRow>.CheckDepth(keys, k => rows.GetValueOrDefault(k)?.Row);
        var values = await ComputeIn(rows.ToDictionary(static r => r.Key, static r => r.Value.Row), connection, transaction, cancellationToken).ConfigureAwait(false);
        var changed = rows.Values.Select(r => ProjectionRollups<TRow>.Apply(r, values)).Where(r => !ReferenceEquals(r, rows[r.Key])).ToList();
        await ReplaceIn(changed, connection, transaction, cancellationToken).ConfigureAwait(false);
        // §29: the rollups over these rows' rollups, in this transaction (their tables are under the rollup lock already)
        await Touch([.. changed.Select(r => (r.Key.Tenant, (TRow?)rows[r.Key].Row, (TRow?)r.Row))], false, limited, connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    // §29: the rows whose column `on` holds one of the (tenant, value) pairs
    private async ValueTask<IReadOnlySet<RowKey>> MatchingIn(IReadOnlySet<RowKey> values, string on, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var found = new HashSet<RowKey>();
        if (values.Count == 0)
            return found;
        var column = NpgsqlReadModelSchema.Quote(TRow.Columns.First(c => c.Member == on).Name);
        await using var command = new NpgsqlCommand(
            $"SELECT tenant, id FROM {Table} WHERE (tenant, {column}) IN (SELECT * FROM unnest($1::uuid[], $2::uuid[]))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = values.Select(static k => k.Tenant).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = values.Select(static k => k.Id).ToArray() });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            found.Add(new RowKey(reader.GetGuid(0), reader.GetGuid(1)));
        return found;
    }

    /// <summary>Test hook (§23): a store that leaves the rollups of other projections stale, to show a test fails without the recompute.</summary>
    internal bool SkipDependents { get; set; }

    /// <summary>
    /// The rollups of other projections over this one (§23): recomputes the rows <paramref name="changes"/> referenced before and
    /// after, in this transaction; every row of theirs when <paramref name="all"/> (this projection has just become current).
    /// </summary>
    private async ValueTask Touch(List<(Guid Tenant, TRow? Before, TRow? After)> changes, bool all, bool limited, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (ReadModels is not { } models || ProjectionRollups<TRow>.Dependents.Count == 0 || SkipDependents)
            return;
        if (all)
        {
            foreach (var dependent in ProjectionRollups<TRow>.Dependents)
                if (dependent.Store(models) is INpgsqlRollups target)
                    await target.RecomputeIn(null, null, limited, connection, transaction, cancellationToken).ConfigureAwait(false);
            return;
        }
        foreach (var (dependent, touched) in ProjectionRollups<TRow>.Touched(changes))
            if (dependent.Store(models) is INpgsqlRollups target)
                await target.RecomputeIn(touched, dependent.MatchedBy, limited, connection, transaction, cancellationToken).ConfigureAwait(false);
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
                    await Touch([.. filled.Select(r => (r.Key.Tenant, before.GetValueOrDefault(r.Key)?.Row, (TRow?)r.Row))], false, false, connection, transaction, cancellationToken)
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
                    await Touch(changes, false, false, connection, transaction, cancellationToken).ConfigureAwait(false);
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
