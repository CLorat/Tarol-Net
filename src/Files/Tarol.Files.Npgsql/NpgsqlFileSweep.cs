using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Tarol.Files.Npgsql;

/// <summary>How the sweep of unreferenced files runs (files.md D3, option 1: a file lives while a current state refers to it).</summary>
public sealed class NpgsqlFileSweepOptions
{
    /// <summary>
    /// How old an unreferenced file must be before it is deleted (default one day): it covers uploads whose change has not
    /// committed yet, and signed links to a photo that was just replaced.
    /// </summary>
    public TimeSpan Grace { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How often the sweep runs (default every hour; the first run is one interval after the start).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The most files one statement deletes (default 1000); a run repeats until fewer are deleted.</summary>
    public int Batch { get; set; } = 1000;

    /// <summary>
    /// Stream types (<c>T.StreamType</c>) without a stored state that never hold a file, e.g. a <c>[LoadByReplay]</c> ledger.
    /// Any other stream without a stored state keeps every file of its tenant, because the sweep cannot see its references.
    /// </summary>
    public ISet<string> StreamTypesWithoutFiles { get; } = new HashSet<string>(StringComparer.Ordinal);
}

public sealed partial class NpgsqlBlobStore
{
    // a FileRef in a stored state: an object with an id and a sha256 (PascalCase, camelCase or snake_case names)
    private const string FileRefPath = """lax $.** ? (@.type() == "object" && (exists(@.Sha256) || exists(@.sha256)) && (exists(@.Id) || exists(@.id)))""";

    /// <summary>
    /// Deletes up to <paramref name="batch"/> files created before <paramref name="olderThan"/> that no stored state of the event
    /// store in <paramref name="storeSchema"/> refers to (files.md D3, option 1). A tenant with a stream whose references cannot
    /// be seen (no stored state and not in <paramref name="withoutFiles"/>, or a state that is not a JSON object) keeps all its files.
    /// The event store must be in this store's database.
    /// </summary>
    /// <param name="storeSchema">The event store's schema (its <c>streams</c> table).</param>
    /// <param name="olderThan">The newest creation time a deleted file may have.</param>
    /// <param name="batch">The most files to delete.</param>
    /// <param name="withoutFiles">Stream types without a stored state that never hold a file.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many files were deleted.</returns>
    /// <exception cref="ArgumentException"><paramref name="storeSchema"/> is not a plain identifier.</exception>
    public async ValueTask<int> Sweep(string storeSchema, DateTimeOffset olderThan, int batch, IReadOnlyCollection<string> withoutFiles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storeSchema);
        ArgumentNullException.ThrowIfNull(withoutFiles);
        ArgumentOutOfRangeException.ThrowIfLessThan(batch, 1);
        if (!Identifier().IsMatch(storeSchema))
            throw new ArgumentException($"The schema '{storeSchema}' must be a lowercase identifier (letters, digits, underscores).", nameof(storeSchema));
        await Ready(cancellationToken).ConfigureAwait(false);
        await using var command = _db.CreateCommand($"""
            WITH blocked AS (
                SELECT DISTINCT tenant FROM {storeSchema}.streams
                WHERE (state IS NULL AND NOT (type = ANY(string_to_array($3, E'\n')))) OR (state IS NOT NULL AND jsonb_typeof(state) <> 'object')
            ), refs AS (
                SELECT DISTINCT s.tenant, coalesce(o->>'Id', o->>'id') AS id
                FROM {storeSchema}.streams s, jsonb_path_query(s.state, '{FileRefPath}') o
                WHERE jsonb_typeof(s.state) = 'object'
            ), doomed AS (
                SELECT f.tenant, f.id FROM {Schema}.files f
                WHERE f.created_at < $1
                  AND NOT EXISTS (SELECT 1 FROM blocked b WHERE b.tenant = f.tenant)
                  AND NOT EXISTS (SELECT 1 FROM refs r WHERE r.tenant = f.tenant AND lower(r.id) = f.id::text)
                LIMIT $2
            )
            DELETE FROM {Schema}.files f USING doomed d WHERE f.tenant = d.tenant AND f.id = d.id
            """);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = olderThan.ToUniversalTime() });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batch });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = string.Join('\n', withoutFiles) });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The tenants whose files <see cref="Sweep"/> keeps because it cannot see all their references.</summary>
    /// <param name="storeSchema">The event store's schema.</param>
    /// <param name="withoutFiles">Stream types without a stored state that never hold a file.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The tenants, with the stream types that block them.</returns>
    /// <exception cref="ArgumentException"><paramref name="storeSchema"/> is not a plain identifier.</exception>
    public async ValueTask<IReadOnlyList<(Guid Tenant, string StreamType)>> SweepBlockers(string storeSchema, IReadOnlyCollection<string> withoutFiles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storeSchema);
        ArgumentNullException.ThrowIfNull(withoutFiles);
        if (!Identifier().IsMatch(storeSchema))
            throw new ArgumentException($"The schema '{storeSchema}' must be a lowercase identifier (letters, digits, underscores).", nameof(storeSchema));
        await using var command = _db.CreateCommand($"""
            SELECT DISTINCT tenant, type FROM {storeSchema}.streams
            WHERE (state IS NULL AND NOT (type = ANY(string_to_array($1, E'\n')))) OR (state IS NOT NULL AND jsonb_typeof(state) <> 'object')
            ORDER BY tenant, type
            """);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = string.Join('\n', withoutFiles) });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var blockers = new List<(Guid, string)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            blockers.Add((reader.GetGuid(0), reader.GetString(1)));
        return blockers;
    }
}

/// <summary>Runs <see cref="NpgsqlBlobStore.Sweep"/> every <see cref="NpgsqlFileSweepOptions.Interval"/>.</summary>
internal sealed partial class NpgsqlFileSweeper(NpgsqlBlobStore store, string storeSchema, NpgsqlFileSweepOptions options, TimeProvider time,
    ILogger<NpgsqlFileSweeper>? logger) : BackgroundService
{
    private readonly HashSet<(Guid, string)> _warned = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var withoutFiles = options.StreamTypesWithoutFiles.ToArray();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.Interval, time, stoppingToken).ConfigureAwait(false);
                await RunOnce(withoutFiles, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // a failed run (the database is down) must not stop the host; the next interval tries again
            catch (Exception e)
#pragma warning restore CA1031
            {
                if (logger is not null)
                    Failed(logger, e);
            }
        }
    }

    internal async Task<int> RunOnce(string[] withoutFiles, CancellationToken cancellationToken)
    {
        var olderThan = time.GetUtcNow() - options.Grace;
        var total = 0;
        int deleted;
        do
        {
            deleted = await store.Sweep(storeSchema, olderThan, options.Batch, withoutFiles, cancellationToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted == options.Batch);
        if (logger is not null)
        {
            if (total > 0)
                Swept(logger, total);
            foreach (var (tenant, type) in await store.SweepBlockers(storeSchema, withoutFiles, cancellationToken).ConfigureAwait(false))
            {
                if (_warned.Add((tenant, type)))                                // once per process, not every hour
                    Blocked(logger, tenant, type);
            }
        }
        return total;
    }

    [LoggerMessage(1, LogLevel.Information, "The file sweep deleted {Count} unreferenced files.")]
    private static partial void Swept(ILogger logger, int count);

    [LoggerMessage(2, LogLevel.Warning, "The file sweep keeps every file of tenant {Tenant}: streams of type {StreamType} have no stored state it can read. List the type in StreamTypesWithoutFiles if it never holds a file.")]
    private static partial void Blocked(ILogger logger, Guid tenant, string streamType);

    [LoggerMessage(3, LogLevel.Error, "The file sweep failed; it runs again after its interval.")]
    private static partial void Failed(ILogger logger, Exception exception);
}
