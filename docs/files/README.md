# Files

`Tarol.Files` keeps photos and documents next to the event store (design [files.md](../architecture/files.md), step note
[migration/files.md](../migration/files.md)). This guide covers step FI-A; the endpoints that receive a file in a change and
serve it from a view (FI-B) and PostgreSQL storage (FI-C) follow.

## Concepts

* **The event keeps a reference.** `FileRef(Id, ContentType, Length, Sha256)` is a small record stored in an event like any
  other member. The content lives in the blob store.
* **Checked before it is stored.** `FileRules` set the largest size and the accepted types. The type is sniffed from the first
  bytes (`FileTypes`); the client's `Content-Type` only has to agree with it.
* **Encrypted per file.** Every file gets a random AES-256-GCM key; the content is encrypted in 64 KiB chunks, each bound to its
  tenant, file and position. The file key is sealed with the tenant's files key from the key store (`IKeyStore`), so a key
  store is required, and erasing the tenant makes all its files unreadable.
* **Two ports.** `IFileStore` is what application code uses. It writes through `IBlobStore`, the storage provider, which holds
  only ciphertext and a header. Providers: `InMemoryBlobStore` now, `NpgsqlBlobStore` in FI-C, an S3 store later.

## Registering

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Bike>())
    .UseNpgsqlStore(connectionString)
    .UseNpgsqlKeyStore()
    .AddFiles()
    .UseInMemoryBlobStore();
```

One blob store per application. **Swapping** the provider means registering another one; nothing is copied, and a `FileRef`
whose blob the new provider does not hold opens as `None` (no migration support, the owner, 2026-12-19).

## Storing and reading

```csharp
var put = await files.Put(context, upload, request.ContentType, FileRules.Photos, ct);
if (put.TryGetValue(out Violation? refused))
    return refused;                       // 400 File.Empty, File.TooLarge, File.TypeNotAllowed, File.TypeMismatch; 409 File.TenantErased
var photo = put.GetValueOrThrow();        // raise new PhotoSet(photo)

var opened = await files.Open(context, photo, ct);   // None: other tenant, deleted, header mismatch, erased tenant
```

## Limits

* `Put` holds the content and its ciphertext in memory, up to `MaxBytes` (default 10 MiB) each.
* No subject per file, no export, no expiry, no clean-up of files no event refers to yet (FI-D and later).
