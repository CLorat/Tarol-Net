---
name: tarol-files
description: >-
  Use when a Tarol application stores, reads or deletes photos or documents (uploads, scans, generated PDFs). Covers
  IFileStore, FileStore, FileRef, FileRules, FileRules.Photos, FileTypes, FileErrors, IBlobStore, BlobInfo,
  InMemoryBlobStore, AddFiles and UseInMemoryBlobStore. Do not put file bytes or base64 into events, trust a client's
  Content-Type, or write to IBlobStore directly.
---
# Tarol.Files: photos and documents

## Rules

1. An event keeps a `FileRef(Id, ContentType, Length, Sha256)`, never the content. Store first (`IFileStore.Put`), then
   raise the event with the returned `FileRef`.
2. Register a key store, `AddFiles()` and exactly one blob store: `.UseNpgsqlKeyStore().AddFiles().UseInMemoryBlobStore()`
   (tests), or `.UseNpgsqlBlobStore()` of Tarol.Files.Npgsql (skill `tarol-files-npgsql`).
   Without a key store resolving `IFileStore` throws `InvalidOperationException` (every file is encrypted); a second blob
   store throws at registration.
3. Use `IFileStore`, never `IBlobStore`: the blob store holds ciphertext only. `FileStore` checks, hashes and encrypts.
4. `FileRules` say what a member accepts: `FileRules.Photos` (JPEG, PNG, WebP, 10 MiB) or
   `new FileRules { Types = [FileTypes.Pdf], MaxBytes = 2 * 1024 * 1024 }`. `Types` may only name `FileTypes.Known`
   (JPEG, PNG, WebP, GIF, PDF); another type throws `ArgumentException` when the rules are made.
5. The type is sniffed from the content. The declared type (`Content-Type`) is a hint: when it disagrees the put is
   refused; pass `null` when none was sent (`application/octet-stream` counts as none).
6. `Open(context, fileRef)` answers `None` for a file of another tenant, a deleted one, one whose header disagrees with the
   `FileRef`, one an earlier provider stored, or a tenant whose keys are erased. Dispose the stream; it throws
   `CryptographicException` on tampered content.
7. Files are scoped by `OperationContext.Tenant`. There is no read across tenants.

## Example

```csharp
var keys = new InMemoryKeyStore(new ConfiguredKeyEncryptionKey("k1", masterKey), TimeProvider.System);
var blobs = new InMemoryBlobStore();
var files = new FileStore(blobs, keys, TimeProvider.System);   // an IFileStore

var put = await files.Put(context, upload, "image/jpeg", FileRules.Photos, ct);
if (put.TryGetValue(out Violation? refused))
    return refused;                              // File.TooLarge, File.TypeNotAllowed, …
var photo = put.GetValueOrThrow();               // keep it in the event: new PhotoSet(photo)

var opened = await files.Open(context, photo, ct);
if (opened.TryGetValue(out Stream? content))
    await using (content)
        await content.CopyToAsync(response, ct);
```

In an application use `AddFiles()` and take `IFileStore` from the container.

## Common mistakes

| Mistake | What happens |
|---|---|
| bytes or base64 in an event | every load and replay reads them; use a `FileRef` |
| `AddFiles()` without a key store | `InvalidOperationException` when `IFileStore` is resolved |
| `UseInMemoryBlobStore()` after another provider | `InvalidOperationException`: one provider per application |
| `new FileRules { Types = ["image/heic"] }` | `ArgumentException`: the content could not be checked |
| an empty upload | `Invalid` with `File.Empty` |
| content larger than `MaxBytes` | `Invalid` with `File.TooLarge` (reading stops at `MaxBytes + 1`) |
| a PNG declared as `image/jpeg` | `Invalid` with `File.TypeMismatch` |
| a put after `IKeyStore.EraseTenant` | `Error` 409 `File.TenantErased` |
| switching provider and expecting old files | old files open as `None`; nothing is copied |

The refusals carry an empty field path; the endpoint that receives the file sets the member's path. For HTTP, don't call
`Put` yourself: a `[File] FileRef` member of an `[Endpoint]` change does it (skill `tarol-file-endpoints`).

## AOT

No reflection: `FileRef` is a plain record (add it to your `JsonSerializerContext` through the event that holds it), and
the crypto is `AesGcm` and `SHA256`. The package is `IsAotCompatible`; `Tarol.Files.AotSmoke` publishes with 0 IL warnings.
