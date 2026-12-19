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
| an unknown or repeated part | 400 `Unknown` / `Multiple` at the part's name |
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
