using System.Globalization;
using System.Security.Claims;
using Tarol.Changes;
using Tarol.Results;

namespace Tarol.Security;

/// <summary>What the application's identity provider says about a sign-in, for <see cref="ChangeRoles.FreshSignIn{TChange}(TimeSpan, bool)"/>.</summary>
public sealed class SignInRules
{
    /// <summary>
    /// The refusal of a token without a readable <c>auth_time</c>: <c>Auth.NoSignInTime</c> (403). Signing in again would bring the
    /// same token, so it is not answered as a challenge: configure the identity provider to put <c>auth_time</c> into the access token.
    /// </summary>
    public const string NoSignInTimeCode = "Auth.NoSignInTime";

    // the identity provider's clock may run ahead of ours, as JwtBearer allows for a token's lifetime
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);

    private readonly Dictionary<Type, (TimeSpan MaxAge, bool SecondFactor, string[]? Factors)> _changes = [];

    internal SignInRules()
    {
    }

    /// <summary>
    /// The <c>amr</c> values (RFC 8176) that count as a second factor; <c>mfa</c> and <c>otp</c> (a one-time password) by default. Remove
    /// <c>otp</c> if your identity provider lets people sign in with the one-time password alone; add <c>hwk</c> (a security key or
    /// passkey) if yours issues it without <c>mfa</c>. A change that names its factors does not ask this set.
    /// </summary>
    public ISet<string> SecondFactors { get; } = new HashSet<string>(StringComparer.Ordinal) { "mfa", "otp" };

    /// <summary>The authentication context classes the client asks the provider for (<c>acr_values</c>, separated by spaces) when a
    /// change refuses the sign-in; <see langword="null"/> (default) for none.</summary>
    /// <exception cref="ArgumentException">A character that does not belong into a quoted header value.</exception>
    public string? AcrValues
    {
        get;
        set
        {
            if (value is not null && (value.Length == 0 || value.Any(static c => c is < ' ' or > '~' or '"' or '\\')))
                throw new ArgumentException("acr_values are printable ASCII without quotes and backslashes.", nameof(value));
            field = value;
        }
    }

    internal void Require(Type change, TimeSpan maxAge, bool secondFactor, string[]? factors = null)
    {
        if (_changes.TryGetValue(change, out var other))                                         // both rules hold: the stricter of each
        {
            if (maxAge > other.MaxAge)
                maxAge = other.MaxAge;
            secondFactor |= other.SecondFactor;
            factors = factors is null ? other.Factors : other.Factors is null ? factors : [.. factors.Intersect(other.Factors, StringComparer.Ordinal)];
            if (factors is { Length: 0 })
                throw new InvalidOperationException($"FreshSignIn<{change.Name}> was said twice with no factor in common: no sign-in would do.");
        }
        _changes[change] = (maxAge, secondFactor, factors);
    }

    /// <summary>The refusal of <paramref name="change"/> for this caller's sign-in, or <see langword="null"/>.</summary>
    internal Error? Refusal(Type change, ClaimsPrincipal user, DateTimeOffset now)
    {
        if (!_changes.TryGetValue(change, out var rule) || user.Identity?.AuthenticationType == SystemPrincipal.AuthenticationType)
            return null;                                                                         // the system never signs in
        if (!long.TryParse(user.FindFirst("auth_time")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return Error.Forbidden(NoSignInTimeCode);
        var age = now.ToUnixTimeSeconds() - seconds;
        if (age > (long)rule.MaxAge.TotalSeconds || age < -(long)Skew.TotalSeconds)
            return SignInAgain.Refuse(secondFactor: false, rule.MaxAge, AcrValues);
        // a rule that names its factors takes these alone; one that only says "a second factor" takes the application's
        if (rule.SecondFactor && !user.FindAll("amr").Any(claim => rule.Factors is { } named ? named.Contains(claim.Value, StringComparer.Ordinal) : SecondFactors.Contains(claim.Value)))
            return SignInAgain.Refuse(secondFactor: true, rule.MaxAge, AcrValues);
        return null;
    }
}
