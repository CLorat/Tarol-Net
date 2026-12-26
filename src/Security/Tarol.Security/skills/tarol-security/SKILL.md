---
name: tarol-security
description: >-
  Use when deciding who may run a Tarol change or read an aggregate: mapping the app's roles onto changes and reads
  (AddSecurity, ChangeRoles, Read<T>), conditioned grants (May<TChange, TAggregate>(condition, code)), row rules on the
  loaded or new aggregate (ChangeHandler<TChange, TAggregate>, Deny), a fresh sign-in or second factor (FreshSignIn),
  which runs are checked (ChangeOptions.Principal, SystemPrincipal), and the results (Auth.Forbidden, Auth.Required).
  Do not write a policy engine, check permissions inside aggregates, or decompile ASP.NET Core authorization.
---
# Tarol.Security: who may run a change

## Rules

1. The **change is the requirement**, the aggregate the resource. Grant changes and reads to the app's roles with
   `AddSecurity(roles => roles.Role("seller").May<CloseAuction>())`; `roles.Authenticated()` grants to every signed-in caller.
2. **Allowed = a grant and no deny.** The role map grants; a row rule `ChangeHandler<TChange, TAggregate>` grants
   (`context.Succeed(requirement)`, an ownership grant) or denies (`Deny(context, "Auction.NotSeller")`, wins over every
   grant). Nothing granted = `Error.Forbidden("Auth.Forbidden")`; an anonymous caller gets `Error.Unauthorized("Auth.Required")`.
2a. **A grant with a condition** is one line, no class: `roles.Role("seller").May<CloseAuction, Auction>(static (change,
   auction, user) => auction.Seller == user.FindFirst("sub")?.Value, "Auction.NotSeller")`. It grants when the condition
   holds for the loaded (or new) aggregate; when it doesn't and nothing else grants, the 403 has its code. It never overrides
   another grant (an admin role still may), unlike `Deny`. With `Read<T>` it grants unrestricted views, never a list. Keep the
   code a constant: the OpenAPI document lists it in `x-tarol-errors`.
2b. **A grant on related aggregates** ("a carer may record for the children assigned to them"): implement `IRelation`
   (`Related(user, operation, ct)` → the ids, one singleton service) and grant
   `roles.Role("carer").MayRelated<RecordAttendance, Child, Assigned>(static (change, child) => child.Id.Value, "Child.NotAssigned")`.
   Same rules as 2a. The list of those children: grant `Read<Child>` and restrict it with
   `services.AddRelationScope<Children, Assigned>("id")` (Tarol.Changes.AspNetCore), so view and list agree.
3. **Only runs with a principal are checked.** HTTP passes `ChangeOptions.Principal` always; jobs, reactions and sagas pass
   none and are not checked. A privileged system action opts in: `new ChangeOptions(Principal: SystemPrincipal.For(actor, "refunds"))`.
4. A GET is the intent `Read<TAggregate>`: grant it like a change; it grants every view, list and row query of the aggregate
   except a restricted one. `[Endpoint("GET …", Restricted = true)]` needs `roles.Role("tpp").MayRead<Caregiver, TaxView>()`,
   which grants that one view (or list) and nothing else. A row rule for one view or row query: `ViewHandler<TView, TAggregate>`
   (`HandleView`), which may also grant a restricted view; `ChangeHandler<Read<T>, T>` rules still run for every view and row
   query, but on a restricted one only their `Deny` counts, never their `Succeed`: it narrows, never widens. Lists and row queries need the role map's grant: a rule can refuse a row (403), not grant it. Rules never run on a
   list, nor on a row of an SQL projection (no aggregate to judge): restrict those with an `IListScope<TQuery>`. `TAggregate` is
   the aggregate the view or query reads.
5. **Who** is a permission (here); **what state allows** is a guard in the aggregate (409). Never read roles in an aggregate.
6. Another tenant's aggregate is never loaded (404), so rules never see it.
7. Register rules as **singleton** `IAuthorizationHandler`s; `requirement.Context` has `Now`, `Operation` and `Read<T>()`.
8. Access log (TN-59): a singleton `IAccessObserver` gets an `AccessRecord` (actor, tenant, intent, aggregate, id, view,
   `AccessDecision`, code, time) for every denial, and for every granted read of `[Endpoint("GET …", Sensitive = true)]`, a
   304 included. Ids and codes only; a failing observer is logged (1004) and never changes the answer.

9. **A change for which the person signs in again** (a release, a payout): `roles.FreshSignIn<ReleaseVersion>(TimeSpan.FromMinutes(5),
   secondFactor: true)` beside the grants. The access token's `auth_time` is at most that old, and its `amr` names a second factor
   (`roles.SignIn.SecondFactors`, default `mfa` and `otp`); `FreshSignIn<Payout>(TimeSpan.FromMinutes(5), "hwk", "mfa")` accepts
   exactly the factors it names; `"email"` is a one-time code Tarol sends (skill `tarol-sign-in-codes`), the weakest of them. Asked after the grant. Refused with 401 `Auth.SignInAgain` or `Auth.SecondFactor` and
   the challenge of RFC 9470, which tarol-client turns into a button; jobs and `SystemPrincipal` are not asked. The identity
   provider must put `auth_time` (and `amr`) into the **access** token.

## Example

```csharp
var services = new ServiceCollection();
services.AddTarol(ShopJson.Default, codec => codec.Add<Auction>())
    .UseInMemoryStore()
    .AddSecurity(roles =>
    {
        roles.Role("seller").May<CloseAuction>();
        roles.Role("admin").May<CloseAuction>();
    });
services.AddSingleton<IAuthorizationHandler, CloseAuctionRule>();
await using var provider = services.BuildServiceProvider();
var pipeline = provider.GetRequiredService<ChangePipeline>();

// alice's auction, created without a principal (an internal run: not checked)
var alice = OperationContext.Start(Actor.User("alice"), Option.None, TimeProvider.System);
var auction = (Id<Auction>)(await pipeline.Run(new CreateAuction(100), alice)).GetValueOrThrow().StreamId;

// bob is a seller, but not this auction's seller: the row rule denies
var bob = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "bob"), new Claim("role", "seller")], "jwt", "sub", "role"));
var refused = await pipeline.Run(new CloseAuction(auction), OperationContext.Start(Actor.User("bob"), Option.None, TimeProvider.System),
    new ChangeOptions(Principal: bob));
// refused: Error.Forbidden("Auction.NotSeller")

public sealed class CloseAuctionRule : ChangeHandler<CloseAuction, Auction>
{
    protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, CloseAuction change, Auction auction)
    {
        if (context.User.FindFirst("sub")?.Value != auction.Seller && !context.User.IsInRole("admin"))
            Deny(context, "Auction.NotSeller");
        return Task.CompletedTask;
    }
}
```

## Common mistakes

| Mistake | What happens |
|---|---|
| a change no role grants (and no rule succeeds) | 403 `Auth.Forbidden`: fail closed |
| expecting 400 or 404 for a caller without the role | 403 `Auth.Forbidden` before the route and body are read, when no grant of the caller's roles names the change and no `ChangeHandler` covers it |
| an `[Endpoint]` that no role and no `ChangeHandler`/`ViewHandler` covers | `MapChanges` throws `InvalidOperationException` "The change X needs X; no role and no row rule grants it" in Development, warning 1003 elsewhere (VA-3) |
| a `ViewHandler` for a list or for another aggregate's view, or a read rule on a row query of an SQL projection without a scope | `MapChanges` throws `InvalidOperationException` "… which can never run", in every environment |
| an ownership rule on `Read<T>` expected to open a restricted view too | 403 `Auth.Forbidden`: grant `MayRead<T, TView>()`, or succeed in a `ViewHandler<TView, T>` |
| a rule that only calls `Succeed` for the seller, expecting it to restrict | the seller role still grants others; use `Deny` to restrict |
| `May<C>()` and `May<C, A>(…)` on the same role | the plain grant wins, the condition never restricts; grant one of them |
| a conditioned `Read<T>` grant for a list | 403 `Auth.Forbidden`: conditions see one aggregate; scope lists with an `IListScope` |
| `context.Fail()` without a reason | 403 `Auth.Forbidden` (no code); use `Deny(context, code)` |
| a principal on a pipeline without `AddSecurity` | 403 `Auth.NotConfigured` |
| passing a user principal from a job or reaction | the job is checked as that user; pass none (or `SystemPrincipal`) |
| forgetting `Read<TAggregate>` in the map | GET answers 403 |
| roles not arriving (`IsInRole` false) | the identity's role claim type differs: set `RoleClaimType` in JwtBearer or map claims in an `IClaimsTransformation` |
| a scoped handler | captive dependency of the singleton authorization; make it a singleton |

| `FreshSignIn` and a provider without `auth_time` in the access token | 403 `Auth.NoSignInTime`, log event 1009: configure the provider |
| `FreshSignIn` without `May` | 403 `Auth.Forbidden`: it grants nothing |

## AOT

No reflection: the map keys on `change.GetType()`, handlers are plain classes. `Microsoft.AspNetCore.Authorization`
comes from the ASP.NET Core shared framework and works without a web host (`AddAuthorizationCore`).
