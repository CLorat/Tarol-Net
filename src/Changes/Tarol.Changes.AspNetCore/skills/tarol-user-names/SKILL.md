---
name: tarol-user-names
description: >-
  Use when a UI must show a person's name where Tarol recorded a user id (who raised, decided, annotated: Actor.User, a
  User value). Covers AddUserNames, UserNameOptions, UseTarolUserNames, MapTarolUsers (GET /users?id=…), IUserNames and
  its stores. Do not decode the identity provider's tokens in the client, call the identity provider's admin API per
  request, or copy names into events.
---
# Users directory: names for user ids

## Rules

1. Register it on the Tarol builder after `AddEndpoints`: `.AddUserNames()`. Names go to the store's `IUserNames`:
   `UseNpgsqlStore` → table `user_names` (schema version 6), `UseInMemoryStore` → the process; none → the process.
2. Record: `app.UseTarolUserNames()` **after** `app.UseAuthentication()`. A signed-in caller whose actor is a `User`
   (the edge's actor rule: `sub`, not a service) gets their name written from the first present claim of
   `UserNameOptions.NameClaims` (default `name`, then `preferred_username`), once per process, and again when it changes.
   A token without any of them writes nothing. A failed write is logged (event 1005) and never fails the request.
3. Serve: `app.MapTarolUsers()` maps `GET /users?id=a&id=b` (authenticated only; operationId `TarolUsers`,
   `x-tarol-kind: me`). Answer: `{ "items": [ { "id": "a", "name": "Ann" } ] }`, in the order asked, each id once,
   unknown ids left out; the caller's tenant only. At most `UsersEndpoint.MaxIds` (100) ids.
4. Names are per tenant (the tenant claim, by the edge's rules). Personal data: `IUserNames.Forget(tenant, id, ct)`
   removes one; the next sign-in records it again.

## Example

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Deviation>())
    .UseNpgsqlStore(connectionString)
    .AddSecurity(roles => roles.Role("qa").May<RaiseDeviation>())
    .AddEndpoints()
    .AddUserNames(o => o.NameClaims.Add(System.Security.Claims.ClaimTypes.Name)); // with inbound claim mapping on

var app = builder.Build();
app.UseAuthentication();
app.UseTarolUserNames();
app.UseAuthorization();
app.MapChanges();
app.MapTarolUsers();          // GET /users?id=qa-specialist-2&id=cem
```

A client collects the user ids of a page, asks `GET /users` once, and shows the id for any it does not get back.

## Common mistakes

| Mistake | What happens |
|---|---|
| `MapTarolUsers()` or `UseTarolUserNames()` without `AddUserNames()` | `InvalidOperationException` at startup |
| `AddUserNames()` without `AddEndpoints()` | `UseTarolUserNames()` throws at startup |
| `UseTarolUserNames()` before `UseAuthentication()` | nobody is signed in yet: nothing is recorded, `GET /users` answers no items |
| the access token carries no `name` / `preferred_username` (an IdP's default) | nothing is recorded: add the claim to the token, or its mapped type to `NameClaims` |
| more than 100 `id`s, an empty one, or one over 255 characters | 400 with field `id` (`Length` / `Format`) |
| expecting another tenant's users | left out: the directory answers the caller's tenant only |
| anonymous call | 401 |

## AOT

No reflection: the answer is written with `Utf8JsonWriter`, the Npgsql store uses plain commands. Native-AOT ready.
