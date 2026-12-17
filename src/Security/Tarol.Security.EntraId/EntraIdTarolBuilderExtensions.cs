using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Tarol.Changes.AspNetCore;
using Tarol.Persistence;

namespace Tarol.Security.EntraId;

/// <summary>Microsoft Entra ID on the <see cref="TarolBuilder"/>.</summary>
public static class EntraIdTarolBuilderExtensions
{
    /// <summary>
    /// JwtBearer as the default scheme against Entra ID's v2.0 authority (one directory, or <c>organizations</c> with an
    /// allow-list checked per token), audience = the API's client id (and <see cref="EntraIdOptions.Audiences"/>), claims as
    /// issued, <c>oid</c> as the name, <c>role</c> as the role claim; the <see cref="EntraIdClaimsTransformation"/>; the Entra
    /// actor rule on the HTTP entries; and <c>oid</c> as their <c>SubjectClaim</c> (<c>/me</c>, search audiences) unless the app
    /// changed it. Call it after <c>AddEndpoints</c>. A client requests the API's scope
    /// (<c>api://&lt;client id&gt;/&lt;scope&gt;</c>, or <c>&lt;client id&gt;/.default</c> for an app) so that the access token is for
    /// the API. Under <see cref="EntraIdOptions.HubPath"/> the token may also come from the query string <c>access_token</c>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">The directory and the API's app registration.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException"><c>AddEndpoints</c> was not called first, or the options are incomplete.</exception>
    public static TarolBuilder AddEntraId(this TarolBuilder builder, Action<EntraIdOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new EntraIdOptions();
        configure(options);
        options.Validate();
        var endpoints = builder.Services.FirstOrDefault(static d => d.ServiceType == typeof(ChangeEndpointOptions))?.ImplementationInstance as ChangeEndpointOptions
            ?? throw new InvalidOperationException("Call AddEndpoints() before AddEntraId(…): it sets the HTTP entries' actor rule.");
        endpoints.Actor ??= EntraIdTenants.Actors();
        if (endpoints.SubjectClaim == "sub")
            endpoints.SubjectClaim = "oid";                                            // sub is pairwise per application
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IClaimsTransformation>(new EntraIdClaimsTransformation(options));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(jwt =>
        {
            jwt.Authority = options.Authority;
            jwt.RequireHttpsMetadata = options.RequireHttpsMetadata;
            jwt.MapInboundClaims = false;
            jwt.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "oid",
                RoleClaimType = "role",
                ValidAudiences = [options.ClientId, .. options.Audiences],
                IssuerValidator = EntraIdTenants.Issuers(options),
            };
            if (options.ClockSkew is { } skew)
                jwt.TokenValidationParameters.ClockSkew = skew;
            if (options.HubPath is { } hub)
                jwt.Events = new JwtBearerEvents { OnMessageReceived = context => QueryToken(context, hub) };
        });
        return builder;
    }

    /// <summary>The <c>access_token</c> query value as the bearer token, for requests under the hub's path only, and only when
    /// no <c>Authorization</c> header is present.</summary>
    private static Task QueryToken(MessageReceivedContext context, string hub)
    {
        var request = context.Request;
        if (request.Path.StartsWithSegments(hub, StringComparison.OrdinalIgnoreCase)
            && request.Headers.Authorization.Count == 0
            && request.Query["access_token"] is [{ Length: > 0 } token])
            context.Token = token;
        return Task.CompletedTask;
    }
}
