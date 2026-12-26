---
name: tarol-overview
description: >-
  Use when starting a Tarol app or deciding which Tarol package or skill covers a task: the meta-package Tarol, the package
  map (aggregates, changes, queries, reactions, messaging, jobs, security, operations, data protection) and which skill to
  load next. Do not decompile packages or web-search for Tarol's API; load the named package's skill.
---
# Tarol: which package, which skill

## Rules

* Reference `Tarol` for the in-process framework, then add the implementations you run on: `Tarol.Persistence.Npgsql` (the
  event store), `Tarol.Queries.Npgsql` (read tables), one transport (`Tarol.Messaging.Npgsql`, `.Nats`, `.RabbitMq`),
  `Tarol.Messaging.SignalR` (UI push) and `Tarol.Security.Zitadel` or `Tarol.Security.EntraId` as needed.
* Every included package's generator runs in your project. Do not add a package's `*.Generators` assembly yourself: generators
  ship inside their runtime package.
* `Tarol` brings the ASP.NET Core shared framework (through `Tarol.Changes.AspNetCore`, `Tarol.Security`, `Tarol.Operations`).
  A worker without HTTP references the packages it uses instead.

## Which skill for what

| Task | Package | Skill |
|---|---|---|
| ids, `Option<T>`, `Result<T>`, value objects with rules | Tarol.StronglyTypedId, Tarol.Options, Tarol.Results, Tarol.Validations | `tarol-strongly-typed-id`, `tarol-options`, `tarol-results`, `tarol-validations` |
| who acts, tenant, correlation, the clock | Tarol.Kernel | `tarol-kernel` |
| aggregates, events, entities, invariants, lifecycles | Tarol.Primitives | `tarol-primitives` |
| where a file goes: one folder per aggregate, `Name.Role.cs`, safe and unsafe moves | Tarol (this package) | `tarol-application-layout` |
| storing and loading aggregates, upcasters, `[PersonalData]` sealing | Tarol.Persistence, Tarol.Persistence.Npgsql | `tarol-persistence`, `tarol-persistence-npgsql` |
| a change (command) and its pipeline; HTTP entries | Tarol.Changes, Tarol.Changes.AspNetCore | `tarol-changes`, `tarol-endpoints` |
| an HTTP entry that changes and reads nothing stored (an AI call, a PDF, a preview) | Tarol.Changes.AspNetCore | `tarol-operation-endpoints` |
| projections, lists, the page cache | Tarol.Queries, Tarol.Queries.Npgsql, Tarol.Caching | `tarol-queries`, `tarol-queries-npgsql`, `tarol-caching` |
| global search over aggregates and entities | Tarol.Search (+ Tarol.Search.Npgsql) | `tarol-search` |
| reacting to own events, sagas | Tarol.Sagas | `tarol-sagas` |
| consuming and publishing messages, effects | Tarol.Messaging (+ a transport) | `tarol-messaging` |
| scheduled jobs | Tarol.Jobs | `tarol-jobs` |
| authorization of changes and queries | Tarol.Security | `tarol-security` |
| health, metrics, the admin entry | Tarol.Operations | `tarol-operations` |
| erasure, export, retention | Tarol.DataProtection | `tarol-data-protection` |

## Minimal start

```xml
<PackageReference Include="Tarol" Version="0.8.0-beta.13" />
<PackageReference Include="Tarol.Persistence.Npgsql" Version="0.8.0-beta.13" />
```

Then load `tarol-primitives` for the first aggregate and `tarol-changes` for the first change.

## An application of several assemblies (bounded contexts)

Put `[assembly: Tarol.Changes.GenerateTarolModule("Billing")]` in each context assembly; the host lists each module once:

```csharp
var tarol = builder.Services.AddTarol(Billing.GeneratedModule.Module, Membership.GeneratedModule.Module
        .With(new SecurityModule(MembershipSecurity.Map)))      // a module's role map
    .UseNpgsqlStore(connectionString).UseNpgsqlReadModels()
    .AddProjections(p => p.AddModules())                        // every module's [Projection] rows
    .AddSecurity(roles => { })                                  // the app's roles, then each SecurityModule
    .AddEndpoints();
builder.Services.AddOpenApi(o => tarol.Modules.ConfigureOpenApi(o));
// after Build(): app.MapModules();                             // every module's [Endpoint]s and [Webhook]s
```

A module carries its JSON context(s), aggregates, reactions, jobs (`AddJobs(j => j.AddModules())`), projections, HTTP
entries and OpenAPI transformers. Give every context the same `[JsonSourceGenerationOptions]`; the first module's apply.

## Common mistakes

* A `*.Generators` package reference: there is none; the generator is in the runtime package.
* One `JsonSerializerContext` subclass that forwards to the others: use modules, or `AddTarol([ctxA, ctxB], codec => …)`.
* Calling every assembly's `GeneratedOpenApi.AddTarolEndpoints` and `MapChanges` by hand: it works (each completes only its
  own operations), but a forgotten assembly shows only at run time; `MapModules` and `ConfigureOpenApi` take them all.
* NU1900 ("error occurred while getting vulnerability data") with warnings as errors: the GitHub Packages feed has no audit
  data; the repository README shows the `nuget.config` with `<auditSources>` (nuget.org only). Do not disable NuGet audit.
* Expecting `Tarol` to bring PostgreSQL or a broker: it brings no implementation. `UseNpgsqlStore` needs
  `Tarol.Persistence.Npgsql`.

## AOT

`Tarol` has no code. Each included package carries its own AOT claim; see its skill.
