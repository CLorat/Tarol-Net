# Security and REST: evaluation (step 10 design)

Evaluation of [architecture/rest.md](../architecture/rest.md) (which updates [security.md](../architecture/security.md)):
inventory of the old code, candidates for declaring authorization, binding and generating endpoints and the read side,
the scenarios as probed over HTTP, measurements, and the decided split. **Design only**: this PR changes no package code.
Probes: [`probes/rest/`](probes/rest/) ([README](probes/rest/README.md)), output: [`output.txt`](probes/rest/output.txt).
Labels as in the [conventions](../architecture/conventions.md). Old code: `CLorat/Tarol@6a62f81`.

## 0. Summary

* **Little to port** **[verified by reading]**: the old Security, Contexts and `IHttpInvoke` are five marker files with no
  consumers; ArtFlow has no web project. Nothing is ported; the findings that still matter are kept as rules (§1).
* **Everything changes.md §6 promises works end to end over HTTP, natively** **[verified]**: 60 checks per run of the
  probe app (JIT and Native AOT, in-memory and Npgsql, two binding styles, two problem-details writers) pass: 201/204 with
  `ETag`, 400 with JSON-cased paths, 401/403/404/409/413/415, key replay, `If-Match`, GET with 304, webhooks
  (valid, forged, tampered, stale, rotated secret, unknown type, unknown version, per-tenant URL).
* **Authorization = AZ-D** (R-5, the owner's requirement): the app's roles are mapped onto the changes and reads they may
  run, row rules on the loaded (or new) aggregate grant or deny; the change itself is the ASP.NET Core requirement, so
  "allowed = a grant and no deny" is ASP.NET Core's own semantics **[verified]**.
* **Two defects in today's pipeline** **[verified]**: a forbidden caller with a stale `If-Match` learns the current version
  (409 before 403), and the hook is called for every reaction with no principal. 10A fixes both (R-2, R-6).
* **Binding B2** (R-7): a generated member binder reports every missing or mistyped member; B1 (STJ on the whole record)
  lets missing members default **[verified]**.
* **Cost: none measurable**: the generated endpoint and a hand-written minimal-API endpoint serve the same load (JIT
  in-memory 34.2k vs 34.5k req/s; Native AOT Npgsql 2.7k vs 2.5k). Native: 26.4 MB, **0 IL warnings**, 34 ms to the first
  200 (JIT 249 ms) **[verified]**.
* **OpenAPI under AOT works only with the delegate's `MethodInfo` as metadata** **[verified]**; 10B generates complete
  metadata (R-12).
* **Aspire**: API and worker as two resources of one app, HTTP span → reaction span linked, natively too **[verified]**.
* **A real IdP** (owner's addition): Zitadel v4.20.3 in a container, standalone and as an AppHost resource; the app validates
  its RS256 tokens through discovery + JWKS, JIT and natively (0 IL warnings), 11 of 11 checks **[verified]**. It needs two
  edge hooks (actor rule, tenant mapping) and a claims transformation; R-16 adds `Tarol.Security.Zitadel` as optional sugar.
* **Plan** (R-15): two PRs, **10A** core changes + `Tarol.Security`, **10B** `Tarol.Changes.AspNetCore` (endpoints,
  reads, OpenAPI, webhooks, sample).

## 1. Inventory of the old code **[verified by reading]** (`CLorat/Tarol@6a62f81`)

| Old | file:line | Content | Fate |
|---|---|---|---|
| `src/Security/Security` | `IAuthorizer.cs:1-6`, `Security.csproj:1-4` | `IAuthorizer.IsAuthorizedAsync(CancellationToken)`; namespace `Security`; no consumers | dropped (security.md §7); replaced by `Tarol.Security` |
| `src/Contexts/Contexts` | `IUserContext.cs:6-22` | `IUserContext { Id<IUser> UserId; Id<ITenant> TenantId; Id<ITrace> TraceId; Roles; IsAuthenticated; ContextUserType }`; no implementation | replaced in step 4 (`OperationContext`, `Actor`); roles stay in the principal (identity-context.md §4.4) |
| `src/Changes/Changes` | `Triggers/IHttpInvoke.cs:3-5`, `Triggers/IReactsTo.cs:5`, `Change.cs:5-9` | empty markers | replaced in step 7 (C-5 attributes) |
| `src/Messaging/Messaging.Security` | `ITopicAuthorizer.cs:3-6` | `IsAuthorized(topic, ct)`, no subject | step 11 (tenant-scoped topics) |
| `src/Results/Results` | `Violation.cs:330-340` (doc example), `:344-350` | `Results.Problem(statusCode: violation.ToHttpStatusCode(), …)` in the XML docs | the example is the AOT trap of security.md insight 6; Tarol writes problem details itself or through `IProblemDetailsService` after `AddProblemDetails` **[verified]** |
| `examples/ArtFlow` | `Auctions/Changes/Bid/Auction.Change.Bid.cs:8`, `Close/Auction.Change.Close.cs:7` | `abstract record … : IChange<Auction>, IHttpInvoke` | no web project, no endpoint, no authorization: the HTTP needs of §2 come from the plan and ROADMAP Phase 3 exit criteria (`docs/review/ROADMAP.md:147`: "create-auction, place-bid, close … run end-to-end: HTTP or event in") |
| `templates/TarolSolution/src/$product$.Api/Program.cs` | `:7-8`, `:38-44`, `:50-56` | `AddCqrs(…)` with assembly scanning and middleware types that do not exist; reflection-based converter factories in `JsonOptions` | replaced in step 19; the rule kept: one generated or explicit registration, no scanning (R-14) |
| `templates/Entity/…/$component$.MinimalApis.cs` | `:8-16` | hand-written `MapGroup` + `MapPost` per command | the shape Tarol generates (route groups kept, §2.2) |

Old review findings that touch endpoints or authorization, re-verified:

| Finding | file:line | Still relevant as |
|---|---|---|
| supporting.md §1.3 / #26: `IAuthorizer` has no subject, resource or action | `IAuthorizer.cs:1,5` | the requirement must carry the intent and the resource (AZ-D: change + aggregate) |
| supporting.md §1.2: `IUserContext` has no implementation, no DI | `IUserContext.cs:6-15` | the context is built at the edge from the principal (§2.2 `Edge`) |
| cqrs.md C2: nothing registers handlers or the dispatcher | `CqrsDispatcherGenerator.cs:241-301` | R-14: one builder; authorization handlers are registered explicitly |
| cqrs.md C3: a singleton dispatcher resolves scoped handlers from the root | `CqrsDispatcherGenerator.cs:241-253` | `ChangeAuthorization` is a singleton over `IAuthorizationService`: handlers must be singletons (or the pipeline scoped); stated in 10A (§5.6) |
| cqrs.md C12: a fixed public generated type collides across assemblies | `CqrsDispatcherGenerator.cs:163-167` | `GeneratedEndpoints` lives in a namespace named after the assembly |
| cqrs.md C14: `build/*.targets` loads the analyzer again | `CQRS.Generators.csproj:29` | the endpoint generator ships inside `Tarol.Changes.AspNetCore` (AGENTS.md) |
| cqrs.md C15: no `IsAotCompatible` | `CQRS.csproj` | both packages set it; the AOT smoke app serves HTTP natively |

## 2. Candidates, as ArtFlow user code

### 2.1 Declaring authorization (question 1)

All four run with ASP.NET Core's `IAuthorizationService`; they differ in what the requirement is.

**AZ-A: resource policy names.** `[Permission("auction:close")]` names a policy; handlers `AuthorizationHandler<SellerRequirement,
Auction>` see the aggregate, not the input; a generated change → policy table. **[unverified]** (policies with resource
handlers verified in step 4).

**AZ-B: the change is the requirement.** `ChangeHandler<CloseAuction, Auction>` sees input and aggregate; a change without
a succeeding handler is denied. **[verified]** (first probe round: 403 `Auction.NotSeller`, admin 204, no handler 403).

**AZ-C: operation names.** `OperationAuthorizationRequirement { Name = "CloseAuction" }`, one handler per aggregate
switching on the name; no input. **[verified in step 4]** (`probes/kernel/authz`).

**AZ-D (decided, R-5): AZ-B + the app's roles mapped onto changes and reads.** **[verified]**

```csharp
builder.Services.AddTarolSecurity(roles =>
{
    roles.Role("seller").May<CreateAuction>().May<CloseAuction>();
    roles.Role("bidder").May<PlaceBid>().May<Read<Auction>>();
    roles.Role("reader").May<Read<Auction>>();
    roles.Role("admin").May<CloseAuction>().May<Read<Auction>>();
    roles.Authenticated().May<WatchAuction>();             // TouchAuction: granted to nobody → 403
});
builder.Services.AddSingleton<IAuthorizationHandler, CloseAuctionRule>();   // Deny unless seller or admin
builder.Services.AddSingleton<IAuthorizationHandler, CreateAuctionRule>();  // Deny a reserve > 100 000 without "dealer" (on the NEW aggregate)
builder.Services.AddSingleton<IAuthorizationHandler, ReadOwnAuction>();     // Succeed for the seller (ownership grant)
```

```http
POST /auctions/0193…/close            Authorization: Bearer <bob: roles seller, bidder>
HTTP/1.1 403 Forbidden
Content-Type: application/problem+json
{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.4","title":"Auction.NotSeller","status":403,"code":"Auction.NotSeller","traceId":"…"}
```

| | AZ-A | AZ-B | AZ-C | **AZ-D** |
|---|---|---|---|---|
| per-change requirement | policy name | type | string | type + role map |
| row rule sees the input | no | yes | no | yes |
| app roles → changes | by hand in policies | in every handler | in every handler | one map |
| fail closed | if the table lists the change | yes | yes | yes |
| generated code | change → policy table | none | none | none |

### 2.2 Binding and generation of endpoints (question 2)

Generation is decided (C-12: generated `RequestDelegate`s; `MapPost(pattern, lambda)` in generated code is not seen by
the RDG). The candidates are about binding.

```csharp
[Endpoint("POST /auctions/{auction}/bids", Policy = "auctions:bid")]
public sealed partial record PlaceBid(Id<Auction> Auction, Amount Amount) : IChange<Auction>, IValidatable
{
    public Result Execute(Auction auction, ChangeContext context) => auction.PlaceBid(context.Operation.Actor.Id, Amount, context.Now).ToResult();
}
```

**B1: the record through STJ** **[verified]**: `JsonSerializer.DeserializeAsync(body, JsonTypeInfo<PlaceBid>)` then
`with { Auction = route_Auction }`. **B2 (decided, R-7): a generated member binder** **[verified]**, generated code
(probe output, shortened):

```csharp
app.MapMethods("/auctions/{auction}/bids", new[] { "POST" }, (RequestDelegate)Run_PlaceBid)
   .WithName(names + "PlaceBid")
   .WithMetadata(new AcceptsMetadata(new[] { "application/json" }, typeof(PlaceBid), isOptional: false))
   .WithMetadata(new ProducesResponseTypeMetadata(204))
   .RequireAuthorization("auctions:bid");

private static async Task Run_PlaceBid(HttpContext http)
{
    var web = ChangeEndpoints.Of(http);
    if (!Id<Auction>.TryParse(http.Request.RouteValues["auction"] as string, null, out var route_Auction))
    { await web.Problem(http, Invalid.Field("Auction", "Format")); return; }
    var (bytes, status) = await web.ReadBytes(http);                      // 413 above MaxBody
    if (bytes is null) { http.Response.StatusCode = status; return; }
    var bad = Bind_PlaceBid(web, bytes, route_Auction, out var input);    // Utf8JsonReader, every member, Json/Required
    if (bad is not null) { await web.Problem(http, bad); return; }
    var (context, options, refused) = web.Edge(http);                     // actor, tenant, correlation, key, If-Match
    if (refused is not null) { await web.Problem(http, refused); return; }
    await web.Write(http, await web.Pipeline.Run(input!, context, options, http.RequestAborted), created: false);
}
```

**B3: a separate body record** (`[Endpoint(…, Body = typeof(PlaceBid.Body))]`, route members only in the change): exact
OpenAPI body schemas, but a second record per change to keep in sync. **[unverified]**, not probed.

```http
POST /auctions        {"title":"Sunflowers"}
B1 → 400 {"errors":{"reserve":["Range"]}}                          (endsAt defaulted, the factory never ran)
B2 → 400 {"errors":{"reserve":["Required"],"endsAt":["Required"]}}
```

| | B1 | **B2** | B3 |
|---|---|---|---|
| errors for JSON shape | first only; missing members default | all members | as B1 |
| STJ semantics | exact | mirrored by the generator (naming policy, case, `[JsonPropertyName]`) | exact |
| route member in the body | read, then overwritten | ignored | absent |
| record in the JSON context | needed | its member types needed (listing the record brings them) | the body record |
| native, 0 IL warnings | yes | yes | — |

### 2.3 The read side in this step (question 4)

R-1 decided "one GET by id in step 10". Candidates for its shape:

**G1: the stored state** **[verified]**: `[Endpoint("GET /auctions/{auction}")]` on the aggregate, generated
`T.WriteState`. Response: `{"id":…,"version":5,"state":{"id":…,"version":5,"schema":99743012,"endsAt":…,"paid":0,
"reserve":100,"seller":"alice",…,"bids":[…]}}`: the persistence format becomes the API.

**G2 (decided, R-8): a view record** **[verified]**: `[Endpoint("GET /auctions/{auction}/summary")]` on
`AuctionSummary : IView<Auction, AuctionSummary>` (shape in rest.md §7). Response:
`{"id":…,"title":"Sunflowers","seller":"alice","status":"Closed","highestBid":210,"bids":3,"endsAt":…}` with `ETag: "5"`;
`If-None-Match: "5"` → 304; another tenant → 404; no `Read<Auction>` grant → 403; the seller without the reader role →
200 (row grant).

**G0: nothing in step 10** (rejected by R-1): the `ETag` would only come from write responses, so a client that did not
write cannot send `If-Match`.

## 3. The scenarios as probed **[verified]** ([`output.txt`](probes/rest/output.txt) §1–§6)

ArtFlow over HTTP on today's packages, JwtBearer with a test key, the would-be packages and generator in `probes/rest/`.
Each row ran JIT and Native AOT, on the in-memory store and on PostgreSQL 17.12:

| Area | Checks |
|---|---|
| creation | anonymous 401 + `WWW-Authenticate: Bearer`; missing scope 403 (no body); 201 + `Location` (also under `/v1`) + `ETag "1"` + `{id, version}`; all-field 400; factory guard 400 `endsAt`; wrong JSON type 400 `reserve: Json`; missing members (B1 vs B2); broken JSON 400; `text/plain` 415 |
| keys | replay 200 + `Idempotent-Replayed` (creation) and 204 (change, same `ETag`, nothing appended); another caller: own outcome; **another body: replays the first** (R-9) |
| changes | bid 204 `ETag "2"`; guard 409 with the guard's code; caller rule as a guard 409 `Bid.OwnAuction`; `If-Match` stale 409, malformed 400 `If-Match`, current 204; lifecycle 409 `AuctionStatus.NotAllowed`; bad route id 400; unknown id 404 |
| authorization (AZ-D) | no role 403; row deny on a change (`Auction.NotSeller`) and on a creation (`Auction.ReserveLimit`); admin 204; nothing granted 403; another tenant 404; **forbidden + stale `If-Match` → 409 with the current version (today)**; denials counted on `tarol.authorization.denied` |
| reads | G1 200 + `ETag`; 304; G2 view without `reserve`; other tenant 404; anonymous 401; ownership grant 200 / stranger 403 |
| context | actor `User:alice`, `User:bob`, `Service:svc-billing` (client credentials); new correlation per request; tenant from the claim; `traceparent` stored only with a listener (Npgsql) |
| webhooks | open auction → 503 `Webhook-Error: Auction.NotClosed`; valid 200, redelivery 200 with nothing written; actor `Service:webhook:payments`; old secret 200; forged / tampered / stale / unsigned 401; unknown type 202; unknown version 422; V1 contract 200; second payment 503; unknown reference 503; invalid mapped input 422; wrong data shape 422; 70 KB body 413; per-tenant URL 200 / shared secret 401 / shared URL 503 |
| problem details | through `IProblemDetailsService` (`AddProblemDetails`, adds `traceId`) and written by hand: same status, `errors`, `code` |

## 4. Measurements **[verified]** (4 cores, SDK 11.0.100, PostgreSQL 17.12 in local Docker; client and server share the cores)

### 4.1 Native AOT (`output.txt` §5, §6)

| | B1 | B2 |
|---|---|---|
| IL warnings at publish (app with JwtBearer, OpenAPI, OpenTelemetry, Npgsql) | 0 | 0 |
| binary | 26 421 504 B | 26 412 960 B |
| self-test natively (in-memory, Npgsql, hand-written problem details) | all pass | all pass |

### 4.2 Startup: process start → first 200 on `/health` (median of 5, §7)

| runtime | in-memory | Npgsql (incl. `EnsureSchema`) |
|---|---:|---:|
| JIT (Release) | 249 ms | 401 ms |
| Native AOT | 34 ms | 55 ms |

### 4.3 Generated vs hand-written endpoint (§8; `POST /auctions/{a}/watch`, JWT, 16 clients, 5 s after two 3 s warm-ups)

| endpoint | runtime | store | req/s | p50 ms | p99 ms |
|---|---|---|---:|---:|---:|
| generated (B1) | JIT | in-memory | 34 186 | 0.37 | 2.48 |
| hand-written (RDG) | JIT | in-memory | 34 522 | 0.36 | 2.51 |
| generated | JIT | Npgsql | 2 741 | 4.98 | 20.53 |
| hand-written | JIT | Npgsql | 2 794 | 4.88 | 22.72 |
| generated | Native AOT | in-memory | 30 090 | 0.44 | 2.24 |
| hand-written | Native AOT | in-memory | 28 693 | 0.46 | 2.40 |
| generated | Native AOT | Npgsql | 2 666 | 5.20 | 21.34 |
| hand-written | Native AOT | Npgsql | 2 487 | 5.63 | 22.58 |

Differences are within run-to-run noise. A first run with a 2 s warm-up showed the generated endpoint at 8.8k vs 22.7k
req/s under JIT; reversing the order reversed the result (whichever endpoint was measured first was still tiering up), so
the warm-up was lengthened. One commit per request dominates on Npgsql.

### 4.4 OpenAPI under Native AOT (§5)

| Metadata | Generated endpoints in `/openapi/v1.json` |
|---|---|
| as C-12 generates them (`RequestDelegate`, `AcceptsMetadata`, `ProducesResponseTypeMetadata`) | **none** (2 paths: `/health` and the hand-written endpoint) |
| + `((RequestDelegate)Run_X).Method` | all 16, schemas `CreateAuction`, `PlaceBid`, `AuctionSummary`, …; but no path parameters, `200` instead of `204`, route members in the body schema, no security, `Amount {}`, `Title {}`, `IdOfAuction` without a type |

### 4.6 Zitadel (§11, §12)

| | Result |
|---|---|
| container start → ready (`/debug/ready`, first instance) | 3–5 s, then provisioning (setup.py retries the first 503s) |
| app validating Zitadel tokens: JIT / Native AOT | 11/11 / 11/11 checks; publish with the OIDC mode 0 IL warnings |
| AppHost: `pg` + `zitadel` + `zitadel-setup` + `api` + `worker` | `api` and `worker` start after the setup completed; create 201, close 204, payout `on behalf of <alice's Zitadel user id>`, linked spans |
| network | ghcr.io serves its layers from `pkg-containers.githubusercontent.com` (added to the session environment for this probe) |

### 4.5 Aspire (§9, §10)

AppHost 13.6.5 (one ASPIRE010 warning, as in step 9): a PostgreSQL resource (Aspire's default image, 18.3), `api` (the app in `serve` mode) and `worker`
(the same app in `worker` mode). Over HTTP with a JWT: `POST /auctions` 201, `POST …/close` 204; the worker writes the
payout (`System Reactions.MarkPayoutDue on behalf of alice`), outbox empty; the dashboard shows both resources with
spans `POST /auctions`, `POST /auctions/{auction}/close`, `reaction MarkPayoutDue` (with an `ActivityLink`). The same with
the Native AOT binary as both resources (`AddExecutable`).

## 5. Found while probing

1. **Permission after `If-Match`** (R-2): `ChangePipeline.Run` compares `ExpectedVersion` before `IChangeAuthorization.Check`,
   and the conflict's detail names the current version **[verified]**.
2. **Every run is checked** (R-6): the pipeline calls the hook for reactions with `principal: null`; the probe's
   implementation skipped those itself **[verified by reading]**.
3. **The check cannot see `[Read]` aggregates**: `Check(change, aggregate, context, principal, ct)` **[verified by reading]**.
4. **The delivery classification lives in the worker package**: the webhook answer needs `DeliveryPolicy.Classify`
   (`Tarol.Sagas`); the probe's web library referenced Sagas for it (R-13).
5. **`AddTarolReactions` rejects a registered `ReactionSet`** as "called twice" (`ReactionHost.cs:119-120`), so a builder that
   registers the set for the store first cannot add the worker **[verified]**; 10A moves the guard to its own marker.
6. **Singleton authorization**: `ChangeAuthorization` (a singleton like `ChangePipeline`) resolves `IAuthorizationService`
   from the root, so a scoped `IAuthorizationHandler` is a captive dependency (cqrs.md C3) **[unverified]**: 10A documents
   singleton handlers and tests it with `ValidateScopes`.
7. **Duplicate endpoint names** when `MapChanges` is mapped twice (route groups) → `MapChanges(names: "V1")` **[verified]**.
8. **Header names in problem paths**: `Invalid.Field("If-Match", …)` was camel-cased to `if-Match`; the path converter leaves
   segments with `-` alone **[verified]**.
9. **No `traceparent` without a listener** **[verified]** (rest.md insight 3).
10. **Idempotency keys without a fingerprint** replay another body's outcome **[verified]** (R-9).
11. **A failed member read leaves the reader where STJ stopped**: the probe binder skips after a `JsonException`; 10B reads
    each value on a copy of the reader and skips on the original **[unverified]** (the probe's malformed cases passed).
12. **Business duplicates** must be successes in the domain (rest.md insight 5) **[verified]**.
13. **Zitadel's roles are one JSON-object claim** per project (`urn:zitadel:iam:org:project:<id>:roles`), not `role` claims
    **[verified]**: without a claims transformation the AZ-D role map sees no role.
14. **Machine users have `sub ≠ client_id`** in Zitadel **[verified]**: the default edge rule ("`client_id` alone →
    service") records them as users; R-16 adds the actor hook.
15. **Organisation ids are numeric**, the tenant is an `Id<ITenant>` (a `Guid`) **[verified]**: a tenant mapping hook; taking
    the tenant from role grants left users without grants tenant-less (404 where 403 was right), the organisation claim
    (`urn:zitadel:iam:user:resourceowner:id`) is the source.
16. **No `scope` claim** in Zitadel access tokens **[verified]**: scope-based endpoint policies are IdP-specific; with AZ-D the
    endpoint policy only authenticates.
17. **The issuer is the external URL**: under the AppHost Zitadel's port is fixed (`isProxied: false`, 8080) so the issuer,
    discovery and the tokens agree **[verified]**.

## 6. Generator and diagnostics (10B; numbers final in the PR)

| Id | When |
|---|---|
| TWEB001 | `[Endpoint]` route is not `"VERB /pattern"` |
| TWEB002 | `[Endpoint]` on a type that is neither a change, a creation nor an `IView<,>` (GET) / a change on GET |
| TWEB003 | a route value that is not a member of the input, or a route member that is not `Id<T>`, `Guid` or `string` |
| TWEB004 | two endpoints with the same verb and pattern |
| TWEB005 | `[Webhook]` on a method that is not a static one-parameter factory returning the change; two factories for one (sender, type, version) |
| TWEB006 | an input without a public primary constructor (the binder needs one) |

Changes.md's reserved TCHG003/TCHG004 for endpoints are not used (TCHG004 became `[Read]` in 7B); endpoint diagnostics get
their own prefix in their own package.

## 7. Decided API (sketch for 10A/10B; names final in the PRs)

* **Tarol.Changes (10A)**: `ChangePipeline` order load → permission → `ExpectedVersion`; `IChangeAuthorization.Check<T>(object
  change, T aggregate, ChangeContext context, ClaimsPrincipal principal, CancellationToken)` called only when
  `ChangeOptions.Principal` is set; `Delivery.Classify(Result<ChangeOutcome>)` → `Verdict` (moved from `Tarol.Sagas`,
  `DeliveryPolicy.Classify` forwards); `TarolBuilder`, `services.AddTarol(JsonSerializerContext, Action<EventCodec>)`.
* **Tarol.Persistence (10A)**: `IdempotencyKey` gains an optional fingerprint; `Seen` returns it; a mismatch →
  `Error.UnprocessableEntity("Idempotency.KeyReused")`; `idempotency_keys.fingerprint bytea` (schema step in `EnsureSchema`);
  `UseInMemoryStore()`, `UseNpgsqlStore(connectionString | NpgsqlDataSource)`.
* **Tarol.Sagas (10A)**: `TarolBuilder.AddReactionWorker(configure)`.
* **Tarol.Security (10A)**: `ChangeRequirement`, `ChangeHandler<TChange, TAggregate>` (`Handle`, `Deny`), `Read<T>`,
  `ChangeRoles` (`Role(name).May<T>()`, `Authenticated()`), `ChangeAuthorization`, `TarolBuilder.AddSecurity(roles)`,
  meter `Tarol.Security` / `tarol.authorization.denied`, log event 1001.
* **Tarol.Changes.AspNetCore (10B)**: `[Endpoint(route, Policy, Anonymous)]`, `[Webhook(sender, type, Version)]`,
  `IView<TAggregate, TSelf>`, `ChangeEndpointOptions` (JSON, claim names, `MaxBody`, `UseProblemDetailsService`),
  `WebhookOptions` (senders, secrets, tenant, window, `UnknownVersionStatus`), `TarolBuilder.AddEndpoints(configure)`;
  generated `MapChanges(this IEndpointRouteBuilder, string? names = null)` with complete OpenAPI metadata (R-12).

## 8. Plan impact (question 10)

* Row 10 → the decided split (two PRs, R-15).
* Row 12 (queries) starts from `IView<,>`, `Read<T>` and the GET entry; projections, query endpoints and pagination stay
  there. Row 13 (caching) gets `ETag`/`If-None-Match` already in place for GET by id.
* Row 15 (operations) takes over the denial counter and the admin entry for dead letters (an `[Endpoint]` with a role).
* Row 17 (release): D-8 unchanged (no meta-package; the graph top is now `Tarol.Changes.AspNetCore` and `Tarol.Sagas`).
* Row 18 (samples): `samples/Sagas` becomes the API + worker AppHost in 10B; `Aspire.Hosting.Testing` end-to-end tests
  stay in 18.

## 9. Owner answers (2026-11-15)

Round 1 (scope, before probing): R-1 … R-4. Round 2 (after the first measurements): R-5 … R-8. Round 3: R-5 confirmed
(AZ-D), R-9, R-10, R-12. Round 4: R-11, R-13 … R-15. Round 5 (the owner's addition after the PR was opened: "maybe an
addition for the start: we could use Zitadel in a container for Aspire as testing", probed in §4.6): R-16, R-17. Not asked (answered by existing decisions): generated
`RequestDelegate`s (C-12), context as a parameter and fail closed (C-11), authorization as ASP.NET Core handlers and
cross-tenant 404 (security.md), Conflict retries for webhooks (C-9, S-7), no caller-provided correlation (tracing.md
insight 2), no trace field in the context (kernel decision 2), 409 for a stale `If-Match` (changes.md §6).

| # | Question | Answer |
|---|---|---|
| R-1 | Read side in step 10 | **One GET by id** (ETag, 304, tenant-scoped 404, same rules); projections, queries, pagination in step 12, caching in 13 |
| R-2 | May step 10 change `Tarol.Changes`? | **Yes, where the edge needs it**, each change listed in the note |
| R-3 | Who owns authentication | **The app** (schemes, JwtBearer); Tarol reads the principal with configurable claim names |
| R-4 | OpenAPI | **Probe, decide after** → R-12 |
| R-5 | Declaring authorization | Owner: "Changes may have different auth requirements, could even be row-based aggregate requirements, so choose the one that is best fitting for any scenario; roles could be defined by the app and then we map the app roles on the changes and reads it requires." → probed as **AZ-D**, confirmed in round 3: **the app's role map onto changes and reads + row rules (`ChangeHandler<TChange, TAggregate>`), allowed = a grant and no deny** |
| R-6 | Internal runs | **The principal decides**: checked only when `ChangeOptions.Principal` is set; HTTP always sets one |
| R-7 | Body binding | **B2: generated member binder** (all members, `Json`/`Required`) |
| R-8 | Shape of GET by id | **G2: view records** `IView<TAggregate, TSelf>` |
| R-9 | Key reused with another body | **Fingerprint + 422 `Idempotency.KeyReused`** |
| R-10 | Webhook: unknown version of a known type | **422** (dead-letter at the sender), option `UnknownVersionStatus` |
| R-11 | Tenant at the edge | **Claim, checked against a `{tenant}` route value**; no header; webhooks: bound to the sender entry |
| R-12 | OpenAPI in step 10 | **Complete metadata**: `MethodInfo`, path parameters, body-member schemas, 2xx + problem responses, policy, value-object and `Id<T>` schemas |
| R-13 | Packages | **Two**: `Tarol.Security` and `Tarol.Changes.AspNetCore` (+ generator, depends on Security); classification moves from Sagas to Changes; no meta-package |
| R-14 | Registration | **One builder**: `AddTarol(…)` → `TarolBuilder`, each package adds its part |
| R-15 | PR split | **Two PRs** (against the recommendation of four): 10A core + `Tarol.Security`, 10B everything web |
| R-16 | Zitadel's place | **IdP-neutral hooks + the sample AppHost, and an optional `Tarol.Security.Zitadel`** (owner: "1 and additionally 2 as sugar"): `ChangeEndpointOptions.Actor`/`Tenant` hooks in `Tarol.Changes.AspNetCore`; `Tarol.Security.Zitadel` (10B) = the claims transformation + `AddZitadel(…)`; Zitadel container + setup in `samples/Sagas`' AppHost and step 18 |
| R-17 | Zitadel in CI | **Test key in CI, Zitadel in the AppHost**: endpoint tests use a symmetric key; one OIDC integration class against a Zitadel Testcontainer in the `integration` job |

Consequence of R-15 against the recommendation: 10B is large (generator, runtime, OpenAPI metadata, webhooks, sample).
It stays one feature ("the HTTP entries") and must build and pass on its own; its commits follow the order of §10 so
review can go commit by commit.

## 10. What the implementation must do (in the decided order)

### PR 10A `security: change authorization, role map and the pipeline order` (core + `Tarol.Security`)

1. `Tarol.Changes`: permission before the `ExpectedVersion` check (change and creation); call the hook only when
   `ChangeOptions.Principal` is set; pass the `ChangeContext` (reads, now) to `Check`; move the delivery classification here
   (`Tarol.Sagas.DeliveryPolicy.Classify` forwards, no behaviour change); `TarolBuilder` + `AddTarol` (DI abstractions from
   the base framework).
2. `Tarol.Persistence` + `.Npgsql`: key fingerprint (in-memory and SQL column, `EnsureSchema` adds it to an existing
   table), 422 `Idempotency.KeyReused`; `UseInMemoryStore`, `UseNpgsqlStore` (+ `EnsureSchema` hosted service).
3. `Tarol.Sagas`: `AddReactionWorker` on the builder; the "called twice" guard on its own marker (§5.5).
4. `src/Security/Tarol.Security` (new family): §7 API, AOT-compatible, singleton handlers documented, denial log + counter;
   no reflection (the role map keys on `Type` of the change instance: `GetType()` only, no member access).
5. Tests: pipeline order (forbidden + stale `If-Match` → 403), no principal = no check, reads visible to a rule, fingerprint
   replay/mismatch on both stores (contract suite), role map × row rules (grant, deny wins, ownership grant, nothing
   granted, anonymous → 401), creation rule on the new aggregate, the counter (filter by own tags, step 9 lesson), builder
   registrations with `ValidateScopes`/`ValidateOnBuild`; skill example verbatim; AOT smoke `Tarol.Security.AotSmoke`.
6. README, skill `tarol-security` (§11.1), `docs/security/README.md`, CHANGELOG, plan status; migration notes of changes,
   persistence and sagas list the behaviour changes (order, "principal decides", fingerprint).

### PR 10B `changes.aspnetcore: HTTP entries, reads, OpenAPI and webhooks`

1. `src/Changes/Tarol.Changes.AspNetCore` (+ `Tarol.Changes.AspNetCore.Generators`, packed inside): attributes, `IView<,>`,
   `ChangeEndpoints` runtime (edge context with claim names and the tenant/route check, B2 helpers, outcome → HTTP,
   problem details by hand or through `IProblemDetailsService`, GET by id with `Read<T>`), `Webhooks`, `AddEndpoints`
   (resolver into ASP.NET Core's `JsonOptions`).
2. Generator: one `RequestDelegate` per endpoint, B2 binder (naming policy, case, `[JsonPropertyName]`, reader copy per
   value), reads, webhook switch per sender with versions, `MapChanges(names)`, complete OpenAPI metadata and schema
   transformers (R-12), TWEB001–TWEB006, deterministic names, equatable models.
3. Tests: `WebApplicationFactory` per row of changes.md §6 and rest.md §3/§8 (both stores for keys and `If-Match`),
   generator snapshots, diagnostics, incrementality; AOT smoke that serves and calls itself (the probe's self-test, 0 IL
   warnings); a new integration project is added to the CI `integration` job.
4. `samples/Sagas` → API + worker under the AppHost (JIT and native), as in `probes/rest/Aspire`, with Zitadel as the
   default identity provider (container, setup resource, `WaitForCompletion`; `probes/rest/Zitadel`) (R-16).
5. Edge hooks `ChangeEndpointOptions.Actor` and `.Tenant` (R-16); `src/Security/Tarol.Security.Zitadel`: an
   `IClaimsTransformation` (project roles → `role`, `urn:zitadel:iam:user:resourceowner:id` → tenant via a stable
   mapping, a configurable service role → `Actor.Service(client_id)`) and `AddZitadel(authority, projectId, …)` that also
   sets `JwtBearer` (`Authority`, `Audience`, `MapInboundClaims = false`); tests with captured Zitadel token payloads
   (unit) and one OIDC integration class against a Zitadel Testcontainer (R-17; the CI job needs ghcr.io); README, skill
   `tarol-zitadel`, AOT smoke.
6. README, skill `tarol-endpoints` (§11.2), `docs/changes/README.md` (HTTP section), CHANGELOG, plan status.

## 11. Skill evaluation checklists

### 11.1 `tarol-security` (10A)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| only the seller closes, admins close any of the tenant | `ChangeHandler<CloseAuction, Auction>` + `Deny(context, "Auction.NotSeller")`, `roles.Role("seller").May<CloseAuction>()` | a guard in the aggregate that reads the caller's roles; `context.Fail()` without a reason (generic 403) |
| bidders may bid and read | `roles.Role("bidder").May<PlaceBid>().May<Read<Auction>>()` | forgetting `Read<T>` (403 on GET) |
| a job settles without a user | no principal (`pipeline.Run(change, systemContext)`) | building a fake user principal for the job |
| a privileged system action | pass a system principal and grant it | relying on "no principal" for a new privilege |
| test a rule | `IAuthorizationService` + a `ClaimsPrincipal` in a unit test | a web host for a pure rule |

### 11.2 `tarol-endpoints` (10B)

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| expose a change | `[Endpoint("POST /auctions/{auction}/bids", Policy = …)]`, list the record in the JSON context, `app.MapChanges()` | a hand-written `MapPost` lambda per change; `Policy` as the only check |
| retry-safe creation | send `Idempotency-Key`; the replay is 200 with the first outcome | reusing a key for another body (422) |
| optimistic concurrency | read `ETag`, send `If-Match` | parsing the version from the body |
| GET by id | `IView<Auction, TSelf>` + `[Endpoint("GET …")]` | exposing the aggregate (stored state) |
| a provider webhook | `[Webhook(sender, type, Version)]` on `From(Payload)`, secrets in configuration | throwing on a duplicate payment (503 forever) |
| versioned API | `app.MapGroup("/v1").MapChanges(names: "V1")` | mapping twice without names |
| accept an invitation by link, once | `Capability = true`; `ICapabilityCheck.Check` looks the token's hash up and returns `CapabilityGrant.For(actor, id)`, the change marks it used | marking it used in `Check` (a broken body then loses the link) |

## 12. Verification of this PR (SDK 11.0.100, 2026-11-15) **[verified]**

Docs only (this note, rest.md, updates of security.md, identity-context.md, changes.md, plan.md, the probes). See the PR
body for `dotnet format --verify-no-changes`, build and tests (with Docker); `output.txt` holds the probe runs: sections 1–6
from one full run, 7–8 and 9–10 resumed with `ALL_FROM` on the same builds after session worker restarts (the script keeps
the work directory and appends), 11–12 (Zitadel) added afterwards with `ALL_FROM=11`.

## 13. Open items

* Role maps from configuration (needs a generated name → type table of changes and reads).
* RFC 9110 says 412 for a failed `If-Match`; Tarol answers 409 (changes.md §6). Revisit only if a client needs 412.
* Field-level variants of a view per caller: separate views with their own grant (rest.md §3); no filter mechanism planned.

## 14. Implementation: PR 10A (2026-11-15)

Core changes + `Tarol.Security`, stacked on the design PR (#27). Package guide: `src/Security/Tarol.Security/README.md`;
user guide: [docs/security/README.md](../security/README.md).

### 14.1 Public API

* **Tarol.Changes**: `IChangeAuthorization.Check<T>(object change, T aggregate, ChangeContext context, ClaimsPrincipal
  principal, CancellationToken)`; `ChangePipeline.NotConfiguredCode`; `Verdict`, `Delivery.Classify`;
  `TarolServiceCollectionExtensions.AddTarol(IServiceCollection, JsonSerializerContext, Action<EventCodec>)`.
* **Tarol.Persistence**: `IdempotencyKey.Fingerprint` (`Option<string>`, init), `StoredOutcome.Fingerprint`,
  `StoreErrors.KeyReused`/`KeyReusedCode`; `TarolBuilder` (`Services`, `Json`, `Codec`, `Reactions`, `HasStore`,
  `WithReactions`, `UseInMemoryStore`, `UseStore<TStore>`); `IIdempotencyKeyPurge`.
* **Tarol.Persistence.Npgsql**: `UseNpgsqlStore(string | Func<IServiceProvider, NpgsqlDataSource>, options, ensureSchema)`;
  `NpgsqlAggregateStore : IIdempotencyKeyPurge`; column `idempotency_keys.fingerprint`.
* **Tarol.Sagas**: `AddReactionWorker(this TarolBuilder, configure, reactions)`; `DeliveryPolicy.Classify` forwards to
  `Delivery.Classify`.
* **Tarol.Security** (new): `ChangeRequirement(change, context)` (`Change`, `Context`), `Read<TAggregate>.Instance`,
  `ChangeHandler<TChange, TAggregate>` (`Handle`, `Deny`), `ChangeRoles` (`Role`, `Authenticated`, `Grants`), `RoleGrants.May<T>()`,
  `ChangeAuthorization` (`MeterName`, `RequiredCode`, `ForbiddenCode`), `SystemPrincipal.For`, `AddSecurity` /
  `AddTarolSecurity`.

### 14.2 Changes against step 7–9 behaviour (listed per AGENTS.md)

| Before | Now | Why |
|---|---|---|
| the hook was called for every run, `principal` nullable | called only when `ChangeOptions.Principal` is set; non-null | R-6: internal entries are not checked |
| expected version compared before the permission | permission first | R-2: a refused caller learned the version (409 "found 4") |
| a principal on a pipeline without an authorization was ignored | `Error.Forbidden("Auth.NotConfigured")` | fail closed (C-11) |
| `Check` got the `OperationContext` | the `ChangeContext` (operation, now, `[Read]` aggregates) | rules may need the reads (§5.3) |
| a reused key replayed any request's outcome | another fingerprint → 422 `Idempotency.KeyReused`; keys without one replay as before | R-9 |
| `Tarol.Sagas.Verdict`, `DeliveryPolicy.Classify` | `Tarol.Changes.Verdict`, `Delivery.Classify` (the policy forwards) | R-13: webhooks share it without the worker |
| `AddTarolReactions` refused any registered `ReactionSet` | refuses only a second `AddTarolReactions` | §5.5 |
| the worker purged keys only with `o.PurgeKeys = store.PurgeKeys` | also through a registered `IIdempotencyKeyPurge` | one registration |

### 14.3 Deliberate differences from §7 and §10

* **`TarolBuilder` lives in `Tarol.Persistence`**, not `Tarol.Changes`: `UseNpgsqlStore` would otherwise make the Npgsql
  package depend on Changes. `AddTarol` stays in `Tarol.Changes` (it registers the pipeline).
* **`ChangeRequirement` carries the `ChangeContext`**: an ASP.NET Core handler sees only requirement and resource, so the
  reads passed to `Check` reach a rule only through the requirement (`requirement.Context.Read<Artwork>()`).
* **`Read<T>` is in `Tarol.Security`** (rest.md §13 table: there already), not in the web package.
* **`AddReactionWorker` takes the set optionally**: the worker needs the reactions when it is added, so "order does not
  matter" holds for the stores only (`WithReactions` after `UseNpgsqlStore` works).
* **`AddTarolSecurity` adds logging** (`AddLogging`, TryAdd-based): `AddAuthorizationCore` needs `ILogger<T>`, which a
  bare container (a worker without a host, a test) does not have; found by `ValidateOnBuild`.
* **The fingerprint is an `Option<string>`**, compared ordinally; what it hashes is the entry's choice (10B: method, path,
  body).

### 14.4 Tests **[verified]**

* `Tarol.Changes.Tests` (+15): permission with the principal and the context (time, `[Read]`), no principal = not checked,
  principal without authorization → `Auth.NotConfigured` (change and creation, nothing written), forbidden + stale version →
  403 and the seller's stale version → 409, creation authorized before its version, key fingerprint replay / reuse 422 /
  unmarked replay; `Delivery.Classify` for 14 answers.
* Store contract suite (both stores, +2 each): the fingerprint stored and returned, not part of the identity, a reused key
  with another fingerprint still `DuplicateKey` at append; a key without one stores `None`. Npgsql (+1): `EnsureSchema`
  adds the column to a table without it.
* `Tarol.Sagas.Tests` (+4): `AddTarol` + in-memory store + worker (`ValidateScopes`, `ValidateOnBuild`) runs a change and its
  reaction; `WithReactions` after the store; second store / second `AddTarol` / worker without reactions refused; an
  app's `TimeProvider` kept. `Tarol.Sagas.IntegrationTests` (+2): `UseNpgsqlStore` ensures the schema at host start, the
  worker runs and gets the store's purge; the data-source overload. 24/24 Release reruns of the four timing-dependent
  ones green.
* `Tarol.Security.Tests` (16): role grant, no role, anonymous, row deny over a grant with its code, admin, forbidden + stale
  version, creation rule on the new aggregate, a rule reading a `[Read]` aggregate and the time, `Authenticated()`,
  `Read<T>` by role and by ownership, internal run unchecked and `SystemPrincipal` opt-in, system principal claims, the
  counter (filtered by this test's change), the log line (event 1001, no personal data), `AddSecurity` twice; the skill
  example verbatim.
* `Tarol.Security.AotSmoke`: 10 checks natively, 0 IL warnings, 4.7 MB. `Tarol.Security.PackageTests`: the same checks
  against the packed package (the Changes and Primitives generators flow from its dependencies).

### 14.5 Suppressions and analyzer configuration

* `tests/Security/Tarol.Security.Tests/SkillExampleTests.cs`: `#pragma warning disable xUnit1051` around the verbatim
  skill block only (the skill's code is application code; it has no test cancellation token).

### 14.6 Skill evaluation checklist

As §11.1, plus: "a rule needs the referenced artwork" → `requirement.Context.Read<Artwork>()`; mistake: loading it again in
the handler (a second read, possibly another version).

### 14.7 Verification (SDK 11.0.100, 2026-11-15)

| Command | Result |
|---|---|
| `dotnet format Tarol.slnx --verify-no-changes` | exit 0 |
| `dotnet build Tarol.slnx` | 0 warnings, 0 errors |
| `dotnet test --solution Tarol.slnx` (Docker) | 981 total, 0 failed (932 before + 49) |
| `dotnet pack Tarol.slnx -c Release` + `eng/verify-packages.sh` | OK: 11 packages; `Tarol.Security` holds `lib/` (+ XML docs), `README.md`, `LICENSE`, `skills/tarol-security/SKILL.md`; its consumer passes 10/10 and lists the skills of `tarol-security` and its dependencies |
| `TAROL_PG=… eng/aot-smoke.sh` | 11 apps, each 0 IL warnings, all checks pass natively (`Tarol.Security.AotSmoke` 10/10) |

## 15. Implementation: PR 10B (2026-11-15)

`Tarol.Changes.AspNetCore` (+ `Tarol.Changes.AspNetCore.Generators`), `Tarol.Security.Zitadel` and the sample, stacked on
PR 10A (#28). Package guides: `src/Changes/Tarol.Changes.AspNetCore/README.md`, `src/Security/Tarol.Security.Zitadel/README.md`;
user guide: [docs/changes/README.md](../changes/README.md) §8.

### 15.1 Public API

* **Tarol.Changes.AspNetCore**:
  * `EndpointAttribute(route) { Policy, Anonymous }`, `WebhookAttribute(sender, type) { Version }`, `IView<TAggregate, TSelf>`;
  * `TarolEndpointMetadata`, `RouteValue`;
  * `ChangeEndpointOptions` (`Json`, `SubjectClaim`, `ClientClaim`, `TenantClaim`, `Actor`, `Tenant`, `MaxBody`,
    `UseProblemDetailsService`);
  * `ChangeEndpoints` (`Edge`, `ReadBytes`, `Write`, `Problem`, `JsonPath`, `Load<T>`, `WriteView`; binder helpers
    hidden from IntelliSense);
  * `WebhookOptions`, `WebhookSender`, `WebhookDelivery`, `Webhooks` (`Read`, `KeyOf`, `Answer`);
  * `TarolBuilder.AddEndpoints(configure)`.
  * Generated per assembly: `GeneratedEndpoints.MapChanges(IEndpointRouteBuilder, string? names)`, and
    `GeneratedOpenApi.AddTarolEndpoints(OpenApiOptions)` when the app references `Microsoft.AspNetCore.OpenApi`.
* **Tarol.Security.Zitadel**: `ZitadelOptions` (`Authority`, `ProjectId`, `RequireHttpsMetadata`, `ServiceRole`),
  `ZitadelClaimsTransformation`, `ZitadelTenants` (`Of`, `Actors`), `TarolBuilder.AddZitadel(configure)`.
* **Tarol.Validations** (analyzer): the TVAL006 exemption of entry factories (C-13) also covers
  `Tarol.Changes.AspNetCore.WebhookAttribute`.

### 15.2 Deliberate differences from §7, §10 and the probe

* **The binder reports `[JsonPropertyName]` names**; value-rule errors (`Validate`) still carry C# member paths, converted
  by the naming policy (the Validations generator knows no JSON names). Stated in the skill.
* **`MapChanges` resolves `ChangeEndpoints` at mapping time**, so a missing `AddEndpoints`/`AddSecurity` fails at startup,
  not at the first request (C-11).
* **OpenAPI without a package dependency**: the transformers are generated into the application only when it references
  `Microsoft.AspNetCore.OpenApi`; route members are removed from the input's body schema there.
* **Webhook payloads are classes** (`Payload<T> where T : class`); records are the contract records.
* **The sample provisions Zitadel with a C# project** (`ZitadelSetup`), not the probe's Python script. Its API adds the
  HTTP entries to the worker's changes as partial declarations, so both share one domain.
* **`AddZitadel` comes after `AddEndpoints`** (it sets the actor rule on the options instance; it throws otherwise).

### 15.3 Found while building

1. **Shared sources across assemblies need the generated namespace**: the generated types live in a namespace named after
   the assembly, so the integration tests, the AOT smoke app and the package consumer that link the endpoint tests'
   domain or program add a project-level `<Using>` for their own namespace.
2. **Microsoft.OpenApi 3.x** types its collections with interfaces (`IOpenApiMediaType`, `IOpenApiHeader`,
   `IOpenApiParameter`); `Minimum`/`Maximum` are strings.
3. **A `WebApplication` keeps its endpoints in `IEndpointRouteBuilder.DataSources`**: the `EndpointDataSource` service is
   empty before the app runs (the skill test).
4. **Zitadel's first instance answers 503 for a few seconds after `/debug/ready`**; provisioning retries.

### 15.4 Tests **[verified]**

* `Tarol.Changes.AspNetCore.Tests` (37, TestHost): endpoints (22), webhooks (8), edge (6: hand-written problem details,
  actor/tenant hooks, a malformed tenant, the OpenAPI document, `JsonPath`, startup without security), the skill example
  verbatim.
* `Tarol.Changes.AspNetCore.Generators.Tests` (16): snapshots with and without OpenAPI; the generated code compiles
  without warnings together with the Primitives, Changes and Validations generators; nothing without entries;
  TWEB001–TWEB006 with their messages; incrementality (an unrelated file, an `Execute` body).
* `Tarol.Changes.AspNetCore.IntegrationTests` (3, PostgreSQL): keys with fingerprints, `If-Match` and the view,
  `traceparent` into the event (CI `integration` job).
* `Tarol.Security.Zitadel.Tests` (9): the transformation on a token shape as Zitadel issued it, idempotence, other
  projects, anonymous, the stable tenant, the actor rule, `AddZitadel` options and its preconditions, the skill example verbatim.
* `Tarol.Security.Zitadel.IntegrationTests` (2, Zitadel v4.20.3 in Testcontainers, R-17): roles, tenant, row rule, no-role
  403, service actor, foreign audience and tampered token 401 (CI `integration` job; the runner pulls from ghcr.io).
* Validations (+1): TVAL006 exempt in a `[Webhook]` factory of the HTTP entries, not in a foreign attribute.
* AOT smoke apps: `Tarol.Changes.AspNetCore.AotSmoke` (Kestrel, 12 checks over HTTP, in memory and on PostgreSQL) and
  `Tarol.Security.Zitadel.AotSmoke` (5 checks); package consumers for both.
* `samples/Sagas` with Zitadel: §4.5's run, JIT and native (README there).

### 15.5 Suppressions and analyzer configuration

None.

### 15.6 Skill evaluation checklists

`tarol-endpoints`: as §11.2. `tarol-zitadel`:

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| authenticate with Zitadel | `.AddEndpoints().AddZitadel(z => { z.Authority = …; z.ProjectId = …; })` | own JWT validation; parsing the role claim by hand |
| roles for the role map | project roles granted in Zitadel, `AddSecurity(roles => roles.Role("seller")…)` | roles of another project |
| a service account | machine user with the `service` role | expecting `Actor.Service` without the role |
| a local container | `RequireHttpsMetadata = false`, a fixed issuer port | a proxied random port (issuer mismatch) |

### 15.7 Verification (SDK 11.0.100, 2026-11-15)

| Command | Result |
|---|---|
| `dotnet format Tarol.slnx --verify-no-changes` | exit 0 |
| `dotnet build Tarol.slnx` | 0 warnings, 0 errors |
| `dotnet test --solution Tarol.slnx` (Docker) | 1049 total, 0 failed (981 after 10A + 68) |
| Release reruns | endpoint + Npgsql tests 20/20, Zitadel integration 3/3 |
| `dotnet pack Tarol.slnx -c Release` + `eng/verify-packages.sh` | OK: 13 packages; `Tarol.Changes.AspNetCore` holds `lib/` (+ XML docs), `analyzers/dotnet/cs/Tarol.Changes.AspNetCore.Generators.dll`, `README.md`, `LICENSE`, `skills/tarol-endpoints/SKILL.md`; `Tarol.Security.Zitadel` holds `skills/tarol-zitadel/SKILL.md`; both consumers pass and list the skills |
| `TAROL_PG=… eng/aot-smoke.sh` | 13 apps, each 0 IL warnings, all checks pass natively (the HTTP smoke app on PostgreSQL) |
| `samples/Sagas` AppHost with Zitadel | JIT and Native AOT: see the sample's README |

## 16. Fix: Zitadel roles and tenant come only from this project and the user's organisation (2026-11-18)

**Behaviour change, security.** `ZitadelClaimsTransformation` had three gaps:
* It also read the generic claim `urn:zitadel:iam:org:project:roles`, which carries the roles of the project the *client* belongs
  to. A client of another project that requests this project's audience passes the audience check, so its own project's roles
  (`admin`, …) counted as this project's roles. Only `urn:zitadel:iam:org:project:<project>:roles` is read now; the probe token
  (probes/rest/output.txt §11) carries only that claim.
* It kept every role name and ignored which organisation granted it (`{"role":{"<org>":"<domain>"}}`), while the tenant is the
  user's organisation. A user of organisation B with an `admin` grant in organisation A was `admin` in tenant B. When the token
  names the user's organisation, only roles granted in it are kept.
* A `tenant` claim already in the token (a Zitadel Action, a metadata mapping) won over the organisation. When the token names
  the organisation, it replaces any `tenant` claim. A token without the organisation scope is left as it was.

Tests: `ZitadelClaimsTests.The_generic_roles_claim_of_the_clients_own_project_is_not_read`,
`A_role_granted_in_another_organisation_is_not_a_role_in_the_users_tenant`,
`The_users_organisation_replaces_a_tenant_claim_in_the_token` (all three fail without the fix).

Follow-up (same day): `Tarol.Security.Zitadel.AotSmoke` granted its roles in organisation `"1"` while the user belonged to
`399724476671000579`, a shape Zitadel does not issue (the probe token and the Zitadel integration test key the roles by the user's
organisation). With the organisation check it failed two checks; its token now uses the user's organisation, as real tokens do.
`eng/aot-smoke.sh` caught it; the unit tests did not.

## 17. A grant with a condition (Tarol-Language N-5, 2026-12-04)

* **Why**: a row rule that only says "this role, when this holds of the aggregate" took a `ChangeHandler` class and a DI line
  (about 30 lines generated per condition by Tarol-Language); its review item N3 asked for the condition in the role map.
* **API** (`Tarol.Security`): `RoleGrants.May<TChange, TAggregate>(Func<TChange, TAggregate, ClaimsPrincipal, bool> condition,
  string code)`. **Behaviour**:
  * the role map's handler grants when one of the caller's roles has a holding condition for the change on the loaded (or new)
    aggregate;
  * a condition that does not hold grants nothing; it is not a `Deny`, so another role's grant (or a row rule's `Succeed`) still
    allows the change. When nothing granted and no rule denied, the refusal is `403` with the code of the first condition of the
    caller's roles that did not hold, else `Auth.Forbidden` as before;
  * `Read<T>` conditions grant unrestricted views of `T`, never a `Restricted` view and never a list (no aggregate: QR-6 stands);
  * VA-3's startup check counts a conditioned grant as a grant.
* **Generator** (`Tarol.Changes.AspNetCore`): a constant `code` of a `May<TChange, TAggregate>(…)` call anywhere in the assembly is
  added to the change's `x-tarol-errors` (for `Read<T>`: every view of `T`), like a row rule's `Deny` codes (BC-28). The aggregate's
  `IAggregateRoot<T>` comes from the Primitives generator, which the endpoint generator can't see, so the call is resolved from its
  single candidate.
* **Tests**: `ConditionedGrantTests` (7: holds, does not hold with its code, another role's grant wins, no role, `Read<T>` on views
  but not restricted views nor lists, VA-3, argument checks); without the handler's conditioned branch or the refusal code, 3 fail
  **[verified]**. `EdgeTests.A_conditioned_grant_answers_its_code_and_the_document_lists_it` over HTTP and
  `GeneratorTests.The_code_of_a_conditioned_grant_is_in_the_changes_metadata`; before the candidate fallback both failed to list
  the code **[verified]**.
* **Skill**: tarol-security rule 2a and two mistakes. Evaluation checklist: task "only the seller may close their auction, admins
  any" → `roles.Role("seller").May<CloseAuction, Auction>(…, "Auction.NotSeller")` and `roles.Role("admin").May<CloseAuction>()`,
  no handler class; mistakes to avoid: `Deny` for a condition that another role should bypass, a conditioned grant expected to
  filter a list, a code built at run time (not listed).

## 18. A grant on related aggregates (Tarol-Language N-16, 2026-12-04)

* **Why**: "a carer may record attendance for the children assigned to them" was a hand-written row rule plus a hand-written
  list scope reading the same assignments twice. Tarol-Language's `related` needs one relation that both sides use.
* **API**:
  * `Tarol.Security.IRelation`: `ValueTask<IReadOnlySet<Guid>> Related(ClaimsPrincipal, OperationContext, CancellationToken)`,
    a singleton service;
  * `RoleGrants.MayRelated<TChange, TAggregate, TRelation>(Func<TChange, TAggregate, Guid> key, string code)`;
  * `Tarol.Changes.AspNetCore.RelationScope<TQuery, TRelation>` (an `IListScope<TQuery>`: `ListScope.In(column, related ids)`,
    `ListScope.None` for none) and `services.AddRelationScope<TQuery, TRelation>(column)` (adds the relation as a singleton if it
    is not registered).
* **Behaviour**: like N-5's conditioned grant (§17): grants when `key(change, aggregate)` is among the caller's related ids;
  otherwise grants nothing and, if nothing else grants and no rule denies, the 403 has `code`; never overrides another grant;
  `Read<T>` relations grant unrestricted views, never a restricted view or a list; VA-3 counts it as a grant. The relation is
  asked only for a caller who has the role, and after the plain grants and conditions. When a condition and a relation both fail,
  the condition's code is the refusal's. The relation scope does not grant the list: the role map's `Read<T>` must.
* **Changed (internal)**: the refusal code of a failed condition or relation is recorded on the `ChangeRequirement` by the role
  map's handler (now asynchronous) and read by `ChangeAuthorization`, in place of evaluating N-5's conditions a second time.
  No public API or observable behaviour of N-5 changed (its tests pass unchanged).
* **Generator**: a constant `code` of `MayRelated<TChange, TAggregate, TRelation>(…)` is listed in `x-tarol-errors` like N-5's.
* **Not done**: the relation is resolved per check, not cached per request; a missing relation registration fails at the first
  check (`InvalidOperationException`, a 500), not at startup **[verified by reading]**. The relation's cancellation token is
  `None` (the authorization handler has none).
* **Tests**: `RelationGrantTests` (8: related, unrelated and related-to-nothing with the code, another grant wins, the condition's
  code first, no role, `Read<T>` views but not restricted views nor lists, VA-3, argument checks);
  `EdgeTests.A_relation_grants_the_change_and_scopes_the_list_and_the_document_lists_its_code` over HTTP;
  `GeneratorTests.The_code_of_a_relation_grant_is_in_the_changes_metadata`. Mutations **[verified]**: the handler never matching the
  key fails 2 security tests; the scope answering `All` fails the HTTP test; the generator not matching `MayRelated` fails the
  HTTP and the generator test.
* **Skill**: tarol-security rule 2b; tarol-list-endpoints names `AddRelationScope`. Evaluation checklist: task "carers record
  attendance and list only the children assigned to them" → one `IRelation`, `MayRelated<RecordAttendance, Child, Assigned>(…,
  "Child.NotAssigned")`, `May<Read<Child>>()` and `AddRelationScope<Children, Assigned>("id")`; mistakes to avoid: two hand-written
  copies of the assignment lookup, expecting the relation to grant the list, a scoped relation (the handlers are singletons).

## 19. Microsoft Entra ID as an identity provider: `Tarol.Security.EntraId` (2026-12-17)

* **Why**: Tarol Atlas, and Tarol apps in general, will use Entra ID (Azure AD) as their identity provider later. Until now
  `Tarol.Security.Zitadel` was the only provider package. The owner asked for the provider without configuring it for any
  test or deployment yet.
* **What Entra needed beyond the generic hooks** **[verified by reading]** (`Tarol.Changes.AspNetCore` reads `sub`, `tenant`
  and the actor rule; `Tarol.Security` reads `role`):
  * the **authority and issuer** with the directory: `<instance><tid>/v2.0`; for a multi-tenant registration the
    `organizations` discovery document names the issuer as a template (`…/{tenantid}/v2.0`), so JwtBearer's default issuer
    check refuses every token. New: a per-token `IssuerValidator`. It accepts only the v2.0 issuer of the token's own `tid`,
    and only directories that are `TenantId` or listed in `AllowedTenants`. `common`/`consumers` are refused (no directory).
  * **v1.0 tokens** (`https://sts.windows.net/<tid>/`) are refused; the registration sets `requestedAccessTokenVersion: 2`.
  * **roles**: app roles arrive as one `roles` claim per role (with `MapInboundClaims = false`), and are copied to `role`.
    Security groups (`groups`, object ids) map to roles only through `GroupRoles`. Overage (more than 200 groups) sends no
    `groups` claim, so app roles are the recommended way.
  * **tenant**: `tid` is a Guid, so `EntraIdTenants.Of(tid)` is the tid itself (no hash as for Zitadel's numeric ids). A
    client reads the same value from the ID token.
  * **actor**: users are `Actor.User(oid)` (owner's decision, 2026-12-17). Entra documents `sub` as pairwise per
    application, so a separately registered SPA and API, or the directory's other apps, see different ids for one person;
    `oid` is the same in all of them. `AddEntraId` also sets `ChangeEndpointOptions.SubjectClaim = "oid"` (unless changed) and
    the name claim; `sub` stays in the principal. Row rules and `[FromClaim]` read `oid`; the UI push needs
    `UiPushOptions.SubjectClaim = "oid"` (another package, set by the app). App-only tokens
    (client credentials: no `scp`, or `idtyp` = `app`) are `Actor.Service(azp)` (`appid` for v1-shaped claims).
  * **audience**: the API's client id (v2.0 tokens), plus optional `Audiences` such as `api://<client id>`.
* **Public API (new package)**: `EntraIdOptions` (`Instance`, `TenantId`, `Organizations`, `ClientId`, `Audiences`,
  `AllowedTenants`, `GroupRoles`, `RequireHttpsMetadata`, `HubPath`, `ClockSkew`), `EntraIdClaimsTransformation`,
  `EntraIdTenants` (`Of`, `Actors`, `Issuers`), `EntraIdTarolBuilderExtensions.AddEntraId`. No change to other packages.
  Not in the meta-package `Tarol` (like Zitadel).
* **Tests** **[verified]**:
  * `Tarol.Security.EntraId.Tests` (11): roles and mapped groups, tenant replaced and idempotent, anonymous untouched, actor
    rule (user, app-only, `idtyp`), issuer check (allowed, other directory, another directory's issuer, v1.0, the template
    itself, national cloud), options refused at registration, `AddEndpoints` first, JwtBearer settings, and the skill example
    verbatim.
  * `Tarol.Security.EntraId.IntegrationTests` (3) against **navikt/mock-oauth2-server 2.1.10** in Testcontainers. It issues
    Entra-shaped v2.0 tokens: the `organizations/v2.0` authority signs every directory's tokens with one key, and each token
    names its own directory's issuer and `tid`, as Entra does. Checked over HTTP:
    * create 201 with the actor `User(sub)` and the tenant from `tid`;
    * a bid by a role from a mapped group, 204;
    * another seller's close 403 `Auction.NotSeller`;
    * no role 403;
    * an app-only token is `Service(azp)`;
    * 401 for another directory, the issuer of another directory, a foreign audience, a v1.0 token and a tampered signature;
    * a single-directory app accepts its own directory's tokens and refuses others.
  * `Tarol.Security.EntraId.AotSmoke`: Native AOT, 0 IL warnings, 6 checks including the issuer validator.
* **Skill evaluation checklist** (`tarol-entra-id`):

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| sign in with one company directory | `AddEntraId(o => (o.TenantId, o.ClientId) = (tid, apiClientId))` after `AddEndpoints` | Microsoft.Identity.Web; hand-written JwtBearer; `TenantId = "common"` |
| accept two customer directories | `TenantId = EntraIdOptions.Organizations`, `AllowedTenants.Add(…)` | `ValidateIssuer = false` |
| a group grants a role | `GroupRoles["<group object id>"] = "seller"` (better: an app role) | expecting group names in the token |
| a nightly job calls the API | client credentials with scope `<client id>/.default` and an app role; the actor is `Service(azp)` | a user account for the job |
| a row rule "only the owner" | compare `oid` (`User.Identity.Name`) | comparing `sub`, pairwise per application |

* **Tarol-Svelte** (not changed here; a note for its session): `@clorat/tarol-oidc` has a Zitadel preset. An Entra preset
  would need:
  * the issuer `https://login.microsoftonline.com/<tenant>/v2.0` (or `organizations`);
  * the scopes `openid offline_access api://<client id>/<scope>`: the API scope is required, or the access token is for Graph;
  * claims mapping: `tenant` = the ID token's `tid` (lowercase Guid, the same as `EntraIdTenants.Of`), `roles` = the ID
    token's `roles` (present when the SPA and the API share the registration, or the roles are assigned to the SPA too;
    otherwise the UI must read them from the API).
  
  The default mapping (`tenant` claim) does not fit: Entra issues no `tenant` claim.
* **Suppressions**: none.
* **Not done**:
  * no Aspire or sample wiring, and Atlas is not configured (the owner asked for it to be ready, not configured);
  * no `common`/personal-account support;
  * no Graph lookup for group overage;
  * v1.0 tokens are refused rather than mapped.
* **Verification (2026-12-17)** **[verified]**:
  * `dotnet build Tarol.slnx`: 0 warnings. `dotnet format Tarol.slnx --verify-no-changes`: clean.
  * `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration"`: 2,341 passed.
  * `Tarol.Security.EntraId.IntegrationTests`: 3/3.
  * `dotnet pack` and `eng/verify-packages.sh`: OK. The package carries `skills/tarol-entra-id/SKILL.md`, and the consumer
    lists it.
  * The Native AOT smoke app: 0 IL warnings, 6/6 checks.
  * Not run: the other integration suites and the other AOT smoke apps (no other package changed).

## 20. Problem details of an application's own endpoints in the document (2026-12-24)

* **Why** (Tarol Workbook WS-5): `GET /openapi/v1.json` answered 500 (`NotSupportedException`: no `JsonTypeInfo` for
  `Microsoft.AspNetCore.Mvc.ProblemDetails`) in a host with `JsonSerializerIsReflectionEnabledByDefault` off, as soon as one
  hand-written endpoint declared `ProducesProblem`. ASP.NET Core adds its own context for the type only with
  `AddProblemDetails()`; the generated entries don't need it (their problems are the `TarolProblem` component).
* **Behaviour**: `AddEndpoints()` appends an internal source-generated context with `ProblemDetails` and
  `HttpValidationProblemDetails` to the end of `JsonOptions.SerializerOptions.TypeInfoResolverChain`, so an application that
  lists the types in its own context keeps its own metadata. No public API change; a host's own registration can be removed.
* **Test** **[verified]**: `OpenApiProblemTests` maps such an endpoint without a reflection-based resolver and reads both
  schemas from the document; it failed with the exception above before the change.
* **Suppressions**: none.

## 21. Operations (2026-12-24)

* **Why** (Tarol-Language D-75, N-47; Tarol Workbook's four hand-written endpoints): an entry that calls another system, makes
  a document or tries something out was a hand-written `MapPost`: outside the role map, the binder, the problem details and the
  typed client.
* **Public API**, `Tarol.Changes.AspNetCore`:
  * `IOperation<TInput, TResult>` and `IOperation<TInput>` (`Run(input, ChangeContext, CancellationToken)`), with `[Endpoint]` on
    the implementing class; `FileAnswer(Content, Name)` with `ContentType` and `Inline`;
  * `EndpointAttribute.Raises` (codes that are not constants in the class) and `Produces` (a file's content type); on another
    entry they are TWEB002;
  * `TarolEndpointMetadata.Produces`, `QueryParameter.Required` and `Aggregate`; the kind `operation`;
  * for generated code, hidden: `ChangeEndpoints.Operation`, `Answer`, `AnswerFile`, `RequireServices` and `OperationRequest`.
* **Public API**, `Tarol.Changes`: `IChangeAuthorization.CheckOperation`, a default member that refuses (fail closed);
  `Tarol.Security.ChangeAuthorization` asks the role map. Row rules and conditioned grants don't run: there is no aggregate.
* **Behaviour**:
  * Order: edge (tenant, principal) → binding (400) → rules (400) → grant (401/403) → `[Read]` aggregates with the caller's read
    grant (404/403) → `Run`. An `ILogger` warning 1007 and the denial counter and access observer report a refusal, with an empty
    aggregate name.
  * The context is `ChangeContext`, not a type of its own as D-75 sketched: it already carries the operation context, the time
    and the read aggregates.
  * No idempotency and no `If-Match`: the document names neither header. A `GET` answers an `ETag` by content and 304.
  * A code the entry does not declare is answered and logged (event 1006), never swallowed.
  * A required constructor service that is not registered stops the host in `MapChanges`; a nullable or defaulted one may miss.
  * `TarolHeaders.Exposed` lists `Content-Disposition`, so a browser client on another origin can read a made file's name.
  * TPRM035 asks for the input (unless `GET`) and the answer in the JSON context; not for `FileAnswer`.
* **Diagnostics**: no new id. TWEB002 (not an operation's shape), TWEB003 (a member a query string cannot hold).
* **Suppressions**: none.
* **Skill evaluation checklist** (`tarol-operation-endpoints`):

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| ask an AI service for a draft | `IOperation<Draft, DraftResult>`, the service in the constructor, `Error.Unavailable` | `MapPost`; throwing; a change that stores nothing |
| the PDF of a stored order | `GET`, `[Read] Id<Order>`, `FileAnswer`, `Produces = "application/pdf"` | loading by hand without the read grant; `IFileView` (stored files) |
| a flag in the URL | a defaulted `bool` member on `GET` | `HttpContext.Request.Query` |
| the service is optional on some hosts | a nullable constructor parameter | `IServiceProvider` in the constructor |
| store the result too | a change through `ChangePipeline` with `context.Operation` | `IAggregateStore.Save` in the operation |

* **Verification**: see the pull request.

## 22. The grant before the input (review findings PROC-9, REST-1, WB-10; 2026-12-24)

Workbook WS-26: a worker who sent a broken body to the admin's preview got 400 with the field errors, a valid one 403. The
input's rules are in the OpenAPI document too, so no data leaked, but the answer depended on the body for a caller who may
never run the entry, and the body (up to `MaxBody`) was parsed for them.

* **Behaviour change, operations**: `ChangeEndpoints.Operation` asks `CheckOperation` before `IValidatable.Validate`. The order
  of §21 becomes: edge → binding (400) → grant (401/403) → rules (400) → `[Read]` → `Run`.
* **Behaviour change, changes and operations**: the generated delegate first calls `ChangeEndpoints.Enter(http, typeof(TInput))`.
  It asks `IChangeAuthorization.MayBeGrantedTo(intent, principal)`; on `false` the answer is 403 `Auth.Forbidden` (401
  `Auth.Required` for an anonymous caller on an `Anonymous` entry) and neither the route values nor the body are read. So for a
  caller whom nothing could grant the entry to, what was 400 (`Format`, `Json`, `Required`, the rules), 404 (missing, another
  tenant), 415/413 from the body or 422 (`[Read]`) is now 403. The answer no longer depends on the id, so it says nothing about
  which aggregates exist. The 10A order of §2 is unchanged for everyone else: `Validate → … → load → permission`.
* **What "could grant" means** (`ChangeAuthorization.MayBeGrantedTo`): a plain, conditioned (N-5) or relation (N-16) grant of
  one of the caller's roles (or `Authenticated()`) names the input type, or a `ChangeHandler<TChange, TAggregate>` covers it (a
  row rule may succeed for anyone; like VA-3 the check cannot see inside it). Those are decided on the loaded aggregate, after
  the input is read: a seller whose row rule denies still gets 400 for a broken body. It answers `null` (cannot tell, nothing
  refused early) when built without the role map or when the application registered a handler of its own that may see the
  change requirement: an `AuthorizationHandler<ChangeRequirement>` (or of a type it is assignable to) that is not a
  `ChangeHandler`, or a class that implements `IAuthorizationHandler` itself (it sees every requirement). Such an application
  keeps the old order for changes; derive the rule from `ChangeHandler` to get the early check. An
  `AuthorizationHandler<TOther>` does not matter. A `ChangeHandler<TChange, …>` covers every input that is a `TChange` (a base
  type, an interface), as it does when it runs.
* **Idempotent replay**: the pipeline's "key seen" step precedes its permission step, so a caller who ran a change and then
  lost the role got the stored answer for a retry with the same key; that retry is now 403.
* **Not changed**: capability links (no principal: the token is the grant), webhooks, reads and lists (no input; already checked
  first). The endpoint policy still runs before all of it, so an anonymous caller of an ordinary entry gets 401 as before.
  The edge's own refusals (tenant claim, a malformed header) can precede the 403.
* **Public API**, `Tarol.Changes`: `IChangeAuthorization.MayBeGrantedTo(Type, ClaimsPrincipal)` (default `null`) and
  `CheckEntry(Type, ChangeContext, ClaimsPrincipal, CancellationToken)` (default: refuses when `MayBeGrantedTo` is `false`);
  `Tarol.Security.ChangeAuthorization` implements both. `Tarol.Changes.AspNetCore`: `ChangeEndpoints.Enter`, hidden, for
  generated code. An application compiled against the old runtime keeps working without the early check until it is rebuilt.
* **Reporting**: an early refusal is log event 1008 (warning), counted on `tarol.authorization.denied` (`change` = the input
  type's name) and reported to the access observers with an empty aggregate name and no id, like an operation's.
* **Cost**: for a caller who may be granted the entry, one lookup per role of the map that names the input type and one pass
  over the registered handlers **[verified by reading]**; not measured against §2's numbers **[unverified]**.
* **Not done**: WS-27 (an absent optional body member is `Required`) is a separate change (done: §34).
* **Suppressions**: none.
* **Tests** **[verified]**: `GrantFirstTests` (5, over HTTP: operation and change refused before binding, the granted caller's
  400 kept, conditioned / relation / row-rule grants read the input first, an authorization that cannot tell, the endpoint
  policy's 401), `EntryGrantTests` (7: per-caller grants, a rule over a base type, the `null` cases, a handler of another requirement,
  the refusal and its access record). With `MayBeGrantedTo` answering `null` and the rules run before `CheckOperation`, 7 of
  the first 9 fail; with the rule matched by type equality and a direct `IAuthorizationHandler` ignored, 2 more fail. Five generator snapshots gain
  the `web.Enter` line.
* **Skills**: `tarol-operation-endpoints` rule 3 and `tarol-security`'s mistakes table say that the 403 comes first.
  Evaluation, added to both checklists: task "a caller without the role sends a broken body"; expected: 403 `Auth.Forbidden`,
  nothing to write; mistake to avoid: a test that expects 400 or 404 for a caller without the grant.

## 23. A limit for field errors, and the token before the body (2026-12-24)

Security review findings http-02 and files-ops-01 (CWE-407). `ChangeEndpoints.Nested` searched all errors so far before it added
one, and nothing limited their number: a body of N empty records with M required members cost O((N·M)²). Measured by the review
(a debug build): 48 KB took 30 s of CPU and answered 5.4 MB, 65 KB took 53 s and answered 7.4 MB. `[Count]` on the list did not help
(the rules run after the binder), and a capability link bound the body before it checked the token, so there the caller was
anonymous.

* **Public API**: `ChangeEndpoints.MaxErrors` = 100.
* **Behaviour change, binding**: the search for missing nested members and the generated binder stop at 100 errors; the errors of
  the members not reached are missing in the answer (the client sees them after it fixed the first hundred). `Nested` visits
  every path once, so the search for an earlier error at the same path is gone, not replaced.
* **Behaviour change, multipart** (`ChangeEndpoints.Receive`): no part is read after 100 errors. A later part that would have
  been 413 or 415 is not reached: 400.
* **Behaviour change, every problem**: `ChangeEndpoints.Problem` writes the first 100 field errors of an `Invalid`, also of one the
  value rules or the domain made. The rules' work grows with the input, not with its square; only the answer was too large.
* **Behaviour change, capability links**: body read → `CapabilityEdge` (the token, then the headers) → binding. What was 400 for a
  broken body is the check's refusal (404, 410) when the token does not open, and a malformed `If-Match` or `Tarol-Confirm` is
  reported before the body's errors. The body is still read first (at most `MaxBody`; 413 and 415 come before the check): it is
  part of the `Idempotency-Key` fingerprint. `ICapabilityCheck.Check` now also runs for a request whose input is then refused, so a
  check that used the token up itself would lose it to a broken body. Its contract was "find what the token opens"; its
  documentation and the skill now say so.
* **Rebuild needed**: the capability order and the limit for one mistyped member sent again and again are in the generated code. The
  rest works for an application compiled against the old runtime.
* **Suppressions**: none.
* **Tests** **[verified]**: `ModuleTests` (3: a list of 1,000 empty records, the names converted while searching as a count of the
  work, a repeated mistyped member), `EdgeTests.A_problem_lists_at_most_a_hundred_field_errors` (both writers),
  `CapabilityTests.The_token_is_checked_before_the_body_is_bound`, `FileEndpointTests.Many_unknown_parts_…`. All fail on the code
  before. The generator snapshots with a binder gain the limit's two lines.
* **Skills**: `tarol-endpoints` rules 1 and 3, `tarol-file-endpoints`' table. Evaluation: one row
  added to the checklist of §11.2.

## 24. One row by id is judged by the row rules (2026-12-24)

`IRowQuery<TRow>` (TN-54) answered one projection row by its id after asking the role map only (`CheckList`). A caller with
`Read<T>` therefore read every row of the tenant by its id, although a `ChangeHandler<Read<T>, T>` or a `ViewHandler<TQuery, T>`
denied it: both were registered, neither ran, and nothing said so. The documentation of `ViewHandler` promised the opposite, for
lists too.

* **Behaviour change, a row an aggregate backs** (every projection that is not `Sql`; for a `PerEntity` row it is the aggregate that
  holds the entity, `Versioned<TRow>.Stream`): after the role map's grant, the
  wait for `Tarol-Read-After` and the read of the row, the endpoint loads the aggregate and asks `IChangeAuthorization.Check` with
  the query's `ReadScope`, as a view does. A denial is 403 with the rule's code. It comes before the `ETag` is compared, so a caller
  who is refused never gets a 304. A row whose aggregate cannot be loaded is 404 `X.NotFound` (it was 200).
* **The role map is still required.** A rule, a condition (N-5) or a relation (N-16) that grants a view does not grant the row query:
  403 `Auth.Forbidden` as before. So the change only narrows, also for a `Restricted` row query, which needs `MayRead`.
* **New, a scope on a row query**: `RequiresScope = true` is accepted (it was TWEB002), and a registered `IListScope<TQuery>` applies with or
  without it. The scope is evaluated on the row that was read (`ListQueryPlan.Matches`), not with a second query, so the row that is
  judged is the row that is answered, on both stores. A row outside the scope is 404, the same answer as a missing row. It works on
  every row query, before the rules; for a row of an SQL projection it is the only restriction, because no aggregate backs it.
* **Behaviour change, startup**: `MapChanges` throws `InvalidOperationException` in every environment when a registered rule can never run:
  * a `ViewHandler<TQuery, T>` for a list, or for a row query of an SQL projection, whatever `T` is;
  * a `ViewHandler<TView, T>` for a view, file view or row query that reads another aggregate than `T`: a rule sees only the aggregate it
    names. For a view it was silent since TN-43;
  * a `ChangeHandler<Read<T>, T>` (or of a base type of `Read<T>`) and a row query of an SQL projection of `T` without an
    `IListScope<TQuery>`. A scope that answers `ListScope.All` says that the rule does not concern those rows.

  A `Read<T>` rule next to an unscoped **list** is not refused: that rows of a list need an `IListScope` is documented (§3, queries.md §19).
* **Not seen by the startup check**: a handler of the application's own (`AuthorizationHandler<ChangeRequirement, T>`). It runs on a row of an
  aggregate; on a list or a row of an SQL projection it does not, silently as before. Derive the rule from `ChangeHandler`. Nor is a
  `ViewHandler` whose `TView` no `[Endpoint]` of the assembly maps (a row record in place of its query, for instance): the check goes
  through the entries.
* **Limit, a lagging row**: the rule judges the aggregate as it is now, and the row is as old as the projection's lag. When one change
  both opens an aggregate to a caller and removes something from it, the caller can read the row from before the change until the
  projection has caught up. Do not rely on a rule over the current state to hide what the row used to hold.
* **Known gap of the VA-3 check**: a row query or list that only a row rule covers (no grant in the role map) passes the startup check
  "nobody may call it", which cannot tell it from a view, and answers 403 on every call. Closed, not open.
* **Access observers** (TN-59): a granted `Sensitive` row read is now reported once, as `Read<T>` with the row's id (was `List<T>` without an
  id; the id of a `PerEntity` row is its aggregate's), and only when a row is answered (or 304). A row of an SQL projection is reported
  as before.
* **OpenAPI document**: a row query lists the `Read<T>` rules' codes in `x-tarol-errors`, and a scoped one carries `x-tarol-scoped` with a
  sentence about the 404.
* **Public API.** `Tarol.Changes`: `IChangeAuthorization.ReadRules(Type? intent, Type? view)` (default: none), implemented by
  `Tarol.Security.ChangeAuthorization`. `Tarol.Changes.AspNetCore`, hidden, for generated code: `ChangeEndpoints.RequireViewRules`,
  `RequireListRules`, `RequireRowRules<TQuery, TRow>` and `Row<TQuery, TAggregate, TRow>`. **Removed**: `ChangeEndpoints.Row<TRow>`, the unchecked one. An assembly with
  row queries that was compiled against the old runtime gets a `MissingMethodException` (500) on them until it is rebuilt: closed, not
  open. Its lists work, without the startup check.
* **Cost**: one aggregate load per answered row, the load a view makes, always: the endpoint cannot know that no handler
  would refuse. A missing row, a row outside the scope and a row of an SQL projection load nothing. Over HTTP on PostgreSQL 17 in local
  Docker (500 requests one after the other, minimum of 6 rounds, a shared 4-core machine): 1.8 ms for the row of an aggregate,
  1.2 ms for a row without the load, 0.8 ms for a view **[verified]**, so about 0.6 ms. A client that reads the row only to save the
  load can read the view.
* **Suppressions**: none.
* **Tests** **[verified]**: `RowRuleEndpointTests` (13 over HTTP; with the old code 10 of the first 11 fail, the one that passes states that a rule
  does not grant the row; the two on a row per entity and on a rule of another aggregate failed on the first version of this change), `NpgsqlRowRuleTests` (PostgreSQL store and read models; fails without the check), `GrantCoverageTests` (+1), the `lists`
  generator snapshot with a row query, and one check in the Native AOT smoke app (0 IL warnings).
* **Skills**: `tarol-list-endpoints` and `tarol-security` say which rules run where. Evaluation, added to both checklists:

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| only the owner reads the projection row of a document by id | the document's `ChangeHandler<Read<Document>, Document>` (already there for the view), or a `ViewHandler<DocumentRowById, Document>` | an ownership check in the client; a second endpoint |
| only the bidder reads the row of a bid (`PerEntity`) | `IListScope<BidRowById>` with `RequiresScope = true`; or a `ViewHandler<BidRowById, Auction>` when the auction decides | `ViewHandler<BidRowById, Bid>`: the entity is no aggregate (does not compile) |
| who reads one row of an SQL projection | `IListScope<TRowQuery>` with `RequiresScope = true` | a `ViewHandler` (stops the start) |
| a row rule for a list | `IListScope<TQuery>` | a `ViewHandler` for the list (stops the start) |

## 25. A `Read<T>` rule does not grant a restricted view (2026-12-25)

A `ChangeHandler<Read<T>, T>` that calls `Succeed` ("the owner reads their own") also opened every `Restricted` view of the
aggregate, without `MayRead`. The documentation said that such a rule narrows and never widens.

* **Behaviour change** (`Tarol.Security`): on a restricted view, only the refusal of a `ChangeHandler<Read<T>, T>` counts. A
  `ViewHandler<TView, T>` names the view and may grant it. `IChangeAuthorization.MayBeGranted` says the same, so the early 403 and the
  Development startup check no longer count such a rule as a grant of a restricted view.
* **Upgrade**: where the owner is meant to read a restricted view, add a `ViewHandler<TView, T>` that succeeds, or `MayRead<T, TView>()`.
* **Not covered**: a handler of the application's own (`AuthorizationHandler<ChangeRequirement, T>`) decides for itself, as in
  ASP.NET Core. It sees `requirement.View.Restricted`.
* **Public API, suppressions**: none.
* **Tests** **[verified]**: `ViewAccessTests` (+3; the two about the `Read<T>` rule fail without the change).

## 26. A signed-in caller without a tenant or a subject is refused (2026-12-25)

**Tenant.** A token without the `tenant` claim ran as a caller of no tenant: it created and read the data without one, and every check that
compares tenants had nothing to compare. With Zitadel the *client* decides that, by leaving out the scope
`urn:zitadel:iam:user:resourceowner`; the same token then carried the project roles of every organisation.

* **New API**: `ChangeEndpointOptions.RequireTenant` (default `true`), `ChangeEndpoints.TenantCode`, `ChangeEndpoints.SubjectCode`;
  `ZitadelOptions.RequireOrganisation` (default `true`), a constructor of `ZitadelClaimsTransformation` with a logger;
  `UiPushOptions.RequireTenant` (default `true`, [messaging.md](messaging.md) §40).
* **Behaviour change**: an authenticated caller without the tenant claim gets 403 `Auth.Tenant` on every generated entry, list, search,
  findings, audit, `/me` and `/users`, and warning 1009 names the claim and the option. 403, not 401: signing in again brings the
  same token. A tenant claim that is not a tenant stays 401. The empty id (`00000000-0000-0000-0000-000000000000`, in the claim or
  from `ChangeEndpointOptions.Tenant`) is no tenant, as a missing claim: the stores keep the data without a tenant under it. Anonymous callers, webhooks, capability links and signed file links are not
  concerned.
* **Behaviour change, Zitadel**: a token that does not name the user's organisation gets no project role and loses any `tenant`
  claim; warning 1010 names the scope. The hub and the application's own endpoints see the same principal.
* **OpenAPI document**: `/me` and `/users` list the 403 and `Auth.Subject`. `x-tarol-errors` of the generated entries does not list the two codes.
* **Entra ID**: no change, its issuer check already requires the directory (`tid`).
* **Upgrade**: an application **without tenants** says so: `.AddEndpoints(o => o.RequireTenant = false)`, with Zitadel also
  `RequireOrganisation = false`. An application with tenants makes sure that every client requests the scope or gets the claim.

**Subject.** ASP.NET Core's `AddJwtBearer()` renames `sub` to `ClaimTypes.NameIdentifier` by default. The edge looked for `sub` only, so with the
setup of our own skill every user was recorded as `Actor.Anonymous`, and one user's `Idempotency-Key` replayed another's answer.

* **Behaviour change**: with the default `SubjectClaim` the edge reads `ClaimTypes.NameIdentifier` too (actor, `/me`, search audience). An
  authenticated caller with neither a subject nor a client id gets 403 `Auth.Subject` instead of the shared `Anonymous`. An application
  with its own `ChangeEndpointOptions.Actor` is not concerned: its rule decides.
* **Behaviour change**: with a `SubjectClaim` of the application's own (`email`), a token that lacks it but has a `sub` (or
  `NameIdentifier`) other than its client id gets 403 `Auth.Subject`. Before, every such user of one client was the same
  `Actor.Service(client_id)`. JwtBearer renames `email` too, so such an application needs `MapInboundClaims = false`. An identity provider
  whose services have a `sub` of their own needs `ChangeEndpointOptions.Actor` with it.
* **Upgrade, stored owners**: an application that ran with a plain `AddJwtBearer()` stored `Actor.Id` = `anonymous` as the owner of what
  its users created. The actor is the real subject now, so an ownership rule that compares the two refuses every user on those objects.
  Assign each of those objects to its user with a change of your own. Nothing in the events says who the user was: take it from the
  application's other data. Users recorded as the service of their client are the same case.
* **Old data**: events recorded as anonymous stay so. A key sent before the upgrade and repeated after it runs again, because the
  actor is part of the key's scope.
* The skill and the READMEs set `MapInboundClaims = false`, so the other claims arrive as issued as well.

* **Suppressions**: none.
* **Tests** **[verified]**: `CallerTests` (a tenantless caller on every kind of entry, real HS256 tokens with both claim mappings, no
  subject, a missing `SubjectClaim` of the application's own, the empty id as the tenant, a rule of the application's own,
  `RequireTenant = false`), `ZitadelClaimsTests` (+2), and `ZitadelOidcTests` against a real Zitadel with the scope left out.

## 27. Webhook secrets are checked at the start (2026-12-25)

An empty secret (an unset variable, an unused rotation slot) was a valid HMAC key: anyone could sign a delivery.

* **New API**: `WebhookSender.MinSecretLength` (UTF-8 bytes, default `WebhookSender.DefaultMinSecretLength` = 32).
* **Behaviour change**: the host does not start (`OptionsValidationException`) when a secret of any sender, in any slot, is empty or
  shorter than the minimum. The message names the setting, never the secret. `MinSecretLength` lowers the minimum for one
  sender whose provider dictates a shorter secret; an empty secret is always refused. The options are checked again when the
  configuration is reloaded: with a broken one, deliveries answer 500 and the sender retries them.
* **Behaviour change**: an entry for one tenant (`payments/<tenant>`) must set `Tenant`, and the one its key names. Without it the
  delivery ran in no tenant.
* **Behaviour change**: `Tenant` = the empty id stops the start as well, on every entry: it is where the data without a tenant is kept.
  Leave `Tenant` unset on a sender without a tenant.
* **Upgrade**: remove empty slots; use random secrets of at least 32 bytes, or set `MinSecretLength` of that sender. A sender with no secrets
  at all still answers 404.
* **Suppressions**: none.
* **Tests** **[verified]**: `WebhookTests` (+4 methods: empty, blank and short in the second slot; the lowered minimum; the tenant; the empty id as the tenant).

## 28. A capability link opens one aggregate (2026-12-25)

The token of a link was checked, and then the change ran on the id in the request. The check never learned that id, so the holder of
one valid link could change every object of that type in the tenant.

* **Breaking change** (`Tarol.Changes.AspNetCore`): `ICapabilityCheck.Check` returns `Result<CapabilityGrant>` instead of `Result<Actor>`. An
  existing check no longer compiles, on purpose: only its author knows what a token was made for.
* **New API**: `CapabilityGrant.For(actor, id)` with the id stored with the token, and `CapabilityGrant.ForAny(actor)` for an entry that
  creates an aggregate, or whose change finds or compares its aggregate by the token itself. `Tarol.Changes`: `ChangeOptions.OnlyTarget`.
* **Behaviour**: the pipeline compares the aggregate that was really loaded (also by the change's own `Load`) or created, before
  permission, version and `Execute`. Another one is 404 `X.NotFound`, the same answer as for an unknown id, and warning 7007.
* **Why not in the check**: it runs before the body is bound (§23), and the id is usually in the body.
* **Applications without tenants**: the `{tenant}` of a link is then the empty id, as before.
* **Not compared**: `[Read]` members. A change that reads another aggregate named in the body checks the relation itself.
* **Upgrade**: return `CapabilityGrant.For(actor, id)`. Generated code did not change, but an assembly with a check compiled against the
  old interface does not load (`TypeLoadException`): rebuild it.
* **Suppressions**: none.
* **Tests** **[verified]**: `CapabilityTests.A_link_opens_only_the_auction_its_token_was_made_for` (fails without the comparison),
  `In_an_application_without_tenants_the_routes_tenant_is_the_empty_id`,
  `PipelineTests.A_run_for_one_target_changes_no_other_aggregate_whoever_finds_it`, the AOT smoke app.

Evaluation for the skills `tarol-endpoints`, `tarol-security`, `tarol-zitadel` and `tarol-messaging-signalr`, sections 25 to 28:

| Task | Expected API | Mistakes to avoid |
|---|---|---|
| the owner reads a restricted view of their own object | `ViewHandler<TView, T>` that succeeds | `ChangeHandler<Read<T>, T>`: its grant does not count there |
| an application without tenants | `RequireTenant = false`, with Zitadel also `RequireOrganisation = false` | inventing a tenant claim |
| plain JwtBearer | `AddJwtBearer(o => o.MapInboundClaims = false)` | reading `ClaimTypes.NameIdentifier` in every rule |
| accept an invitation by link | `CapabilityGrant.For(actor, invitation.Id)` | `ForAny`, or `For` with an id of the request |
| a provider with a 16-byte secret | `MinSecretLength = 16` on that sender | padding the secret |

## 29. No 304 for an answer that held erased values (2026-12-25)

An erasure changes what an aggregate and its rows say without a new version, and the `ETag` of a view, a row and a list came from
versions. A browser or client that had cached the answer asked with `If-None-Match`, got 304 and went on showing the erased name. A file
answered 304 without looking whether its content still existed.

* **View**: the `ETag` stays `"<version>"`. An aggregate that was loaded with an erased key is never answered with 304, but with 200 and the
  view as it is now. The stores say so (`Tarol.Persistence.ErasedValues`), also after `RebuildStates` rewrote the stored state.
* **List**: the `ETag` is a hash of the answer's JSON instead of the rows' ids and versions. `Page<T>.ETag` is unchanged; the endpoint no
  longer uses it. A retention removes rows, so the hash changes too.
* **Row by id**: never 304 when the aggregate has `[PersonalData]` (a row may hold a value the aggregate does not) and for an SQL
  projection, whose rows your own participant cleans. As before, never with copies or rollups.
* **File and file link**: the file is opened first: a deleted or erased one is 404 `File.NotFound`, not 304.
* Contextual views, search, findings and operations already hash their answer.
* **Behaviour changes**: the above, and the value of every list `ETag`: each client fetches a list once more after the upgrade. No change
  to clients or generated code.
* **Public API**: `+ ErasedValues` (`Mark`, `In`), for authors of a store. A store of your own that does not call `Mark` keeps the old
  answers for views.
* **Cost**: a list that answers 304 now serializes its page; a file that answers 304 is read from the blob store.
* **Limits**: a file link tells the browser not to ask until the link expires; until then it shows the file it has.
  In a rolling deploy the old processes still answer 304 until they stop.
* **Suppressions**: none.
* **Tests** **[verified]**: `ErasedAnswerTests` (view, row and list, in memory and on PostgreSQL 17),
  `FileLinkTests.A_deleted_or_erased_file_Should_be_404_and_not_304`; both failed before.
  `MissedErasureTests.A_rebuilt_state_still_says_that_values_were_erased`.

## 30. TWEB009: an operation's input with rules must be `IValidatable` (2026-12-25)

* **Finding** (CWE-20): the endpoint validates an operation's input only when it is `IValidatable`. `record OpIn(Zip Zip)` without it reached `Run`
  with any text as `Zip`, from the body and from the query string, and nothing said so; for a change TCHG005 does.
* **Change** (generator, no runtime change): **TWEB009** (warning, as TCHG005) for an input that is not `IValidatable` and has a member with a rule
  attribute, or one that holds a value object or an `IValidatable` record at any depth (`Option<T>`, `T?`, lists, plain records), or a custom rule of its
  own. The XML docs of `IOperation.Run` promised a valid input in every case; they now name the condition.
* **Upgrade**: declare the input `partial record … : IValidatable`. A request with a wrong value is then 400 instead of reaching the operation.
  Tarol-Language generates its inputs that way already.
* **Suppressions**: none.
* **Tests**: `GeneratorTests.TWEB009_an_operations_input_with_rules_is_IValidatable` (8 shapes; fail without the check **[verified]**),
  `TWEB009_is_silent_when_nothing_is_missed`.
* **Skill**: `tarol-operation-endpoints` rule 2. Evaluation:

| Task | Expected | Mistakes to avoid |
|---|---|---|
| an operation that takes a postcode | `sealed partial record QuoteFor(Zip Zip) : IValidatable` | a plain `record`; a check of `input.Zip` in `Run` |

## 31. The caller's application is recorded: `ChangeEndpointOptions.Client` (2026-12-25)

* **Behaviour**: the edge sets `OperationContext.Client` ([kernel.md §16](kernel.md)) for an authenticated caller from `ClientClaim` (`client_id`),
  else `azp` (OpenID Connect, Entra ID v2.0), else `appid` (Entra ID v1.0); a blank value is none. It reads the token only, no header.
  Actor, tenant, access, idempotency scope and answers are unchanged.
* **Public API**: `ChangeEndpointOptions.Client` (`Func<ClaimsPrincipal, string?>?`) replaces the rule.
* **Limit**: applications that share one registration at the identity provider have one client id. Give each its own.
* **Suppressions**: none.
* **Tests** **[verified]**: `CallerTests.The_application_the_token_names_is_recorded_with_the_change` (5 tokens),
  `The_applications_own_client_rule_decides_and_no_header_does`.
* **Skill**: `tarol-endpoints` rule 4. Evaluation:

| Task | Expected | Mistakes to avoid |
|---|---|---|
| record which app a change came from | nothing to do, or `ChangeEndpointOptions.Client` | a request header, a member on every event |

## 32. A fresh sign-in before a change: `FreshSignIn` (TM-3, 2026-12-26)

Asked for by the owner for Tarol Workbook (releasing a checklist version: "a reauthentication with best case 2 factor"). Before, an
application had to read the claims itself, and nothing told the client to sign in again.

* **Public API**: `ChangeRoles.FreshSignIn<TChange>(maxAge, secondFactor)` and `FreshSignIn<TChange>(maxAge, params factors)` (the factors one
  change accepts; owner, 2026-12-26: "per command what is fine"), `ChangeRoles.SignIn` (`SignInRules`: `SecondFactors`, `AcrValues`)
  in `Tarol.Security`; `SignInAgain` (`Refuse`, `TryChallenge`, the two codes) in `Tarol.Changes`.
* **Behaviour**: nothing changes without a `FreshSignIn`. With one, changes and operations are refused after the grant: 401 with the
  challenge of RFC 9470, or 403 `Auth.NoSignInTime`. The denial is logged (1009), counted and reported to the access observers.
* **Differs from the proposal of TM-3** (`RequireSecondFactor` on an authorization policy): the rule stands in the role map, because a
  policy runs before the grant, belongs to an endpoint instead of the change (MCP tools and hand-written entries call the pipeline), and
  can't be generated beside the roles. And the default second factors are `mfa` and `otp` (owner, 2026-12-26: "otp is fine"), not `hwk, swk, user`.
  Limit: a provider that lets people sign in with a one-time password alone also says `otp`; remove it there (`SecondFactors.Remove("otp")`).
* **Not covered**: reads; a proof bound to the one change (within `maxAge` the sign-in holds for others too); Entra ID's authentication
  contexts (`acrs`), which Conditional Access can ask for per action.
* **Providers**: Entra ID documents `auth_time` and `amr` as optional claims of the access token **[verified by reading Microsoft's
  documentation]**, not tried against a directory **[unverified]**. Whether Zitadel puts them into its JWT access token is **[unverified]**.
* **Suppressions**: none.
* **Tests** **[verified]**: `FreshSignInTests`, `FreshSignInEndpointTests`.
* **Skill**: `tarol-security` rule 9. Evaluation:

| Task | Expected | Mistakes to avoid |
|---|---|---|
| a payout needs a sign-in of the last five minutes with MFA | `FreshSignIn<Payout>(TimeSpan.FromMinutes(5), secondFactor: true)` beside `May<Payout>()` | reading `auth_time` in the aggregate or an endpoint filter; `hwk` added to `SecondFactors` without looking at the provider |

## 33. One-time codes by e-mail for a change: the factor `email` (2026-12-26)

Asked for by the owner ("tarol should provide a default way via email ... to send an otp for that release"), for applications whose identity
provider has no second factor.

* **Flow**: a change whose `FreshSignIn` accepts `email` is refused as in §32, and the challenge also says `code_for="ReleaseVersion:<id>"` (and
  `code_only="true"` when signing in again would not help). `POST /sign-in-codes` with `{"for": …}` sends six digits to the caller's own address
  and answers `{id, sentTo, expiresAt}`. The change is sent again with `Tarol-Sign-In-Code: <id>.<code>`.
* **Public API**: `SignInRules.EmailFactor`, `AcceptsCode`, `OfferCodes`; `SignInCodeIdentity` (Tarol.Security); `SignInAgain.CodeWrongCode` and
  `Refuse(code, maxAge, acrValues, codeFor, codeOnly)`; `AddSignInCodes`, `SignInCodeOptions`, `SignInCodeText`, `UseTarolSignInCodes`,
  `MapTarolSignInCodes`, `IMailSender`, `Mail`, `AddSmtpMail`, `SmtpMailOptions`, `TarolHeaders.SignInCode` (Tarol.Changes.AspNetCore);
  `ISignInCodes`, `SignInCode`, `SignInCodes`, `InMemorySignInCodes` (Tarol.Persistence); `NpgsqlSignInCodes` (Tarol.Persistence.Npgsql).
* **What a code is good for**: one change of one aggregate, for the person and tenant it was sent to, 5 minutes. It replaces the fresh sign-in,
  not the grant. It stays right until it expires, so a request sent again after a lost answer does not fail. A change that creates its
  aggregate, and an operation, have no id: there the code is for the name alone.
* **Limits against guessing**: 5 wrong tries kill a code, 6 codes an hour per person: 30 guesses an hour out of a million. Counted in the store, so
  in every process.
* **What is stored**: hashes with 128 random bits only the browser has; six digits alone could be found from their hash.
* **The address** is the token's `email` (not with `email_verified: false`), else the users directory's. No other address can be asked for. Logs
  name neither code nor address.
* **Weaker than the other factors**: whoever sits at a person's open browser often has their mailbox open too. So it is never on by itself: a
  change names it, or the application adds it to `SignIn.SecondFactors`.
* **SMTP**: `System.Net.Mail.SmtpClient` (no new dependency) with STARTTLS and user and password. Not covered: port 465, OAuth. For those, or a
  mail service's API, implement `IMailSender`. A sending to a real mail server was not tried **[unverified]**.
* **Suppressions**: none.
* **Tests** **[verified]**: `SignInCodeTests`, `SmtpMailTests` (against a server that speaks SMTP), `SignInCodesContract` in memory and on PostgreSQL 17
  (also parallel tries and requests); the AOT smoke app. Broken on purpose: a code for another aggregate accepted, wrong tries not counted: noticed.
* **Skill**: `tarol-sign-in-codes`. Evaluation:

| Task | Expected | Mistakes to avoid |
|---|---|---|
| confirm a release with a code by e-mail | `"email"` in the change's `FreshSignIn`, `AddSmtpMail`, `AddSignInCodes`, `Use…`, `Map…` | a code of one's own in an aggregate; the code in an event or a log; an address from the request |
| send through a mail service's API | an `IMailSender` singleton | a second code endpoint |

## 34. A left-out `Option<T>` member of an input is none (TN-12 b, WS-27, 2026-12-30)

The binder read `"note": null` as none, but answered `Required` when `note` was missing, at the top level and in nested records. So a client had to
send every optional member, and a new one refused every client that did not know it yet. In a query string a missing `Option<T>` was none already.

* **Behaviour**: a missing `Option<T>` member of a change, a creation or an operation is none, at the top level, in a nested record and in the
  records of a list. The type decides, as [validations.md](validations.md) V-4 says and as the validation rules, `T?` and a member with a default did
  before. Nothing that was accepted is refused now.
* **Decided** on 2026-12-30 on the owner's standing instruction to follow the recommendations. It reverses the sentence of TN-23
  ([tatalu-round-2.md](tatalu-round-2.md)) that a missing `Option<T>` is `Required`.
* **As before**: a missing id, date, enum, value object, record or list is `Required`; a value that is there is checked (`last.on: Required`).
* **Mind**: a change replaces what it names. A page loaded before the member existed leaves it out, and the change then clears what another page
  stored; before, that page got 400. Send `If-Match`, or give a new member a change of its own, where that matters.
* **OpenAPI document: unchanged.** `required` lists every constructor parameter without a default, a nullable one and an `Option<T>` too, and their
  type has `null`. An input and an answer share a component, and an answer always writes the member, so a generated client still names every member and
  sends `null`. The probe of [options.md](options.md) §3 took `Option<T>` out of `required`; that would make the fields of every generated
  client optional and is not done here.
* **Rebuild**: the binder is generated code; an application gets this when it is built anew.
* **Suppressions**: none.
* **Tests** **[verified]**: `ModuleTests.An_Option_member_that_is_left_out_is_none_in_every_depth` (red before: 400 `Required` three times),
  `ModuleTests.A_member_missing_in_a_nested_record_is_required` (its records have an `Option<T>` member now; red before), the snapshot `operations`
  (without the `Required` of `Base`). `ModuleTests.An_Option_member_is_described_like_a_nullable_one` holds the document as it is.
* **Skill**: `tarol-endpoints` rule 1. Evaluation:

| Task | Expected | Mistakes to avoid |
|---|---|---|
| an input with an optional note | `Option<Title> Note`; clients may leave it out | `Option<Title> Note = default` (TWEB007); a check for "missing" in the change |
| refuse a request without a list | `IReadOnlyList<Line> Lines`, `Required` by itself | expecting an empty list for a missing one |

## 35. An entry's own limit of its request (Tarol-Language N-60, 2027-01-01)

`ChangeEndpointOptions.MaxBody` was one number for every command (64 KiB). A formatted text has up to 400,000 bytes, so an application with one
raised the limit of every command, also of those an anonymous caller reaches.

* **API**: `EndpointAttribute.MaxBody` (`int`, bytes): `[Endpoint("PUT /machines/{machine}/manual", MaxBody = 512 * 1024)]`, on a change, a creation or an
  operation. A constant on the attribute, because that is where a person looks for what an entry accepts and the one line a generator writes anyway;
  no options by type name, no second attribute. For generated code: `ChangeEndpoints.ReadJson(http, maxBody)` and `Receive(http, fields, maxBody)`.
* **Behaviour**: the entry's limit replaces the application's, up or down; above it 413, with and without `Content-Length`. In a request with files it is the
  limit of the `input` part, each file keeps its `[File(MaxBytes = …)]`. Entries without `MaxBody`, webhooks and the code generated for them are as before.
* **The server's limit** (`KestrelServerLimits.MaxRequestBodySize`, 30 MB by default) is raised for such a request when it is lower than twice what the
  entry allows plus 64 KiB; the server also counts the frames of a chunked body and the heads of the parts. It is never lowered, and not touched for an entry
  without `MaxBody`. Once something has read the body (a middleware that buffers it) it can't be raised any more, and the server's answer stands. A limit
  in front of the server (a proxy, IIS request filtering) is the operator's.
* **Diagnostics**: TWEB002 when `MaxBody` is below 1, or the entry reads no body (a view, a list, a command with route members only).
* **Who may send so much**: the caller's grant is checked before the body is read (§22, WS-26). A capability link has no caller yet: its body is read before
  its token is checked, so give one a large limit only if it needs it.
* **Not in the OpenAPI document**: no client asks for it yet.
* **Rebuild**: the limit is in generated code.
* **Suppressions**: none.
* **Tests** **[verified]**: `MaxBodyTests` (the limit to the byte, without a length, the `input` part beside a file, a server limit of 32 kB on Kestrel for
  a length and for chunks, every other command as before); `GeneratorTests.MaxBody_is_the_limit_of_that_entry_s_body_only`,
  `Editing_only_MaxBody_regenerates_the_limit` and `TWEB002_MaxBody_needs_a_body_and_a_size`. Broken on purpose: the server's limit left alone (one test
  fails), the limit not in the generated code (four fail), a changed limit not seen by the generator (one fails).
* **Skill**: `tarol-endpoints`, `tarol-file-endpoints`, `tarol-rich-text`. Evaluation:

| Task | Expected | Mistakes to avoid |
|---|---|---|
| a command that takes a text of 200 kB | `MaxBody = 512 * 1024` on its `[Endpoint]` | raising `ChangeEndpointOptions.MaxBody` for all; `RequestSizeLimit` or `ConfigureKestrel` beside it |
| the same with a picture in the request | `MaxBody` for the `input` part, `[File(MaxBytes = …)]` for the picture | one number for both |

## 36. A member a record doesn't have is refused (2027-01-01)

`{"frame":{"colour":"gold","widht":20}}` was answered with 204, and the width was gone: the JSON reader leaves out what a record doesn't have, and nobody said so. An
application whose fields are defined at run time sends deep records, and its people can't see that a name is wrong.

* **Found**: an unknown member *of the command itself* was left out too, and on purpose: generated code passes over it because clients send what the route says already, and a page that is
  newer than the server goes on working (`EndpointTests.Unknown_members_and_route_members_in_the_body_are_ignored`). "The same one level down" would therefore have changed nothing.
* **Decided**: inside a record it is refused; beside the command's own members it stays left out, unless the application says otherwise. A list's query string has refused unknown keys from the start, and the part
  names of a multipart body too; both say `Unknown`, and so does this.
* **API**: `ChangeEndpointOptions.UnknownMembers` with the enum `UnknownMembers`: `Ignored` (everything as before), `RefusedInRecords` (the default), `Refused` (the command's own level too; the names of the route's members may still stand
  there). For generated code: `ChangeEndpoints.TryValue<T>(ref reader, field, ref errors, out value)` and `Unknown(ref reader, ref errors, route…)`. The old `TryValue` stays.
* **Behaviour change**: 400 with `errors: {"frame.widht": ["Unknown"]}` and the detail "not a member this request can have", together with every other error of the request (at most 100; of a longer name the first 100 characters are sent back). In any depth, in lists
  (`lines[2].skuu`), dictionaries (`sizes[small].widht`), `T?` and `Option<T>`. For changes, creations and operations, also those with files and those of a capability link.
* **How**: the value is read as before; then the same JSON is walked once more beside the metadata of the application's `JsonSerializerContext` (`JsonTypeInfo.Properties`, names and case as the options say). No reflection; only members that
  hold an object or a list are walked. A computed member (without a setter) is known, because the view writes it and a page
  sends the record back as it came: its value is left out, as before. A member with `[JsonIgnore]` is never written and never read, so it is refused like a misspelt one.
* **Not looked into**: a type or a member with a converter of its own (a formatted text, an id, a value object), a polymorphic type, a record with `[JsonExtensionData]` or `[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]`, and everything
  when the options have a `ReferenceHandler`. `[JsonUnmappedMemberHandling(Disallow)]` still refuses by itself: `Json` at the member. Webhooks (the sender's contract grows), stored events and seeds are untouched.
* **What an application does**: rebuild, since the call is in generated code; without a rebuild it is as before. Then look for pages that send a nested record with members only the view has, and send what the command takes.
* **During an update**:

| Who is older | What happens |
|---|---|
| the page; the new server dropped or renamed a nested member | 400 `Unknown` at the old name, where the value was lost with 204 before. Keep the old member one release, or reload the pages |
| one of the servers (a rolling update); the new page sends a new nested member | the old server refuses it with 400, where it lost the value before; the same request passes on a new one. Let the servers finish before the page uses the member, or update with `Ignored` |
| a server from before this version | as before: left out |
| the page; the new server has a new optional member | nothing: a missing member is no unknown one |

* **Suppressions**: none.
* **Tests** **[verified]**: `UnknownMemberTests` (every way a record is held, five levels deep, the errors at once and at most 100, names by the application's policy and case, the three values of the option and one that is none, `$id` with a `ReferenceHandler`, `[JsonIgnore]`); generator snapshots.
  Broken on purpose, each found: nothing refused (13 tests fail), a member's own converter, `Skip`, extension data and polymorphism not respected, the route's names refused,
  the `ReferenceHandler` not respected, a value that is none accepted, `[JsonIgnore]` known.
* **Skill**: `tarol-endpoints`. Evaluation:

| Task | Expected | Mistakes to avoid |
|---|---|---|
| a page sends a view's record back with one value changed and gets 400 `Unknown` | send the members of the command's record | `UnknownMembers.Ignored` for the whole application |
| a nested record that takes whatever an import has | `[JsonExtensionData]` on that record | a converter of its own; switching the check off |
