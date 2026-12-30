using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Tarol.Queries.Npgsql;

/// <summary>
/// The SQL of the read tables, derived from a projection's generated column map (the generator emits the map, this class
/// the PostgreSQL text, once per projection version). Hand <see cref="Script{TRow}"/> to a migration tool, or let
/// <see cref="NpgsqlReadModelStore{TRow}.Prepare"/> run it.
/// </summary>
public static partial class NpgsqlReadModelSchema
{
    /// <summary>The default schema (the store's: <c>tarol</c>).</summary>
    public const string DefaultSchema = "tarol";

    /// <summary>
    /// A column name as a quoted identifier: a member named <c>From</c> or <c>Order</c> gives a reserved word
    /// (<c>from</c>, <c>order</c>) that PostgreSQL refuses unquoted (Tatalu FB-F05.8-3). Column names are snake case of a
    /// C# identifier, so they never contain a double quote.
    /// </summary>
    internal static string Quote(string column) => "\"" + column + "\"";

    /// <summary>
    /// The checkpoint table: one row per projection version. When one of the tables is missing, the script takes the preparation's
    /// advisory lock first: every host creates these tables, and <c>IF NOT EXISTS</c> does not see a table another session has not
    /// committed yet (23505 on the catalog). When they exist it takes no lock, so it does not wait for a read table's long upgrade.
    /// </summary>
    /// <param name="schema">The schema.</param>
    /// <returns>The SQL (idempotent).</returns>
    public static string ProjectionsTable(string schema = DefaultSchema)
    {
        Validate(schema);
        return $"""
            {LockIfMissing(schema, Shared)}
            SELECT FROM pg_namespace WHERE nspname = '{schema}';               -- shows this session a schema another one created during the wait
            CREATE SCHEMA IF NOT EXISTS {schema};
            CREATE TABLE IF NOT EXISTS {schema}.projections (
                name        text        NOT NULL,
                version     integer     NOT NULL,
                tx          xid8        NOT NULL DEFAULT '0',          -- the checkpoint: (tx, pos) of the last event handled
                pos         bigint      NOT NULL DEFAULT 0,
                state       text        NOT NULL DEFAULT 'building',   -- 'building' until the head of the feed, then 'current'
                updated_at  timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY (name, version));
            CREATE TABLE IF NOT EXISTS {schema}.projection_quarantine (  -- the streams the projections set aside (queries.md §31)
                id           bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                name         text        NOT NULL,
                version      integer     NOT NULL,
                tenant       uuid        NOT NULL,
                type         text        NOT NULL,
                stream_id    uuid        NOT NULL,
                tx           xid8        NOT NULL,                     -- (tx, pos): the first event that was not applied
                pos          bigint      NOT NULL,
                event_id     uuid        NOT NULL,
                attempts     integer     NOT NULL,
                error        text        NOT NULL,                     -- the exception's type and SQL state, no values
                dead_at      timestamptz NOT NULL,
                retry        boolean     NOT NULL DEFAULT false,       -- requested: the runner applies the stream again
                discarded_at timestamptz NULL,                         -- accepted: not reported, still not applied
                UNIQUE (name, version, tenant, type, stream_id));

            """;
    }

    // the tables every read table's script creates
    private static readonly string[] Shared = ["projections", "projection_quarantine"];

    /// <summary>The name of the advisory lock that lets one session at a time create tables in <paramref name="schema"/>.</summary>
    internal static string PreparationLock(string schema) => "tarol.read-models:" + schema;

    /// <summary>
    /// Takes the preparation's lock until the transaction ends, but only when a table or an index of <paramref name="relations"/> (or
    /// what <paramref name="orMissing"/> tests) is not there. The <c>IF NOT EXISTS</c> statements after it look again under the lock.
    /// </summary>
    /// <remarks>
    /// <c>to_regclass</c>, a failed statement and <c>"$user"</c> in the search path make the session remember that a schema does not exist.
    /// Waiting for an advisory lock does not correct that, and <c>CREATE SCHEMA IF NOT EXISTS</c> then creates it a second time (23505). So the
    /// condition asks the catalogs by query, and <see cref="ProjectionsTable"/> reads a table after the lock: a statement that names a table
    /// first takes in what other sessions changed.
    /// </remarks>
    internal static string LockIfMissing(string schema, IEnumerable<string> relations, string? orMissing = null) => $"""
        SELECT pg_advisory_xact_lock(hashtext('{PreparationLock(schema)}'))
        WHERE EXISTS (SELECT FROM unnest(ARRAY[{string.Join(", ", relations.Select(static r => $"'{r}'"))}]::name[]) AS r
                      WHERE NOT EXISTS (SELECT FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = '{schema}' AND c.relname = r)){(orMissing is null ? "" : "\n   OR " + orMissing)};
        """;

    /// <summary>
    /// The read table of <typeparamref name="TRow"/>'s version: (tenant, id, version, typed columns, doc), the key
    /// (tenant, id), an index (tenant, column, id) per sort; plus its checkpoint row.
    /// </summary>
    /// <typeparam name="TRow">The row record.</typeparam>
    /// <param name="schema">The schema.</param>
    /// <returns>The SQL (idempotent).</returns>
    public static string Script<TRow>(string schema = DefaultSchema)
        where TRow : class, IProjection<TRow>
        => TableScript<TRow>(schema) + IndexScript<TRow>(schema);

    /// <summary>
    /// The checkpoint table, the checkpoint row and the read table (without its indexes). It starts with the preparation's lock, held
    /// for what follows, when anything of the read table is missing: a table, a column (the upgrade adds it) or an index.
    /// </summary>
    internal static string TableScript<TRow>(string schema)
        where TRow : class, IProjection<TRow>
    {
        Validate(schema);
        var table = $"{schema}.{Projections.TableOf<TRow>()}";
        var sb = new StringBuilder(LockIfMissing(schema, [.. Shared, Projections.TableOf<TRow>(), .. Indexes<TRow>(schema).Select(static i => i.Name)], $"""
            EXISTS (SELECT FROM unnest(ARRAY[{string.Join(", ", TRow.Columns.Select(static c => $"'{c.Name}'"))}]::name[]) AS m
                    WHERE NOT EXISTS (SELECT FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                                      WHERE n.nspname = '{schema}' AND c.relname = '{Projections.TableOf<TRow>()}' AND a.attname = m AND NOT a.attisdropped))
            """)).Append('\n').Append(ProjectionsTable(schema));
        sb.Append(CultureInfo.InvariantCulture, $"INSERT INTO {schema}.projections (name, version) VALUES ('{TRow.Name}', {TRow.Version}) ON CONFLICT DO NOTHING;\n");
        sb.Append(CultureInfo.InvariantCulture, $"CREATE TABLE IF NOT EXISTS {table} (\n");
        sb.Append("    tenant      uuid        NOT NULL,\n    id          uuid        NOT NULL,\n    version     bigint      NOT NULL,\n");
        if (TRow.PerEntity)
            sb.Append("    stream_id   uuid        NOT NULL,\n");                         // TN-54: a row per entity keeps its stream
        foreach (var column in TRow.Columns)
            sb.Append(CultureInfo.InvariantCulture, $"    {Quote(column.Name)} {SqlType(column)}{(column.Nullable ? "" : " NOT NULL")},\n");
        sb.Append("    doc         jsonb       NOT NULL,\n    PRIMARY KEY (tenant, id));\n");
        return sb.ToString();
    }

    /// <summary>The read table's indexes.</summary>
    internal static string IndexScript<TRow>(string schema)
        where TRow : class, IProjection<TRow>
        => string.Concat(Indexes<TRow>(schema).Select(static i => $"CREATE INDEX IF NOT EXISTS {i.Name} {i.On};\n"));

    // (tenant, column, id) per sort, a GIN index per array column (set filters), (tenant, reference) per reference column of a
    // copy (the re-copy after a referenced row changed, queries.md §21)
    private static List<(string Name, string On)> Indexes<TRow>(string schema)
        where TRow : class, IProjection<TRow>
    {
        var name = Projections.TableOf<TRow>();
        var table = $"{schema}.{name}";
        var indexes = new List<(string, string)>();
        if (TRow.PerEntity)
            indexes.Add(($"{name}_stream", $"ON {table} (tenant, stream_id)"));
        var i = 0;
        foreach (var column in TRow.Columns)
        {
            i++;
            if (column.Sortable)
                indexes.Add(($"{name}_s{i}", $"ON {table} (tenant, {Quote(column.Name)}, id)"));
            if (column.IsArray)
                indexes.Add(($"{name}_a{i}", $"ON {table} USING gin ({Quote(column.Name)})"));
        }
        var references = TRow.Copies.Select(static c => c.ReferenceColumn.Name).ToHashSet(StringComparer.Ordinal);
        i = 0;
        foreach (var column in TRow.Columns)
        {
            i++;
            if (references.Contains(column.Name))
                indexes.Add(($"{name}_r{i}", $"ON {table} (tenant, {Quote(column.Name)})"));
        }
        return indexes;
    }

    /// <summary>The PostgreSQL type of a column (text with <c>COLLATE "C"</c>: ordinal, as the in-memory store orders it).</summary>
    /// <param name="type">The column type.</param>
    /// <returns>The SQL type.</returns>
    public static string SqlType(ColumnType type) => type switch
    {
        ColumnType.Uuid => "uuid",
        ColumnType.Text => "text COLLATE \"C\"",
        ColumnType.Boolean => "boolean",
        ColumnType.Int2 => "smallint",
        ColumnType.Int4 => "integer",
        ColumnType.BigInt => "bigint",
        ColumnType.Numeric => "numeric",
        ColumnType.Float8 => "double precision",
        ColumnType.TimestampTz => "timestamptz",
        ColumnType.Date => "date",
        ColumnType.Time => "time",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    /// <summary>The PostgreSQL type of a column: <see cref="SqlType(ColumnType)"/>, or its array for an array column (<c>uuid[]</c>, <c>text[] COLLATE "C"</c>).</summary>
    /// <typeparam name="TRow">The row record.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The SQL type.</returns>
    public static string SqlType<TRow>(ProjectionColumn<TRow> column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (!column.IsArray)
            return SqlType(column.Type);
        return column.Type == ColumnType.Text ? "text[] COLLATE \"C\"" : SqlType(column.Type) + "[]";
    }

    /// <summary>The array type of a cast (<c>uuid[]</c>, <c>text[]</c>): no collation, which a cast does not take.</summary>
    internal static string CastArrayType(ColumnType type) => type == ColumnType.Text ? "text[]" : SqlType(type) + "[]";

    internal static string ArrayType(ColumnType type) => type switch
    {
        ColumnType.Text => "text[]",
        _ => SqlType(type) + "[]",
    };

    internal static void Validate(string schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!Identifier().IsMatch(schema))
            throw new ArgumentException($"'{schema}' is not a plain PostgreSQL identifier (lowercase letters, digits and _, at most 63 characters).", nameof(schema));
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Identifier();
}
