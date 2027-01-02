---
name: tarol-file-endpoints
description: >-
  Use when an HTTP change must take a photo or document upload, or a GET must serve a stored file (Tarol.Changes.AspNetCore
  with Tarol.Files). Covers [File(Types, MaxBytes)] FileRef members, the multipart/form-data request (input part plus one part
  per file), IFileView<TAggregate, TSelf>, AddFiles, the 400 refusals, TWEB008, x-tarol-files, and the pictures of a text
  (IScopedFileStore, MapTarolScopedFiles, WriteScopedFile). Do not write a separate upload endpoint for a FileRef member, read a FileRef from JSON,
  store bytes or base64 in events, or write the headers of a download yourself.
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

## The pictures of a text

Uploaded while the text is written, before anything is saved: files with a **scope** (`KeepFiles`, `AddScopedFiles`, skill `tarol-files`). The command that saves the text names the ids (`IReadOnlyList<Id<IFile>>`), its event keeps
them; one the caller may not use is 409 `File.NotUsable`.

When your own code knows the rights, map both routes; your question is asked before anything is read or stored, and not allowed, unknown and another
scope's file are one 404. Don't answer the request in it. It returns the endpoints' builder (`RequireRateLimiting`, a policy); other rules are the last argument.

```csharp
app.MapTarolScopedFiles("/records/{record}/pictures", async (http, access, ct) =>
{
    var record = http.Request.RouteValues["record"] as string;
    return await Rights.May(http.User, record, access, ct) ? $"record/{record}" : null;    // null: 404, like a file that isn't there
});
```

`POST` takes the file as the body, `GET …/{file}` answers it. When an aggregate's grants are the rights, write them yourself: `web.Load` answers by itself.

```csharp
app.MapPost("/bikes/{bike}/tour/pictures", (RequestDelegate)(async http =>
{
    var web = ChangeEndpoints.Of(http);
    if (await TourScope(http, web, upload: true) is not { } scope)
        return;
    var stored = await http.RequestServices.GetRequiredService<IScopedFileStore>()
        .Put(web.Edge(http).Context, scope, http.Request.Body, http.Request.ContentType, FileRules.Pictures, http.RequestAborted);
    if (stored.TryGetValue(out Violation? refused))
        await web.Problem(http, refused);
    else
        await http.Response.WriteAsJsonAsync(stored.GetValueOrThrow(), BikeJson.Default.StoredFile);
})).RequireAuthorization();

app.MapGet("/bikes/{bike}/tour/pictures/{picture}", (RequestDelegate)(async http =>
{
    var web = ChangeEndpoints.Of(http);
    if (!Id<IFile>.TryParse(http.Request.RouteValues["picture"] as string, null, out var picture))
        await web.Problem(http, FileErrors.NotFound());
    else if (await TourScope(http, web, upload: false) is { } scope)
        await web.WriteScopedFile(http, await http.RequestServices.GetRequiredService<IScopedFileStore>()
            .Open(web.Edge(http).Context, scope, picture, http.RequestAborted));
})).RequireAuthorization();

// the rights are the application's: who may read the bike reads its pictures, who may save the text uploads them
static async ValueTask<string?> TourScope(HttpContext http, ChangeEndpoints web, bool upload)
{
    if (!Id<Bike>.TryParse(http.Request.RouteValues["bike"] as string, null, out var id))
    {
        await web.Problem(http, FileErrors.NotFound());
        return null;
    }

    if (await web.Load(http, id) is not { } bike)                      // it answered already
        return null;
    if (upload && (await http.RequestServices.GetRequiredService<IChangeAuthorization>().Check(new DescribeTour(id, "", []), bike,
        new ChangeContext(web.Edge(http).Context, TimeProvider.System.GetUtcNow()), http.User, http.RequestAborted)).TryGetValue(out Violation? denied))
    {
        await web.Problem(http, denied);
        return null;
    }

    return $"bike/{id}/tour";
}
```

The upload answers `{"file":{"id":…},"size":{"width":…,"height":…}}`: put both on the `<img>`, so nothing moves when it is there.
No signed links for them: a link outlives the right. The page fetches the picture with its token and shows it as a blob.

## Answers

| Request | Answer |
|---|---|
| a file too large, of a type not allowed, empty, or declared as another type than its content | 400, `File.TooLarge` / `File.TypeNotAllowed` / `File.Empty` / `File.TypeMismatch` at the member's path (`errors.photo`) |
| a required file missing, an unknown or repeated part | 400 `Required` / `Unknown` / `Multiple` (no part is read after 100 errors) |
| not `multipart/form-data`; the `input` part above `MaxBody` (64 KiB, or the entry's own `[Endpoint(…, MaxBody = …)]`) | 415; 413 |
| more uploads at once than the host takes (`LimitUploads`, skill `tarol-files`) | 503 `File.Busy` with `Retry-After`: send the same request again |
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
