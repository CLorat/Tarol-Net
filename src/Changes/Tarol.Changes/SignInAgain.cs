using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Tarol.Results;

namespace Tarol.Changes;

/// <summary>
/// The refusal of a change that needs a sign-in just now, or one with a second factor (<c>ChangeRoles.FreshSignIn</c> in
/// <c>Tarol.Security</c>, TM-3): an <see cref="ErrorType.Unauthorized"/> error. The HTTP entries answer it as 401 with the
/// challenge of RFC 9470 (<c>WWW-Authenticate: Bearer error="insufficient_user_authentication"</c>), so the client lets the person
/// sign in again instead of refreshing its token.
/// </summary>
public static class SignInAgain
{
    /// <summary>The person signed in too long ago: <c>Auth.SignInAgain</c>.</summary>
    public const string RequiredCode = "Auth.SignInAgain";

    /// <summary>The person signed in without a second factor: <c>Auth.SecondFactor</c>.</summary>
    public const string SecondFactorCode = "Auth.SecondFactor";

    private const string MaxAge = "max_age";
    private const string AcrValues = "acr_values";

    /// <summary>The refusal.</summary>
    /// <param name="secondFactor">Whether a second factor is what is missing (<see cref="SecondFactorCode"/>).</param>
    /// <param name="maxAge">The oldest sign-in the change accepts.</param>
    /// <param name="acrValues">The authentication context classes to ask the identity provider for, or <see langword="null"/>.</param>
    /// <returns>The error.</returns>
    public static Error Refuse(bool secondFactor, TimeSpan maxAge, string? acrValues = null)
    {
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MaxAge] = ((long)maxAge.TotalSeconds).ToString(CultureInfo.InvariantCulture),
        };
        if (acrValues is not null)
            arguments[AcrValues] = acrValues;
        return Error.Unauthorized(secondFactor ? SecondFactorCode : RequiredCode) with { Arguments = arguments };
    }

    /// <summary>The <c>WWW-Authenticate</c> value of such a refusal (RFC 9470 §3); its code is the <c>error_description</c>.</summary>
    /// <param name="violation">A refusal.</param>
    /// <param name="challenge">The header's value.</param>
    /// <returns>Whether <paramref name="violation"/> is one of <see cref="Refuse"/>.</returns>
    public static bool TryChallenge(Violation violation, [NotNullWhen(true)] out string? challenge)
    {
        challenge = null;
        if (violation is not Error { Type: ErrorType.Unauthorized, Code: RequiredCode or SecondFactorCode, Arguments: { } arguments } error
            || !arguments.TryGetValue(MaxAge, out var maxAge))
            return false;
        challenge = $"Bearer error=\"insufficient_user_authentication\", error_description=\"{error.Code}\", max_age=\"{maxAge}\"";
        if (arguments.TryGetValue(AcrValues, out var acr))
            challenge += $", acr_values=\"{acr.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        return true;
    }
}
