---
name: tarol-findings
description: >-
  Use when a Tarol application reports findings (a state the domain allows but that should not stay so: a component of a
  retired system, a certificate expiring in 30 days): FindingRule<TRow, TAggregate> over a projection row, FindingRegistry and
  AddFindings, FindingClock and today, RangeBound.Below/Above, IFindingScope<TAggregate>, MapTarolFindings (GET /findings) and
  its OpenAPI list, and pushing "findings changed" to the UI (FindingsChanged, IProjectionObserver). Do not compute findings in the client, do not write a daily job that stores them, do not use a guard.
---
# Findings (Tarol.Queries, Tarol.Changes.AspNetCore)

## Rules

1. A finding is **not a guard**: the change is allowed, the finding reports the state afterwards. It is read, never stored:
   a `FindingRule<TRow, TAggregate>` names which rows of a projection have it, as the filters and ranges of a `ListQuery`, so
   both read stores answer alike and PostgreSQL answers in SQL.
2. Split the condition: the part that does not depend on the clock is a **`bool` member of the row** (a computed property is a
   column: `public bool Live => !Revoked;`), filtered with `new ColumnFilter("live", true)`. The part that does is **ranges
   relative to `FindingClock.Today` (or `Now`)**: `AtLeast` (>=), `AtMost` (<=), `Above` (>), `Below` (<). `today` is a
   parameter of every request, so a time-dependent finding is right every day without a job or a write.
3. Values another aggregate holds (its system's state) come into the row as `[From<TRow>]` copies (skill tarol-queries): the
   copy keeps the row in step, and a computed `bool` over a copy is recomputed when the copy changes.
4. `select` returns the rule's own filters on an empty query; `Findings` **adds** them to the caller's scope and the `id`
   filter. Severity and message values are functions of the row: values are text (`FindingValues.Of(day)` is `yyyy-MM-dd`,
   enums by `FindingValues.Name(e)`), keyed by the message's placeholder names.
5. Codes are kebab-case and stable (clients key messages by them); a code is added once (`InvalidOperationException`).
6. Register in the process that reads: `AddFindings(f => f.Add(rules))`, `app.MapTarolFindings()`. Host the rows' projections
   like any (`AddProjections(p => p.Add<CertificateFindingsRow>())`). `f.TimeZone` is the zone of `today` (default UTC).
7. Access: a finding about `T` is listed only to a caller holding `Read<T>` (the role map). Row rules do not run on findings:
   register an `IFindingScope<T>` for "only my own" (`ListScope.Where("owner", sub)`), like `IListScope<TQuery>` for a list.

8. **Tell the UI at once** (opt-in, `Tarol.Messaging.SignalR`): `services.AddUiEvents("<app>", AppJson.Default, e =>
   { e.FindingsChanged(); e.Rules.Subscribe("<app>.findings-changed"); })` and `app.MapMessageHub()`. When a projection a rule
   reads (`rule.Reads`: its row's and those it rolls up over) writes rows, each affected tenant's subscribers get an empty
   message, at most once a second, with `position` for `Tarol-Read-After`; the client re-reads `GET /findings` (tarol-svelte
   ScreenApp: `findings.live`). Only writes are told: a finding that **the clock alone** changes (`today`, `now`) needs the
   client's timer still. Per process: the one that runs the projections must host the hub.

## Example

```csharp
[Projection("certificate-findings")]
public sealed partial record CertificateFindingsRow(Guid Id, string Name, string Owner, [Sort] DateOnly Expires, Renewal Renewal, bool Revoked)
{
    public bool Live => !Revoked;                                      // the clock-free part: a column
    public static CertificateFindingsRow When(Certificate.Issued e, RecordedEvent r) => new(r.StreamId, e.Name, e.Owner, e.Expires, e.Renewal, false);
    public CertificateFindingsRow When(Certificate.Renewed e) => this with { Expires = e.Expires };
    public CertificateFindingsRow When(Certificate.Revoked e) => this with { Revoked = true };
}

public static class CertificateFindings
{
    public static readonly FindingRule[] Rules =
    [
        new FindingRule<CertificateFindingsRow, Certificate>("certificate-expiring",
            static (c, q) => q with
            {
                Filters = [new("live", true)],
                Ranges = [new("expires", RangeBound.AtLeast, c.Today), new("expires", RangeBound.AtMost, c.Today.AddDays(30))],
            },
            static r => r.Id,
            static r => r.Renewal == Renewal.Manual ? FindingSeverity.Warning : FindingSeverity.Info,
            static r => new Dictionary<string, string> { ["certificate"] = r.Name, ["expires"] = FindingValues.Of(r.Expires) }),
    ];
}

builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Certificate>())
    .UseNpgsqlStore(cs).UseNpgsqlReadModels()
    .AddProjections(p => p.Add<CertificateFindingsRow>())
    .AddFindings(f => { f.Add(CertificateFindings.Rules); f.TimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"); });
// app.MapTarolFindings();  GET /findings?code=…&severity=Warning&aggregate=Certificate&id=…&limit=50&count=true
```

Answer: `{ "items": [{ "code", "severity", "aggregate", "id", "values": { … } }], "next", "total" }`, errors first, then by
aggregate, code and id; `Tarol-Read-After`, `Tarol-Position`, weak `ETag` and 304, 503 while a row's projection builds, like a
list. `?id=` gives one item's findings (a detail page). In the OpenAPI document it is `x-tarol-kind: list`; `code`,
`severity` and `aggregate` are enums, so tarol-codegen types it.

In code: `IFindings.List(new FindingsQuery(tenant, FindingClock.At(now, zone)) { Codes = [...] }, access, ct)`.

## Common mistakes

| Mistake | What happens |
|---|---|
| `x.Expires <= today` written as a `bool` member computed with `DateOnly.FromDateTime(DateTime.Now)` | wrong from the next day on; a `When` has no clock. Use a range on `FindingClock.Today` |
| a materialized "findings" projection and a nightly job | wrong between runs; 100,000 rows rewrite in 2.1 s every night (queries.md §11) |
| loading every row and filtering in C# | 644 ms at 100,000 rows instead of 18 ms in SQL (queries.md §11) |
| a range on a member without a column (`string[]`, a record) | `ArgumentException` (no column) |
| `ListScope.All` from a scope for a caller who may see nothing | every finding is listed: return `ListScope.None` |
| `"CertificateExpiring"` as a code | `ArgumentException`: kebab-case |
| more than `MaxFindings` (10,000) findings in one request | 400 `Findings.TooMany` (field `code`): filter by code, severity, aggregate or id |
| `MapTarolFindings()` without `AddFindings` | `InvalidOperationException` at startup |
| the finding rows in a pushed message, or a job that stores findings to notify | data the caller may not read; wrong between runs. Push `FindingsChanged`, re-read |
| dropping the client's timer once `FindingsChanged` is pushed | a finding that only `today`/`now` changes never shows |

## AOT

No reflection: rules are delegates, the rows' columns are generated. `MapTarolFindings` writes its JSON with a
`Utf8JsonWriter`; the rows go through your `JsonSerializerContext` like any projection row.
