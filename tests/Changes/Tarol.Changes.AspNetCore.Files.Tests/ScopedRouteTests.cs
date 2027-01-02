using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Files;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Changes.AspNetCore.Files.Tests.FileApp;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>MapTarolScopedFiles: the two routes of a scope's pictures, for records whose rights only the application knows.</summary>
public sealed class ScopedRouteTests
{
    internal static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, .. Convert.FromHexString("FFC0000B080001000101011100FFDA0008010100003F00D2FFD9")];

    private static ByteArrayContent Picture(string type = "image/jpeg") => new(Jpeg) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };

    /// <summary>Ann works on the records a and b, Mia reads them, Rob knows nothing of them.</summary>
    private static class Rights
    {
        public static ValueTask<bool> May(ClaimsPrincipal user, string? record, ScopedFileAccess access, CancellationToken cancellationToken)
            => ValueTask.FromResult(record is "a" or "b" && (user.Identity!.Name == "ann" || (user.Identity.Name == "mia" && access == ScopedFileAccess.Read)));
    }

    private static void Map(WebApplication app)
    {
        // skill: the routes
        app.MapTarolScopedFiles("/records/{record}/pictures", async (http, access, ct) =>
        {
            var record = http.Request.RouteValues["record"] as string;
            return await Rights.May(http.User, record, access, ct) ? $"record/{record}" : null;    // null: 404, like a file that isn't there
        });
        // end of the skill
    }

    private static Task<FileApp> Started(Action<IServiceCollection>? services = null) => StartWith(map: Map, services: services);

    private static async Task<string> Uploaded(FileApp app, string record = "a")
    {
        var answer = await app.Send(HttpMethod.Post, $"/records/{record}/pictures", Ann, null, Picture());
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Text);
        return JsonElement.Parse(answer.Text).GetProperty("file").GetProperty("id").GetString()!;
    }

    // what a caller could tell two refusals apart by
    private static string Told(Answer answer)
        => $"{(int)answer.Status} {answer.Response.Headers.CacheControl} {answer.Response.Headers.Vary} {answer.Response.Headers.ETag} {answer.Response.Content.Headers.ContentType} "
            + string.Join(',', JsonElement.Parse(answer.Text).EnumerateObject().Where(static p => p.Name != "traceId").Select(static p => p.Name + "=" + p.Value.GetRawText()));

    [Fact]
    public async Task An_upload_Should_answer_with_the_file_and_its_size_and_be_readable()
    {
        await using var app = await Started();

        var upload = await app.Send(HttpMethod.Post, "/records/a/pictures", Ann, null, Picture());

        upload.Status.ShouldBe(HttpStatusCode.OK, upload.Text);
        var file = JsonElement.Parse(upload.Text).GetProperty("file");
        JsonElement.Parse(upload.Text).GetProperty("size").GetRawText().ShouldBe("""{"width":1,"height":1}""");
        var got = await app.Get($"/records/a/pictures/{file.GetProperty("id").GetString()}", Ann);
        got.Status.ShouldBe(HttpStatusCode.OK);
        got.Body.Length.ShouldBe(file.GetProperty("length").GetInt32());
        got.Response.Content.Headers.ContentType!.MediaType.ShouldBe(file.GetProperty("contentType").GetString());
        got.Response.Headers.ETag!.Tag.ShouldBe("\"" + file.GetProperty("sha256").GetString() + "\"");
        got.Response.Headers.CacheControl!.ToString().ShouldBe("no-cache, private");
        (await app.Get($"/records/a/pictures/{file.GetProperty("id").GetString()}", Ann, h => h.IfNoneMatch.Add(got.Response.Headers.ETag))).Status.ShouldBe(HttpStatusCode.NotModified);
    }

    [Fact]
    public async Task Not_allowed_unknown_and_another_scope_s_Should_be_one_answer()
    {
        await using var app = await Started();
        var picture = await Uploaded(app);
        var etag = (await app.Get($"/records/a/pictures/{picture}", Ann)).Response.Headers.ETag!;

        var answers = new[]
        {
            await app.Get($"/records/a/pictures/{picture}", Rob),                                // not allowed
            await app.Get($"/records/a/pictures/{picture}", Rob, h => h.IfNoneMatch.Add(etag)),  // and knows its hash
            await app.Get($"/records/a/pictures/{picture}", Mia),                                // may read the record; the picture is still its uploader's
            await app.Get($"/records/a/pictures/{Guid.CreateVersion7()}", Ann),
            await app.Get("/records/a/pictures/nonsense", Ann),
            await app.Get($"/records/b/pictures/{picture}", Ann),                                // another scope's
            await app.Get($"/records/b/pictures/{picture}", Ann, h => h.IfNoneMatch.Add(etag)),
            await app.Get($"/records/c/pictures/{picture}", Ann),                                // no such record
            await app.Send(HttpMethod.Post, "/records/a/pictures", Mia, null, Picture()),        // reads, doesn't write
            await app.Send(HttpMethod.Post, "/records/c/pictures", Ann, null, Picture()),
        };

        answers.Select(Told).Distinct().ShouldHaveSingleItem().ShouldStartWith("404 ");
        answers[0].Text.ShouldContain("File.NotFound");
        app.Blobs.ScopedCount.ShouldBe(1);
        (await app.Get($"/records/a/pictures/{picture}", null)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_caller_who_may_not_Should_be_refused_before_the_store_is_asked()
    {
        var store = new Counting();
        await using var app = await Started(services => services.AddSingleton<IScopedFileStore>(store));

        (await app.Get($"/records/a/pictures/{Guid.CreateVersion7()}", Rob)).Status.ShouldBe(HttpStatusCode.NotFound);
        (await app.Send(HttpMethod.Post, "/records/a/pictures", Rob, null, Picture())).Status.ShouldBe(HttpStatusCode.NotFound);
        store.Asked.ShouldBe(0);

        (await app.Get($"/records/a/pictures/{Guid.CreateVersion7()}", Ann)).Status.ShouldBe(HttpStatusCode.NotFound);
        store.Asked.ShouldBe(1);
    }

    [Fact]
    public async Task What_the_rules_don_t_accept_Should_be_400_with_its_code()
    {
        await using var app = await Started();

        var refused = await app.Send(HttpMethod.Post, "/records/a/pictures", Ann, null, new ByteArrayContent("GIF89a"u8.ToArray()) { Headers = { ContentType = new("image/gif") } });

        refused.Status.ShouldBe(HttpStatusCode.BadRequest);
        refused.Text.ShouldContain("File.TypeNotAllowed");
        app.Blobs.ScopedCount.ShouldBe(0);
    }

    /// <summary>On Kestrel, whose own limit is lower than the file.</summary>
    [Fact]
    public async Task The_application_s_own_rules_Should_hold_and_raise_the_server_s_limit()
    {
        var rules = new FileRules { Types = [FileTypes.Pdf], MaxBytes = 200_000 };
        await using var app = await StartOnKestrel(serverLimit: 32_000, app => app.MapTarolScopedFiles("/records/{record}/papers", static (_, _, _) => ValueTask.FromResult<string?>("papers"), rules));
        Task<Answer> Upload(byte[] bytes) => app.Send(HttpMethod.Post, "/records/a/papers", Ann, null, new ByteArrayContent(bytes));

        var paper = await Upload(Samples.Pdf(200_000));
        var longer = await Upload(Samples.Pdf(200_001));
        var picture = await Upload(Jpeg);

        paper.Status.ShouldBe(HttpStatusCode.OK, paper.Text);
        JsonElement.Parse(paper.Text).GetProperty("size").ValueKind.ShouldBe(JsonValueKind.Null);
        longer.Status.ShouldBe(HttpStatusCode.BadRequest, longer.Text);
        longer.Text.ShouldContain("File.TooLarge");
        picture.Status.ShouldBe(HttpStatusCode.BadRequest, picture.Text);
        picture.Text.ShouldContain("File.TypeNotAllowed");
        app.Blobs.ScopedCount.ShouldBe(1);
    }

    /// <summary>What every endpoint refuses by the request's head, both routes refuse too, before the application is asked.</summary>
    [Fact]
    public async Task A_caller_without_a_tenant_and_a_wrong_head_Should_be_refused_before_the_right_is_asked()
    {
        var asked = 0;
        await using var app = await StartWith(map: app => app.MapTarolScopedFiles("/records/{record}/pictures", (_, _, _) =>
        {
            asked++;
            return ValueTask.FromResult<string?>("record/a");
        }));
        var picture = await Uploaded(app);
        asked = 0;
        var homeless = Ann with { Tenant = Guid.Empty };

        foreach (var (method, path) in new[] { (HttpMethod.Post, "/records/a/pictures"), (HttpMethod.Get, $"/records/a/pictures/{picture}") })
        {
            HttpContent? Body() => method == HttpMethod.Post ? Picture() : null;
            var tenantless = await app.Send(method, path, homeless, null, Body());
            var key = await app.Send(method, path, Ann, static h => h.Add("Idempotency-Key", new string('k', 300)), Body());

            tenantless.Status.ShouldBe(HttpStatusCode.Forbidden, tenantless.Text);
            key.Status.ShouldBe(HttpStatusCode.BadRequest, key.Text);
            key.Text.ShouldContain("Idempotency-Key");
        }

        asked.ShouldBe(0);
        app.Blobs.ScopedCount.ShouldBe(1);
    }

    [Fact]
    public async Task Without_AddScopedFiles_Should_say_so_at_the_start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddTarol(BikeJson.Default, codec => codec.Add<Bike>()).UseInMemoryStore();
        await using var app = builder.Build();

        Should.Throw<InvalidOperationException>(() => Map(app)).Message.ShouldContain("AddScopedFiles()");
    }

    private sealed class Counting : IScopedFileStore
    {
        public int Asked { get; private set; }

        public ValueTask<Result<StoredFile>> Put(OperationContext context, string scope, Stream content, string? declaredType, FileRules rules, CancellationToken cancellationToken)
        {
            Asked++;
            return ValueTask.FromResult<Result<StoredFile>>(FileErrors.NotFound());
        }

        public ValueTask<Option<ScopedFile>> Open(OperationContext context, string scope, Id<IFile> id, CancellationToken cancellationToken)
        {
            Asked++;
            return ValueTask.FromResult<Option<ScopedFile>>(Option.None);
        }

        public ValueTask<IReadOnlyList<StoredFile>> Usable(OperationContext context, string scope, IReadOnlyCollection<Id<IFile>> ids, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<bool> Delete(OperationContext context, string scope, Id<IFile> id, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
