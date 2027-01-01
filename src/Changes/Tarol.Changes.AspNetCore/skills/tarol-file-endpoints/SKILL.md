---
name: tarol-file-endpoints
description: >-
  Use when an HTTP change must take a photo or document upload, or a GET must serve a stored file (Tarol.Changes.AspNetCore
  with Tarol.Files). Covers [File(Types, MaxBytes)] FileRef members, the multipart/form-data request (input part plus one part
  per file), IFileView<TAggregate, TSelf>, AddFiles, the 400 refusals, TWEB008 and x-tarol-files. Do not write a separate
  upload endpoint, read a FileRef from JSON, store bytes or base64 in events, or hand-write a download endpoint.
---
# Files over HTTP (Tarol.Changes.AspNetCore + Tarol.Files)

## Rules

* A change takes a file as a **direct constructor member** `FileRef` (required) or `FileRef?` (optional) marked
  `[File(Types = [FileTypes.Jpeg, …], MaxBytes = …)]`. `Types` is required and each type must be one of `FileTypes.Known`
  (JPEG, PNG, WebP, GIF, PDF); `MaxBytes` defaults to 10 MiB.
* The request is `multipart/form-data`: the part `input` holds the JSON of the other members (left out when there are none),
  each file is the part named by its member's JSON name (`photo`). The part's `Content-Type` is only a hint: the type is
  sniffed from the content.
* The generated endpoint stores every file (checked, hashed, encrypted) **before** the change runs and deletes them again
  when anything fails: a refused file, an invalid input, a failed or unauthorized change, a replayed `Idempotency-Key`.
* Serve a file with a record implementing `IFileView<TAggregate, TSelf>` and `[Endpoint("GET …")]`: a static
  `From(aggregate)` **or** `From(aggregate, ViewContext)` returning `Option<FileRef>`. It is authorized like a view
  (`Read<TAggregate>`; `Restricted = true` needs `MayRead<TAggregate, TView>()`).
* Register `AddFiles()`, a key store (`IKeyStore`) and one blob store (`UseInMemoryBlobStore()` in tests). Without
  `AddFiles()`, `MapChanges()` throws at startup.
* Keep the `FileRef` in the aggregate's event; the event stays small, the content lives in the blob store.
* For `<img src>` or a download without a bearer token, ask the file view for a **signed link**: `GET /bikes/{id}/photo?link`
  answers `{"url": "/tarol/files/…?…&sig=…", "expiresAt": "…"}` after the view's authorization; the URL serves the content
  without a principal until it expires (default 5 minutes). Configure the keys:
  `services.Configure<FileLinkOptions>(configuration.GetSection("Tarol:Files:Links"))` with `Keys` (≥ 32 bytes each; the first
  signs, all verify, for a rotation) and `Lifetime`.

## Example

```csharp
[Endpoint("POST /bikes")]
public sealed partial record RegisterBike(
    string Name,
    [File(Types = [FileTypes.Jpeg, FileTypes.Png], MaxBytes = 4096)] FileRef Photo,
    [File(Types = [FileTypes.Pdf])] FileRef? Manual) : ICreation<Bike>
{
    public Result<Bike> Execute(ChangeContext context) => Bike.Register(Name, Photo, Manual);
}

[Endpoint("GET /bikes/{bike}/photo")]
public sealed record BikePhoto : IFileView<Bike, BikePhoto>
{
    public static Option<FileRef> From(Bike bike) => bike.Photo.ToOption();
}

// registration
builder.Services.AddSingleton<IKeyStore>(p => new InMemoryKeyStore(master, p.GetRequiredService<TimeProvider>()));
builder.Services.AddTarol(BikeJson.Default, codec => codec.Add<Bike>())
    .UseInMemoryStore()
    .AddSecurity(roles => roles.Role("owner").May<RegisterBike>().May<Read<Bike>>())
    .AddEndpoints()
    .AddFiles()
    .UseInMemoryBlobStore();
```

`POST /bikes` with parts `input` = `{"name":"Bolt"}` and `photo` (a JPEG) answers 201 `{id, version}`;
`GET /bikes/{id}/photo` answers the decrypted bytes.

## Answers

| Request | Answer |
|---|---|
| a file too large, of a type not allowed, empty, or declared as another type than its content | 400, `File.TooLarge` / `File.TypeNotAllowed` / `File.Empty` / `File.TypeMismatch` at the member's path (`errors.photo`) |
| a required file missing, an unknown or repeated part | 400 `Required` / `Unknown` / `Multiple` (no part is read after 100 errors) |
| not `multipart/form-data`; the `input` part above `MaxBody` (64 KiB, or the entry's own `[Endpoint(…, MaxBody = …)]`) | 415; 413 |
| the tenant's keys erased | 409 `File.TenantErased` on upload, 404 `File.NotFound` on download |
| a signed link | 200 content until `expiresAt`; a changed or foreign link 403 `File.LinkInvalid`, an expired one 410 `File.LinkExpired`, a deleted file 404 |
| a file view | 200 with the stored type, `ETag` = the SHA-256 (304 for `If-None-Match`), `nosniff`, `Content-Security-Policy: sandbox`, `inline` for images and `attachment` otherwise; `None` is 404 `File.NotFound` |

## Common mistakes

* A `FileRef` without `[File]`, `[File]` without `Types`, or a `FileRef` in a list, an `Option<T>` or a nested record or class (as a
  constructor parameter or a settable property): **TWEB008** (error). A file reference is never read from JSON: a client could name another stored file.
* A file view with both `From` overloads, or not on GET: TWEB002.
* Sending the change as `application/json`: 415.
* `?link` without `FileLinkOptions.Keys` (or a key under 32 bytes): `InvalidOperationException` naming `Tarol:Files:Links:Keys`.
* Different keys per instance: a link from one instance is 403 on another. Every instance needs the same keys.
* Uploads above Kestrel's request limit (30 MB by default) are cut off before Tarol sees them; raise the server's
  `MaxRequestBodySize` when `MaxBytes` needs more. An entry with its own `MaxBody` raises it by itself, for its files too.
* The OpenAPI document describes the body as `multipart/form-data` with `x-tarol-files` (name, types, `maxBytes`,
  `optional`) and the download as binary (`x-tarol-kind: file`); the input's JSON schema leaves the files out.

## AOT

Native-AOT ready: the multipart reader and the file store use no reflection (`tests/Changes/Tarol.Changes.AspNetCore.Files.AotSmoke`).
