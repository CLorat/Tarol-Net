using System.Security.Claims;

namespace Tarol.Security;

/// <summary>
/// Beside the caller's own identity: a one-time code they typed in was checked (<c>UseTarolSignInCodes</c> of
/// <c>Tarol.Changes.AspNetCore</c>). The authorization looks for this type, not for a claim, so no token can claim it.
/// </summary>
/// <param name="scope">What the code is for (<see cref="ScopeOf"/>), or <see langword="null"/> when it was wrong.</param>
public sealed class SignInCodeIdentity(string? scope) : ClaimsIdentity
{
    /// <summary>What the code is for, or <see langword="null"/> when it was wrong.</summary>
    public string? Scope { get; } = scope;

    /// <summary>The scope of a change: its name, and the aggregate it changes.</summary>
    /// <param name="change">The input's type.</param>
    /// <param name="aggregate">The aggregate, or <see langword="null"/> for one that does not exist yet and for an operation.</param>
    /// <returns>E.g. <c>ReleaseVersion:0193a000-0000-7000-8000-00000000000a</c>.</returns>
    public static string ScopeOf(Type change, Guid? aggregate)
    {
        ArgumentNullException.ThrowIfNull(change);
        return aggregate is { } id ? $"{change.Name}:{id}" : change.Name;
    }
}
