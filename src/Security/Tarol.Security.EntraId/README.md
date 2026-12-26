# Tarol.Security.EntraId

Optional: [Microsoft Entra ID](https://learn.microsoft.com/entra/identity-platform/) (Azure AD) as the identity provider of a
Tarol application. One call configures JwtBearer against Entra's v2.0 endpoints and maps Entra's token shape onto what Tarol
reads.

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
    .UseNpgsqlStore(connectionString)
    .AddSecurity(roles => roles.Role("seller").May<CreateAuction>().May<CloseAuction>())   // app roles of the API registration
    .AddEndpoints()
    .AddEntraId(entra =>
    {
        entra.TenantId = "72f988bf-86f1-41af-91ab-2d7cd011db47";   // the directory
        entra.ClientId = "11111111-2222-4333-8444-555555555555";   // the API's app registration
    });
```

| Entra issues (v2.0 access token) | Tarol gets |
|---|---|
| `roles` (app roles assigned to the user or the calling app; one claim per role) | `role` claims → the `Tarol.Security` role map |
| `groups` (security group object ids) | a `role` for each group listed in `GroupRoles`; others are ignored |
| `tid` (the directory, a Guid) | the `tenant` claim: `EntraIdTenants.Of(tid)` = the tid itself; it replaces a `tenant` claim the token carried |
| `oid` (the user's object id, the same in every app of the directory) | `Actor.User(oid)`, the name, and the HTTP entries' `SubjectClaim` (`/me`, search audiences); `sub` is pairwise per application and stays in the principal |
| an app-only token (client credentials: no `scp`, or `idtyp` = `app`) | `Actor.Service(azp)`, the calling app's client id |
| `azp` (the application the user signed in to: the web app, an assistant) | `OperationContext.Client`, recorded with every change; one app registration per application tells them apart |
| `iss` = `<instance><tid>/v2.0` | checked per token: the issuer of the token's own directory, which must be `TenantId` or in `AllowedTenants` |
| `aud` = the API's client id | JwtBearer's audience (`ClientId`, plus `Audiences`); another audience → 401 |

* **One directory**: `TenantId` = the directory id. **Several** (a multi-tenant registration): `TenantId =
  EntraIdOptions.Organizations` and every accepted directory in `AllowedTenants`; a token of any other directory is 401
  even if its organisation consented to the app. `common` and `consumers` are refused (personal accounts have no directory).
* **The API registration**: expose an API (`api://<client id>`, a scope such as `access_as_user`), define app roles named
  like the role map's roles, assign them to users, groups or apps, and set `"requestedAccessTokenVersion": 2` in the
  manifest: v1.0 tokens (`https://sts.windows.net/…`) are refused.
* **Clients** request the API's scope, not only `openid`: a browser `api://<client id>/access_as_user`, an app
  `<client id>/.default` (client credentials). Without it the access token is for Microsoft Graph and every call is 401.
* **Groups**: prefer app roles. A user in more than 200 groups gets no `groups` claim (overage), so no role from `GroupRoles`.
* `EntraIdOptions`: `Instance` (default `https://login.microsoftonline.com/`; a national cloud or a test provider),
  `TenantId`, `ClientId`, `Audiences` (e.g. `api://<client id>`), `AllowedTenants`, `GroupRoles`, `RequireHttpsMetadata`
  (default true), `HubPath` (default `/tarol/messages`: under it the token may come from the query string `access_token`),
  `ClockSkew` (default `null`: JwtBearer's 5 minutes).
* `AddEntraId` comes after `AddEndpoints` (it sets the actor rule unless the app set one, and `SubjectClaim` = `oid` unless the
  app changed it). Row rules and `[FromClaim("oid")]` read `oid`; with the UI push set `UiPushOptions.SubjectClaim = "oid"`.
* Discovery and signing keys come from the authority (`<instance><tenant>/v2.0`, or `organizations/v2.0`); Native-AOT ready
  (0 IL warnings). Not a dependency of any other Tarol package. Tests use an OIDC provider in a container that issues
  Entra-shaped tokens (`tests/Security/Tarol.Security.EntraId.IntegrationTests`); no real directory is needed.

## A fresh sign-in before a change (`FreshSignIn`)

`roles.FreshSignIn<ReleaseVersion>(TimeSpan.FromMinutes(5), secondFactor: true)` reads `auth_time` and `amr` from the access token. v2.0
tokens carry them only when the **API's** app registration asks for them, in its manifest:

```json
"optionalClaims": { "accessToken": [ { "name": "auth_time" }, { "name": "amr" } ] }
```

Without `auth_time` the change answers 403 `Auth.NoSignInTime`. Entra puts `mfa` into `amr` only when the user has completed MFA, so
`secondFactor: true` also needs a Conditional Access policy that requires MFA for the app (Entra ID P1).
The client signs in again with `prompt=login`.
