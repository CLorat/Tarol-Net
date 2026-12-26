using Npgsql;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql;

/// <summary>The one-time codes of an <see cref="NpgsqlAggregateStore"/> (<c>sign_in_codes</c>, schema version 10). Old rows go with the next code.</summary>
public sealed class NpgsqlSignInCodes : ISignInCodes
{
    private readonly NpgsqlDataSource _db;
    private readonly string _add;
    private readonly string _check;
    private readonly string _purge;

    internal NpgsqlSignInCodes(NpgsqlDataSource dataSource, string schema)
    {
        _db = dataSource;
        _add = $"""
            INSERT INTO {schema}.sign_in_codes (tenant, user_id, id_hash, code_hash, scope, wrong, created_at, expires_at)
            SELECT $1, $2, $3, $4, $5, 0, $6, $7
            WHERE (SELECT count(*) FROM {schema}.sign_in_codes WHERE tenant = $1 AND user_id = $2 AND created_at > $6 - interval '1 hour') < $8
            """;
        // one statement on one row: parallel tries wait for each other, and each sees the count of the one before
        _check = $"""
            UPDATE {schema}.sign_in_codes SET wrong = wrong + CASE WHEN code_hash = $4 THEN 0 ELSE 1 END
            WHERE tenant = $1 AND user_id = $2 AND id_hash = $3 AND expires_at > $5 AND wrong < $6
            RETURNING CASE WHEN code_hash = $4 THEN scope END
            """;
        _purge = $"DELETE FROM {schema}.sign_in_codes WHERE created_at <= $1 - interval '1 hour' AND expires_at <= $1";
    }

    /// <inheritdoc />
    public async ValueTask<bool> Add(SignInCode code, int mostPerHour, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        var tenant = UserNames.Key(code.Tenant);
        await using var connection = await _db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // one user's codes are counted one after another, or parallel requests would all see the count before them
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction) { Parameters = { new() { Value = $"tarol.sign_in_codes:{tenant:N}:{code.User}" } } })
            _ = await gate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using (var purge = new NpgsqlCommand(_purge, connection, transaction) { Parameters = { new() { Value = code.CreatedAt } } })
            _ = await purge.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using var add = new NpgsqlCommand(_add, connection, transaction)
        {
            Parameters =
            {
                new() { Value = tenant }, new() { Value = code.User }, new() { Value = code.IdHash }, new() { Value = code.CodeHash }, new() { Value = code.Scope },
                new() { Value = code.CreatedAt }, new() { Value = code.ExpiresAt }, new() { Value = (long)mostPerHour },
            },
        };
        var added = await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return added;
    }

    /// <inheritdoc />
    public async ValueTask<string?> Check(Option<Id<ITenant>> tenant, string user, string idHash, string codeHash, int tries, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = _db.CreateCommand(_check);
        command.Parameters.Add(new NpgsqlParameter { Value = UserNames.Key(tenant) });
        command.Parameters.Add(new NpgsqlParameter { Value = user });
        command.Parameters.Add(new NpgsqlParameter { Value = idHash });
        command.Parameters.Add(new NpgsqlParameter { Value = codeHash });
        command.Parameters.Add(new NpgsqlParameter { Value = now });
        command.Parameters.Add(new NpgsqlParameter { Value = tries });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
}
