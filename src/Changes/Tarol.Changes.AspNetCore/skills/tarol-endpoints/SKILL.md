---
name: tarol-endpoints
description: >-
  Use when exposing Tarol changes over HTTP: [Endpoint] on a change or an IView<TAggregate, TSelf> (GET by id), the
  generated MapChanges(), AddEndpoints, ChangeEndpointOptions (claims, actor and tenant hooks), Idempotency-Key, If-Match
  and ETag, problem details, [Webhook] factories with WebhookOptions, and OpenAPI (AddTarolEndpoints); fixing TWEB001-TWEB006. Lists: skill tarol-queries; calling out or making a document: skill tarol-operation-endpoints.
  Do not hand-write MapPost lambdas per change, do not decompile the generator, do not web-search ASP.NET Core binding.
---
# Tarol.Changes.AspNetCore: HTTP entries

## Rules

1. **An endpoint is an attribute on the change**: `[Endpoint("POST /auctions/{auction}/bids", Policy = "auctions:bid")]`
   on the `partial record`. Route values bind the members of the same name (`Id<T>`, `Guid`, `string`, `int`, `long`, an enum by its name, case-insensitive); the
   others come from the JSON body, every missing (`Required`) or mistyped (`Json`) member reported at once (at most 100 errors). A left-out
   `Option<T>`, `T?` or member with a default is none, null or the default, in nested records too; a missing list or date is `Required`. In a record with a
   `[JsonConverter]` of its own only the converter knows the names: what it refuses is `Json` at the member. A member that a **nested**
   record doesn't have (or has with `[JsonIgnore]`) is 400 `Unknown` at its path (`frame.widht`); a computed one is left out; beside the command's own members it is left out (`ChangeEndpointOptions.UnknownMembers`:
   `Refused` there too, `Ignored` everywhere). A record that takes any says `[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]` or `[JsonExtensionData]`. List the record in the app's `JsonSerializerContext`.
2. **Register once, map once**: `AddTarol(…).UseNpgsqlStore(…).AddSecurity(roles => …).AddEndpoints()`, then
   `app.MapChanges()` (a route group: `app.MapGroup("/v1").MapChanges(names: "V1")`). `AddSecurity` is required.
3. **Two checks**: the endpoint `Policy` (or the default policy: authenticated) and the change's authorization (skill
   `tarol-security`: role map + row rules). `Anonymous = true` skips only the first. A link without sign-in (invitation,
   confirmation): `[Endpoint("POST /invitations/{tenant}/{token}/accept", Capability = true)]` on a change; the registered
   `ICapabilityCheck.Check(CapabilityRequest, ct)` finds what the token opens (by its hash) and returns
   `CapabilityGrant.For(actor, id)`, the actor to run as and the id **stored with the token**, or the refusal (`Error.NotFound`
   for unknown or used); no principal, no role map. The caller writes the ids in the request: another aggregate than the
   granted one is 404. `CapabilityGrant.ForAny(actor)` only for a creation, or a change that finds its aggregate by the token.
   `[Read]` members are not compared: the change does it. `Check` runs before the body is bound, which may still be 400: never
   use the token up in it, the change does that. Rate-limit it.
4. **Authentication is the app's** (JwtBearer, …; set `MapInboundClaims = false`, or `sub` and other claims arrive renamed). The
   edge reads `sub`, `client_id`, `tenant`; an identity provider with other shapes sets `ChangeEndpointOptions.Actor` / `.Tenant`
   (or maps claims in an `IClaimsTransformation`). A signed-in caller without a tenant is 403 `Auth.Tenant` (the empty id is
   none); one without `sub` and `client_id`, or a user without your own `SubjectClaim`, 403 `Auth.Subject`. An app that has
   no tenants says so: `.AddEndpoints(o => o.RequireTenant = false)`. Which application the caller used (a web app, an
   assistant) is recorded from `client_id`, `azp` or `appid` as `OperationContext.Client`; another claim:
   `ChangeEndpointOptions.Client`. Never take it from a header.
5. **Retries**: clients send `Idempotency-Key` (the same key with another body → 422) and `If-Match: "<version>"` from the
   `ETag` (stale → 409). Creations without a key are not deduplicated.
6. **GET by id is a view**, never the aggregate: `[Endpoint("GET /auctions/{auction}")]` on a record implementing
   `IView<Auction, TSelf>` with `static TSelf From(Auction)`; grant `Read<Auction>`. A view for its reader (the actor, the
   day): `static TSelf From(Auction aggregate, ViewContext context)` (`context.Operation.Actor`, `context.Now`; ETag by content).
   A view that asks another bounded context: `static ValueTask<TSelf> From(Auction a, ViewContext context, CancellationToken ct)`
   resolves a contract query's port from `context.Services` (ETag by content). One factory per view, else TWEB002.
   A member named `From`: implement the factory explicitly (`static V IView<A, V>.From(A a)`).
7. **Lists over projections** are `[Endpoint("GET …")]` on an `IQuery<TRow>` record: see the skill `tarol-list-endpoints`
   (filters, `Sort` enum, `[FromClaim]`, `IListScope<TQuery>` with `RequiresScope = true` for rows the caller may see,
   cursor, `Tarol-Read-After`). Change answers carry `Tarol-Position` for it.
   List and view answers carry `Cache-Control: private, no-cache` and `Vary: Authorization` (`CacheHeaders`): browsers
   revalidate by `ETag`, shared caches do not store them. For fast lists add `AddCaching()` (skill `tarol-caching`),
   never `AddOutputCache()`/`.CacheOutput()` (it skips `Authorization`, leaks across tenants without a vary rule, and
   ignores `Tarol-Read-After`).
8. **Webhooks**: `[Webhook(sender, type, Version = "2")]` on `public static TChange From(TPayload)`; configure
   `WebhookOptions.Senders[sender].Secrets` (random, at least 32 bytes each; an empty or shorter one stops the start, an unused
   rotation slot too; `MinSecretLength` for a sender that dictates less); a duplicate *business* event must be a success in the domain.

## Example

```csharp
var builder = WebApplication.CreateSlimBuilder();
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
    .UseInMemoryStore()                                    // .UseNpgsqlStore(connectionString) in production
    .AddSecurity(roles =>
    {
        roles.Role("seller").May<CreateAuction>().May<CloseAuction>();
        roles.Role("bidder").May<PlaceBid>().May<Read<Auction>>();
    })
    .AddEndpoints();
builder.Services.AddAuthentication().AddJwtBearer(o => o.MapInboundClaims = false);   // authentication stays the app's; claims as issued
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("auctions:write", p => p.RequireAuthenticatedUser())
    .AddPolicy("auctions:bid", p => p.RequireAuthenticatedUser())
    .AddPolicy("auctions:read", p => p.RequireAuthenticatedUser());
builder.Services.AddOpenApi(o => o.AddTarolEndpoints());

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapOpenApi();
app.MapChanges();                                          // every [Endpoint] and [Webhook] of this assembly
```

```http
POST /auctions/0193…/bids  {"amount":150}   → 204  ETag: "2"
POST /auctions/0193…/bids  {"amount":120}   → 409  {"code":"Bid.TooLow",…}
POST /auctions/0193…/bids  {}               → 400  {"errors":{"amount":["Required"]}}
```

## Global search (step 18)
`app.MapTarolSearch("/search", policy)` (after `AddSearch` from Tarol.Search) answers `GET /search?q=…&types=…&prefix=true&counts=true&snippets=true&limit=20&after=…&lang=de`
in the caller's tenant: the types default to every searchable type whose `Read<T>` the caller holds (a requested type without
it is 403), the caller's `sub` and roles are its audience, `Tarol-Read-After` waits for the search host, 503 while no index
version is current, a weak `ETag` answers 304. A hit's `snippet` is plain text; its matched words are
`highlights: [{start, length}]` (UTF-16 offsets): render the text escaped and mark the ranges, never as HTML. Row rules do not filter hits: mark an `[SearchAudience]` member instead.

## Common mistakes

| Mistake | What happens |
|---|---|
| `[Endpoint]` on the aggregate | TWEB002: declare a view |
| a `{value}` with no member of that name | TWEB003 |
| `Capability = true` without `{tenant}` and `{token}`, with a `Policy`, or on a read | TWEB003, TWEB002 |
| a capability entry and no `ICapabilityCheck` registered | the host does not start |
| `CapabilityGrant.ForAny` on a link that changes an existing object | the holder of one link changes every object of the tenant; return `For(actor, id)` |
| a token without a `tenant` claim | 403 `Auth.Tenant`, warning 1009 names the remedy: issue the claim, or `RequireTenant = false` in an app without tenants |
| an empty or short webhook secret | `OptionsValidationException` at startup |
| `MapChanges()` without `AddSecurity` | `InvalidOperationException` at startup (fail closed) |
| a second `MapChanges()` without `names:` | "Duplicate endpoint name" at the first request |
| a long text (a formatted one) in a command: 413 above 64 KiB | that command's own limit, `[Endpoint("PUT /…", MaxBody = 512 * 1024)]`; `ChangeEndpointOptions.MaxBody` raises it for all. On an entry without a body: TWEB002 |
| the input not in the JSON context | `NotSupportedException` for its member types at the first request |
| a role claim the identity does not use (`IsInRole` false) | 403 `Auth.Forbidden`: set `RoleClaimType` or map claims |
| `Option<T> X = default` on an input or view member | TWEB007 (the OpenAPI document would throw): drop the default, a left-out member is none without it |
| a nested record sent back with members only the view has | 400 `Unknown`: send what the command takes |
| `If-Match: W/"2"` | 400 `If-Match: Format` (strong ETags only) |
| decoding the IdP's JWT in the UI to find the roles or the tenant | `app.MapTarolMe()` answers `GET /me` with `subject`, `actor`, `tenant`, `roles` as Tarol sees them |
| showing user ids (`qa-specialist-2`) where a person's name belongs | `app.MapTarolUsers()` answers `GET /users?id=…` with names (skill `tarol-user-names`) |
| a browser client on another origin without a CORS policy, or one without `.WithTarolHeaders()` | the browser blocks the call, or the script reads `null` for `ETag`/`Tarol-Position`; `UseCors` goes before `UseAuthentication` |
| a webhook factory that throws for a duplicate payment | 503 until the sender gives up; return success in the domain |
| expecting a renamed member's value-rule errors under its JSON name | value rules report C# paths (converted by the naming policy); the binder reports `[JsonPropertyName]` names |

## AOT

The delegates are generated (no reflection, no RDG); JSON goes through the app's context; OpenAPI needs the delegate's
`MethodInfo`, which the generator adds. Publish with `PublishAot`: 0 IL warnings.
