# Files

`Tarol.Files` keeps photos and documents next to the event store (design [files.md](../architecture/files.md), step note
[migration/files.md](../migration/files.md)). This guide covers the core (FI-A), the endpoints that receive a file in a change and
serve it from a view (FI-B) and PostgreSQL storage (FI-C); signed links (FI-D) follow.

## Concepts

* **The event keeps a reference.** `FileRef(Id, ContentType, Length, Sha256)` is a small record stored in an event like any
  other member. The content lives in the blob store.
* **Checked before it is stored.** `FileRules` set the largest size and the accepted types. The type is sniffed from the first
  bytes (`FileTypes`); the client's `Content-Type` only has to agree with it.
* **Encrypted per file.** Every file gets a random AES-256-GCM key; the content is encrypted in 64 KiB chunks, each bound to its
  tenant, file and position. The file key is sealed with the tenant's files key from the key store (`IKeyStore`), so a key
  store is required, and erasing the tenant makes all its files unreadable.
* **Two ports.** `IFileStore` is what application code uses. It writes through `IBlobStore`, the storage provider, which holds
  only ciphertext and a header. Providers: `InMemoryBlobStore` (tests), `NpgsqlBlobStore` (`Tarol.Files.Npgsql`, PostgreSQL), an S3 store later.

## Registering

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Bike>())
    .UseNpgsqlStore(connectionString)
    .UseNpgsqlKeyStore()
    .AddFiles()
    .UseNpgsqlBlobStore();         // Tarol.Files.Npgsql; UseInMemoryBlobStore() in tests
```

One blob store per application. **Swapping** the provider means registering another one; nothing is copied, and a `FileRef`
whose blob the new provider does not hold opens as `None` (no migration support, the owner, 2026-12-19).

## In PostgreSQL (step FI-C)

`UseNpgsqlBlobStore()` keeps files in the event store's database and schema: `files` holds one header row per file, and
`file_chunks` holds the ciphertext in 256 KiB `bytea` rows. A file is written in one transaction and read one chunk per query,
so a download holds no connection between chunks. The tables are created on first use and by `TarolStore.Prepare`; with
`ensureSchema: false` a migration tool runs `NpgsqlBlobStore.Script()`. A tenant erasure deletes the tenant's files. Files of
replaced or cleared files and the files of deleted streams are deleted by the opt-in `SweepNpgsqlFiles()`: every hour,
files older than a day that no aggregate's stored state refers to (FI-F).

## Storing and reading

```csharp
var put = await files.Put(context, upload, request.ContentType, FileRules.Photos, ct);
if (put.TryGetValue(out Violation? refused))
    return refused;                       // 400 File.Empty, File.TooLarge, File.TypeNotAllowed, File.TypeMismatch; 409 File.TenantErased
var photo = put.GetValueOrThrow();        // raise new PhotoSet(photo)

var opened = await files.Open(context, photo, ct);   // None: other tenant, deleted, header mismatch, erased tenant
```

## Over HTTP (step FI-B)

A change takes a file as a member, and a file view serves it; the endpoint generator of `Tarol.Changes.AspNetCore` writes
both ([skill](../../src/Changes/Tarol.Changes.AspNetCore/skills/tarol-file-endpoints/SKILL.md)).

```csharp
[Endpoint("PUT /bikes/{bike}/photo")]
public sealed partial record SetBikePhoto(Id<Bike> Bike, [File(Types = [FileTypes.Jpeg, FileTypes.Png, FileTypes.WebP])] FileRef Photo) : IChange<Bike>
{
    public Result Execute(Bike bike, ChangeContext context) => bike.SetPhoto(Photo);
}

[Endpoint("GET /bikes/{bike}/photo")]
public sealed record BikePhoto : IFileView<Bike, BikePhoto>
{
    public static Option<FileRef> From(Bike bike) => bike.Photo.ToOption();
}
```

* The request is `multipart/form-data`: the part `input` with the other members' JSON (none here), and the part `photo`.
* A refused file is **400** with the code at the member (`errors.photo: ["File.TooLarge"]`), so a form shows it at the field
  (the owner's decision, 2026-12-19; not 413/415). The `input` part above `MaxBody` (the application's, or the entry's own: `[Endpoint(…, MaxBody = …)]`) is 413, a body that is not multipart 415.
* Files are stored before the change runs and deleted when it doesn't commit them (a refusal, a failed or unauthorized change,
  a replayed `Idempotency-Key`). The key's fingerprint covers the files' hashes: the same key with another photo is 422.
* The download is authorized like a view, answers the stored type with `ETag` = the SHA-256 (304), `nosniff`,
  `Content-Security-Policy: sandbox`, `inline` for images and `attachment` otherwise; no file is 404 `File.NotFound`.
* **Signed links** (step FI-D): `GET /bikes/{id}/photo?link` answers `{"url", "expiresAt"}` after the view's authorization.
  The URL (`/tarol/files/{tenant}/{id}?t=…&n=…&h=…&exp=…&sig=…`) serves the content without a principal until it expires,
  for `<img src>` and downloads that cannot send a bearer token. HMAC-SHA256 over tenant, file id, type, length, hash and
  expiry; keys in `FileLinkOptions.Keys` (configuration `Tarol:Files:Links:Keys:0`, the first signs, all verify), lifetime
  5 minutes by default. A changed link is 403 `File.LinkInvalid`, an expired one 410 `File.LinkExpired`.
* Kestrel limits a request to 30 MB by default (`KestrelServerLimits.MaxRequestBodySize`) **[unverified]**;
  raise it for larger `MaxBytes`. An entry with its own `MaxBody` raises it for its requests, its files included.

## Limits

* `Put` holds the content and its ciphertext in memory, up to `MaxBytes` (default 10 MiB) each.
* No subject per file, no export, no expiry. Replaced photos stay stored unless the application turns on
  `SweepNpgsqlFiles()` (current state only, the owner's choice of 2026-12-19; [step note](../migration/files.md#files-step-fi-f-sweep)).
