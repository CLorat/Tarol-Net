using System.Security.Cryptography;
using System.Text;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence;

/// <summary>A one-time code sent to a user for one change, as a store keeps it: neither the code nor its id, only hashes.</summary>
/// <param name="Tenant">The tenant.</param>
/// <param name="User">The user's id.</param>
/// <param name="IdHash">The hash of the id the browser got (<see cref="SignInCodes.HashId"/>).</param>
/// <param name="CodeHash">The hash of id and code (<see cref="SignInCodes.HashCode"/>).</param>
/// <param name="Scope">What the code is for: the change, and the aggregate.</param>
/// <param name="CreatedAt">When it was sent.</param>
/// <param name="ExpiresAt">Until when it counts.</param>
public sealed record SignInCode(Option<Id<ITenant>> Tenant, string User, string IdHash, string CodeHash, string Scope, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// Where one-time codes wait to be typed in (<c>AddSignInCodes</c> of <c>Tarol.Changes.AspNetCore</c>): the PostgreSQL store's table
/// <c>sign_in_codes</c>, so every process checks them and counts the wrong tries, or <see cref="InMemorySignInCodes"/>.
/// </summary>
public interface ISignInCodes
{
    /// <summary>Keeps a code, unless the user got <paramref name="mostPerHour"/> within the hour before it.</summary>
    /// <param name="code">The code.</param>
    /// <param name="mostPerHour">The most codes per user and hour.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><see langword="false"/> when the user got too many.</returns>
    ValueTask<bool> Add(SignInCode code, int mostPerHour, CancellationToken cancellationToken);

    /// <summary>
    /// Checks a typed code. A wrong one is counted, and after <paramref name="tries"/> wrong ones the code is dead. A right one stays
    /// right until it expires: a request sent again after a lost answer must not fail.
    /// </summary>
    /// <param name="tenant">The caller's tenant.</param>
    /// <param name="user">The caller.</param>
    /// <param name="idHash">The hash of the id.</param>
    /// <param name="codeHash">The hash of id and code.</param>
    /// <param name="tries">The most wrong tries.</param>
    /// <param name="now">The time.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>What the code is for, or <see langword="null"/> when it is wrong, dead, expired or another user's.</returns>
    ValueTask<string?> Check(Option<Id<ITenant>> tenant, string user, string idHash, string codeHash, int tries, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The hashes of one-time codes. The id has 128 random bits, so a six-digit code cannot be found from its hash.</summary>
public static class SignInCodes
{
    /// <summary>The hash of an id.</summary>
    /// <param name="id">The id.</param>
    /// <returns>SHA-256, hexadecimal.</returns>
    public static string HashId(string id) => Hash("id\n" + id);

    /// <summary>The hash of a code under its id.</summary>
    /// <param name="id">The id.</param>
    /// <param name="code">The code.</param>
    /// <returns>SHA-256, hexadecimal.</returns>
    public static string HashCode(string id, string code) => Hash("code\n" + id + "\n" + code);

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

/// <summary>One-time codes in the process (tests, an application with one process and no database).</summary>
public sealed class InMemorySignInCodes : ISignInCodes
{
    private readonly Lock _gate = new();
    private readonly List<(SignInCode Code, int Wrong)> _codes = [];

    /// <inheritdoc />
    public ValueTask<bool> Add(SignInCode code, int mostPerHour, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        var since = code.CreatedAt.AddHours(-1);
        lock (_gate)
        {
            _codes.RemoveAll(c => c.Code.CreatedAt <= since && c.Code.ExpiresAt <= code.CreatedAt);
            if (_codes.Count(c => c.Code.Tenant == code.Tenant && c.Code.User == code.User && c.Code.CreatedAt > since) >= mostPerHour)
                return ValueTask.FromResult(false);
            _codes.Add((code, 0));
        }
        return ValueTask.FromResult(true);
    }

    /// <inheritdoc />
    public ValueTask<string?> Check(Option<Id<ITenant>> tenant, string user, string idHash, string codeHash, int tries, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var at = _codes.FindIndex(c => c.Code.Tenant == tenant && c.Code.User == user && c.Code.IdHash == idHash && c.Code.ExpiresAt > now && c.Wrong < tries);
            if (at < 0)
                return ValueTask.FromResult<string?>(null);
            if (_codes[at].Code.CodeHash == codeHash)
                return ValueTask.FromResult<string?>(_codes[at].Code.Scope);
            _codes[at] = _codes[at] with { Wrong = _codes[at].Wrong + 1 };
            return ValueTask.FromResult<string?>(null);
        }
    }
}
