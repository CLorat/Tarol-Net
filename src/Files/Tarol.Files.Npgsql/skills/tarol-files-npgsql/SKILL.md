---
name: tarol-files-npgsql
description: >-
  Use when Tarol files (Tarol.Files) are stored in PostgreSQL. Covers UseNpgsqlBlobStore, NpgsqlBlobStore, its tables, Script
  for migration tools, ForgetTenant, the erasure participant, SweepNpgsqlFiles (deleting unreferenced files) and the tables of
  files with a scope (AddScopedFiles). Do not create the file tables by hand, read them with SQL or put file bytes into events or your own bytea columns.
---
# Tarol files in PostgreSQL

## Rules
* Register after a key store and `AddFiles()`, and register exactly one blob store:
  `builder.UseNpgsqlStore(connectionString).UseNpgsqlKeyStore().AddFiles().UseNpgsqlBlobStore();`
* The schema defaults to the event store's (`tarol` without one); the data source to the registered `NpgsqlDataSource`.
  Both can be passed: `UseNpgsqlBlobStore(schema: "files", dataSource: p => …)`.
* Tables: `<schema>.files` (one row per file: tenant, id, type, length, SHA-256, sealed key, chunk count) and
  `<schema>.file_chunks` (the ciphertext in 256 KiB `bytea` rows). They hold only ciphertext: read files through `IFileStore`.
* The tables are created on first use and by `TarolStore.Prepare`. With `ensureSchema: false` a migration tool runs
  `new NpgsqlBlobStore(dataSource, schema, ensureSchema: false).Script()` (idempotent).
* A tenant erasure (`IDataSubjects.EraseTenant`) runs the participant `files`, which deletes the tenant's rows
  (`NpgsqlBlobStore.ForgetTenant`).
* Replaced, cleared and deleted streams' files are removed only with `.SweepNpgsqlFiles()`: every hour it deletes files older
  than a day (`Grace`) that no stored state (`streams.state`) refers to. A file only an event or a projection refers to is
  deleted too, so keep the `FileRef` that a view serves in the aggregate's state. A tenant with a `[LoadByReplay]` stream keeps
  all its files unless that stream type is listed in `StreamTypesWithoutFiles` (the sweep logs a warning naming it).
  So does a tenant with a stored state from before a change of the model or a new event version: run
  `store.RebuildStates<T>(ct)` after such an upgrade, or the sweep deletes nothing there.
* Files with a scope (`AddScopedFiles`, skill `tarol-files`) are in `<schema>.scoped_files` (with a picture's `width` and `height`) and `scoped_file_chunks`. `kept_at` is set in the append's
  transaction, so the files must be in the event store's **database** (another schema is fine). The sweep never touches them, their own expiry deletes only
  what no event kept. An application from before gets the tables at its next start; with `ensureSchema: false` run
  `Script()` again before `AddScopedFiles` (without it nothing needs them).
* Swapping providers copies nothing: a `FileRef` whose blob the new provider lacks opens as `None`.

## Example
```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Bike>())
    .UseNpgsqlStore(connectionString)
    .UseNpgsqlKeyStore()
    .AddFiles()
    .UseNpgsqlBlobStore();

// application code is the same for every provider
Result<FileRef> put = await files.Put(context, upload, "image/jpeg", FileRules.Photos, ct);
```

## Common mistakes
| Mistake | What happens |
|---|---|
| `UseInMemoryBlobStore()` and `UseNpgsqlBlobStore()` together | `InvalidOperationException`: register one provider |
| no key store | resolving `IFileStore` throws, naming `UseNpgsqlKeyStore()` |
| a schema with capitals or quotes | `ArgumentException`: a lowercase identifier |
| `ensureSchema: false` without running `Script()` | `PostgresException` 42P01 (relation does not exist) on the first file |
| `SweepNpgsqlFiles()` while a `FileRef` lives only in events or a projection | the file is deleted after the grace; the view answers 404 |
| files with a scope in another database than the events | `InvalidOperationException` at the first save that names one |
| `SweepNpgsqlFiles()` without `UseNpgsqlStore` | `InvalidOperationException` when the host starts |
| deleting rows of `file_chunks` by hand | the download throws (`IOException` for a missing chunk, `CryptographicException` for a changed one) |

## AOT
No reflection; parameters are typed (`NpgsqlParameter<T>`), so a slim data source (`NpgsqlSlimDataSourceBuilder`) is enough.
