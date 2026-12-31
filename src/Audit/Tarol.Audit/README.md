# Tarol.Audit

The change log of a Tarol application: who changed which field of which object when, from what to what. It is fed from the
event feed, so nothing can be forgotten, and personal values stay sealed, so erasing a subject erases them here too.

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Child>().Add<Guardian>())
    .UseInMemoryStore()
    .AddAudit(a => a.Add<Child>().Add<Guardian>())      // every event of these aggregates; or a.AddModule(GeneratedModule.Module)
    .UseInMemoryAudit();                                 // or UseNpgsqlAudit() from Tarol.Audit.Npgsql
app.MapAudit("/protokoll", policy: "audit:read");       // GET ?target=(repeatable)&actor=&streamType=&field=&item=&kind=(repeatable)&from=&to=&after=&limit=
                                                        // a list entry in the OpenAPI document: { items: AuditRow[], next }
```

* **Complete by construction.** One row per event and changed field: every member of every event of the added aggregates is a
  field (its JSON name). `[NotAudited(Reason = …)]` leaves a member or an event out; `[AuditRemoved]` (or an entity's `Deleted`
  event) writes one `Removed` row; an event that changes no field (a lifecycle step such as `Retired`, or the same values again)
  writes one row without a field, its alias in `Event`, so every event leaves a row; `[AuditTime]` names the member with the time on the device (else `Tarol-Captured-At`).
* **Before and after.** The before of a field is its last value; the same value again is no row for the field. An entity event's target is
  the entity, the stream is its aggregate.
* **The items of a list.** `[AuditItem]` on the member that names the item (`FieldRelabelled([property: AuditItem] string Key, …)`) keeps the values
  of each item for itself: `Item` is on every row of the event, `AuditQuery.Item` and `?item=` answer one item's rows.
* **Through what.** `Client` is the application the change came through (the client id of the caller's token), so a history can say
  "by Anna, through the assistant"; map the ids to names in your application. Reads and denials do not have it.
* **Erasure-proof.** A `[PersonalData]` value is stored sealed under its subject's key and reads as `null` once the subject is
  erased; the rows stay. Tenant erasure deletes the tenant's rows.
* **Reads and denials** from `Tarol.Security` (`Sensitive = true` entries and every refusal) are rows of the same log; refusals
  of anonymous callers are only counted (`tarol.audit.anonymous_denials`). A page is the newest rows of every kind, so refusals can
  fill it: a history of changes asks for `?kind=Created&kind=Changed&kind=Removed` (`AuditQuery.Kinds`).
* **Rebuild.** Row ids are derived from the event and the field: raising `a.Version` rebuilds the same rows from the feed.
* **Retention** of its own: `Tarol:Audit:RetentionDays` (or `a.RetentionDays`), run by the maintenance task `tarol.audit.purge`.

`IAuditLog.Query(query, context, ct)` reads a page for code (the tenant is the caller's). Native-AOT ready: no reflection.

Licence: AGPL-3.0-only, or the owner's commercial licence.
