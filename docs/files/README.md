# Files

`Tarol.Files` keeps photos and documents next to the event store (design [files.md](../architecture/files.md), step note
[migration/files.md](../migration/files.md)). This guide covers the core (FI-A), the endpoints that receive a file in a change and
serve it from a view (FI-B), PostgreSQL storage (FI-C), signed links (FI-D) and the pictures of a text (FI-G).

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
files older than a day that no aggregate's stored state refers to (FI-F). After a change of the model or a new event version run
`RebuildStates<T>()`: until then a tenant with an old state keeps all its files.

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

## The pictures of a text (step FI-G)

A text shows pictures that are uploaded while it is written, before there is an event to put a `FileRef` into, and old versions of the text go on
showing theirs. `IScopedFileStore` is for these; `IFileStore` stays the one for a file that is a member of a change.

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Machine>())
    .UseNpgsqlStore(connectionString)
    .UseNpgsqlKeyStore()
    .UseNpgsqlBlobStore()          // in tests: UseInMemoryStore() with UseInMemoryBlobStore()
    .AddScopedFiles();             // once, in the host; the time after which the others go is an option of it

// each module, for its own events, before or after that
services.KeepFiles<Machine, Machine.ManualWritten>((machine, e) => [new KeptFiles($"machine/{machine}/manual", e.Pictures)]);
```

A host whose modules keep files and that doesn't call `AddScopedFiles` refuses to start, and so does one that calls it while nobody keeps anything. A program
that saves events without starting a host calls `TarolStore.Prepare` first (`SeedIfEmpty` does): it refuses the same.

1. **Upload.** The application's endpoint asks whether the caller may change what the scope stands for, then calls
   `Put(context, scope, body, contentType, FileRules.Pictures, ct)`. The answer is a `StoredFile`: the file's id, and a
   picture's `Size` as it is shown.
2. **Until it is kept,** only its uploader opens and uses it. After 7 days (`Expiry`) it is deleted.
3. **Save.** The event names the ids. In its transaction every file is marked as kept; if one isn't there, has another scope, or is somebody
   else's upload, nothing is saved: 409 `File.NotUsable`. `Usable(context, scope, ids, ct)` tells before that, for an error at the field.
4. **Afterwards** everybody the application lets into the scope reads it and may use it again, for example to bring back an old version. Time never deletes it.
5. **Read.** The application asks whether the caller may read, then `Open(context, scope, id, ct)` and `web.WriteScopedFile(http, file)`. A file of another scope is the
   same 404 as one that never was.

`app.MapTarolScopedFiles("/records/{record}/pictures", scope)` maps both endpoints, for an application whose question of rights is a function of its own: it is asked first, and who may not, an unknown file and
one of another scope get the same 404. Endpoints written by hand, tested, are in the [skill](../../src/Changes/Tarol.Changes.AspNetCore/skills/tarol-file-endpoints/SKILL.md).

* **A picture's size** (`PictureSize`, in pixels, as browsers show it: a JPEG or PNG turned as the camera says, a WebP never) comes with `Put`, `Usable` and `Open`, so a page keeps the picture's place free before it is there.
  The server read it from the file; a width and height that a client sends may be anything. What stores a size takes it from `Usable`, by the file's id.
* **The store knows no rights.** A scope is a name; whoever passes it has asked before.
* **The uploader** is the person an actor acts for (`OnBehalfOf`), else the actor. An anonymous caller uploads nothing (403 `File.NoUploader`).
* **Pictures** (`FileRules.Picture`, also for `IFileStore.Put`): the pixels the file names are limited, 25 million by default, before anybody unpacks it (400
  `File.TooManyPixels`). Everything that doesn't draw the picture is left out: EXIF, XMP, IPTC, comments, times, small previews, what follows the end. The
  picture's turning stays, and so do the colour profile, the density and the frames of an animation. The compressed picture is copied byte for byte. A cut or damaged file is 400
  `File.PictureBroken`. Length and hash are those of the stored file, not of the upload.
* **Erasing:** a tenant's erasure deletes its files. What belongs to one aggregate is the application's to delete when it erases it: the store doesn't
  know which scope belongs to which stream. `Delete` needs every file's id, and only the events name the pictures of old versions, so read the ids from all
  events before the stream is deleted. Nothing lists or deletes a whole scope: pictures that a retention leaves behind stay until the tenant is erased.
* **Same database:** the mark is set in the append's transaction, so the blob store uses the event store's database; with an event store of another kind
  the host doesn't start.

## Limits

* **Memory and disk of uploads.** `Put` receives a file into a temporary one, already encrypted, in buffers of 64 KiB. Only a file that is there waits for its turn to be checked, cleaned and sealed; a picture is in memory
  then, twice (`MaxBytes` for it, the same for its cleaned copy), and with the defaults one at a time. So a slow phone holds a place on the disk, never the turn. `AddFiles().LimitUploads(o => …)`, once, for `IFileStore` and
  `IScopedFileStore` together:

  | `UploadOptions` | Default | What it is |
  |---|---|---|
  | `MaxReceiving` | 32 | uploads received at once; the disk needs this times the largest `MaxBytes` (320 MiB) |
  | `MaxReceivingPerCaller` | 16 | of them, those of one caller (an anonymous one: of one tenant); its next ones wait and hold up nobody behind them |
  | `MaxCleaning` | 1 | pictures checked and cleaned at once; each needs twice `MaxBytes` of memory |
  | `MaxWaiting` | 64 | uploads that wait for a place to be received |
  | `MaxWait` | 10 s | how long one of them waits |
  | `Directory` | the system's for temporary files | where the files go |

  One more than may wait, or one that waited too long, is **503 `File.Busy`**; over HTTP with `Retry-After: 5`. Nothing is stored, so the same request is right again.
* **The temporary files.** Each is readable by the host's user only, encrypted under a key that is nowhere but in the memory of this upload, and on Linux and macOS without a name from the moment it is open: it is gone when the upload ends,
  is cancelled, or the process is killed. On Windows the system deletes it when it is closed. A full disk fails the upload (an exception, 500). In a container `/tmp` is the container's own disk unless it is mounted in memory
  (`tmpfs`), which counts as the container's memory: name a `Directory` on a disk then. A root file system that can't be written keeps uploads in memory instead and logs a warning once. **Mount a directory then**: in memory only as many are received
  at once as a quarter of the memory holds, each counted with its `MaxBytes` (four of 10 MiB in a container of 256 MB), and slow senders do hold the others up. A `Directory` that is named and missing, or that
  the process's user can't write to, stops the host when it starts; building the host (a tool that only reads the OpenAPI document) needs none.
* **Many slow senders.** One caller never has more than `MaxReceivingPerCaller` places, so one alone can't keep the others out. 32 slow phones of several people can: a picture of 10 MiB at 50 kB/s holds its place for over three minutes. Where more
  than that are usual, raise `MaxReceiving`: a place costs about 250 KiB of memory and `MaxBytes` on the disk. Against people who do it on purpose raise Kestrel's `MinRequestBodyDataRate` (it ends requests below 240 bytes/s) and
  limit the uploads per user with ASP.NET Core's rate limiter.
* No subject per file, no export; an expiry only for files with a scope. Replaced photos stay stored unless the application turns on
  `SweepNpgsqlFiles()` (current state only, the owner's choice of 2026-12-19; [step note](../migration/files.md#files-step-fi-f-sweep)).
