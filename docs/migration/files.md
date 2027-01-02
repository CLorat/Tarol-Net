# Files: step FI-A (`Tarol.Files`)

A new family, not a migration: there is no Files code in `CLorat/Tarol`. Design: [files.md](../architecture/files.md) (FI-1 … FI-5)
with the owner's answers of 2026-12-19. This note is the review and migration note of step FI-A. Labels as in the
[conventions](../architecture/conventions.md).

## 1. Scope

The owner's answers for photos in Tarol-Language models:

* PostgreSQL storage (FI-C), **swappable later for another provider such as S3, without migration support** (2026-12-19);
* no personal data (FI-3's subject case, erasure and export come later); online only;
* question 1: the file enters through the change (FI-1 (ii)), no separate upload endpoint;
* question 3: **every file is encrypted**;
* question 4: EXIF stays with the client for now.

FI-A builds the core: `FileRef`, the rules and type sniffing, encryption, the port to a storage provider and an in-memory
provider. No endpoints (FI-B), no database (FI-C), no links, export or skill-level host integration beyond `AddFiles` (FI-D).

## 2. Design: two ports, so the store can be swapped

```
change / view (FI-B) ──► IFileStore            (Tarol.Files: limits, sniffing, hash, encryption)
                              │
                              ▼
                         IBlobStore            (the provider: opaque bytes plus a small header)
                     InMemoryBlobStore (FI-A) · NpgsqlBlobStore (FI-C) · an S3 store (later)
```

* **`IFileStore`** is what application code and the generated endpoints use. Its one implementation, `FileStore`, checks the
  rules, sniffs the type, hashes and encrypts, and only then hands the result to the provider.
* **`IBlobStore`** is the provider port. It stores a `BlobInfo` (tenant, id, content type, length, hash, sealed key, time) and
  the ciphertext, and gives them back. It never sees plaintext or a key, has no rules and no crypto: an S3 provider is a
  `PutObject`/`GetObject`/`DeleteObject` with the header as object metadata.
* **Swapping** is registering another provider. Files written by the old one are not copied (no migration support, the owner,
  2026-12-19): a `FileRef` whose blob the provider does not hold opens as `None`, as a deleted file does.

## 3. API

```csharp
builder.UseInMemoryKeyStore()            // or UseNpgsqlKeyStore(): every file is encrypted, so a key store is required
       .AddFiles()
       .UseInMemoryBlobStore();          // FI-C: UseNpgsqlBlobStore()

Result<FileRef> put = await files.Put(context, stream, "image/jpeg", FileRules.Photos, ct);
Option<Stream> content = await files.Open(context, fileRef, ct);
bool deleted = await files.Delete(context, fileRef.Id, ct);
```

| Type | Role |
|---|---|
| `IFile` | marker of `Id<IFile>` |
| `FileRef(Id<IFile> Id, string ContentType, long Length, string Sha256)` | what an event stores; JSON like any record |
| `FileRules { MaxBytes, Types }`, `FileRules.Photos` | what a member accepts; `Photos`: JPEG, PNG, WebP, ≤ 10 MiB |
| `FileTypes` | the types the sniffer knows (`image/jpeg`, `image/png`, `image/webp`, `image/gif`, `application/pdf`) |
| `FileErrors` | `File.Empty`, `File.TooLarge`, `File.TypeNotAllowed`, `File.TypeMismatch`, `File.TenantErased` |
| `IFileStore`, `FileStore` | the core |
| `IBlobStore`, `BlobInfo`, `InMemoryBlobStore` | the provider port and the in-memory provider |
| `FilesTarolBuilderExtensions.AddFiles`, `UseInMemoryBlobStore` | registration |

## 4. Behaviour

* **Limits** (FI-2): more than `MaxBytes` is `File.TooLarge`, checked while reading (the stream is read up to `MaxBytes + 1`
  bytes, never further); an empty stream is `File.Empty`.
* **Type** (FI-2): sniffed from the first bytes. A type outside `Types` is `File.TypeNotAllowed`; a declared type (the client's
  `Content-Type`, a hint) that disagrees with the sniffed one is `File.TypeMismatch`. `Types` may only name types the sniffer knows
  (`ArgumentException` when the rules are made), so a rule can never accept unchecked content.
* **Refusals** are `Invalid` with one `FieldError` whose field is empty; FI-B sets the member's path. The design note said
  413/415: `ErrorType` has no such statuses, and a form wants a 400 it can place at the input. Decided again in FI-B (§7 question 1).
* **Encryption** (FI-3, tenant case): a random 256-bit file key per file; the content is AES-256-GCM in 64 KiB chunks, nonce = the
  chunk's index, associated data = tenant, file id, index and a last-chunk flag, so chunks can't be reordered, cut off or moved to
  another file or tenant. The file key is sealed (`tdp1.` envelope) with the data key of the reserved subject
  `FileStore.TenantFilesSubject` of the tenant. Erasing the tenant (`IKeyStore.EraseTenant`) makes every file of it unreadable
  at once; `Put` then answers `File.TenantErased` (409) and `Open` answers `None`.
* **Open** returns a stream that decrypts chunk by chunk and throws `CryptographicException` on tampered content. A blob whose
  header disagrees with the `FileRef` (length, type, hash) opens as `None`.
* **Memory**: `Put` buffers the ciphertext (at most `MaxBytes` plus 16 bytes per chunk) before the provider writes it. Streaming
  into the provider can come later without an API change (`IBlobStore.Put` takes a `Stream`).

## 5. Not in FI-A

Endpoints and OpenAPI (FI-B), PostgreSQL (FI-C), signed links, export, a subject per file, expiry and the clean-up of
unreferenced files (FI-D and later), S3, metrics and logs.

## 6. Suppressions

None.

## 7. Open questions

1. ~~FI-B: refusals as 400 with a field or 413/415?~~ Answered by the owner (2026-12-19): **400 with a field** (FI-B §B4).
2. Should `FileRules.Photos` also accept HEIC (iPhone)? A browser that resizes before upload sends JPEG or WebP; not now.

## 8. Skill evaluation checklist (`tarol-files`)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| store a photo a user uploaded | `IFileStore.Put` with `FileRules.Photos`, keep the `FileRef` in the event | storing bytes or base64 in an event; trusting the client's content type |
| read it back | `IFileStore.Open(context, fileRef)`, handle `None` | opening by id across tenants; ignoring `None` |
| register | a key store, `AddFiles()`, one blob store | `AddFiles()` without a key store (startup error); writing to `IBlobStore` directly |
| accept PDFs too | `new FileRules { Types = [FileTypes.Pdf], MaxBytes = … }` | a type the sniffer doesn't know (`ArgumentException`) |

## 9. Verification (SDK 11.0.x, 2026-12-19)

| Command | Result |
|---|---|
| `dotnet build Tarol.slnx` | succeeded, 0 warnings **[verified]** |
| `dotnet format Tarol.slnx --verify-no-changes` | no changes **[verified]** |
| `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration" --ignore-exit-code 8` | 2378 passed, 0 failed; `Tarol.Files.Tests` 37 **[verified]** (no Docker here; Files has no integration tests) |
| `dotnet publish tests/Files/Tarol.Files.AotSmoke -c Release -r linux-x64`, then the binary | 0 IL2xxx/IL3xxx warnings, 8 checks `ok` **[verified]**; the other smoke apps of `eng/aot-smoke.sh` were not rerun |
| `dotnet pack Tarol.slnx -c Release`, `eng/verify-packages.sh` | passed: `Tarol.Files` has `lib/`, `README.md`, `LICENSE`, `NOTICE`, `skills/tarol-files/SKILL.md`; the consumer stores and opens a PNG; `project.assets.json` lists `skills/tarol-files/SKILL.md` **[verified]** |

Checks proven by a deliberate break, each failing one test and restored **[verified]**: the declared-type comparison
(`Put_Should_refuse_a_declared_type_that_disagrees_with_the_content`), the end-of-content check
(`Bytes_after_the_last_chunk_Should_throw`) and the last-chunk flag in the associated data
(`Dropping_the_last_chunk_and_shortening_the_header_Should_throw`, added when the first break of the flag went unnoticed).

---

# Files: step FI-B (endpoints)

Changes that take files and views that serve them, generated by the `[Endpoint]` generator of `Tarol.Changes.AspNetCore`.
The owner's answer of 2026-12-19: a refused file stays **400 with a field error** (not 413/415).

## B1. Scope

* A change or creation input takes a file as a member `FileRef` (required) or `FileRef?` (optional) marked `[File(Types = […],
  MaxBytes = …)]`. The request is `multipart/form-data`; the generated delegate streams each file into `IFileStore.Put` before the
  change runs.
* `IFileView<TAggregate, TSelf>` with `[Endpoint("GET …")]` serves the file an aggregate refers to.
* The OpenAPI document describes both. Not in FI-B: a raw (non-multipart) body for a single file, signed links, `HEAD` and range
  requests, a subject per file (FI-D and later).

## B2. Design decisions

* **Dependency.** `Tarol.Changes.AspNetCore` references `Tarol.Files`, like it references `Tarol.Search` and `Tarol.Queries`: the
  generator's runtime lives in the runtime package (conventions §3), and a separate `Tarol.Files.AspNetCore` would only hold the
  three helpers the generated code calls. `[File]` lives in `Tarol.Files` (a model attribute, like the validation rules).
* **A `FileRef` comes only from an upload.** The binder never reads a `FileRef` from JSON: a client could otherwise name a stored
  file of its tenant by id and hash. So a `FileRef` is a direct constructor member with `[File]`; inside a list, an `Option<T>` or a
  nested record it is an error (TWEB008), as is a member without `[File]`, `[File]` without `Types`, a file route value and a
  capability link with a file.
* **One request.** The JSON of the other members is the part `input` (`application/json`; may be left out when nothing in it is
  required); each file is the part named by its member's JSON name, its `Content-Type` the declared type (a hint). File names are
  ignored. An unknown part is 400 `Unknown` at its name, a repeated one 400 `Multiple`.
* **Order.** The edge (tenant, headers) → each file is checked and stored (`IFileStore.Put` with the member's rules) → the binder
  (JSON members, then the files; a missing required file is `Required`) → the pipeline. Files already stored are deleted when a
  later step fails: another refusal, an invalid input, a failed change, and a replayed `Idempotency-Key` (the first request's files
  are the ones referenced). A crash between storing and committing leaves an unreferenced blob; cleaning those is FI-D.
* **Idempotency.** The key's fingerprint covers method, path, the `input` JSON and each file's SHA-256 (in member order), so the
  same key with another photo is `Idempotency.KeyReused`.
* **Download.** `From(aggregate)` or `From(aggregate, ViewContext)` returns `Option<FileRef>`. The aggregate is loaded and
  authorized like a contextual view (`Read<T>`, `Restricted`, `Sensitive`); `None`, a missing blob and an erased tenant are 404
  `File.NotFound`. `ETag` is the content hash (`"<sha256>"`; 304 for `If-None-Match`), not the version: the file doesn't change
  when the aggregate does.
* **Headers.** `Content-Type` (the sniffed type, stored), `Content-Length`, `X-Content-Type-Options: nosniff`,
  `Content-Security-Policy: sandbox`, `Cache-Control: private, no-cache`, `Vary: Authorization`. `Content-Disposition: inline` for
  images, `attachment` for everything else. The design note had `attachment` unless `Inline = true`; images inline need no flag,
  and a PDF opened inline is the case the sandbox and the attachment avoid.
* **Startup.** `MapChanges` fails when an entry takes or serves files and no `IFileStore` is registered (`AddFiles()`), as it fails
  without a capability check.

## B3. API (public additions, all in `PublicAPI.Unshipped.txt`)

* `Tarol.Files.FileAttribute` (`Types`, `MaxBytes`).
* `Tarol.Changes.AspNetCore.IFileView<TAggregate, TSelf>`.
* `TarolEndpointMetadata.Files` (`IReadOnlyList<FileField>`; empty for entries without files) and the record `FileField(Part,
  Field, Rules, Optional)`; the kind `"file"` for downloads.
* `ChangeEndpoints.Receive`, `FileUpload` (`Json`, `Files`, `Context`, `Options`, `Discard`, `Settle`), `ChangeEndpoints.WriteFile`
  and `ChangeEndpoints.RequireFiles`: called by generated code (`EditorBrowsable(Never)`).
* `FileErrors.NotFound` and `FileErrors.NotFoundCode` (`File.NotFound`, 404).
* Diagnostic `TWEB008` (error): a file member the generator cannot bind.
* `x-tarol-kind: "file"` and `x-tarol-files` in the OpenAPI document; `x-tarol-errors` of a change with files lists the five
  file codes (`File.Empty`, `File.TenantErased`, `File.TooLarge`, `File.TypeMismatch`, `File.TypeNotAllowed`).

## B4. Behaviour (HTTP)

| Request | Answer |
|---|---|
| a file change with a body that is not `multipart/form-data` | 415 |
| the `input` part larger than `ChangeEndpointOptions.MaxBody` | 413 |
| a file too large, of a type not allowed, or whose declared type disagrees with the content, or empty | **400**, the code (`File.TooLarge`, `File.TypeNotAllowed`, `File.TypeMismatch`, `File.Empty`) at the member's JSON path (owner, 2026-12-19) |
| an unknown or repeated part | 400 `Unknown` / `Multiple` at the part's name; no part is read after 100 errors ([rest.md](rest.md) §23) |
| a required file missing | 400 `Required` at the member |
| the tenant's keys erased | 409 `File.TenantErased` |
| a valid request | as any change: 204, 201 (creation, `Location`), 200 for a replayed key |
| `GET` of a file view | 200 with the content, 304, 404 `File.NotFound`, 401/403/404 as any view |

## B5. Not in FI-B

A raw body for one file (`PUT …/photo` with `Content-Type: image/jpeg`), signed links for `<img src>` without a bearer token, range
requests, the browser side (Tarol-Svelte: a photo field and the multipart client), the Tarol-Language `Photo` type.

Open points: a file member whose JSON name is `input` collides with the JSON part (no diagnostic yet; rename the member);
uploads above Kestrel's request limit need the server's `MaxRequestBodySize` raised; an unreferenced blob after a crash between
storing and committing is cleaned up only by FI-D.

## B6. Behaviour changes outside the new API

* **`Tarol.Changes.AspNetCore` depends on `Tarol.Files`** (and through it nothing new: `Tarol.Persistence` was already a
  dependency). Applications without files are unchanged: no entry needs `AddFiles()` unless it takes or serves a file.
* **Tarol.Validations generator**: a `FileRef` member of an `IValidatable` input no longer warns TVAL008; only null is checked
  (a required `FileRef` is `Required` when missing), because the file is checked where it enters. Rule attributes on it are
  refused like on any type without rules. Found by the generator test that compiles the file entries without warnings.
* **The shared OpenAPI transformer** (generated into every application with `Microsoft.AspNetCore.OpenApi`) gained the `file`
  kind and the multipart description; for applications without files its output is unchanged (the three updated snapshots
  differ only in that code).

## B7. Suppressions

None.

## B8. Skill evaluation checklist (`tarol-file-endpoints`)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| a change that sets a photo | `[File(Types = [FileTypes.Jpeg, FileTypes.Png, FileTypes.WebP])] FileRef Photo` on the change record, the `FileRef` in the event | a separate upload endpoint; `string PhotoBase64`; a `FileRef` read from JSON (TWEB008) |
| an optional attachment | `[File(Types = [FileTypes.Pdf])] FileRef? Manual` | `Option<FileRef>` (TWEB008); `[File]` without `Types` |
| serve the photo | `IFileView<Bike, BikePhoto>` with `static Option<FileRef> From(Bike)` and `[Endpoint("GET …")]` | a hand-written `MapGet` that opens the store without the view's authorization |
| a restricted document | `Restricted = true` on the file view, `roles.Role(…).MayRead<Bike, BikeManual>()` | relying on `Read<Bike>` alone |
| register | `AddFiles()`, an `IKeyStore`, `UseInMemoryBlobStore()` (tests) or a provider | forgetting `AddFiles()` (startup error naming it) |
| call it from a client | `multipart/form-data` with `input` and the file parts named like the members | `application/json` (415); expecting 413 for a large file (it is 400 at the member) |

## B9. Verification (SDK 11.0.x, 2026-12-19)

| Command | Result |
|---|---|
| `dotnet build Tarol.slnx` | succeeded, 0 warnings **[verified]** |
| `dotnet format Tarol.slnx --verify-no-changes` | no changes **[verified]** |
| `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration" --ignore-exit-code 8` | 2411 passed, 0 failed **[verified]**; new: `Tarol.Changes.AspNetCore.Files.Tests` 27 (endpoints, OpenAPI, skill example), generator tests +5 (snapshot `files`, compile without warnings, TWEB008 ×2, file view factories), validation generator +1. No Docker here; FI-B has no integration tests |
| `TAROL_ACCEPT_SNAPSHOTS=1` | new snapshot `files`; `lists`, `openapi` and `topics` changed only in the shared OpenAPI transformer's file and multipart code (reviewed) **[verified]** |
| `dotnet publish tests/Changes/Tarol.Changes.AspNetCore.Files.AotSmoke -c Release -r linux-x64`, then the binary | 0 IL2xxx/IL3xxx warnings, 7 checks `ok` (upload, download, ETag, 304, a 400 refusal, nothing left behind, the document) **[verified]** |
| `Tarol.Changes.AspNetCore.AotSmoke` (in memory) | 0 IL warnings, all checks passed **[verified]**; the other smoke apps of `eng/aot-smoke.sh` were not rerun |
| `dotnet pack Tarol.slnx -c Release`, `eng/verify-packages.sh` | passed; `Tarol.Changes.AspNetCore` ships `skills/tarol-file-endpoints/SKILL.md` and depends on `Tarol.Files` **[verified]** |
| `eng/public-api.py update` | `Tarol.Files` +8 lines, `Tarol.Changes.AspNetCore` +33 lines, generated **[verified]** |

Checks proven by a deliberate break, each failing a test and restored **[verified]**: the replay clean-up in `FileUpload.Settle`
and the files' hashes in the idempotency fingerprint (`A_replayed_idempotency_key_Should_keep_the_first_files_only`), the
clean-up after a refusal (`A_refused_file_after_a_stored_one_Should_delete_the_stored_one`, `An_unknown_or_repeated_part_Should_be_400`),
the generator's refusal of a `FileRef` that would come from JSON (`TWEB008_a_file_reference_never_comes_from_the_json`), and the
skill example against the tested domain (`The_skill_records_Should_be_the_tested_ones_verbatim`).

---

# Files: step FI-C (PostgreSQL)

The package `Tarol.Files.Npgsql`: the provider `NpgsqlBlobStore` behind the `IBlobStore` port of FI-A, in the event store's
database (the owner, 2026-12-19: PostgreSQL, swappable later for another provider without migration support).

## C1. Scope

* `NpgsqlBlobStore : IBlobStore` with `Script()`, `Prepare`, `ForgetTenant` and `ChunkSize`; `UseNpgsqlBlobStore(schema,
  dataSource, ensureSchema)`; the erasure participant `files`.
* Not in FI-C: deleting the files of deleted streams or files no event refers to any more (FI-D, it needs the references), a
  subject per file (FI-3's first case, not in scope), streaming the upload into the database (`FileStore.Put` still buffers the
  ciphertext, FI-A §4).

## C2. Design decisions

* **Two tables.** `<schema>.files` (tenant, id, content type, length, SHA-256, sealed key, created at, chunk count, stored bytes;
  primary key `(tenant, id)`) and `<schema>.file_chunks` (tenant, id, index, `bytea`; `ON DELETE CASCADE` from `files`,
  `STORAGE EXTERNAL` because ciphertext does not compress). Rows of 256 KiB rather than one `bytea` per file: a download reads one
  row per query, so it holds no connection between chunks and at most one chunk in memory, and no value comes near PostgreSQL's
  1 GB limit. Large objects (`lo_*`) were not used: they live outside the tenant's rows, need their own clean-up
  (`vacuumlo`) and are not deleted by `DELETE`.
* **The provider chunk is independent of the cipher chunk** (64 KiB plus tag): the provider sees opaque bytes, as an S3 store would.
* **One transaction per file.** The header row goes first (a duplicate id is a unique violation, rethrown as
  `InvalidOperationException` like `InMemoryBlobStore`), then the chunks, then the chunk count. A failed upload leaves nothing.
  `Open` only sees completed rows (`chunks IS NOT NULL`, a second guard next to the transaction).
* **Tenant in every query**, including the chunk reads.
* **A file deleted while it is read** throws `IOException` at the first missing chunk instead of ending the stream early (the
  decryption would also fail on a cut-off stream, but the message names the cause).
* **Schema.** Created on first use (once per store, retried after a failure) and registered as the `StorePreparation` `files`, so
  `TarolStore.Prepare` creates it for a seed; no hosted service. `ensureSchema: false` leaves it to a migration tool
  (`Script()`, idempotent). The default schema is the event store's (`NpgsqlAggregateStore.Schema`), else `tarol`, like
  `UseNpgsqlAudit`.
* **Erasure.** A tenant erasure deletes the tenant's rows (`ForgetTenant`, participant `files`); a subject erasure does nothing,
  since files carry no personal data yet.
* **One provider.** `UseNpgsqlBlobStore` throws when another `IBlobStore` is registered, like `UseInMemoryBlobStore`.

## C3. API (public additions, all in `PublicAPI.Unshipped.txt`)

| Type | Members |
|---|---|
| `NpgsqlBlobStore` | ctor `(NpgsqlDataSource, string schema = "tarol", bool ensureSchema = true)`, `Schema`, `Script()`, `Prepare(ct)`, `Put`, `Open`, `Delete`, `ForgetTenant(tenant, ct) → int`, `const ChunkSize = 262144` |
| `NpgsqlFilesTarolBuilderExtensions` | `UseNpgsqlBlobStore(this TarolBuilder, string? schema = null, Func<IServiceProvider, NpgsqlDataSource>? dataSource = null, bool ensureSchema = true)` |

No behaviour change outside the new package.

## C4. Suppressions

One, in a test: `CA1849` around the synchronous `Stream.CopyTo` in `The_synchronous_Read_Should_return_the_same_bytes`, whose
subject is the synchronous path.

## C5. Skill evaluation checklist (`tarol-files-npgsql`)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| store photos in PostgreSQL | `.UseNpgsqlKeyStore().AddFiles().UseNpgsqlBlobStore()` | a `bytea` column of its own; bytes in an event; `UseInMemoryBlobStore()` as well (throws) |
| a separate schema or database | `UseNpgsqlBlobStore(schema: "files", dataSource: p => …)` | a schema with capitals or quotes (`ArgumentException`) |
| a migration tool owns the DDL | `ensureSchema: false` and `NpgsqlBlobStore.Script()` | hand-written `CREATE TABLE` statements |
| erase a tenant | `IDataSubjects.EraseTenant` (the participant `files` deletes the rows) | `DELETE` by hand; expecting a subject erasure to delete files |
| read a file | `IFileStore.Open` | `SELECT` from `file_chunks` (ciphertext) |

## C6. Verification (SDK 11.0.x, 2026-12-19)

| Command | Result |
|---|---|
| `dotnet test --project tests/Files/Tarol.Files.Npgsql.IntegrationTests` (PostgreSQL 17 in Testcontainers, `dockerd` started) | 27 passed **[verified]**: round trip through `FileStore`, six chunk boundaries (0, 1, 256 KiB − 1, 256 KiB, 256 KiB + 1, 512 KiB, written by a stream that returns 1000 bytes per read), the synchronous read, a duplicate id, a failed upload, another tenant, delete with cascade, delete while reading, `ForgetTenant`, a changed chunk (`CryptographicException`), `Script` twice, `ensureSchema: false`, schema names ×3, the registration (README and skill chain, default schemas, one provider either way, the participant, the preparation) |
| `dotnet build Tarol.slnx` | succeeded, 0 warnings **[verified]** |
| `dotnet format Tarol.slnx --verify-no-changes` | no changes **[verified]** |
| `dotnet test --solution Tarol.slnx -- --filter-not-trait "Category=Integration" --ignore-exit-code 8` | 2411 passed, 0 failed **[verified]** (FI-C adds integration tests only) |
| `dotnet pack Tarol.slnx -c Release`, `eng/verify-packages.sh` | passed; `Tarol.Files.Npgsql` ships `README.md`, the XML docs and `skills/tarol-files-npgsql/SKILL.md`, and depends on `Tarol.Files` and `Tarol.Persistence.Npgsql` **[verified]**. No package consumer project, like `Tarol.Audit.Npgsql` |
| `eng/public-api.py update` | `Tarol.Files.Npgsql` +13 lines, generated **[verified]** |
| `dotnet publish tests/Files/Tarol.Files.Npgsql.AotSmoke -c Release -r linux-x64`, then the binary with `TAROL_PG` (PostgreSQL 17 in Docker) | 0 IL2xxx/IL3xxx warnings, 5 checks `ok` (the DDL, store, read back over three chunks, delete, tenant erasure) **[verified]** |

Checks proven by a deliberate break, each failing a test and restored **[verified]**: filling each chunk across short reads
(one `ReadAsync` per chunk failed four boundary cases), the tenant in `Open` (`Another_tenant_Should_neither_open_nor_delete_the_blob`)
and the missing-chunk error (`A_blob_deleted_while_it_is_read_Should_throw_IOException`).

---

# Files: step FI-D (signed links)

Signed links to the content of a file view (files.md FI-4), for `<img src>` and downloads that cannot send a bearer token,
which the Tarol-Svelte photo field needs. Built in `Tarol.Changes.AspNetCore` and its generator; no new package.

## D1. Design decisions

* **The link comes from the file view.** `GET <file view>?link` runs the same load and authorization as the download
  (`Read<T>`, `Restricted`, tenant) and answers `{"url", "expiresAt"}` with `Cache-Control: no-store`. No second generated
  route, so nothing new to authorize; the OpenAPI document gets the `link` query parameter, a second `200` media type
  (`application/json`) and `x-tarol-file-link: {"parameter": "link"}`.
* **The link route** `GET /tarol/files/{tenant}/{id}?t=&n=&h=&exp=&sig=` is mapped by the generated `MapChanges()` when the
  application has a file view (endpoint name `<names>TarolFileLink`, so a second mapping in a route group gets its own route and
  links), anonymous, and left out of the OpenAPI document. File views find it by name through `LinkGenerator`, so `PathBase`
  and route groups are honoured.
* **What is signed.** HMAC-SHA256 over `tarol-file-link-1`, tenant, file id, content type, length, SHA-256 and expiry (Unix
  seconds), base64url. The link carries the whole `FileRef`, so `IFileStore.Open` checks the stored header against it as for a
  download and `Tarol.Files` needs no change. Verification compares with every key in fixed time.
* **Keys** (`FileLinkOptions.Keys`, configuration `Tarol:Files:Links:Keys:0`): at least 32 UTF-8 bytes each; the first signs,
  every one verifies (a rotation keeps the old key second until its links expired). No key, or a short one, throws
  `InvalidOperationException` when a link is asked for; downloads without links need no key. Every instance needs the same keys.
* **Lifetime** 5 minutes by default (`FileLinkOptions.Lifetime`), the design's default; the content answer carries
  `Cache-Control: private, max-age=<seconds left>`, so a browser keeps the image while the link lives.
* **Answers.** A malformed, changed or foreign link: 403 `File.LinkInvalid` (no hint which part was wrong). Expired: 410
  `File.LinkExpired` (the client asks the view again). Deleted file or erased tenant: 404 `File.NotFound`. `If-None-Match`: 304.
* **Owner question 5** (lifetime, `Sensitive` views) is answered by these defaults, which the owner accepted on 2026-12-19: the
  lifetime is configurable, and a link is created only through the view, so a `Sensitive` view records the read when the link
  is created, not when it is fetched (the link request passes the view's `ReadScope` with `Sensitive` to the same load
  **[verified by reading]**).

## D2. API (public additions, all in `PublicAPI.Unshipped.txt`)

| Type | Members |
|---|---|
| `FileLinkOptions` | `Keys`, `Lifetime` (5 minutes), `const MinKeyLength = 32` |
| `FileLink` | record `(string Url, DateTimeOffset ExpiresAt)`, the answer's shape |
| `ChangeEndpoints` | `FileLinkPattern`, `FileLinkInvalidCode`, `FileLinkExpiredCode`, `MapFileLinks(app, name)` (for generated code) |
| `TarolEndpointMetadata` | `FileLink` (the link route's endpoint name on a file view) |

**Behaviour change:** a file view answers JSON instead of the content when the query has `link`. The shared OpenAPI transformer
(generated into every application) gained the file view's `link` parameter; applications without file views see no difference
(the `lists`, `openapi` and `topics` snapshots changed only in that code).

## D3. Not in FI-D: the clean-up needs a decision (decided: option 1, see FI-F)

A replaced photo, a cleared optional file and the files of a stream deleted by retention stay stored: no code deletes a blob
once a change committed it. Finding what is unreferenced means deciding what counts as a reference, which decides what users
lose, so it is left to the owner:

1. **Current state only** (recommended): a file is referenced while a current aggregate state holds its `FileRef`; a sweep
   deletes blobs older than a grace period (e.g. a day) that no state refers to. Simple; history views that show an old photo
   from an event lose it.
2. **Any event**: a file is kept while any event of a live stream holds it; only retention (a deleted stream) frees it. Keeps
   history, frees little.
3. **Explicit**: the application deletes a file in its change (`IFileStore.Delete`) when it replaces it. No sweep, easy to forget.

Export of files (FI-5) stays out with personal data (the owner, 2026-12-19).

## D4. Suppressions

None.

## D5. Skill evaluation checklist (`tarol-file-endpoints`, additions)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| show the photo in `<img>` | `GET …/photo?link`, then `src = url`; ask again after `expiresAt` (410) | putting the bearer token in the query; an anonymous file view |
| configure links | `services.Configure<FileLinkOptions>(configuration.GetSection("Tarol:Files:Links"))`, a key of ≥ 32 bytes, the same on every instance | a key in source code; a different key per instance (403 elsewhere) |
| rotate the key | the new key first, the old second, remove the old after the lifetime | replacing the key at once (open links break, 403) |

## D6. Verification (SDK 11.0.x, 2026-12-19)

| Command | Result |
|---|---|
| `dotnet test --project tests/Changes/Tarol.Changes.AspNetCore.Files.Tests` | 39 passed **[verified]**; new: `FileLinkTests` 11 (content without a principal and 410 after the lifetime, authorization to create, four changed parameters, another tenant, key rotation, deleted file, 304, missing keys) and the OpenAPI link test |
| `TAROL_ACCEPT_SNAPSHOTS=1` (generator tests) | `files` (the link route and `FileLink` metadata), `lists`, `openapi`, `topics` (the shared transformer's link code), reviewed **[verified]** |
| `dotnet publish tests/Changes/Tarol.Changes.AspNetCore.Files.AotSmoke -c Release -r linux-x64`, then the binary | 0 IL2xxx/IL3xxx warnings, 9 checks `ok` (new: a link serves the photo without a principal, a forged link 403) **[verified]** |
| `eng/public-api.py update` | `Tarol.Changes.AspNetCore` +26 lines, generated **[verified]** |

Checks proven by a deliberate break, each failing a test and restored **[verified]**: the content type in the signature
(`A_changed_link_Should_be_403(t)`), the expiry (`A_link_Should_serve_the_content_without_a_principal_until_it_expires`) and
verifying with every key (`A_link_signed_with_the_old_key_Should_still_work_during_a_rotation`).

---

# Files: step FI-F (sweep)

The owner's choice of 2026-12-19 for D3: **option 1, current state only**. A file lives while a current aggregate state
refers to it; a sweep deletes the others after a grace period. Built in `Tarol.Files.Npgsql`, opt-in.

## F1. Design decisions

* **Opt-in**: `.SweepNpgsqlFiles(o => …)` registers a hosted service. Without it nothing is deleted. It deletes data, and an
  application that keeps a `FileRef` only in events or a projection (a history view) would lose those files.
* **References** are read from the event store's `streams.state` in the same database, in one statement: every JSON object with
  an `id` and a `sha256` member (any letter case of these names: PascalCase, camelCase or snake_case options), at any depth
  (`jsonb_path_query` with `$.**`), so a `FileRef` in a list or a nested record counts. A stream deleted by retention has no
  row, so its files become unreferenced.
* **When the sweep can't see a tenant's references, it deletes none of that tenant's files.** Two cases block a tenant:
  * a stream without a stored state (`[LoadByReplay]`) whose type is not listed in `StreamTypesWithoutFiles`;
  * a state that is not a JSON object.

  Since 2027-01-01 also a state of another version of the model ([below](#the-sweep-keeps-the-files-of-states-of-another-version-of-the-model-n-69-2027-01-01)). `SweepBlockers` lists them, and the service logs each pair once per process, at warning level.
* **Grace** 1 day by default. It covers uploads whose change hasn't committed yet and links to a photo that was just replaced.
* **Interval and batch:** every hour by default; the first run is one interval after the start. Up to 1000 files per statement,
  repeated until fewer are deleted. A failed run is logged, and the next interval tries again.
* **Instances:** several instances may sweep at the same time, because the `DELETE` is idempotent.
* **Not seen:** a `FileRef` member marked `[PersonalData]` is sealed in the state, so the sweep cannot see it. Personal data in
  files is out of scope (the owner); this is listed as a limit.
* **In-memory provider:** no sweep. It is for tests.
* **Cost:** each run reads every stored state once. That is fine for an hourly job on moderate stores; a reference table
  written with the commit would be the next step if it is not.

## F2. API (public additions, all in `PublicAPI.Unshipped.txt`)

| Type | Members |
|---|---|
| `NpgsqlFileSweepOptions` | `Grace` (1 day), `Interval` (1 hour), `Batch` (1000), `StreamTypesWithoutFiles` |
| `NpgsqlBlobStore` | `Sweep(storeSchema, olderThan, batch, withoutFiles, ct) → int`, `SweepBlockers(storeSchema, withoutFiles, ct)` |
| `NpgsqlFilesTarolBuilderExtensions` | `SweepNpgsqlFiles(this TarolBuilder, Action<NpgsqlFileSweepOptions>? configure = null)` |

No behaviour change without `SweepNpgsqlFiles()`.

## F3. Suppressions

* `CA1031` around the sweep service's catch-all: a failed run must not stop the host.
* `CA1822` on an empty `On` handler of a test aggregate.

## F4. Skill evaluation checklist (`tarol-files-npgsql`, additions)

| Task | Expected | Mistakes to avoid |
|---|---|---|
| delete replaced photos | `.SweepNpgsqlFiles()` after `UseNpgsqlBlobStore()`, the `FileRef` kept in the aggregate's state | deleting rows by hand; a `FileRef` only in events (deleted after a day) |
| a `[LoadByReplay]` ledger blocks the sweep (warning) | `o.StreamTypesWithoutFiles.Add("<stream type>")` when it never holds a file | lowering `Grace` to zero |

## F5. Verification (SDK 11.0.x, 2026-12-19)

| Command | Result |
|---|---|
| `dotnet test --project tests/Files/Tarol.Files.Npgsql.IntegrationTests` (PostgreSQL 17, Testcontainers) | 34 passed **[verified]**. The 7 new ones: replaced, cleared and never-committed files go only after the grace, while current, listed and nested ones stay; another tenant; a `[LoadByReplay]` stream blocks until declared; a non-object state blocks; the real state's JSON shape; batches repeat; registration |
| `dotnet publish tests/Files/Tarol.Files.Npgsql.AotSmoke`, then the binary with `TAROL_PG` | 0 IL warnings, 6 checks `ok` (new: the sweep) **[verified]** |
| `eng/public-api.py update` | `Tarol.Files.Npgsql` +12 lines, generated **[verified]** |

Checks proven by a deliberate break, each failing a test and restored **[verified]**:
* the blockers (two tests);
* the grace (`The_sweep_Should_delete_replaced_cleared_and_never_committed_files_past_the_grace_only`);
* the recursive path. With `$.*`, PostgreSQL's lax mode still unwrapped the top-level list, so the break went unnoticed until
  a `FileRef` nested in a record was added to that test.

# TWEB008 finds every `FileRef` the JSON can set (security review, Dec 25, 2026)

* **Finding** (CWE-20): the check that a `FileRef` never comes from a request's JSON looked at the constructor parameters of nested
  records, to a depth of four. `record Proof(string Kind) { public FileRef? Doc { get; init; } }` was bound from the JSON with an id the client
  chose. `FileStore.Open` also needs the stored file's hash, which limits what a forged reference can open.
* **Change** (generator, no runtime change): `HoldsFileRef` follows constructor parameters, settable properties (inherited, `[JsonInclude]`),
  classes as well as records, dictionaries and types derived from a collection, and `[JsonDerivedType]`, at any depth. The settable members are
  those of TVAL012 (`JsonMembers.cs`, compiled into both generators).
* **Upgrade**: an input that is now reported (TWEB008, error) makes the file a direct `[File]` member of the change, or marks the
  property `[JsonIgnore]` when only code sets it.
* **Tests**: `GeneratorTests.TWEB008_a_nested_file_reference_…` (8 shapes) and `TWEB008_is_silent_where_…` (3).

# The sweep keeps the files of states of another version of the model (N-69, 2027-01-01)

The sweep (FI-F) reads the files' references in `streams.state`. A state whose `schema` isn't the aggregate's is not what a load returns: the load replays the events. If the replay names another file, by an
upcast or because a member is new, the sweep saw only the old one and deleted the file the aggregate refers to **[verified]**. With the schema of [persistence.md](persistence.md) §46 that
happens with a new event version too.

* **Behaviour**: a state of another schema than the application's blocks its tenant, as a stream without a state does: no file of the tenant is deleted, and the service logs the stream type once
  per process. A type in `StreamTypesWithoutFiles` doesn't block. A stream type that the application doesn't know blocks nothing, as before: its state counts as it is.
* **Upgrade**: run `RebuildStates<T>()` after every change that gives an aggregate another `StateSchema`. Without it the sweep deletes nothing for a tenant until each of its old streams of that type has its next
  commit: storage grows, nothing is lost. An instance with an earlier Tarol beside it still sweeps without the check: rebuild before a file that only an upcast names is older than `Grace`, or stop it.
* **Not seen**: what `StateSchema` doesn't see either, another result of an upcaster without a new version.
* **API**: `NpgsqlBlobStore.Sweep` and `SweepBlockers` with `stateSchemas` (`EventCodec.StateSchemas`, new in `Tarol.Persistence`); the service passes them. The overloads without them are as they were.
* **Tests**: `SweepTests`, a state from before an upcast to another file, before and after `RebuildStates`: without the check the file was deleted; and a type without files.
* **Suppressions**: none.

---

# Files: step FI-G (pictures of a text, 2027-01-01)

A text shows pictures that are uploaded before it is saved and that its old versions go on showing. `FileRef` members (FI-B) can't do that: the file
arrives with the change, and the sweep (FI-F) looks only at the current state.

## G1. Scope

Built: files with a scope and an uploader, the mark "kept" in the event's transaction, the expiry, the check and cleaning of pictures, and the answer to a GET.
Not built: endpoints (the rights are the application's), a check of the text itself (Tarol.RichText asks `known`), reading a GIF, making small versions.

The owner's answer 4 of FI-A (the EXIF is the client's) still holds for `FileRules.Photos`; the server removes it where the rules have `Picture`.

What the code said before: a key store exists already (`UseNpgsqlKeyStore()`, `UseInMemoryKeyStore()`), and the headers of a file's answer too
(`WriteContent`, `CacheHeaders`), but only for a file view, which knows nothing but the aggregate's id. So no new key store, and one method for the answer.

## G2. Design decisions

* **Two tables of their own,** `scoped_files` and `scoped_file_chunks`, not new columns in `files`. An instance of the earlier version that still runs, or comes back,
  sweeps `files` only and would delete a kept picture after a day; it never sees these. `IFileStore` answers for none of them either.
* **The scope is a text the application makes** (1 to 400 characters), compared as it is written. The store never asks who may: it has one rule of its own, *kept, or
  yours*, in one SQL condition that reading, using and deleting share.
* **The mark belongs to the commit.** `KeepFiles<TAggregate, TEvent>` says which files an event names. The stores got a small hook for it ([persistence.md](persistence.md) §45).
  A projection or a reaction would mark later, and the expiry could win in between; a call by the application beside the save could be forgotten or outlive
  a refused save.
* **A name that can't be used refuses the commit** (409 `File.NotUsable`), one answer for not there, expired, another scope and somebody else's: an event never names a
  file that is gone, and a guessed id tells nothing.
* **Order of locks:** the files of a commit are locked by scope and id, kept ones too. Two saves never wait for each other in a circle, and no file is deleted under
  a save. The expiry skips what is locked.
* **Expiry on by default** (unlike the sweep): it deletes only what no event ever named. At the start and every hour; the age is counted on the application's clock, the
  wait on the infrastructure's. At least one `KeepFiles` is required, or everything would go.
* **Each module says what its events keep, the host says once where files are.** `KeepFiles` is on `IServiceCollection`, because a module registers itself there and can't
  ask who else has files; the order doesn't matter, because everything is read from the container at the first commit. It is the only way to say it: an
  option of `AddScopedFiles` would be a second one that a module can't use. Two checks at the start: modules that keep files without `AddScopedFiles`, and `AddScopedFiles`
  without a `KeepFiles`. The first could store no file, the second would delete every one after its time. `TarolStore.Prepare` makes the first check too, for a program that
  fills the store and starts no host: its events would name files that nobody keeps, and the host beside it would delete them.
* **The same event named twice counts twice.** One event may hold two texts, and then two parts that know nothing of each other name it, often with different
  scopes. Refusing that would need them to agree. Nothing goes wrong by a repetition: an id counts once in a scope, and keeping a file again changes nothing.
* **A picture's size comes from the server.** Cleaning reads it anyway. It is stored as browsers show it, tried with the three of Playwright: 5 to 8 of the
  eight turnings swap width and height of a JPEG and a PNG, and no browser turns a WebP. Its turning stays in the file all the same, for programs that do turn it.
  It isn't in `FileRef`, which is in the events of released versions, but beside it in `StoredFile`, and for a provider beside `BlobInfo`. A picture stored without `FileRules.Picture` is
  measured too (one more pass over the file, only here, not in `IFileStore.Put`), and a GIF by its first ten bytes: who asks for a size shouldn't have to know which rules let the file in.
  No size: another file, or a picture whose file is broken, which only such rules store.
* **Wrong registration stops the start:** in-memory files with events in PostgreSQL, or the other way round, would never be kept. Two different databases can't be told
  apart at the start; the first save fails with a message that says so.
* **Pictures are read, not decoded.** One pass over the file, a few headers by hand, no image library. What is kept is a list of known pieces; everything unknown goes,
  so the next maker's segment goes too. An unknown piece that the format calls necessary is a broken file.
* **The turning** is written as an EXIF block with one entry. Without it, pictures of a phone would lie on their side. One that stands behind a PNG's picture goes: no browser
  reads it there, and moved to the front it would turn what nobody saw turned.
* **The colour profile stays:** without it the colours change. It describes the camera's or the screen's colours, never the photo.

## G3. API (public additions, all in `PublicAPI.Unshipped.txt`)

| Type | Members |
|---|---|
| `IScopedFileStore`, `ScopedFileStore` | `Put` → `StoredFile`, `Open` → `Option<ScopedFile>`, `Usable` → `StoredFile`s, `Delete`; `MaxScopeLength`, `UploaderOf(context)` |
| `StoredFile`, `PictureSize` | `(FileRef File, PictureSize? Size)`, `(int Width, int Height)` |
| `ScopedFile`, `KeptFiles` | `(FileRef File, PictureSize? Size, bool Kept, Stream Content)`, `(string Scope, IEnumerable<Id<IFile>> Files)` |
| `ScopedFileOptions` | `Expiry` (7 days), `Interval` (1 hour), `Batch` (1000) |
| `FilesServiceCollectionExtensions`, `FileKeepers` | `KeepFiles<TAggregate, TEvent>(files)`; `Kept(commit)`, what all modules keep, for providers |
| `IScopedBlobStore` | the provider's port; `InMemoryBlobStore` and `NpgsqlBlobStore` implement it |
| `FilesTarolBuilderExtensions` | `AddScopedFiles(configure = null)` |
| `FileRules`, `PictureRules` | `FileRules.Pictures`, `FileRules.Picture`; `MaxPixels`, `DefaultMaxPixels` |
| `FileErrors` | `PictureBroken`, `TooManyPixels`, `NotUsable`, `NoUploader` and their codes |
| `InMemoryBlobStore` | `ScopedCount` |
| `ChangeEndpoints` | `WriteScopedFile(http, file)` |

## G4. Behaviour

* **Nothing changes without `AddScopedFiles` or `FileRules.Picture`**, except that the two tables are created, empty, with the others. `Script()` has them; with
  `ensureSchema: false` run it again before `AddScopedFiles`. An application that never adds it needs no run: nothing asks for the tables, and a tenant's
  erasure leaves them out where they don't exist. The script only adds. Instances that start together upgrade one after the other: the script changes `file_chunks`
  first, and that lock is held to its end.
* A database that a build of this step without the picture's size has made (never released) has a `scoped_files` without `width` and `height`: drop the two tables.
* `ForgetTenant` deletes and counts a tenant's files of both kinds.
* A file is read whole into memory, as before, and a picture's cleaned copy beside it: at most three times `MaxBytes` with the ciphertext, cleared afterwards (since FI-H below: twice, one picture at a time).
* Kept: JPEG tables, frame, scans, JFIF without its small picture, Adobe's colour mark, ICC; PNG `IHDR PLTE IDAT IEND tRNS cHRM gAMA iCCP sBIT sRGB cICP mDCV cLLI bKGD
  pHYs acTL fcTL fdAT`; WebP `VP8 VP8L VP8X ALPH ANIM ANMF ICCP`. Further pictures behind a JPEG's end (HDR maps, portrait depth) go.
* Refused as broken: cut files, a JPEG without an end mark, wrong PNG checksums, two frames, a WebP whose picture isn't the size of its canvas. In an
  animation the frames' pixels together are limited as well.

## G5. Limits

* **A scope's files are not deleted with a stream that a retention deletes, and there is no call that lists or deletes a whole scope.** `Delete` needs each file's
  id, and the ids of pictures that only old versions show are in the events alone. So read them from all events of the stream *before* it goes, and delete
  them one by one. After a retention (`[Retention]`) only an application that holds the ids itself can name them; else the files stay, kept, until the tenant is
  erased. A `DeleteScope(context, scope)` would close this; it is a new API and the owner's decision.
* An event that names a deleted file again is refused.
* A size is what the file says, not what is drawn: no picture is decoded. If a file lies, the page keeps a place of the wrong size free, nothing worse. Browsers differ for two
  kinds: WebKit (Playwright's, on Linux; Safari itself wasn't tried) doesn't turn a PNG, Chromium and Firefox do; and a GIF whose first frame is larger than the GIF says
  is larger in all three, each in its own way (a GIF87a also with a smaller one). `FileRules.Picture` takes no GIF. A JPEG without its end mark has no size, though browsers show it.
* A program that saves events without starting a host and without `TarolStore.Prepare` isn't checked: without a blob store nobody marks the files its events name.
* The uploader's id stays in the row after the file is kept, like the actor's in the events.
* `KeepFiles` gets the aggregate's id, not that of an entity inside it; an entity's event names it itself if the scope needs it.
* How much one person uploads within the 7 days isn't limited here: limit the endpoint's rate.
* In the in-memory store a part's refusal doesn't take back what an earlier part wrote ([persistence.md](persistence.md) §45).

## G6. Suppressions

* `CA1031` around the expiry's catch-all: a failed run must not stop the host (as FI-F).
* `CA1822` on an empty `On` handler of a test aggregate.

## G7. Skill evaluation checklist

| Skill | Task | Expected | Mistakes to avoid |
|---|---|---|---|
| `tarol-files` | pictures in a formatted text | `KeepFiles` in the module, `AddScopedFiles` in the host, `FileRules.Pictures` | `IFileStore` and the sweep (old versions lose their pictures); marking in a reaction |
| `tarol-files` | limit a photo's pixels, remove its place | `Picture = new()` in the rules | an image library; drawing it anew |
| `tarol-file-endpoints` | the endpoints for them | the application's right first, then `Put` / `Open`, `WriteScopedFile` | 403 for another scope; headers by hand; signed links |
| `tarol-files-npgsql` | "why is my picture gone after a week?" | no event named it: `KeepFiles` for every event that does | a longer `Expiry` as the remedy |

## G8. Verification (SDK 11.0.x, 2027-01-01)

* **[verified]** `Tarol.Files.Tests` (146): `PictureCleanerTests` over eight real pictures (JPEG, progressive JPEG, PNG, animated PNG, WebP, lossless, animated and simple WebP): the pieces left, no word
  of the camera's data, the compressed bytes unchanged, every turning 1 to 9 in both byte orders, cut at every length, 20,000 damaged versions of each (never an
  exception, what is accepted reads again and comes out the same), 10 MiB of nothing in one pass with under 64 KiB allocated; `ScopedFileTests` on the in-memory store,
  with two modules before and after the host's call that name the same event, and both checks at the start. The sizes of the eight pictures are the ones browsers show.
* **[verified]** by hand, not in the tests: 37 pictures in Chromium, Firefox and WebKit (Playwright 1.66.1, Linux), as they came and, but for the GIFs, cleaned: JPEG, PNG and WebP with the turnings 1, 3, 5, 6 and 8,
  the eight of the tests, and GIFs of both versions with six sizes. The size is the browser's but for what G5 names.
* **[verified]** `Tarol.Files.Npgsql.IntegrationTests` (49, PostgreSQL 19 in Testcontainers): the mark and the event have the same transaction id; a save beside the expiry and beside a deletion;
  40 saves of the same files at once; two modules that name the same event, one file and two scopes; the sweep of FI-F leaves them; another tenant with the same scope and user id; the tables of 0.8.0 with a file in them,
  upgraded by the start and, with `ensureSchema: false`, as they are.
* **[verified]** `Tarol.Changes.AspNetCore.Files.Tests`: the skill's endpoints, verbatim, with the size in the upload's answer; a web host that refuses to start without `AddScopedFiles`. Both smoke apps published with Native AOT, 0 IL warnings.
* **[verified]** by hand, not in the tests: 15 pictures (up to 4000 × 3000, CMYK, grey, 16 bit, palette) decoded with Pillow before and after: the same pixels, the same turning, the same
  profile, no other EXIF entry. Cleaning the 4 MB JPEG took 2 ms.
* **[verified]** broken on purpose, each found by a test and restored: PostgreSQL: the expiry ignores the mark, the uploader or the scope isn't asked, no `SKIP LOCKED`, no order of locks, the
  commit's parts not asked, a refusal that commits, the tenant's erasure without the new table. In memory: the same four, the check at the start, the expiry at the start.
  Pictures: the turning lost, every segment kept, no pixel limit, frames not counted, no checksum, a missing check of a length, a frame with a larger picture in it, `Put` without cleaning.
  Modules: only the first or the last one counts, only the first scope or the last event, an id counted twice, a scope not checked, another aggregate's asked, no check at the start
  or in `Prepare`, `AddScopedFiles` twice or without a `KeepFiles`. Sizes: not turned, a WebP turned, turned one value too early or late, not stored, width and height swapped, missing
  in `Open` or `Usable`, in both stores.
  Also: the tenant not asked, the erasure on the tables of 0.8.0, a failed run of the expiry that stops the host, an answer without its cache headers.

---

# Files: step FI-H (uploads that keep memory small, 2027-01-01)

Checked with the .NET SDK of `global.json`. Labels as above.

## H1. Why

`FileSealer.Seal` read the request's body itself, into pooled buffers of up to three times `MaxBytes`. Two things followed: a burst of large pictures needed 20 to 30 MB each, all at once, and
the pool kept what it had given; and an application that limited the number of seals itself held its place for as long as the slowest phone took to send.

Measured **[verified]**: a Release host in `aspnet:11.0`, two CPUs, pictures of 9.8 MB (PNG), a blob store that reads and forgets, so only this package is measured.

| Container | Load | Before | After |
|---|---|---|---|
| 256 MB | bursts of ten, with a scope | 11 of 60 stored, 49 out of memory | 120 of 120; process memory at most 75 MB, 182 MB with the files' pages |
| 256 MB | bursts of ten, `IFileStore` | 3 of 60 | 120 of 120; at most 29 MB |
| 512 MB | bursts of ten, with a scope | 38 of 120, none from the sixth burst on | 120 of 120; at most 85 MB |
| 256 MB | forty at once | 1 of 120 | 120 of 120; at most 93 MB |
| 128 MB | bursts of ten, with a scope | not run | 120 of 120 |
| 256 MB, read-only root, no directory | 32 at once from four callers, each taking over half a second | with the files in memory and no limit of them 60 of 160, 100 out of memory | 160 of 160, 5.6 s a burst (2.7 s with a directory); process memory at most 212 MB |
| 256 MB | 1 MB at 50 kB/s beside quick ones of 9.8 MB, the application's own single place around `Put` | the quick one waited 18.8 s | 0.06 to 0.1 s without one, which isn't needed any more |

A burst of ten takes 0.55 to 0.7 s.

## H2. Design decisions

1. **Receive first, then work.** `Put` takes one of `MaxReceiving` places, reads the body in pieces of 64 KiB, hashes, and writes each piece to a temporary file already encrypted. Only the finished file asks for one of `MaxCleaning` turns; in it a
   picture is read into memory, checked, cleaned and sealed. The turn never waits for the network. Files without `FileRules.Picture` and without a scope need no turn: what was received is what is stored.
2. **The file's own format.** The piece on the disk is the piece that is stored (`TFL1`, same bounds, same binding), under a key of this upload that lives in memory only. The format and the provider's port are as before.
3. **Nothing left behind.** Mode 0600, `FileShare.None`, and on Unix unlinked right after it is opened, so a killed process leaves nothing; on Windows `DeleteOnClose`.
4. **Buffers are kept, not pooled.** One pair per turn, used again by the next, held weakly: the garbage collector may take it when nobody uploads. Cleared after use.
5. **No caller has all places.** At most `MaxReceivingPerCaller` (half of them) are one caller's: the tenant and whom the operation is recorded for. Who waits comes in turn, but one whose caller has enough holds up nobody behind it. A limit of time
   was left out: it would end honest uploads over a bad line, and Kestrel has one for the connection that is dead.
6. **In memory only what fits.** Where no file can be made, the uploads received at once may have a quarter of the memory the garbage collector may use, each counted with its `MaxBytes`; one alone always may. It is found out once, when the host starts.
7. **A clear no.** `File.Busy` is `Error.Unavailable` (503); `ChangeEndpoints.Problem` adds `Retry-After: 5`. Uploads that wait have not been read.
8. **The routes of a scope** (`MapTarolScopedFiles`): the application's question first, then the store, and only then `If-None-Match`; one 404. Small, because `WriteScopedFile` was there.

## H3. API (public additions, all in `PublicAPI.Unshipped.txt`)

* `Tarol.Files`: `UploadOptions` (`MaxReceiving`, `MaxReceivingPerCaller`, `MaxCleaning`, `MaxWaiting`, `MaxWait`, `Directory`), `TarolBuilder.LimitUploads`, `FileErrors.BusyCode`, `FileErrors.Busy()`.
* `Tarol.Changes.AspNetCore`: `ScopedFileEndpoints.MapTarolScopedFiles`, `FileValue`, the delegate `FileScope`, the enum `ScopedFileAccess`.

## H4. Behaviour changes

* An upload needs room on a disk: `MaxReceiving` times the largest `MaxBytes` (320 MiB with the defaults) in the system's temporary directory, or in `UploadOptions.Directory`. Where none can be written (a read-only root file system) it stays in memory, with one warning, and only as many
  are received at once as a quarter of the memory holds: the promise for 256 MB and for slow senders is for a host with a directory, so mount one. A `Directory` that is named and can't be written stops the host at its start.
* More than 32 uploads at once wait, at most 64 of them and 10 seconds; the others get 503 `File.Busy`. Before there was no limit, and no memory either. Entries with files name the code and the answer in the OpenAPI document (**rebuild**); generate the client again.
  Where more than 32 phones on slow lines upload at once, raise `MaxReceiving`.
* One caller has at most 16 uploads in hand; more of them wait like the others. An importer that sends more at once, slowly, sets `MaxReceivingPerCaller`.
* A `FileStore` or `ScopedFileStore` made with `new` has limits of its own; the two from the container share theirs.
* An application's own semaphore or buffer around `Put` can go.
* The blob provider gets the content as a stream over the temporary file and not over memory; it can still seek.

## H5. Limits

* 32 slow senders of two or more callers do keep the next one out: after 10 seconds it is told `File.Busy`. Raise `MaxReceiving`; against intent raise Kestrel's `MinRequestBodyDataRate` (240 bytes/s) and limit the uploads per user.
* A `tmpfs` counts as the container's memory. The pages of the temporary files count as well, until the system needs them; it takes them back by itself.
* On a full disk `Put` throws, and the request is 500.
* `MapTarolScopedFiles` isn't in the OpenAPI document.

## H6. Suppressions

* `CA1001` on `UploadGate` (two semaphores whose wait handle nobody asks for; they live as long as the process), with its reason in the code.

## H7. Skill evaluation checklist

| Skill | Task | Expected | Mistakes to avoid |
|---|---|---|---|
| `tarol-files` | photo uploads run out of memory in a small container | nothing, or `LimitUploads` with a `Directory` on a disk | a `SemaphoreSlim` around `Put`; copying the body into a `MemoryStream` |
| `tarol-file-endpoints` | pictures of records whose rights the application keeps itself | `MapTarolScopedFiles` with a question that answers the scope or `null` | 403 beside 404; asking after the store; comparing the hash first |

## H8. Verification (SDK 11.0.x, 2027-01-01)

* **[verified]** `Tarol.Files.Tests` (`UploadTests`: the places, the waiting, the time, cancellation while received and while waiting, no file left, the file's rights, no name, no readable content, memory where no directory can be written, buffers used again and given
  back; whoever waited gives its turn back however it ended; one caller's forty slow uploads keep nobody out; in memory no more than fits; cleaned pictures of one to 46 chunks read back byte for byte, in files and in memory; another key and id for
  what replaces an upload), `BusyUploadTests` and `ScopedRouteTests` over HTTP, the latter with the application's own rules on a Kestrel whose limit is lower.
* **[verified]** by hand in the container: killed with SIGKILL during a slow upload, the directory (mounted) held nothing of ours; with a read-only root file system and no directory uploads work in memory.
* **[verified]** broken on purpose, each found by a test and restored: no unlink, the content in clear on the disk, the number of the waiting ignored, receiving inside the turn, no `Retry-After`, the right not asked for reading and for
  uploading, no sign-in; in the second round one nonce for all chunks (written and read), the upload's key kept for the cleaned picture, its key or content not cleared, a waiting upload that never gives its turn back, the caller's share ignored,
  not given back or holding up the queue, the memory not limited, no check at the start, the application's rules, the raised limit and the head's refusals ignored.
* **[unverified]** Windows and macOS.
