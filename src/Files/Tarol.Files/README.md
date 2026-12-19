# Tarol.Files

Files for [Tarol](https://github.com/CLorat/Tarol-Net): photos and documents next to the event store. An event keeps a small
`FileRef` (id, type, length, SHA-256); the content is checked, hashed and **encrypted per file under the tenant's key**, then
written through a swappable storage provider. Native-AOT ready.

This is step FI-A of [files.md](https://github.com/CLorat/Tarol-Net/blob/main/docs/architecture/files.md): the core and an
in-memory provider. Endpoints that take a file in a change and serve it from a view are in `Tarol.Changes.AspNetCore` (FI-B),
PostgreSQL storage in `Tarol.Files.Npgsql` (FI-C); signed links (FI-D) follow.

## Install

```bash
dotnet add package Tarol.Files     # brings Tarol.Persistence
```

## 30 seconds

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Bike>())
    .UseNpgsqlStore(connectionString)
    .UseNpgsqlKeyStore()           // every file is encrypted: a key store is required
    .AddFiles()
    .UseInMemoryBlobStore();       // tests and samples; PostgreSQL: UseNpgsqlBlobStore() (Tarol.Files.Npgsql)

// where the upload arrives
Result<FileRef> put = await files.Put(context, upload, "image/jpeg", FileRules.Photos, ct);
// keep the FileRef in an event: public sealed record PhotoSet(FileRef Photo) : Event;

// where it is shown
Option<Stream> content = await files.Open(context, photo, ct);
```

## How it works

| Piece | Behaviour |
|---|---|
| `IFileStore`, `FileStore` | `Put` reads at most `MaxBytes + 1` bytes, refuses an empty or too large content, sniffs the type from the first bytes and compares it with the rules and the declared type, hashes, encrypts and writes; `Open` checks the stored header against the `FileRef` and decrypts while the stream is read; `Delete` |
| `FileRules`, `FileRules.Photos` | `MaxBytes` (default 10 MiB) and `Types`; only types `FileTypes` can sniff are allowed. `Photos`: JPEG, PNG, WebP |
| `FileTypes` | JPEG, PNG, WebP, GIF, PDF by their signatures; the stored type is the sniffed one |
| `FileErrors` | `File.Empty`, `File.TooLarge`, `File.TypeNotAllowed`, `File.TypeMismatch` (400, one field error) and `File.TenantErased` (409) |
| encryption | a random AES-256-GCM key per file, the content in 64 KiB chunks bound to tenant, file, index and the last chunk; the file key sealed with the tenant's files key (`FileStore.TenantFilesSubject`) in the key store. Erasing the tenant makes all its files unreadable |
| `IBlobStore`, `BlobInfo` | the provider port: a header and ciphertext, nothing else. `InMemoryBlobStore` here; PostgreSQL in `Tarol.Files.Npgsql`; an S3 store can be added the same way |
| `AddFiles()`, `UseInMemoryBlobStore()` | registration; one provider per application |

**Swapping the provider** is registering another one. Files are not copied between providers: a `FileRef` whose blob the new
provider does not hold opens as `None`.

## Links

* Skill: `skills/tarol-files/SKILL.md` (shipped in the package)
* Over HTTP: `[File]` members and `IFileView` in `Tarol.Changes.AspNetCore` (its skill `tarol-file-endpoints`)
* Design: [docs/architecture/files.md](https://github.com/CLorat/Tarol-Net/blob/main/docs/architecture/files.md)
* Step note: [docs/migration/files.md](https://github.com/CLorat/Tarol-Net/blob/main/docs/migration/files.md)
