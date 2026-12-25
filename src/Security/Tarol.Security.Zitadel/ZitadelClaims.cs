using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Kernel;
using Tarol.StronglyTypedId;

namespace Tarol.Security.Zitadel;

/// <summary>
/// Zitadel's token shape → what Tarol reads (docs/architecture/rest.md §11): the roles of the project (one JSON-object
/// claim <c>urn:zitadel:iam:org:project:&lt;id&gt;:roles</c>; not the generic <c>urn:zitadel:iam:org:project:roles</c>)
/// become <c>role</c> claims, only those granted in the user's organisation; the user's
/// organisation (<c>urn:zitadel:iam:user:resourceowner:id</c>, requested with the scope
/// <c>urn:zitadel:iam:user:resourceowner</c>) becomes the <c>tenant</c> claim through <see cref="ZitadelTenants.Of"/>,
/// replacing any <c>tenant</c> claim the token carried. A token that does not name the organisation gets neither
/// (<see cref="ZitadelOptions.RequireOrganisation"/>).
/// </summary>
public sealed partial class ZitadelClaimsTransformation : IClaimsTransformation
{
    /// <summary>Added once per identity, so a second call (ASP.NET Core may call it per authentication) changes nothing.</summary>
    public const string MarkerClaim = "tarol:zitadel";

    private readonly string _projectRoles;
    private readonly bool _requireOrganisation;
    private readonly ILogger _log;

    /// <summary>Creates the transformation for a project.</summary>
    /// <param name="options">The project.</param>
    public ZitadelClaimsTransformation(ZitadelOptions options)
        : this(options, NullLogger<ZitadelClaimsTransformation>.Instance)
    {
    }

    /// <summary>Creates the transformation for a project, with a log.</summary>
    /// <param name="options">The project.</param>
    /// <param name="logger">Logs a token that does not name the organisation (1010).</param>
    public ZitadelClaimsTransformation(ZitadelOptions options, ILogger<ZitadelClaimsTransformation> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _log = logger;
        _requireOrganisation = options.RequireOrganisation;
        _projectRoles = $"urn:zitadel:iam:org:project:{options.ProjectId}:roles";
    }

    /// <inheritdoc />
    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true } identity || identity.HasClaim(c => c.Type == MarkerClaim))
            return Task.FromResult(principal);
        identity.AddClaim(new Claim(MarkerClaim, "1"));
        var organisation = identity.FindFirst("urn:zitadel:iam:user:resourceowner:id")?.Value is { Length: > 0 } owner ? owner : null;
        if (organisation is null && _requireOrganisation)
        {
            // the client chose not to ask for the scope: it must not get out of the organisation check and the tenant that way
            foreach (var tenant in identity.FindAll("tenant").ToArray())
                identity.RemoveClaim(tenant);
            NoOrganisation(_log);
            return Task.FromResult(principal);
        }

        // only this project's claim: the generic urn:zitadel:iam:org:project:roles carries the roles of the project the
        // client belongs to, which may be another project whose tokens pass the audience check
        foreach (var claim in identity.FindAll(_projectRoles).ToArray())
        {
            try
            {
                using var roles = JsonDocument.Parse(claim.Value);
                if (roles.RootElement.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var role in roles.RootElement.EnumerateObject())
                {
                    // {"role":{"<organisation id>":"<domain>"}}: a role granted in another organisation is not a role in this
                    // user's tenant (the tenant is the user's organisation)
                    if (organisation is not null && (role.Value.ValueKind != JsonValueKind.Object || !role.Value.TryGetProperty(organisation, out _)))
                        continue;
                    if (!identity.HasClaim(identity.RoleClaimType, role.Name))
                        identity.AddClaim(new Claim(identity.RoleClaimType, role.Name));
                }
            }
            catch (JsonException)
            {
                // not Zitadel's shape: no roles from it
            }
        }

        // the user's organisation decides the tenant: a tenant claim put into the token otherwise (an Action, a metadata
        // mapping) does not override it
        if (organisation is not null)
        {
            foreach (var other in identity.FindAll("tenant").ToArray())
                identity.RemoveClaim(other);
            identity.AddClaim(new Claim("tenant", ZitadelTenants.Of(organisation).ToString()));
        }
        return Task.FromResult(principal);
    }

    [LoggerMessage(EventId = 1010, Level = LogLevel.Warning, Message = "A Zitadel token does not name the user's organisation, so it has no roles and no tenant: the client must request the scope urn:zitadel:iam:user:resourceowner (ZitadelOptions.RequireOrganisation = false only in an application without tenants)")]
    private static partial void NoOrganisation(ILogger logger);
}

/// <summary>Zitadel organisations as Tarol tenants: an organisation id is numeric, a tenant an <c>Id&lt;ITenant&gt;</c>.</summary>
public static class ZitadelTenants
{
    /// <summary>The tenant of an organisation: a stable (name-based, version 8) Guid, the same in every process and release.
    /// Use it wherever an organisation id must be a tenant (webhook sender entries, seed data).</summary>
    /// <param name="organisation">The organisation id, e.g. <c>"399724476671000579"</c>.</param>
    /// <returns>The tenant.</returns>
    public static Id<ITenant> Of(string organisation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organisation);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("zitadel-organisation:" + organisation));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return (Id<ITenant>)new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    /// <summary>The actor rule for Zitadel: a principal with the service role is <c>Actor.Service(client_id)</c>, any other
    /// <c>Actor.User(sub)</c>.</summary>
    /// <param name="serviceRole">The service role, or <see langword="null"/>.</param>
    /// <returns>The rule for <c>ChangeEndpointOptions.Actor</c>.</returns>
    public static Func<ClaimsPrincipal, Actor> Actors(string? serviceRole) => user =>
    {
        var subject = user.FindFirst("sub")?.Value ?? "unknown";
        return serviceRole is not null && user.IsInRole(serviceRole)
            ? Actor.Service(user.FindFirst("client_id")?.Value ?? subject)
            : Actor.User(subject);
    };
}
