# Tarol.Changes.AspNetCore

HTTP entries for Tarol changes. Put `[Endpoint]` on a change record (or on a view) and the generator writes a
`RequestDelegate` for it; `app.MapChanges()` maps them all. Native-AOT ready (the Request Delegate Generator does not see
generated code, so the delegates bind by themselves).

```csharp
[Endpoint("POST /auctions/{auction}/bids", Policy = "auctions:bid")]
public sealed partial record PlaceBid(Id<Auction> Auction, Amount Amount) : IChange<Auction>, IValidatable
{
    public Result Execute(Auction auction, ChangeContext context) => auction.PlaceBid(context.Operation.Actor.Id, Amount, context.Now).ToResult();
}

builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
    .UseNpgsqlStore(connectionString)
    .AddSecurity(roles => roles.Role("bidder").May<PlaceBid>())
    .AddEndpoints();
app.MapChanges();
```

| Request | Answer |
|---|---|
| a change committed | 204, `ETag: "<version>"`, `Tarol-Position: <tx>.<pos>` (the commit's place in the feed) |
| a creation committed | 201, `Location`, `{"id":…,"version":…}`, `ETag` |
| the same `Idempotency-Key` again | the first outcome (200 for a creation), `Idempotent-Replayed: true`; another body → 422 |
| invalid input (binder or value rules) | 400 problem details, `errors` keyed by JSON paths (codes), every field at once, at most 100 errors (`ChangeEndpoints.MaxErrors`); `errorDetails` the same paths with `{code, detail}` (the rule's detail, e.g. `3..60`) |
| a member that a record inside the input doesn't have, in any depth | 400 with the code `Unknown` at its path (`lines[2].skuu`); beside the input's own members it is left out, and so is a computed one that the view writes. `ChangeEndpointOptions.UnknownMembers` changes both |
| more uploads at once than the host takes (`LimitUploads` of `Tarol.Files`) | 503 `File.Busy` with `Retry-After` |
| `If-Match` stale | 409 `Stream.VersionConflict` |
| not authenticated / endpoint policy | 401 / 403 |
| a signed-in caller without a tenant / without `sub` and `client_id` | 403 `Auth.Tenant` / `Auth.Subject` |
| refused by the change's authorization (Tarol.Security) | 403 with the rule's `code` |
| missing, or another tenant's | 404 |
| a guard or lifecycle step | 409 with the guard's `code` |
| not JSON (also a body without `Content-Type`) / above 64 KiB (`ChangeEndpointOptions.MaxBody`, or the entry's own `[Endpoint(…, MaxBody = …)]`) | 415 / 413 |

* **Binding**: route values bind the members of the same name (`Id<T>`, `Guid`, `string`, `int`, `long`); body members are
  read one by one through the app's JSON context (value objects included), `[JsonPropertyName]` and defaults honoured.
* **Context**: actor from `sub` / `client_id` (or the app's `ChangeEndpointOptions.Actor`), tenant from the `tenant` claim
  (or `ChangeEndpointOptions.Tenant`; a `{tenant}` route value must equal it), a new correlation, the principal for the
  authorization. Authentication itself is the app's; with JwtBearer set `MapInboundClaims = false` (a
  `SubjectClaim` other than `sub` needs it, and a token without that claim is 403). The empty id is no tenant. An application without
  tenants sets `ChangeEndpointOptions.RequireTenant = false`. The application the caller used (`client_id`, else `azp`, else `appid`,
  or `ChangeEndpointOptions.Client`) is recorded as `OperationContext.Client`, from the token only.
* **Webhook secrets**: at least 32 bytes each (`WebhookSender.MinSecretLength`); an empty or shorter one, in a rotation slot too,
  stops the start. An entry for one tenant (`payments/<tenant>`) must set its `Tenant`; the empty id is none.
* **Capability links** (`Capability = true`): `ICapabilityCheck` answers with `CapabilityGrant.For(actor, id)`, the aggregate the
  token was made for; a request for another one is 404.
* **Views**: `[Endpoint("GET /auctions/{auction}")]` on a record implementing `IView<Auction, TSelf>` (`static TSelf
  From(Auction)`): load, `Read<Auction>` authorization, `ETag`, 304 on `If-None-Match` (never once a value of it was erased)
  (RFC 9110 weak comparison, a list of tags or `*`: the same matcher for views, lists and search).
* **Files** (step FI-B, with `Tarol.Files`): a change member `[File(Types = [FileTypes.Jpeg], MaxBytes = …)] FileRef Photo`
  (or `FileRef?`) makes the body `multipart/form-data`: the part `input` (the other members' JSON) and one part per file. Each
  file is checked (size, type sniffed from the content), encrypted and stored before the change runs, and deleted again when
  the request fails or replays a key; a refused file is 400 at its member (`File.TooLarge`, `File.TypeNotAllowed`, …).
  `IFileView<TAggregate, TSelf>` (`static Option<FileRef> From(TAggregate)`) on a GET serves it with its type, `ETag` = its
  SHA-256, `nosniff` and `Content-Security-Policy: sandbox`. Needs `AddFiles()` (startup fails without it); TWEB008 for a
  file member it cannot bind. `?link` on a file view answers a signed link (`FileLinkOptions`: keys, 5-minute lifetime) that
  serves the content without a token, for `<img src>` (step FI-D). `WriteScopedFile` answers the application's own GET with a picture of a text
  (`IScopedFileStore`); `MapTarolScopedFiles(pattern, scope)` maps the routes to upload and read such files, with the application's question of rights asked before the store is. Skill: `skills/tarol-file-endpoints/SKILL.md`.
* **Operations** (Tarol-Language N-47): what neither changes an aggregate nor reads stored data (calling another system, a
  document, a preview) is a class with `[Endpoint("POST …")]` that implements `IOperation<TInput, TResult>` (200 with JSON;
  `FileAnswer` for a file made on the fly, its type in `Produces`) or `IOperation<TInput>` (204). The input binds and validates
  like a change's (on `GET` its other members are query parameters), is granted with `May<TInput>()`, and its `[Read] Id<T>`
  members are loaded and authorized before `Run` (404, 403). The constructor's parameters are the request's services; a missing
  required one stops the host. No idempotency: the same request twice runs twice. Codes that are not constants in the class go
  into `Raises`; an undeclared one is answered and logged (event 1006). Skill: `skills/tarol-operation-endpoints/SKILL.md`.
* **Lists** (step 12): `[Endpoint("GET /auctions", Policy = "auctions:read")]` on a record implementing `IQuery<TRow>`
  over a `[Projection]` row (`Tarol.Queries`): nullable members named like a row column are equality filters from the query
  string (`?status=Open`), nullable array members are set filters from the repeated key (`string[]? Tags`, `?tags=a&tags=b`:
  overlap on an array column, one of the values on a scalar column), a `Sort` enum member names `[Sort]` columns (`[Descending]`; the id breaks ties), route members
  filter too, `[Contains(nameof(Row.Name))] string? Q` is a search by part of a text (queries.md §36), `[FromClaim("sub")]` members come from the caller only, and an `IListScope<TQuery>` adds the rows the
  caller may see from domain data (`RequiresScope = true`: startup fails without one; an empty set is an empty page). Paging: `limit` (≤ 200), `after` (the opaque cursor of
  the previous page's `next`), `offset` (≤ 1,000), `count=true`, and `facets=status,categories` (the list's own enum, `bool`
  and `Guid` filters, arrays per element): the answer adds `"facets":{"status":[{"value":"Open","count":4},…]}` and
  `"facetsCapped":[…]`, counted over every row of the filters and the scope (queries.md §28). Any other key is 400 with the field code `Unknown` (a typo
  would list unfiltered rows; a claim-bound member such as `?seller=` is refused, not ignored). The answer is `{"items":[…],"next":…,"total":…}` with a weak
  `ETag` (304 on `If-None-Match`) and `Tarol-Position`; `Tarol-Read-After: <position>` waits up to 2 s for the projection,
  then answers with `Tarol-Stale: true`; 503 + `Retry-After` while a projection version builds. A list needs the role map's
  `Read<TAggregate>`, is always tenant-scoped, and runs no row rules (a `ViewHandler` for a list stops the start). Limits in
  `ChangeEndpointOptions.Queries`. Diagnostics TQRY005–TQRY006.
* **One row**: `[Endpoint("GET …")]` on a record implementing `IRowQuery<TRow>` answers one projection row by its id (or the
  tenant's row of a `[PerTenant]` aggregate), `ETag` = the row's version. It needs the role map's `Read<TAggregate>` like a list, and
  the row rules of the aggregate judge it like a view: the endpoint loads the aggregate and answers 403 with the rule's code, also
  instead of a 304. A `PerEntity` row is judged by the aggregate that holds the entity. The rules judge the aggregate as it is now, and
  the row can be older while the projection lags. A row of an SQL projection has no aggregate to load: restrict it with an
  `IListScope<TQuery>` (`RequiresScope = true`; a row outside it is 404; it works on every row query). `MapChanges` throws when a
  registered row rule could never run: for such a row, or a `ViewHandler` that names another aggregate than the view or query reads.
* **Cache headers** (step 13): list answers (200, 304, problems) and view answers (200, 304) carry
  `Cache-Control: private, no-cache` and `Vary: Authorization` (`CacheHeaders`). No output caching; for fast lists,
  `Tarol.Caching`'s `AddCaching()` caches the pages behind `CheckList` and `Tarol-Read-After`.
* **Webhooks**: `[Webhook("payments", "payment.succeeded", Version = "2")]` on a `static From(Payload)` factory; served at
  `POST /webhooks/payments` (and `/webhooks/payments/{tenant}`); HMAC-SHA256 over `timestamp.body`, ±5 minutes, secrets from
  `WebhookOptions` (rotation), delivery-id key; 200 / 202 (unknown type) / 401 / 422 / 503 (retry).
* **OpenAPI**: with `Microsoft.AspNetCore.OpenApi`, `AddOpenApi(o => o.AddTarolEndpoints())` describes every entry
  (path and header parameters, 2xx with `ETag`, problem responses, value-object rules), complete enough for a typed client:
  every problem response is the `TarolProblem` component (`type`, `status`, `title`, `code`, `detail`, `errors`);
  `x-tarol-kind` (`creation`, `change`, `view`, `file`, `list`, `search`, `operation`, `admin`) on every operation; `x-tarol-files` on a
  change with files; `x-tarol-errors`, the codes
  known at compile time (Tarol's own and the literal `Error.*("…")` codes of the change and the aggregate methods it calls);
  `x-tarol-id: "<Aggregate>"` on `Id<T>` schemas and path parameters; `Tarol-Position` and `Idempotent-Replayed` on writes,
  `Tarol-Stale` on reads; numbers typed `number`/`integer` (not the web defaults' `["number","string"]` with a pattern);
  `Option<T>` as `T` or `null`; `MapTarolSearch` and `MapTarolAdmin` (Tarol.Operations) with their parameters and answers.
  Every rule-carrying schema has `x-tarol-rules: [{rule, code, min?, max?, pattern?, flags?}]` with the codes a 400 reports:
  value objects, the members of multi-field and class value objects and of `IValidatable` inputs (with `minLength`,
  `minimum`, `minItems`, … as JSON Schema keywords too), `Count`, `IgnoreCase` (`flags: "i"`), Unicode categories
  (`flags: "u"`), and `x-tarol-email` with `[Email]`'s exact check. Patterns a JavaScript `RegExp` reads differently warn TVAL010.
  A type with `[ClientType("Colour", "@shop/colours")]` (Tarol.Kernel), such as `FormattedText` or `PlanSheets`, is written by its own converter, so its schema doesn't show
  its form: `x-tarol-type` is its .NET name, `x-tarol-import: {name, from}` what the client imports instead, and from which npm package. Only the two of `x-tarol-import`
  say which type it is: an application may have a `PlanSheets` of its own.
  With `Tarol.Messaging.SignalR`'s `PushToUi` in the app, the document also has `x-tarol-topics` (BC-25): per UI push topic
  `{version?, stream?, schema?, subscribe?, publish?}`, the contract record's schema in `components/schemas` (see that
  package's README).
* **Problem details** through `IProblemDetailsService` when the app registered one, else written directly.
  An endpoint of your own may declare `ProducesProblem()` without listing `ProblemDetails` in a JSON context.
* **`GET /me`** (opt-in, `app.MapTarolMe()`): `{subject, actor: {kind, id}, tenant, roles}` of an authenticated caller by the
  entries' own rules (actor rule, tenant claim and mapping, role claims), so a UI shows role-dependent actions without
  decoding the identity provider's token.
* **`GET /users`** (opt-in, S-15; `AddUserNames()`, `app.UseTarolUserNames()` after `UseAuthentication`, `app.MapTarolUsers()`):
  the display names of user ids, `GET /users?id=a&id=b` → `{ "items": [ { "id", "name" } ] }` in the order asked, unknown ids
  left out, the caller's tenant only, authenticated callers only, at most 100 ids (operationId `TarolUsers`,
  `x-tarol-kind: me`). Names are recorded from the signed-in user's `name` (else `preferred_username`) claim, once per user
  and day and again when it changes, into the store's `IUserNames` (PostgreSQL: table `user_names`, sealed with a key store), with user name,
  e-mail address, first and last name, which only callers of `UserNameOptions.ProfilePolicy` get. Users not seen for `ForgetAfter` (365 days)
  are forgotten. Skill `tarol-user-names`.
* **One-time codes by e-mail** (opt-in; `AddSmtpMail()`, `AddSignInCodes()`, `app.UseTarolSignInCodes()`, `app.MapTarolSignInCodes()`): confirm a
  change whose `FreshSignIn` accepts the factor `email`. Skill `tarol-sign-in-codes`.
* **Request id**: every answer of an entry, a list, search and the admin entry carries `Tarol-Request-Id` (the trace id of the
  request's activity, else `HttpContext.TraceIdentifier`), and every problem `traceId` with the same value: what a user quotes
  when reporting an error, and what the traces are found by.
* **Browsers on another origin** (CORS): `TarolHeaders.Allowed` are the request headers a browser client sends,
  `TarolHeaders.Exposed` the response headers it must read (`ETag`, `Location`, `Tarol-Position`, `Tarol-Stale`,
  `Idempotent-Replayed`, `Retry-After`, `WWW-Authenticate`, `Content-Disposition`); without them a script cannot revalidate or read its own writes.
  The recipe (origins and credentials stay yours; `UseCors` before `UseAuthentication`, a preflight carries no token):

  ```csharp
  builder.Services.AddCors(cors => cors.AddPolicy("browser", policy => policy
      .WithOrigins("https://app.example.com").AllowAnyMethod().WithTarolHeaders()));
  var app = builder.Build();
  app.UseCors("browser");
  app.UseAuthentication();
  app.UseAuthorization();
  ```
* Fails closed: an entry without `Policy` needs an authenticated caller, the change is always authorized, `MapChanges`
  refuses to start without `AddSecurity`. Diagnostics TWEB001–TWEB009.

Guide: [docs/changes/README.md](https://github.com/CLorat/Tarol-Net/blob/main/docs/changes/README.md) (HTTP entries). Design: `docs/architecture/rest.md`.
