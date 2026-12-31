using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using NpgsqlTypes;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Queries.Npgsql;

/// <summary>
/// The read table of one projection version on PostgreSQL (QR-2, QR-3): <c>&lt;schema&gt;.rm_&lt;name&gt;_v&lt;n&gt;</c> with
/// typed columns written by the host next to the row as <c>jsonb</c>, and its checkpoint row in <c>&lt;schema&gt;.projections</c>.
/// A write moves the checkpoint first, guarded by the position the batch read from (the row lock serializes two runners:
/// the second finds 0 rows, rolls back and re-reads), then upserts the rows whose version is above the stored one; one
/// transaction.
/// </summary>
/// <typeparam name="TRow">The row record; its type must be in the application's <c>JsonSerializerContext</c>.</typeparam>
public sealed partial class NpgsqlReadModelStore<TRow> : IReadModelStore<TRow>
    where TRow : class, IProjection<TRow>
{
    private readonly NpgsqlDataSource? _db;
    private readonly JsonTypeInfo<TRow> _json;
    private readonly IReadOnlyList<ProjectionColumn<TRow>> _columns;
    private readonly string _schema;
    private readonly string _upsert;
    private readonly string _replace;
    private readonly string _advance;
    private readonly string _checkpoint;
    private readonly string _load;
    private readonly string? _channel;

    /// <summary>Creates the store.</summary>
    /// <param name="dataSource">The data source (arrays enabled).</param>
    /// <param name="json">The application's JSON options: the row is stored and returned as JSON through them.</param>
    /// <param name="schema">The schema (default <c>tarol</c>, the store's).</param>
    /// <param name="pushCheckpoints">
    /// Whether <see cref="Write"/> sends the checkpoint <c>NOTIFY &lt;schema&gt;_checkpoint</c> in the batch transaction
    /// (<see cref="NpgsqlReadModelOptions.PushCheckpoints"/>; read by <see cref="NpgsqlProjectionPositions"/>).
    /// </param>
    /// <exception cref="InvalidOperationException"><typeparamref name="TRow"/> is not in the JSON options' resolver.</exception>
    public NpgsqlReadModelStore(NpgsqlDataSource dataSource, JsonSerializerOptions json, string schema = NpgsqlReadModelSchema.DefaultSchema,
        bool pushCheckpoints = false)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(json);
        NpgsqlReadModelSchema.Validate(schema);
        _db = dataSource;
        (_json, _columns, _schema, _channel, Table, _upsert, _replace, _advance, _checkpoint, _load) = Statements(json, schema, pushCheckpoints);
    }

    // the statements of an SQL projection's rows (NpgsqlRows, TN-54 P-2): no data source, it writes in the batch's transaction
    internal NpgsqlReadModelStore(JsonSerializerOptions json, string schema)
    {
        ArgumentNullException.ThrowIfNull(json);
        NpgsqlReadModelSchema.Validate(schema);
        (_json, _columns, _schema, _channel, Table, _upsert, _replace, _advance, _checkpoint, _load) = Statements(json, schema, false);
    }

    private NpgsqlDataSource Db => _db ?? throw new InvalidOperationException("These rows are written by an SQL projection in its transaction (NpgsqlRows).");

    private static (JsonTypeInfo<TRow>, IReadOnlyList<ProjectionColumn<TRow>>, string, string?, string, string, string, string, string, string) Statements(
        JsonSerializerOptions json, string schema, bool pushCheckpoints)
    {
        var typeInfo = TypeInfo(json);
        var columns = TRow.Columns;
        var channel = pushCheckpoints ? CheckpointSql.Channel(schema) : null;
        var table = $"{schema}.{Projections.TableOf<TRow>()}";

        var names = new StringBuilder("tenant, id, version");
        var arrays = new StringBuilder("$1::uuid[], $2::uuid[], $3::bigint[]");
        var aliases = new StringBuilder("c1, c2, c3");
        var select = new StringBuilder("c1, c2, c3");
        var updates = new StringBuilder("version = excluded.version");
        var p = 3;
        if (TRow.PerEntity)
        {
            // TN-54: the row's stream, for erasure and retention by stream
            p++;
            names.Append(", stream_id");
            arrays.Append(", $4::uuid[]");
            aliases.Append(", c4");
            select.Append(", c4");
            updates.Append(", stream_id = excluded.stream_id");
        }
        foreach (var column in columns)
        {
            p++;
            names.Append(", ").Append(NpgsqlReadModelSchema.Quote(column.Name));
            // an array column travels as text[] of PostgreSQL array literals: unnest would flatten an array of arrays
            arrays.Append(CultureInfo.InvariantCulture, $", ${p}::{(column.IsArray ? "text[]" : NpgsqlReadModelSchema.ArrayType(column.Type))}");
            aliases.Append(CultureInfo.InvariantCulture, $", c{p}");
            select.Append(column.IsArray ? $", c{p}::{NpgsqlReadModelSchema.CastArrayType(column.Type)}" : $", c{p}");
            updates.Append(CultureInfo.InvariantCulture, $", {NpgsqlReadModelSchema.Quote(column.Name)} = excluded.{NpgsqlReadModelSchema.Quote(column.Name)}");
        }
        names.Append(", doc");
        p++;
        arrays.Append(CultureInfo.InvariantCulture, $", ${p}::jsonb[]");
        aliases.Append(CultureInfo.InvariantCulture, $", c{p}");
        select.Append(CultureInfo.InvariantCulture, $", c{p}");
        updates.Append(", doc = excluded.doc");
        var upsert = $"""
            INSERT INTO {table} AS t ({names})
            SELECT {select} FROM unnest({arrays}) AS u({aliases})
            ON CONFLICT (tenant, id) DO UPDATE SET {updates}
            WHERE t.version < excluded.version
            """;
        // an erasure's re-fold rewrites a row at the same version (DP-5): the guard above would refuse it
        var replace = $"""
            INSERT INTO {table} AS t ({names})
            SELECT {select} FROM unnest({arrays}) AS u({aliases})
            ON CONFLICT (tenant, id) DO UPDATE SET {updates}
            """;
        var advance = $"""
            UPDATE {schema}.projections SET tx = $3::text::xid8, pos = $4, state = $5, updated_at = now()
            WHERE name = $1 AND version = $2 AND tx = $6::text::xid8 AND pos = $7 AND state IN ('building', $5)
            """;
        var checkpoint = $"SELECT tx::text, pos, state FROM {schema}.projections WHERE name = $1 AND version = $2";
        var load = $"SELECT tenant, id, version, doc::text{(TRow.PerEntity ? ", stream_id" : "")} FROM {table} WHERE (tenant, id) IN (SELECT * FROM unnest($1::uuid[], $2::uuid[]))";
        return (typeInfo, columns, schema, channel, table, upsert, replace, advance, checkpoint, load);
    }

    /// <summary>The error code of <see cref="Search"/> before any host prepared the table (<see cref="ErrorType.Unavailable"/>: HTTP 503).</summary>
    public const string NotPreparedCode = "Projection.NotPrepared";

    /// <summary>The qualified table name (<c>tarol.rm_auction_list_v1</c>).</summary>
    public string Table { get; }

    /// <summary>Whether <see cref="Write"/> sends the checkpoint <c>NOTIFY</c>.</summary>
    public bool PushesCheckpoints => _channel is not null;

    /// <summary>
    /// The read stores the copied members read from (<see cref="IProjection{TRow}.Copies"/>, Tarol Atlas 03);
    /// <see cref="NpgsqlReadModels"/> sets itself. A store without it refuses a row with copies.
    /// </summary>
    public IReadModels? ReadModels { get; init; }

    /// <inheritdoc />
    public async ValueTask Prepare(CancellationToken cancellationToken)
    {
        var connection = await Db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await PrepareIn(connection, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        await PrepareRollups(cancellationToken).ConfigureAwait(false);                // §23: the referencing tables and their index
    }

    // the table, its upgrade and its indexes, in the caller's transaction. The script takes the preparation's lock when anything is
    // missing; a table that is complete does not wait for the long upgrade of another one.
    internal async ValueTask PrepareIn(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using (var create = new NpgsqlCommand(NpgsqlReadModelSchema.TableScript<TRow>(_schema), connection, transaction))
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await Upgrade(connection, transaction, cancellationToken).ConfigureAwait(false);
        await using (var indexes = new NpgsqlCommand(NpgsqlReadModelSchema.IndexScript<TRow>(_schema), connection, transaction))
            if (indexes.CommandText.Length > 0)
                await indexes.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // rows as given (an SQL projection decides them; no version guard), in the caller's transaction
    internal async ValueTask<int> WriteIn(IReadOnlyList<Versioned<TRow>> rows, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
            return 0;
        await using var command = new NpgsqlCommand(_replace, connection, transaction);
        AddRows(command.Parameters, rows);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<int> RemoveIn(IReadOnlyCollection<RowKey> keys, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
            return 0;
        await using var command = new NpgsqlCommand($"DELETE FROM {Table} t USING unnest($1::uuid[], $2::uuid[]) AS k(tenant, id) WHERE t.tenant = k.tenant AND t.id = k.id", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Tenant).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Id).ToArray() });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The schema upgrade of a read table created before a member type got a column (array columns, TN-6): adds the missing
    /// columns, fills them from the stored rows' <c>doc</c> (the row's shape is the version's, so the JSON still reads), then
    /// sets <c>NOT NULL</c> where the member is not nullable. The checkpoint does not move; nothing is rebuilt.
    /// </summary>
    private async Task Upgrade(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await using (var read = new NpgsqlCommand("SELECT column_name FROM information_schema.columns WHERE table_schema = $1 AND table_name = $2", connection, transaction))
        {
            read.Parameters.Add(new NpgsqlParameter { Value = _schema });
            read.Parameters.Add(new NpgsqlParameter { Value = Projections.TableOf<TRow>() });
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                existing.Add(reader.GetString(0));
        }
        var missing = _columns.Where(c => !existing.Contains(c.Name)).ToList();
        if (missing.Count == 0)
            return;
        foreach (var column in missing)
        {
            await using var add = new NpgsqlCommand($"ALTER TABLE {Table} ADD COLUMN {NpgsqlReadModelSchema.Quote(column.Name)} {NpgsqlReadModelSchema.SqlType(column)}", connection, transaction);
            await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        var set = string.Join(", ", missing.Select((c, i) => $"{NpgsqlReadModelSchema.Quote(c.Name)} = u.c{i + 3}"));
        var arrays = string.Join(", ", missing.Select((c, i) => $"${i + 3}::" + (c.IsArray ? "text[]" : NpgsqlReadModelSchema.ArrayType(c.Type))));
        var aliases = string.Join(", ", missing.Select((c, i) => $"c{i + 3}"));
        var update = $"UPDATE {Table} t SET {set} FROM (SELECT c1, c2, "
            + string.Join(", ", missing.Select((c, i) => c.IsArray ? $"c{i + 3}::{NpgsqlReadModelSchema.CastArrayType(c.Type)} AS c{i + 3}" : $"c{i + 3}"))
            + $" FROM unnest($1::uuid[], $2::uuid[], {arrays}) AS x(c1, c2, {aliases})) AS u WHERE t.tenant = u.c1 AND t.id = u.c2";
        const int Chunk = 500;
        (Guid Tenant, Guid Id)? after = null;
        while (true)
        {
            var keys = new List<(Guid Tenant, Guid Id)>(Chunk);
            var rows = new List<TRow>(Chunk);
            await using (var page = new NpgsqlCommand(after is null
                ? $"SELECT tenant, id, doc::text FROM {Table} ORDER BY tenant, id LIMIT {Chunk}"
                : $"SELECT tenant, id, doc::text FROM {Table} WHERE (tenant, id) > ($1, $2) ORDER BY tenant, id LIMIT {Chunk}", connection, transaction))
            {
                if (after is { } a)
                {
                    page.Parameters.Add(new NpgsqlParameter { Value = a.Tenant });
                    page.Parameters.Add(new NpgsqlParameter { Value = a.Id });
                }
                await using var reader = await page.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    keys.Add((reader.GetGuid(0), reader.GetGuid(1)));
                    rows.Add(Deserialize(reader.GetString(2)));
                }
            }
            if (keys.Count == 0)
                break;
            await using (var fill = new NpgsqlCommand(update, connection, transaction))
            {
                fill.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Tenant).ToArray() });
                fill.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Id).ToArray() });
                foreach (var column in missing)
                    fill.Parameters.Add(ColumnParameter(column, rows));
                await fill.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            after = keys[^1];
            if (keys.Count < Chunk)
                break;
        }
        foreach (var column in missing.Where(static c => !c.Nullable))
        {
            await using var required = new NpgsqlCommand($"ALTER TABLE {Table} ALTER COLUMN {NpgsqlReadModelSchema.Quote(column.Name)} SET NOT NULL", connection, transaction);
            await required.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<ProjectionCheckpoint> Checkpoint(CancellationToken cancellationToken)
    {
        await using var command = Db.CreateCommand(_checkpoint);
        command.Parameters.Add(new NpgsqlParameter { Value = TRow.Name });
        command.Parameters.Add(new NpgsqlParameter { Value = TRow.Version });
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? CheckpointSql.Read(reader, 0) : default;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return default;                                         // no worker has prepared the projection yet: building, at the start
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<RowKey, Versioned<TRow>>> Load(IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var found = new Dictionary<RowKey, Versioned<TRow>>(keys.Count);
        if (keys.Count == 0)
            return found;
        await using var command = Db.CreateCommand(_load);
        command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Tenant).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Id).ToArray() });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = new RowKey(reader.GetGuid(0), reader.GetGuid(1));
            found[key] = new Versioned<TRow>(key, reader.GetInt64(2), Deserialize(reader.GetString(3))) { Stream = TRow.PerEntity ? reader.GetGuid(4) : key.Id };
        }
        return found;
    }

    /// <inheritdoc />
    public async ValueTask<bool> Write(ProjectionBatch<TRow> batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        // queries.md §21: the referenced values first (the referenced projection is at or past this batch), outside the transaction
        var copies = ProjectionCopies<TRow>.Any
            ? await ProjectionCopies<TRow>.Load(Models(), batch.Rows, batch.Referenced, cancellationToken).ConfigureAwait(false)
            : null;
        IReadOnlyList<Versioned<TRow>> rows = copies is null ? batch.Rows : [.. batch.Rows.Select(copies.Apply)];
        var dependents = ProjectionRollups<TRow>.Dependents.Count > 0 && ReadModels is not null;
        var connection = await Db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                // §23: whether this batch makes the projection current (then every rollup over it is recomputed), read under the row lock
                var became = dependents && batch.State == ProjectionState.Current
                    && !await WasCurrent(connection, transaction, cancellationToken).ConfigureAwait(false);
                // first: the guarded checkpoint move; its row lock makes a concurrent runner wait, then find 0 rows
                await using (var advance = new NpgsqlCommand(_advance, connection, transaction))
                {
                    CheckpointSql.Add(advance.Parameters, TRow.Name, TRow.Version, batch.From, batch.To, batch.State);
                    if (await advance.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                    {
                        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        return false;
                    }
                }
                // then the notice: PostgreSQL delivers it after the commit, so a listener never sees a checkpoint before its rows
                if (_channel is not null)
                    await CheckpointSql.Notify(connection, transaction, _channel, TRow.Name, TRow.Version, batch.To, batch.State, cancellationToken).ConfigureAwait(false);
                // §23: the rollup lock, the rows as they were (for the dependents), this row's rollups from the referencing rows
                if (Participates)
                    await LockRollups(connection, transaction, cancellationToken).ConfigureAwait(false);
                var before = dependents && rows.Count > 0
                    ? await LoadIn([.. rows.Select(static r => r.Key)], connection, transaction, cancellationToken).ConfigureAwait(false)
                    : null;
                rows = await FillIn(rows, connection, transaction, cancellationToken).ConfigureAwait(false);
                var changes = new List<(Guid, TRow?, TRow?)>();
                if (rows.Count > 0)
                {
                    await using var upsert = new NpgsqlCommand(_upsert, connection, transaction);
                    AddRows(upsert.Parameters, rows);
                    await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    if (before is not null)
                        foreach (var row in rows)
                            if (before.GetValueOrDefault(row.Key) is not { } old || old.Version < row.Version)   // the upsert's own guard
                                changes.Add((row.Key.Tenant, before.GetValueOrDefault(row.Key)?.Row, row.Row));
                }
                // §21: a referenced row changed: re-copy into every row that references it, where the value differs
                if (copies is not null && batch.Referenced.Count > 0)
                {
                    var referencing = await Referencing(batch.Referenced, connection, transaction, cancellationToken).ConfigureAwait(false);
                    var recopied = referencing.Select(copies.Apply).Where((r, i) => !ReferenceEquals(r, referencing[i])).ToList();
                    await ReplaceIn(recopied, connection, transaction, cancellationToken).ConfigureAwait(false);
                    if (dependents)
                    {
                        var stored = referencing.ToDictionary(static r => r.Key);
                        changes.AddRange(recopied.Select(r => (r.Key.Tenant, (TRow?)stored[r.Key].Row, (TRow?)r.Row)));
                    }
                }
                if (dependents)
                    await Touch(changes, became, true, connection, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return true;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask Replace(IReadOnlyList<Versioned<TRow>> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
            return;
        if (Participates)
        {
            await ReplaceWithRollups(rows, cancellationToken).ConfigureAwait(false);
            return;
        }
        await using var command = Db.CreateCommand(_replace);
        AddRows(command.Parameters, rows);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // TN-25: no host prepared the table yet, so none has read the feed into it; it is built later from the
            // erased streams (an erasure on a fresh database failed here with ErasureIncomplete, Tatalu FB-F17.5-4)
        }
    }

    /// <inheritdoc />
    public ValueTask<int> ClearCopies(IReadOnlyCollection<RowKey> referenced, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(referenced);
        var set = referenced as IReadOnlySet<RowKey> ?? referenced.ToHashSet();
        return Recopy(referenced, r => ProjectionCopies<TRow>.Clear(r, set), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<int> RefreshCopies(IReadOnlyCollection<RowKey> referenced, ProjectionCopies<TRow> copies, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(referenced);
        ArgumentNullException.ThrowIfNull(copies);
        return Recopy(referenced, copies.Apply, cancellationToken);
    }

    private async ValueTask<int> Recopy(IReadOnlyCollection<RowKey> referenced, Func<Versioned<TRow>, Versioned<TRow>> copy, CancellationToken cancellationToken)
    {
        if (!ProjectionCopies<TRow>.Any || referenced.Count == 0)
            return 0;
        var connection = await Db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                IReadOnlyList<Versioned<TRow>> referencing;
                try
                {
                    if (Participates)
                        await LockRollups(connection, transaction, cancellationToken).ConfigureAwait(false);
                    referencing = await Referencing(referenced, connection, transaction, cancellationToken).ConfigureAwait(false);
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
                {
                    return 0;                                                         // TN-25: no table, no rows
                }
                var changed = referencing.Select(copy).Where((r, i) => !ReferenceEquals(r, referencing[i])).ToList();
                await ReplaceIn(changed, connection, transaction, cancellationToken).ConfigureAwait(false);
                var stored = referencing.ToDictionary(static r => r.Key);
                await Touch([.. changed.Select(r => (r.Key.Tenant, (TRow?)stored[r.Key].Row, (TRow?)r.Row))], false, false, connection, transaction, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return changed.Count;
            }
        }
    }

    // §21: the rows whose reference column is one of the referenced streams, locked until the transaction ends
    private async ValueTask<IReadOnlyList<Versioned<TRow>>> Referencing(IReadOnlyCollection<RowKey> referenced, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var where = string.Join(" OR ", TRow.Copies.Select(static c => c.ReferenceColumn.Name).Distinct(StringComparer.Ordinal)
            .Select(static c => $"(tenant, {NpgsqlReadModelSchema.Quote(c)}) IN (SELECT * FROM unnest($1::uuid[], $2::uuid[]))"));
        await using var command = new NpgsqlCommand(
            $"SELECT tenant, id, version, doc::text{(TRow.PerEntity ? ", stream_id" : "")} FROM {Table} WHERE {where} ORDER BY tenant, id FOR UPDATE", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = referenced.Select(static k => k.Tenant).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = referenced.Select(static k => k.Id).ToArray() });
        var rows = new List<Versioned<TRow>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = new RowKey(reader.GetGuid(0), reader.GetGuid(1));
            rows.Add(new Versioned<TRow>(key, reader.GetInt64(2), Deserialize(reader.GetString(3))) { Stream = TRow.PerEntity ? reader.GetGuid(4) : key.Id });
        }
        return rows;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<RowKey>> Referencing(ProjectionColumn<TRow> reference, IReadOnlyCollection<RowKey> referenced, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(referenced);
        if (referenced.Count == 0)
            return [];
        if (!_columns.Contains(reference) || reference.Type != ColumnType.Uuid || reference.IsArray)
            throw new ArgumentException($"'{reference.Name}' is no uuid column of {Table}.", nameof(reference));
        await using var command = Db.CreateCommand(
            $"SELECT tenant, id FROM {Table} WHERE (tenant, {NpgsqlReadModelSchema.Quote(reference.Name)}) IN (SELECT * FROM unnest($1::uuid[], $2::uuid[]))");
        command.Parameters.Add(new NpgsqlParameter { Value = referenced.Select(static k => k.Tenant).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = referenced.Select(static k => k.Id).ToArray() });
        var keys = new List<RowKey>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                keys.Add(new RowKey(reader.GetGuid(0), reader.GetGuid(1)));
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return [];                                                                // TN-25: no table, no rows
        }
        return keys;
    }

    private async ValueTask ReplaceIn(List<Versioned<TRow>> rows, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
            return;
        await using var command = new NpgsqlCommand(_replace, connection, transaction);
        AddRows(command.Parameters, rows);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private IReadModels Models() => ReadModels ?? throw new InvalidOperationException(
        $"{typeof(TRow).Name} copies members of other projections' rows ([From]) or rolls them up ([Count], [Collect]); create its store through NpgsqlReadModels, which reads the other rows.");

    /// <inheritdoc />
    public async ValueTask<int> Remove(IReadOnlyCollection<RowKey> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
            return 0;
        if (ProjectionRollups<TRow>.Dependents.Count > 0 && ReadModels is not null)
            return await RemoveWithRollups("t.id = k.id", keys, cancellationToken).ConfigureAwait(false);
        await using var command = Db.CreateCommand($"DELETE FROM {Table} t USING unnest($1::uuid[], $2::uuid[]) AS k(tenant, id) WHERE t.tenant = k.tenant AND t.id = k.id");
        command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Tenant).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(static k => k.Id).ToArray() });
        try
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return 0;                                                             // TN-25: no table, no rows
        }
    }

    /// <inheritdoc />
    public async ValueTask<int> RemoveStreams(IReadOnlyCollection<RowKey> streams, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(streams);
        if (!TRow.PerEntity)
            return await Remove(streams, cancellationToken).ConfigureAwait(false);
        if (streams.Count == 0)
            return 0;
        if (ProjectionRollups<TRow>.Dependents.Count > 0 && ReadModels is not null)
            return await RemoveWithRollups("t.stream_id = k.id", streams, cancellationToken).ConfigureAwait(false);
        await using var command = Db.CreateCommand($"DELETE FROM {Table} t USING unnest($1::uuid[], $2::uuid[]) AS k(tenant, id) WHERE t.tenant = k.tenant AND t.stream_id = k.id");
        command.Parameters.Add(new NpgsqlParameter { Value = streams.Select(static k => k.Tenant).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = streams.Select(static k => k.Id).ToArray() });
        try
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return 0;                                                             // TN-25: no table, no rows
        }
    }

    /// <inheritdoc />
    public async ValueTask<Versioned<TRow>?> Find(RowKey key, CancellationToken cancellationToken)
    {
        var rows = await Load([key], cancellationToken).ConfigureAwait(false);
        return rows.TryGetValue(key, out var row) ? row : null;
    }

    /// <inheritdoc />
    public async ValueTask<Result<Page<TRow>>> Search(ListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var planned = ListQueryPlan<TRow>.Create(query);
        if (!planned.TryGetValue(out ListQueryPlan<TRow>? plan))
            return planned.TryGetValue(out Violation? invalid) ? invalid : Error.Internal("Query.Plan");

        // one round trip: the checkpoint first (so the page's position never claims more than the rows show), the rows, the count
        var batch = new NpgsqlBatch();
        await using (batch.ConfigureAwait(false))
        {
            var checkpoint = new NpgsqlBatchCommand(_checkpoint);
            checkpoint.Parameters.Add(new NpgsqlParameter { Value = TRow.Name });
            checkpoint.Parameters.Add(new NpgsqlParameter { Value = TRow.Version });
            batch.BatchCommands.Add(checkpoint);

            var rows = new NpgsqlBatchCommand();
            var where = Where(plan, rows.Parameters);
            var sql = new StringBuilder($"SELECT id, version, doc::text FROM {Table} WHERE {where}");
            var direction = query.Descending ? " DESC" : "";
            if (plan.HasCursor)
            {
                rows.Parameters.Add(new NpgsqlParameter { Value = plan.CursorId });
                var idParameter = rows.Parameters.Count;
                var op = query.Descending ? "<" : ">";
                if (plan.Sort is { } sorted)
                {
                    rows.Parameters.Add(new NpgsqlParameter { Value = plan.CursorValue ?? DBNull.Value });
                    sql.Append(CultureInfo.InvariantCulture, $" AND ({NpgsqlReadModelSchema.Quote(sorted.Name)}, id) {op} (${rows.Parameters.Count}, ${idParameter})");
                }
                else
                {
                    sql.Append(CultureInfo.InvariantCulture, $" AND id {op} ${idParameter}");
                }
            }
            sql.Append(" ORDER BY ");
            if (plan.Sort is { } sort)
                sql.Append(NpgsqlReadModelSchema.Quote(sort.Name)).Append(direction).Append(", ");
            sql.Append("id").Append(direction);
            sql.Append(CultureInfo.InvariantCulture, $" LIMIT {plan.Limit + 1}");
            if (plan.Offset > 0)
                sql.Append(CultureInfo.InvariantCulture, $" OFFSET {plan.Offset}");
            rows.CommandText = sql.ToString();
            batch.BatchCommands.Add(rows);

            if (query.Count)
            {
                var count = new NpgsqlBatchCommand();
                count.CommandText = $"SELECT count(*) FROM {Table} WHERE {Where(plan, count.Parameters)}";
                batch.BatchCommands.Add(count);
            }

            foreach (var facet in plan.Facets)
            {
                // per value (null included) of a scalar column; per element of an array, a row counted once however often it holds it
                var counts = new NpgsqlBatchCommand();
                var filtered = Where(plan, counts.Parameters);
                var column = NpgsqlReadModelSchema.Quote(facet.Name);
                counts.CommandText = facet.IsArray
                    ? $"SELECT v, count(*) FROM (SELECT DISTINCT id, v FROM {Table} CROSS JOIN LATERAL unnest({column}) AS u(v) WHERE {filtered}) AS d "
                      + $"GROUP BY v ORDER BY count(*) DESC, v LIMIT {ListQuery.MaxFacetValues + 1}"
                    : $"SELECT {column}, count(*) FROM {Table} WHERE {filtered} GROUP BY {column} ORDER BY count(*) DESC, {column} NULLS LAST LIMIT {ListQuery.MaxFacetValues + 1}";
                batch.BatchCommands.Add(counts);
            }

            var connection = await Db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                batch.Connection = connection;
                NpgsqlDataReader reader;
                try
                {
                    reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
                {
                    return Error.Unavailable(NotPreparedCode, $"The read table {Table} does not exist yet: no projection host has prepared it.");
                }
                await using var disposeReader = reader.ConfigureAwait(false);
                var position = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? CheckpointSql.Read(reader, 0).Position : GlobalPosition.Start;
                await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
                var fetched = new List<Versioned<TRow>>(plan.Limit + 1);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var key = new RowKey(query.Tenant, reader.GetGuid(0));
                    fetched.Add(new Versioned<TRow>(key, reader.GetInt64(1), Deserialize(reader.GetString(2))));
                }
                long? total = null;
                if (query.Count && await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)
                                && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    total = reader.GetInt64(0);
                if (plan.Facets.Count == 0)
                    return plan.ToPage(fetched, position, total);
                var facets = new Facet[plan.Facets.Count];
                for (var i = 0; i < facets.Length; i++)
                {
                    var column = plan.Facets[i];
                    var counts = new List<FacetCount>();
                    if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            counts.Add(new FacetCount(reader.IsDBNull(0) ? null : FacetValue(column.Type, reader, 0), reader.GetInt64(1)));
                    facets[i] = Facet.Of(column.Name, column.Type, counts);    // the 501st value marks the facet capped
                }
                return plan.ToPage(fetched, position, total, facets);
            }
        }
    }

    // the stored type of a facet value, read with the typed getters (no boxing through GetValue's provider types)
    private static object FacetValue(ColumnType type, NpgsqlDataReader reader, int ordinal) => type switch
    {
        ColumnType.Uuid => reader.GetGuid(ordinal),
        ColumnType.Text => reader.GetString(ordinal),
        ColumnType.Boolean => reader.GetBoolean(ordinal),
        ColumnType.Int2 => reader.GetInt16(ordinal),
        ColumnType.Int4 => reader.GetInt32(ordinal),
        ColumnType.BigInt => reader.GetInt64(ordinal),
        _ => throw new InvalidOperationException($"A {type} column is not a facet."),
    };

    private static string Where(ListQueryPlan<TRow> plan, NpgsqlParameterCollection parameters)
    {
        parameters.Add(new NpgsqlParameter { Value = plan.Query.Tenant });
        var where = new StringBuilder("tenant = $1");
        foreach (var (column, value) in plan.Filters)
        {
            if (value is null)
            {
                where.Append(CultureInfo.InvariantCulture, $" AND {NpgsqlReadModelSchema.Quote(column.Name)} IS NULL");
                continue;
            }
            parameters.Add(new NpgsqlParameter { Value = value });
            where.Append(CultureInfo.InvariantCulture, $" AND {NpgsqlReadModelSchema.Quote(column.Name)} = ${parameters.Count}");
        }
        foreach (var set in plan.Sets)
        {
            // an empty array matches nothing: = ANY('{}') and && '{}' are false, so a scope without rows lists no row
            parameters.Add(new NpgsqlParameter { Value = TypedArray(set.Type, set.Values), NpgsqlDbType = NpgsqlDbType.Array | DbType(set.Type) });
            where.Append(set.Column is { IsArray: true }
                ? $" AND {NpgsqlReadModelSchema.Quote(set.Name)} && ${parameters.Count}"
                : $" AND {NpgsqlReadModelSchema.Quote(set.Name)} = ANY(${parameters.Count})");
        }
        foreach (var (column, bound, value) in plan.Ranges)
        {
            // a null column fails >= and <=, as in the in-memory store
            parameters.Add(new NpgsqlParameter { Value = value });
            where.Append(CultureInfo.InvariantCulture, $" AND {NpgsqlReadModelSchema.Quote(column.Name)} {RangeBounds.Operator(bound)} ${parameters.Count}");
        }
        foreach (var (columns, text) in plan.Texts)
        {
            parameters.Add(new NpgsqlParameter { Value = text });
            var searched = Folded("$" + parameters.Count.ToString(CultureInfo.InvariantCulture));
            where.Append(" AND (").AppendJoin(" OR ", columns.Select(c => $"strpos({Folded(NpgsqlReadModelSchema.Quote(c.Name))}, {searched}) > 0")).Append(')');
        }
        return where.ToString();
    }

    // TextFilter.Holds in SQL. The text columns are COLLATE "C", where ILIKE and lower() know the letters A to Z only; the ICU collation knows all,
    // and is the same whatever the locale of the database. It writes a Σ at the end of a word as ς, which the part of a word must not depend on
    private static string Folded(string text) => $"translate(lower({text} COLLATE \"und-x-icu\"), 'ς', 'σ')";

    private void AddRows(NpgsqlParameterCollection parameters, IReadOnlyList<Versioned<TRow>> rows)
    {
        var values = new TRow[rows.Count];
        var tenants = new Guid[rows.Count];
        var ids = new Guid[rows.Count];
        var versions = new long[rows.Count];
        var docs = new string[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            values[i] = rows[i].Row;
            tenants[i] = rows[i].Key.Tenant;
            ids[i] = rows[i].Key.Id;
            versions[i] = rows[i].Version;
            docs[i] = JsonSerializer.Serialize(rows[i].Row, _json);
        }
        parameters.Add(new NpgsqlParameter { Value = tenants });
        parameters.Add(new NpgsqlParameter { Value = ids });
        parameters.Add(new NpgsqlParameter { Value = versions });
        if (TRow.PerEntity)
            parameters.Add(new NpgsqlParameter { Value = rows.Select(static r => r.Stream).ToArray() });
        foreach (var column in _columns)
            parameters.Add(ColumnParameter(column, values));
        parameters.Add(new NpgsqlParameter { Value = docs, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb });
    }

    private static NpgsqlParameter ColumnParameter(ProjectionColumn<TRow> column, IReadOnlyList<TRow> rows)
    {
        var values = column.Values(rows);
        if (!column.IsArray)
            return new NpgsqlParameter { Value = values, NpgsqlDbType = NpgsqlDbType.Array | DbType(column.Type) };
        var literals = new string?[values.Length];
        for (var i = 0; i < literals.Length; i++)
            literals[i] = values.GetValue(i) is System.Collections.IEnumerable items ? ArrayLiteral(column.Type, items) : null;
        return new NpgsqlParameter { Value = literals, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };
    }

    /// <summary>A PostgreSQL array literal: every element quoted, <c>\</c> and <c>"</c> escaped (<c>{"a","b"}</c>).</summary>
    private static string ArrayLiteral(ColumnType type, System.Collections.IEnumerable items)
    {
        var sb = new StringBuilder("{");
        foreach (var item in items)
        {
            if (sb.Length > 1)
                sb.Append(',');
            var text = item switch
            {
                null => throw new InvalidOperationException("An array column cannot hold a null element."),
                Guid g => g.ToString("D"),
                string t => t,
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => throw new InvalidOperationException($"A {type} array cannot hold {item.GetType().Name}."),
            };
            sb.Append('"').Append(text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
        }
        return sb.Append('}').ToString();
    }

    private static Array TypedArray(ColumnType type, IReadOnlyList<object> values) => type switch
    {
        ColumnType.Uuid => values.Cast<Guid>().ToArray(),
        ColumnType.Text => values.Cast<string>().ToArray(),
        ColumnType.Boolean => values.Cast<bool>().ToArray(),
        ColumnType.Int2 => values.Cast<short>().ToArray(),
        ColumnType.Int4 => values.Cast<int>().ToArray(),
        ColumnType.BigInt => values.Cast<long>().ToArray(),
        ColumnType.Numeric => values.Cast<decimal>().ToArray(),
        ColumnType.Float8 => values.Cast<double>().ToArray(),
        ColumnType.TimestampTz => values.Cast<DateTimeOffset>().ToArray(),
        ColumnType.Date => values.Cast<DateOnly>().ToArray(),
        ColumnType.Time => values.Cast<TimeOnly>().ToArray(),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private static NpgsqlDbType DbType(ColumnType type) => type switch
    {
        ColumnType.Uuid => NpgsqlDbType.Uuid,
        ColumnType.Text => NpgsqlDbType.Text,
        ColumnType.Boolean => NpgsqlDbType.Boolean,
        ColumnType.Int2 => NpgsqlDbType.Smallint,
        ColumnType.Int4 => NpgsqlDbType.Integer,
        ColumnType.BigInt => NpgsqlDbType.Bigint,
        ColumnType.Numeric => NpgsqlDbType.Numeric,
        ColumnType.Float8 => NpgsqlDbType.Double,
        ColumnType.TimestampTz => NpgsqlDbType.TimestampTz,
        ColumnType.Date => NpgsqlDbType.Date,
        ColumnType.Time => NpgsqlDbType.Time,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    private TRow Deserialize(string doc)
        => JsonSerializer.Deserialize(doc, _json) ?? throw new InvalidOperationException($"A row of {Table} holds JSON null.");

    private static JsonTypeInfo<TRow> TypeInfo(JsonSerializerOptions json)
    {
        try
        {
            return json.GetTypeInfo<TRow>();
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"The row {typeof(TRow).Name} of projection '{TRow.Name}' is not in the application's JsonSerializerContext; add [JsonSerializable(typeof({typeof(TRow).Name}))].", e);
        }
    }
}

/// <summary>The checkpoint row's parameters and columns, shared by row and SQL projections.</summary>
internal static class CheckpointSql
{
    internal static void Add(NpgsqlParameterCollection parameters, string name, int version, GlobalPosition from, GlobalPosition to, ProjectionState state)
    {
        parameters.Add(new NpgsqlParameter { Value = name });
        parameters.Add(new NpgsqlParameter { Value = version });
        parameters.Add(new NpgsqlParameter { Value = to.Transaction.ToString(CultureInfo.InvariantCulture) });
        parameters.Add(new NpgsqlParameter { Value = to.Position });
        parameters.Add(new NpgsqlParameter { Value = state == ProjectionState.Current ? "current" : "building" });
        parameters.Add(new NpgsqlParameter { Value = from.Transaction.ToString(CultureInfo.InvariantCulture) });
        parameters.Add(new NpgsqlParameter { Value = from.Position });
    }

    internal static string Channel(string schema)
    {
        var channel = schema + NpgsqlProjectionPositions.ChannelSuffix;
        NpgsqlReadModelSchema.Validate(channel);
        return channel;
    }

    internal static async Task Notify(NpgsqlConnection connection, NpgsqlTransaction transaction, string channel, string name, int version,
        GlobalPosition to, ProjectionState state, CancellationToken cancellationToken)
    {
        await using var notify = new NpgsqlCommand("SELECT pg_notify($1, $2)", connection, transaction);
        notify.Parameters.Add(new NpgsqlParameter { Value = channel });
        notify.Parameters.Add(new NpgsqlParameter { Value = CheckpointNotice.Format(name, version, to, state) });
        await notify.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static ProjectionCheckpoint Read(NpgsqlDataReader reader, int first)
        => new(new GlobalPosition(ulong.Parse(reader.GetString(first), CultureInfo.InvariantCulture), reader.GetInt64(first + 1)),
            reader.GetString(first + 2) == "current" ? ProjectionState.Current : ProjectionState.Building);
}
