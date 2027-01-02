---
name: tarol-files
description: >-
  Use when a Tarol application stores, reads or deletes photos or documents (uploads, scans, generated PDFs), or the pictures a
  text shows. Covers IFileStore, FileStore, FileRef, FileRules, FileRules.Photos, FileTypes, FileErrors, IBlobStore, BlobInfo,
  InMemoryBlobStore, AddFiles, UseInMemoryBlobStore, LimitUploads; pixels and camera data (FileRules.Picture, PictureRules); files with a scope
  (KeepFiles, AddScopedFiles, IScopedFileStore) and how large a picture is shown (StoredFile, PictureSize). Do not decode pictures with an image library, put file bytes or base64 into events, trust a client's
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
7. **Pictures from phones and cameras:** `Picture = new()` in the rules (or `FileRules.Pictures`) refuses more than 25 million pixels
   (`PictureRules.MaxPixels`) and removes place, time, maker and comments before storing; the turning and the colour profile stay. The
   stored length and hash are the cleaned file's. Not with GIF: `ArgumentException`.
8. **Don't limit or buffer uploads around `Put`.** It receives into an encrypted temporary file (up to 32 at once) and cleans one picture at a time, so memory stays small; one caller has at most 16 of the places. Other numbers:
   `AddFiles().LimitUploads(o => { o.MaxCleaning = 2; o.Directory = "/uploads"; })`, once; each `MaxCleaning` needs twice `MaxBytes` of memory, `MaxReceiving × MaxBytes` is the disk. With a read-only root file system mount a directory and name it, else only a few are received at once, in memory. Too many: `File.Busy` (503), send it again.
9. Files belong to `OperationContext.Tenant`. There is no read across tenants.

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

## Pictures of a text: files with a scope

Uploaded while the text is written, shown by old versions too. Not for a file that is a member of a change.

```csharp
// where the module registers its services
services.KeepFiles<Machine, Machine.ManualWritten>((machine, e) => [new KeptFiles($"machine/{machine}/manual", e.Pictures)]);
// in the host, once, for every module; in PostgreSQL: both stores of Npgsql
builder.UseInMemoryStore().UseInMemoryBlobStore().AddScopedFiles();
```

* **The scope is yours, and so are the rights**: ask first whether the caller may change (`Put`) or read (`Open`) what it stands for; the store
  doesn't. A file of another scope is `None`, like one that doesn't exist: answer 404 for both (`web.WriteScopedFile`, skill `tarol-file-endpoints`).
* Until an event keeps it, only the **uploader** opens and uses a file; after `Expiry` (7 days) it is deleted.
* `KeepFiles` marks the files in the event's transaction. Each module says it for **every** event of its own that names files, in any order with
  `AddScopedFiles`, and names all of them, old ones too. An event named twice keeps what both name.
* `Put` and `Usable` answer `StoredFile(File, Size)`, `Open` a `ScopedFile`; `Size` is a picture's width and height **as a browser shows it**, read from the file. Give it to
  the page, which keeps the place free. To store a size, take it from `Usable` by the id, never from the request.
* One that can't be used refuses the save: 409 `File.NotUsable`. For an error at the field ask `Usable(context, scope, ids, ct)` before.
* Time never deletes a kept file. Before you erase what a scope stands for, read the ids from **all** its events (old versions too) and call
  `Delete` for each: nothing lists or deletes a whole scope, so once the events are gone (`[Retention]` too) the files stay until the tenant is erased.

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
| an event that names files without a `KeepFiles` | they are deleted after 7 days: the picture is gone from a saved text |
| `KeepFiles` without `AddScopedFiles`, or the other way round | the host doesn't start; a program that starts none gets the error from `TarolStore.Prepare` or `SeedIfEmpty`: call one before it saves, else it keeps nothing and says nothing |
| `AddScopedFiles` a second time, e.g. in a module | `InvalidOperationException`: the host calls it once |
| `AddScopedFiles` with events in PostgreSQL and files in memory | the host doesn't start |
| a `SemaphoreSlim` or a `MemoryStream` around `Put` | the slot is held for the sender's network time, the memory twice: leave both out |
| `LimitUploads` twice, or a `Directory` the process can't write to | `InvalidOperationException`, the second when the host starts |
| a broken picture, or one with too many pixels | `Invalid` with `File.PictureBroken` / `File.TooManyPixels` (only with `Picture`) |
| switching provider and expecting old files | old files open as `None`; nothing is copied |

The refusals carry an empty field path; the endpoint that receives the file sets the member's path. For HTTP, don't call
`Put` yourself: a `[File] FileRef` member of an `[Endpoint]` change does it (skill `tarol-file-endpoints`).

## AOT

No reflection: `FileRef` is a plain record (add it to your `JsonSerializerContext` through the event that holds it), and
the crypto is `AesGcm` and `SHA256`. The package is `IsAotCompatible`; `Tarol.Files.AotSmoke` publishes with 0 IL warnings.
