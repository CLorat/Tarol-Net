using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Results;

namespace Tarol.Files.Npgsql;

public sealed partial class NpgsqlBlobStore : IScopedBlobStore
{
    // one answer for everybody: a kept file of the scope, or the caller's own upload
    private const string Usable = "tenant = $1 AND scope = $2 AND (kept_at IS NOT NULL OR uploader = $3) AND chunks IS NOT NULL";

    ValueTask IScopedBlobStore.Put(BlobInfo info, PictureSize? size, string scope, string uploader, Stream ciphertext, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(ciphertext);
        return Write("scoped_file", info, (scope, uploader, size), ciphertext, cancellationToken);
    }

    async ValueTask<(StoredBlob Blob, PictureSize? Size, bool Kept)?> IScopedBlobStore.Open(Guid tenant, string scope, string uploader, Guid id, CancellationToken cancellationToken)
    {
        await Ready(cancellationToken).ConfigureAwait(false);
        await using var command = _db.CreateCommand($"""
            SELECT id, content_type, length, sha256, sealed_key, created_at, width, height, chunks, stored_bytes, kept_at IS NOT NULL FROM {Schema}.scoped_files
            WHERE {Usable} AND id = $4
            """);
        Who(command, tenant, scope, uploader);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (new StoredBlob(Header(tenant, reader), new ChunkStream(this, "scoped_file", tenant, id, reader.GetInt32(8), reader.GetInt64(9))), Size(reader), reader.GetBoolean(10))
            : null;
    }

    async ValueTask<IReadOnlyList<(BlobInfo Info, PictureSize? Size)>> IScopedBlobStore.Find(Guid tenant, string scope, string uploader, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        await Ready(cancellationToken).ConfigureAwait(false);
        await using var command = _db.CreateCommand($"""
            SELECT id, content_type, length, sha256, sealed_key, created_at, width, height FROM {Schema}.scoped_files WHERE {Usable} AND id = ANY(string_to_array($4, ',')::uuid[])
            """);
        Who(command, tenant, scope, uploader);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = string.Join(',', ids) });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var found = new List<(BlobInfo, PictureSize?)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            found.Add((Header(tenant, reader), Size(reader)));
        return found;
    }

    async ValueTask<bool> IScopedBlobStore.Delete(Guid tenant, string scope, string uploader, Guid id, CancellationToken cancellationToken)
    {
        await Ready(cancellationToken).ConfigureAwait(false);
        await using var command = _db.CreateCommand($"DELETE FROM {Schema}.scoped_files WHERE {Usable} AND id = $4");
        Who(command, tenant, scope, uploader);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    async ValueTask<int> IScopedBlobStore.DeleteUnkept(DateTimeOffset olderThan, int batch, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batch, 1);
        await Ready(cancellationToken).ConfigureAwait(false);
        // a file some commit is keeping right now is locked: it is skipped here, and kept or looked at again in the next run
        await using var command = _db.CreateCommand($"""
            WITH expired AS (
                SELECT tenant, id FROM {Schema}.scoped_files WHERE kept_at IS NULL AND created_at < $1
                ORDER BY created_at LIMIT $2 FOR UPDATE SKIP LOCKED)
            DELETE FROM {Schema}.scoped_files f USING expired e WHERE f.tenant = e.tenant AND f.id = e.id
            """);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = olderThan.ToUniversalTime() });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batch });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    string? IScopedBlobStore.CannotKeep(IServiceProvider services)
        => services.GetService<NpgsqlAggregateStore>() is not null ? null
            : "Files with a scope are kept in the event store's transaction: UseNpgsqlBlobStore() needs UseNpgsqlStore(…) on the same database, and with UseInMemoryStore() call UseInMemoryBlobStore().";

    /// <summary>
    /// Marks files in the append's transaction; <see langword="false"/> when one may not be used (the caller rolls back). The rows are locked
    /// in one order, kept ones too, so two commits never wait for each other and no file is deleted under a commit that names it.
    /// </summary>
    internal async ValueTask<bool> Keep(NpgsqlTransaction transaction, Guid tenant, string uploader, string scope, IReadOnlyList<Guid> ids, DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            WITH found AS MATERIALIZED (
                SELECT id, kept_at FROM {Schema}.scoped_files WHERE {Usable} AND id = ANY(string_to_array($4, ',')::uuid[]) ORDER BY id FOR NO KEY UPDATE
            ), marked AS (
                UPDATE {Schema}.scoped_files f SET kept_at = $5 FROM found n WHERE f.tenant = $1 AND f.id = n.id AND n.kept_at IS NULL)
            SELECT count(*) FROM found
            """, transaction.Connection, transaction);
        Who(command, tenant, scope, uploader);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = string.Join(',', ids) });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at.ToUniversalTime() });
        try
        {
            return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))! == ids.Count;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            throw new InvalidOperationException(
                $"The event store's database has no table {Schema}.scoped_files: files with a scope are kept in the event store's transaction, so UseNpgsqlBlobStore() must use its database.", e);
        }
    }

    private static void Who(NpgsqlCommand command, Guid tenant, string scope, string uploader)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = tenant });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = scope });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = uploader });
    }

    private static BlobInfo Header(Guid tenant, NpgsqlDataReader reader)
        => new(tenant, reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5));

    private static PictureSize? Size(NpgsqlDataReader reader) => reader.IsDBNull(6) ? null : new PictureSize(reader.GetInt32(6), reader.GetInt32(7));
}

/// <summary>
/// Keeps the files an append names, in its transaction. The services are asked at the commit: the blob store finds its schema through
/// the event store, which is being made when this part is.
/// </summary>
internal sealed class NpgsqlKeptFiles(IServiceProvider services) : INpgsqlCommitPart
{
    public async ValueTask<Violation?> Join(StoreCommit commit, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (services.GetService<FileKeepers>()?.Kept(commit) is not { Count: > 0 } files)
            return null;
        var store = services.GetRequiredService<NpgsqlBlobStore>();
        var uploader = ScopedFileStore.UploaderOf(commit.Context) ?? "";
        var at = services.GetRequiredService<TimeProvider>().GetUtcNow();
        foreach (var (scope, ids) in files)
            if (!await store.Keep(transaction, commit.Stream.Tenant, uploader, scope, ids, at, cancellationToken).ConfigureAwait(false))
                return FileErrors.NotUsable();
        return null;
    }
}
