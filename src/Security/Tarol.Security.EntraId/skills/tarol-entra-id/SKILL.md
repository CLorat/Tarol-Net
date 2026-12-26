---
name: tarol-entra-id
description: >-
  Use when a Tarol application signs users in with Microsoft Entra ID (Azure AD). Covers AddEntraId, EntraIdOptions
  (TenantId, ClientId, Organizations + AllowedTenants, Audiences, GroupRoles, Instance), EntraIdTenants (Of, Actors, Issuers)
  and EntraIdClaimsTransformation. Do not hand-write JwtBearer for Entra, add Microsoft.Identity.Web, or web-search token
  shapes; this package maps them.
---
# Entra ID as Tarol's identity provider

**`FreshSignIn` (Tarol.Security)** needs two optional claims in the API registration's **access** token: `auth_time` and `amr`
(manifest `optionalClaims.accessToken`). Entra writes `mfa` into `amr` only after MFA, so a Conditional Access policy must ask for it.

## Rules

1. Call `.AddEntraId(o => …)` after `.AddEndpoints()`; set `TenantId` (the directory id, a Guid) and `ClientId` (the API's
   app registration, the tokens' audience).
2. Several directories: `TenantId = EntraIdOptions.Organizations` and list each accepted directory in `AllowedTenants`.
   Each token must carry the issuer of its own directory (`<instance><tid>/v2.0`); other directories get 401.
3. Roles are **app roles** of the API registration (the `roles` claim), named like the role map's roles
   (`AddSecurity(r => r.Role("seller")…)`). A security group grants a role only through `GroupRoles["<group id>"] = "role"`.
4. The tenant is the directory: `tenant` = `EntraIdTenants.Of(tid)`, the tid as `Id<ITenant>`. Seed data and clients use the
   same value.
5. A user is `Actor.User(oid)` (the object id: `sub` is pairwise per application); an app-only token (client credentials: no
   `scp`) is `Actor.Service(azp)`. Row rules compare `oid` (`context.User.Identity.Name`), lists use `[FromClaim("oid")]`, and
   the UI push sets `UiPushOptions.SubjectClaim = "oid"`.
6. The registration's manifest sets `"requestedAccessTokenVersion": 2`; clients request the API's scope
   (`api://<client id>/access_as_user`, an app `<client id>/.default`).

## Example

```csharp
var builder = WebApplication.CreateSlimBuilder();
builder.Services.AddSingleton<Tarol.Changes.AspNetCore.ICapabilityCheck, Tarol.Changes.AspNetCore.Tests.LinkCheck>();   // the shared endpoints include a capability link (TN-50)
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
    .UseInMemoryStore()                                    // .UseNpgsqlStore(connectionString) in production
    .AddSecurity(roles => roles.Role("seller").May<CreateAuction>().May<CloseAuction>())   // app roles of the API registration
    .AddEndpoints()
    .AddEntraId(entra =>
    {
        entra.TenantId = "72f988bf-86f1-41af-91ab-2d7cd011db47";   // the directory; or EntraIdOptions.Organizations + AllowedTenants
        entra.ClientId = "11111111-2222-4333-8444-555555555555";   // the API's app registration: the audience
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("auctions:write", p => p.RequireAuthenticatedUser());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapChanges();
```

## Common mistakes

| Mistake | What happens |
|---|---|
| `AddEntraId` before `AddEndpoints` | `InvalidOperationException` naming `AddEndpoints` |
| `TenantId = "common"`, `"consumers"` or empty | `InvalidOperationException` at registration (`TenantId`) |
| `Organizations` without `AllowedTenants` | `InvalidOperationException` (`AllowedTenants`) |
| the client asks only for `openid profile` | the access token is for Microsoft Graph: 401 (audience) |
| v1.0 tokens (manifest without `requestedAccessTokenVersion: 2`) | 401: the issuer `https://sts.windows.net/…` is refused |
| roles as security groups without `GroupRoles` | the role map sees no role: 403 |
| a row rule or `[FromClaim("sub")]` reading `sub` while Tarol records `oid` | the owner check never matches: read `oid` |
| endpoint policies requiring scopes | Tarol's role map decides; let the policy require an authenticated user |

## AOT

No reflection: JwtBearer, the claims transformation and the issuer check (a delegate) run under Native AOT with 0 IL warnings
(`tests/Security/Tarol.Security.EntraId.AotSmoke`).
