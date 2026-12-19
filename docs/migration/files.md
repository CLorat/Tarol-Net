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

1. FI-B: refusals as 400 with a field (recommended, a form places it) or 413/415 (would need new `ErrorType` members in Tarol.Results).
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
