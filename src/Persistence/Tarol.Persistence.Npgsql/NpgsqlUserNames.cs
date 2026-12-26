using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql;

/// <summary>
/// The users directory of an <see cref="NpgsqlAggregateStore"/> (<c>user_names</c>, schema version 6, profiles since version 10; S-15):
/// one row per (tenant, user id) with the profile and when the user was last seen. With a key store
/// (<see cref="NpgsqlStoreOptions.Keys"/>) the profile is sealed under a key of its own and the column <c>name</c> holds the id;
/// forgetting a user deletes the row and erases that key. Without one the profile is plain JSON.
/// </summary>
public sealed class NpgsqlUserNames : IUserNames
{
    private const int Attempts = 4;

    private readonly NpgsqlDataSource _db;
    private readonly TimeProvider _time;
    private readonly IKeyStore? _keys;
    private readonly string _read;
    private readonly string _insert;
    private readonly string _update;
    private readonly string _forget;
    private readonly string _forgetUnseen;

    internal NpgsqlUserNames(NpgsqlDataSource dataSource, TimeProvider time, string schema, IKeyStore? keys = null)
    {
        _db = dataSource;
        _time = time;
        _keys = keys;
        _read = $"SELECT id, name, profile, subject FROM {schema}.user_names WHERE tenant = $1 AND id = ANY($2)";
        _insert = $"""
            INSERT INTO {schema}.user_names (tenant, id, name, profile, subject, updated_at, seen_at) VALUES ($1, $2, $3, $4, $5, $6, $6)
            ON CONFLICT (tenant, id) DO NOTHING
            """;
        // only over the row that was read: another process may have forgotten the user, or given them another key
        _update = $"""
            UPDATE {schema}.user_names SET name = $3, profile = $4, subject = $5, updated_at = CASE WHEN profile IS NOT DISTINCT FROM $4 THEN updated_at ELSE $6 END, seen_at = $6
            WHERE tenant = $1 AND id = $2 AND profile IS NOT DISTINCT FROM $7 AND name = $8
            """;
        _forget = $"DELETE FROM {schema}.user_names WHERE tenant = $1 AND id = $2 RETURNING tenant, subject";
        _forgetUnseen = $"""
            DELETE FROM {schema}.user_names WHERE (tenant, id) IN
                (SELECT tenant, id FROM {schema}.user_names WHERE seen_at < $1 ORDER BY seen_at LIMIT $2 FOR UPDATE SKIP LOCKED)
            RETURNING tenant, subject
            """;
    }

    private sealed record Row(string Id, string Name, string? Profile, Guid? Subject);

    /// <inheritdoc />
    public async ValueTask Record(Option<Id<ITenant>> tenant, UserProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        var key = UserNames.Key(tenant);
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var row = (await Rows(key, [profile.Id], cancellationToken).ConfigureAwait(false)).SingleOrDefault();
            var known = row is null ? null : (await Open(key, [row], cancellationToken).ConfigureAwait(false)).SingleOrDefault();
            var merged = known is null ? profile : profile.Over(known);
            if (merged.Name is null)
                return;                                                                          // nobody the directory knows, and nothing to show
            // the same words sealed again would be another envelope: an unchanged row keeps its own
            var (name, stored, subject) = row is not null && merged == known && row.Subject is not null == _keys is not null && row.Profile is not null
                ? (row.Name, row.Profile, row.Subject)
                : await Seal(key, merged, known is null ? null : row!.Subject, cancellationToken).ConfigureAwait(false);
            if (stored is null)
                return;                                                                          // the tenant is erased
            await using var command = _db.CreateCommand(row is null ? _insert : _update);
            command.Parameters.Add(new NpgsqlParameter { Value = key });
            command.Parameters.Add(new NpgsqlParameter { Value = profile.Id });
            command.Parameters.Add(new NpgsqlParameter { Value = name });
            command.Parameters.Add(new NpgsqlParameter { Value = stored });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)subject ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
            command.Parameters.Add(new NpgsqlParameter { Value = _time.GetUtcNow() });
            if (row is not null)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = (object?)row.Profile ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
                command.Parameters.Add(new NpgsqlParameter { Value = row.Name });
            }
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0)
                return;
        }
        // others wrote this user each time: they were seen, and what they are called is written
    }

    /// <inheritdoc cref="IUserNames.Record(Option{Id{ITenant}}, string, string, CancellationToken)" />
    public ValueTask Record(Option<Id<ITenant>> tenant, string id, string name, CancellationToken cancellationToken)
    {
        UserNames.Validate(id, name);
        return Record(tenant, new UserProfile(id) { Name = name }, cancellationToken);
    }

    /// <inheritdoc cref="IUserNames.Find" />
    public async ValueTask<IReadOnlyList<UserName>> Find(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
        => [.. (await Profiles(tenant, ids, cancellationToken).ConfigureAwait(false)).Select(static user => new UserName(user.Id, user.Name!))];

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<UserProfile>> Profiles(Option<Id<ITenant>> tenant, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var asked = ids.Where(static i => i is not null).Distinct(StringComparer.Ordinal).ToArray();
        if (asked.Length == 0)
            return [];
        var key = UserNames.Key(tenant);
        return await Open(key, await Rows(key, asked, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> Forget(Option<Id<ITenant>> tenant, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(id);
        return await Delete(new NpgsqlCommand(_forget) { Parameters = { new() { Value = UserNames.Key(tenant) }, new() { Value = id } } }, cancellationToken)
            .ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<int> ForgetUnseen(DateTimeOffset before, int batch, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batch, 1);
        return await Delete(new NpgsqlCommand(_forgetUnseen) { Parameters = { new() { Value = before.ToUniversalTime() }, new() { Value = (long)batch } } }, cancellationToken)
            .ConfigureAwait(false);
    }

    // the rows go when their keys are gone: an erasure that fails leaves both for the next run
    private async Task<int> Delete(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await using var connection = await _db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            command.Connection = connection;
            command.Transaction = transaction;
            var deleted = new List<(Guid Tenant, Guid? Subject)>();
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    deleted.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
            foreach (var (tenant, subject) in deleted)
                if (subject is { } sealedFor)
                    _ = await (_keys ?? throw new InvalidOperationException("The users directory holds sealed profiles: it needs the key store they were sealed with (UseNpgsqlKeyStore)."))
                        .EraseSubject(tenant, sealedFor, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return deleted.Count;
        }
    }

    private async Task<List<Row>> Rows(Guid tenant, string[] ids, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand(_read);
        command.Parameters.Add(new NpgsqlParameter { Value = tenant });
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        var rows = new List<Row>(ids.Length);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add(new Row(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3)));
        return rows;
    }

    private async Task<List<UserProfile>> Open(Guid tenant, List<Row> rows, CancellationToken cancellationToken)
    {
        var subjects = rows.Where(static r => r.Subject is not null).Select(static r => r.Subject!.Value).ToArray();
        var ring = subjects.Length > 0 && _keys is not null ? await _keys.Keys(tenant, subjects, create: false, cancellationToken).ConfigureAwait(false) : null;
        var found = new List<UserProfile>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Profile is null)
                found.Add(new UserProfile(row.Id) { Name = row.Name });                          // written by a version before 10
            else if (row.Subject is null)
                Add(Encoding.UTF8.GetBytes(row.Profile), row.Id);
            else if (ring is not null)
            {
                var plain = new ArrayBufferWriter<byte>(256);
                if (Envelope.TryOpen(ring, Encoding.UTF8.GetBytes(row.Profile), plain))
                    Add(plain.WrittenSpan, row.Id);
            }
        }
        return found;

        // a profile copied to another user's row is nobody's
        void Add(ReadOnlySpan<byte> json, string id)
        {
            if (JsonSerializer.Deserialize(json, UserProfileJson.Default.UserProfile) is { Name: not null } profile && profile.Id == id)
                found.Add(profile);
        }
    }

    private async Task<(string Name, string? Stored, Guid? Subject)> Seal(Guid tenant, UserProfile profile, Guid? subject, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(profile, UserProfileJson.Default.UserProfile);
        if (_keys is null)
            return (profile.Name!, Encoding.UTF8.GetString(json), null);
        var sealedFor = subject ?? Guid.CreateVersion7(_time.GetUtcNow());
        var ring = await _keys.Keys(tenant, [sealedFor], create: true, cancellationToken).ConfigureAwait(false);
        if (!ring.TryGet(sealedFor, out var dataKey) || dataKey.IsErased)
            return (profile.Id, null, null);
        var envelope = new byte[Envelope.MaxLength(json.Length)];
        var length = Envelope.Seal(dataKey, json, envelope);
        return (profile.Id, Encoding.UTF8.GetString(envelope.AsSpan(0, length)), sealedFor);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UserProfile))]
internal sealed partial class UserProfileJson : JsonSerializerContext;
