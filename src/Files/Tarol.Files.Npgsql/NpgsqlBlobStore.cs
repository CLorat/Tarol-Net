using System.Buffers;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Tarol.Persistence.Npgsql;

namespace Tarol.Files.Npgsql;

/// <summary>
/// The <see cref="IBlobStore"/> in PostgreSQL (files.md FI-C): <c>files</c> holds the header (<see cref="BlobInfo"/>, the chunk
/// count and the ciphertext's length), <c>file_chunks</c> the encrypted content in <see cref="ChunkSize"/> <c>bytea</c> rows. A
/// blob is written in one transaction and read one chunk at a time, so a reader holds no connection between chunks and at most one
/// chunk in memory. Files with a scope (<see cref="IScopedFileStore"/>) are in <c>scoped_files</c> and <c>scoped_file_chunks</c>, which
/// an earlier version doesn't know and therefore never touches. The tables are created on first use (<see cref="Prepare"/>) unless the application runs <see cref="Script"/>
/// itself.
/// </summary>
public sealed partial class NpgsqlBlobStore : IBlobStore
{
    /// <summary>The size of a <c>file_chunks</c> row (256 KiB): the last row of a blob is shorter.</summary>
    public const int ChunkSize = 256 * 1024;

    private readonly NpgsqlDataSource _db;
    private readonly bool _ensureSchema;
    private readonly Lock _gate = new();
    private Task? _prepared;

    /// <summary>Creates the store.</summary>
    /// <param name="dataSource">The database (the event store's).</param>
    /// <param name="schema">The schema (default <c>tarol</c>): a lowercase identifier.</param>
    /// <param name="ensureSchema"><see langword="true"/> (default): create the tables on first use; <see langword="false"/>: a migration tool runs <see cref="Script"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="schema"/> is not a plain identifier.</exception>
    public NpgsqlBlobStore(NpgsqlDataSource dataSource, string schema = NpgsqlSchema.DefaultSchema, bool ensureSchema = true)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(schema);
        if (!Identifier().IsMatch(schema))
            throw new ArgumentException($"The schema '{schema}' must be a lowercase identifier (letters, digits, underscores).", nameof(schema));
        _db = dataSource;
        Schema = schema;
        _ensureSchema = ensureSchema;
    }

    /// <summary>The schema.</summary>
    public string Schema { get; }

    /// <summary>The tables (idempotent), for a migration tool.</summary>
    /// <returns>The SQL.</returns>
    public string Script()
    {
        var s = Schema;
        return $"""
            CREATE SCHEMA IF NOT EXISTS {s};
            CREATE TABLE IF NOT EXISTS {s}.files (
                tenant       uuid        NOT NULL,
                id           uuid        NOT NULL,
                content_type text        NOT NULL,
                length       bigint      NOT NULL,              -- the plaintext's length
                sha256       text        NOT NULL,              -- the plaintext's hash, lowercase hex
                sealed_key   text        NOT NULL,              -- the file key under the tenant's files key (tdp1.)
                created_at   timestamptz NOT NULL,
                chunks       integer     NULL,                  -- set when the last chunk is written, in the same transaction
                stored_bytes bigint      NULL,                  -- the ciphertext's length
                PRIMARY KEY (tenant, id));
            CREATE TABLE IF NOT EXISTS {s}.file_chunks (
                tenant uuid    NOT NULL,
                id     uuid    NOT NULL,
                index  integer NOT NULL,
                bytes  bytea   NOT NULL,
                PRIMARY KEY (tenant, id, index),
                FOREIGN KEY (tenant, id) REFERENCES {s}.files (tenant, id) ON DELETE CASCADE);
            ALTER TABLE {s}.file_chunks ALTER COLUMN bytes SET STORAGE EXTERNAL;   -- ciphertext does not compress
            CREATE TABLE IF NOT EXISTS {s}.scoped_files (
                tenant       uuid        NOT NULL,
                id           uuid        NOT NULL,
                scope        text        NOT NULL,              -- what the file is for, as the application names it
                uploader     text        NOT NULL,              -- until it is kept, only the uploader sees it
                kept_at      timestamptz NULL,                  -- set in the commit of the event that names the file
                content_type text        NOT NULL,
                length       bigint      NOT NULL,
                sha256       text        NOT NULL,
                sealed_key   text        NOT NULL,
                created_at   timestamptz NOT NULL,
                width        integer     NULL,                  -- a picture's size as it is shown, turned
                height       integer     NULL,
                chunks       integer     NULL,
                stored_bytes bigint      NULL,
                PRIMARY KEY (tenant, id));
            CREATE INDEX IF NOT EXISTS scoped_files_unkept ON {s}.scoped_files (created_at) WHERE kept_at IS NULL;
            CREATE TABLE IF NOT EXISTS {s}.scoped_file_chunks (
                tenant uuid    NOT NULL,
                id     uuid    NOT NULL,
                index  integer NOT NULL,
                bytes  bytea   NOT NULL,
                PRIMARY KEY (tenant, id, index),
                FOREIGN KEY (tenant, id) REFERENCES {s}.scoped_files (tenant, id) ON DELETE CASCADE);
            ALTER TABLE {s}.scoped_file_chunks ALTER COLUMN bytes SET STORAGE EXTERNAL;
            """;
    }

    /// <summary>Creates the tables once per store (idempotent; again after a failure). The store calls it on first use when it ensures the schema.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    public Task Prepare(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_prepared is null || _prepared.IsFaulted || _prepared.IsCanceled)
                _prepared = Run(Script(), cancellationToken);
            return _prepared;
        }
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The tenant already holds a blob with this id.</exception>
    public ValueTask Put(BlobInfo info, Stream ciphertext, CancellationToken cancellationToken) => Write("file", info, null, ciphertext, cancellationToken);

    /// <summary>Writes a blob into <c>&lt;kind&gt;s</c> and <c>&lt;kind&gt;_chunks</c>, in one transaction.</summary>
    private async ValueTask Write(string kind, BlobInfo info, (string Scope, string Uploader, PictureSize? Size)? scoped, Stream ciphertext, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(ciphertext);
        await Ready(cancellationToken).ConfigureAwait(false);
        await using var connection = await _db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var header = new NpgsqlCommand($"""
            INSERT INTO {Schema}.{kind}s (tenant, id, content_type, length, sha256, sealed_key, created_at{(scoped is null ? "" : ", scope, uploader, width, height")})
            VALUES ($1, $2, $3, $4, $5, $6, $7{(scoped is null ? "" : ", $8, $9, $10, $11")})
            """, connection, transaction))
        {
            header.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = info.Tenant });
            header.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = info.Id });
            header.Parameters.Add(new NpgsqlParameter<string> { TypedValue = info.ContentType });
            header.Parameters.Add(new NpgsqlParameter<long> { TypedValue = info.Length });
            header.Parameters.Add(new NpgsqlParameter<string> { TypedValue = info.Sha256 });
            header.Parameters.Add(new NpgsqlParameter<string> { TypedValue = info.SealedKey });
            header.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = info.CreatedAt.ToUniversalTime() });
            if (scoped is var (scope, uploader, size))
            {
                header.Parameters.Add(new NpgsqlParameter<string> { TypedValue = scope });
                header.Parameters.Add(new NpgsqlParameter<string> { TypedValue = uploader });
                header.Parameters.Add(new NpgsqlParameter<int?> { TypedValue = size?.Width, NpgsqlDbType = NpgsqlDbType.Integer });
                header.Parameters.Add(new NpgsqlParameter<int?> { TypedValue = size?.Height, NpgsqlDbType = NpgsqlDbType.Integer });
            }

            try
            {
                await header.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new InvalidOperationException($"Tenant {info.Tenant} already holds the file {info.Id}.", e);
            }
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            var index = 0;
            long stored = 0;
            await using (var chunk = new NpgsqlCommand($"INSERT INTO {Schema}.{kind}_chunks (tenant, id, index, bytes) VALUES ($1, $2, $3, $4)", connection, transaction))
            {
                var number = new NpgsqlParameter<int>();
                var bytes = new NpgsqlParameter<ReadOnlyMemory<byte>> { NpgsqlDbType = NpgsqlDbType.Bytea };
                chunk.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = info.Tenant });
                chunk.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = info.Id });
                chunk.Parameters.Add(number);
                chunk.Parameters.Add(bytes);
                while (true)
                {
                    var read = await ciphertext.ReadAtLeastAsync(buffer.AsMemory(0, ChunkSize), ChunkSize, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    number.TypedValue = index++;
                    bytes.TypedValue = buffer.AsMemory(0, read);
                    await chunk.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    stored += read;
                    if (read < ChunkSize)
                        break;
                }
            }

            await using (var done = new NpgsqlCommand($"UPDATE {Schema}.{kind}s SET chunks = $3, stored_bytes = $4 WHERE tenant = $1 AND id = $2", connection, transaction))
            {
                done.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = info.Tenant });
                done.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = info.Id });
                done.Parameters.Add(new NpgsqlParameter<int> { TypedValue = index });
                done.Parameters.Add(new NpgsqlParameter<long> { TypedValue = stored });
                await done.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>The stream reads one chunk per query; a blob deleted while it is read throws <see cref="IOException"/> at the missing chunk.</remarks>
    public async ValueTask<StoredBlob?> Open(Guid tenant, Guid id, CancellationToken cancellationToken)
    {
        await Ready(cancellationToken).ConfigureAwait(false);
        await using var command = _db.CreateCommand($"""
            SELECT content_type, length, sha256, sealed_key, created_at, chunks, stored_bytes FROM {Schema}.files
            WHERE tenant = $1 AND id = $2 AND chunks IS NOT NULL
            """);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenant });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        var info = new BlobInfo(tenant, id, reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
            reader.GetFieldValue<DateTimeOffset>(4));
        return new StoredBlob(info, new ChunkStream(this, "file", tenant, id, reader.GetInt32(5), reader.GetInt64(6)));
    }

    /// <inheritdoc />
    public async ValueTask<bool> Delete(Guid tenant, Guid id, CancellationToken cancellationToken)
    {
        await Ready(cancellationToken).ConfigureAwait(false);
        await using var command = _db.CreateCommand($"DELETE FROM {Schema}.files WHERE tenant = $1 AND id = $2");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenant });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// Deletes every blob of a tenant, those with a scope too (the erasure participant <c>files</c> calls it on a tenant erasure: the tenant key is blanked,
    /// so the content is unreadable already; this frees the space).
    /// </summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many blobs were deleted.</returns>
    public async ValueTask<int> ForgetTenant(Guid tenant, CancellationToken cancellationToken)
    {
        await Ready(cancellationToken).ConfigureAwait(false);
        // tables that a migration tool made for an earlier version: an application without files with a scope need not run Script() again
        await using var upgraded = _db.CreateCommand("SELECT to_regclass($1) IS NOT NULL");
        upgraded.Parameters.Add(new NpgsqlParameter<string> { TypedValue = Schema + ".scoped_files" });
        var scoped = (bool)(await upgraded.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        await using var command = _db.CreateCommand(scoped
            ? $"""
                WITH scoped AS (DELETE FROM {Schema}.scoped_files WHERE tenant = $1 RETURNING 1), files AS (DELETE FROM {Schema}.files WHERE tenant = $1 RETURNING 1)
                SELECT (SELECT count(*) FROM scoped) + (SELECT count(*) FROM files)
                """
            : $"WITH files AS (DELETE FROM {Schema}.files WHERE tenant = $1 RETURNING 1) SELECT count(*) FROM files");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenant });
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    internal async ValueTask<byte[]?> Chunk(string kind, Guid tenant, Guid id, int index, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand($"SELECT bytes FROM {Schema}.{kind}_chunks WHERE tenant = $1 AND id = $2 AND index = $3");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenant });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = index });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[];
    }

    private Task Ready(CancellationToken cancellationToken) => _ensureSchema ? Prepare(cancellationToken) : Task.CompletedTask;

    private async Task Run(string sql, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}
