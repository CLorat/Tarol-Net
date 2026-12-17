using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Tarol.Kernel;
using Tarol.StronglyTypedId;

namespace Tarol.Security.EntraId;

/// <summary>
/// Entra ID's v2.0 access token → what Tarol reads: the app roles (one <c>roles</c> claim per role) and the roles of the
/// mapped security groups (<see cref="EntraIdOptions.GroupRoles"/>) become <c>role</c> claims; the directory (<c>tid</c>)
/// becomes the <c>tenant</c> claim through <see cref="EntraIdTenants.Of"/>, replacing any <c>tenant</c> claim the token carried.
/// </summary>
public sealed class EntraIdClaimsTransformation : IClaimsTransformation
{
    /// <summary>Added once per identity, so a second call (ASP.NET Core may call it per authentication) changes nothing.</summary>
    public const string MarkerClaim = "tarol:entra-id";

    private readonly Dictionary<string, string> _groups;

    /// <summary>Creates the transformation.</summary>
    /// <param name="options">The group mapping.</param>
    public EntraIdClaimsTransformation(EntraIdOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _groups = new Dictionary<string, string>(options.GroupRoles, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true } identity || identity.HasClaim(c => c.Type == MarkerClaim))
            return Task.FromResult(principal);
        identity.AddClaim(new Claim(MarkerClaim, "1"));

        foreach (var role in identity.FindAll("roles").Select(static c => c.Value).ToArray())
            AddRole(identity, role);
        foreach (var group in identity.FindAll("groups").Select(static c => c.Value).ToArray())
        {
            if (_groups.TryGetValue(group, out var role))
                AddRole(identity, role);
        }

        // the directory decides the tenant: a tenant claim put into the token otherwise (an optional claim, a claims mapping
        // policy) does not override it
        if (identity.FindFirst("tid")?.Value is { } tid && Guid.TryParse(tid, out _))
        {
            foreach (var other in identity.FindAll("tenant").ToArray())
                identity.RemoveClaim(other);
            identity.AddClaim(new Claim("tenant", EntraIdTenants.Of(tid).ToString()));
        }
        return Task.FromResult(principal);
    }

    private static void AddRole(ClaimsIdentity identity, string role)
    {
        if (role.Length > 0 && !identity.HasClaim(identity.RoleClaimType, role))
            identity.AddClaim(new Claim(identity.RoleClaimType, role));
    }
}

/// <summary>Entra ID directories as Tarol tenants, the actor rule, and the issuer check of v2.0 tokens.</summary>
public static class EntraIdTenants
{
    /// <summary>
    /// The tenant of a directory: its tenant id itself (a Guid), so the tenant a client reads from the token's <c>tid</c> is the
    /// one the backend uses. Use it wherever a directory must be a tenant (seed data, webhook sender entries).
    /// </summary>
    /// <param name="tenantId">The directory (tenant) id, e.g. <c>"72f988bf-86f1-41af-91ab-2d7cd011db47"</c>.</param>
    /// <returns>The tenant.</returns>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is not a Guid.</exception>
    public static Id<ITenant> Of(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return Guid.TryParse(tenantId, out var guid)
            ? (Id<ITenant>)guid
            : throw new ArgumentException($"'{tenantId}' is not a directory (tenant) id.", nameof(tenantId));
    }

    /// <summary>
    /// The actor rule for Entra ID: an app-only token (client credentials: <c>idtyp</c> = <c>app</c>, or no <c>scp</c> claim)
    /// is <c>Actor.Service(azp)</c>, the calling app's client id; a user is <c>Actor.User(sub)</c>, as with every Tarol identity
    /// provider (<c>[FromClaim("sub")]</c>, the UI push and row rules read the same claim). Entra's <c>sub</c> is stable for one
    /// API registration; the object id (<c>oid</c>, the same in every app of the directory) stays in the principal.
    /// </summary>
    /// <returns>The rule for <c>ChangeEndpointOptions.Actor</c>.</returns>
    public static Func<ClaimsPrincipal, Actor> Actors() => static user =>
    {
        var app = user.FindFirst("idtyp")?.Value == "app" || user.FindFirst("scp") is null;
        return app
            ? Actor.Service(user.FindFirst("azp")?.Value ?? user.FindFirst("appid")?.Value ?? user.FindFirst("oid")?.Value ?? "unknown")
            : Actor.User(user.FindFirst("sub")?.Value ?? "unknown");
    };

    /// <summary>
    /// The issuer check (<c>TokenValidationParameters.IssuerValidator</c>): the token's <c>iss</c> must be the v2.0 issuer of its own
    /// directory (<c>&lt;Instance&gt;&lt;tid&gt;/v2.0</c>), and that directory must be the configured one or in
    /// <see cref="EntraIdOptions.AllowedTenants"/>. The discovery document of <c>organizations</c> names the issuer as a template
    /// (<c>{tenantid}</c>), so the default check would refuse every multi-tenant token.
    /// </summary>
    /// <param name="options">The directories.</param>
    /// <returns>The validator.</returns>
    public static IssuerValidator Issuers(EntraIdOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return (issuer, token, parameters) =>
        {
            var tid = token is JsonWebToken jwt && jwt.TryGetClaim("tid", out var claim) ? claim.Value : null;
            if (tid is null || !Guid.TryParse(tid, out _))
                throw new SecurityTokenInvalidIssuerException("The token names no directory (tid).");
            if (!string.Equals(issuer, options.IssuerOf(tid), StringComparison.Ordinal))
                throw new SecurityTokenInvalidIssuerException("The issuer is not the v2.0 issuer of the token's directory.");
            if (!options.Allows(tid))
                throw new SecurityTokenInvalidIssuerException("The token's directory is not allowed.");
            return issuer;
        };
    }
}
