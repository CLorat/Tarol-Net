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

    /// <summary>
    /// The factor <c>email</c>: a one-time code Tarol sends to the person's e-mail address for one change (<c>AddSignInCodes</c> of
    /// <c>Tarol.Changes.AspNetCore</c>), for an identity provider without a second factor. Weaker than the others: whoever has the
    /// person's open browser often has their mailbox too. Name it per change, or add it to <see cref="SecondFactors"/>.
    /// </summary>
    public const string EmailFactor = "email";

    // the identity provider's clock may run ahead of ours, as JwtBearer allows for a token's lifetime
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);

    private readonly Dictionary<Type, (TimeSpan MaxAge, bool SecondFactor, string[]? Factors)> _changes = [];
    private volatile bool _offersCodes;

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

    /// <summary>
    /// Whether <paramref name="change"/> (the input's type name) may be confirmed with a one-time code sent by e-mail: its rule accepts the
    /// factor <see cref="EmailFactor"/>, and the application offers codes.
    /// </summary>
    /// <param name="change">The name.</param>
    /// <returns>Whether a code helps.</returns>
    public bool AcceptsCode(string change) => _offersCodes && _changes.Any(rule => rule.Key.Name == change && AcceptsEmail(rule.Value.Factors));

    /// <summary>Says that the application sends one-time codes (<c>MapTarolSignInCodes</c> calls it), so refusals name what a code is for.</summary>
    public void OfferCodes() => _offersCodes = true;

    private bool AcceptsEmail(string[]? factors) => factors?.Contains(EmailFactor, StringComparer.Ordinal) ?? SecondFactors.Contains(EmailFactor);

    /// <summary>The refusal of <paramref name="change"/> for this caller's sign-in, or <see langword="null"/>.</summary>
    internal Error? Refusal(Type change, Guid? aggregate, ClaimsPrincipal user, DateTimeOffset now)
    {
        if (!_changes.TryGetValue(change, out var rule) || user.Identity?.AuthenticationType == SystemPrincipal.AuthenticationType)
            return null;                                                                         // the system never signs in
        if (Missing(rule, user, now) is not { } missing)
            return null;
        if (!_offersCodes || !AcceptsEmail(rule.Factors))
            return missing == NoSignInTimeCode ? Error.Forbidden(missing) : SignInAgain.Refuse(missing, rule.MaxAge, AcrValues);
        // a code typed in just now is the person and a second factor at once; it counts for this change of this aggregate only
        var scope = SignInCodeIdentity.ScopeOf(change, aggregate);
        var typed = user.Identities.OfType<SignInCodeIdentity>().ToArray();
        if (typed.Any(code => code.Scope == scope))
            return null;
        return SignInAgain.Refuse(typed.Length > 0 ? SignInAgain.CodeWrongCode : missing == NoSignInTimeCode ? SignInAgain.SecondFactorCode : missing,
            rule.MaxAge, AcrValues, scope, codeOnly: missing == NoSignInTimeCode || rule.Factors is [EmailFactor]);
    }

    private string? Missing((TimeSpan MaxAge, bool SecondFactor, string[]? Factors) rule, ClaimsPrincipal user, DateTimeOffset now)
    {
        if (!long.TryParse(user.FindFirst("auth_time")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return NoSignInTimeCode;
        var age = now.ToUnixTimeSeconds() - seconds;
        if (age > (long)rule.MaxAge.TotalSeconds || age < -(long)Skew.TotalSeconds)
            return SignInAgain.RequiredCode;
        // a rule that names its factors takes these alone; one that only says "a second factor" takes the application's
        return rule.SecondFactor && !user.FindAll("amr").Any(claim => rule.Factors is { } named ? named.Contains(claim.Value, StringComparer.Ordinal) : SecondFactors.Contains(claim.Value))
            ? SignInAgain.SecondFactorCode
            : null;
    }
}
