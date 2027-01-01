using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Tarol.Files;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>Pictures of a text over HTTP: uploaded on their own, kept by the command that saves the text.</summary>
public sealed class ScopedFileEndpointTests
{
    private static readonly byte[] Gif = "GIF89a"u8.ToArray();

    // one pixel's frame and scan, with a comment "Secret"
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xFE, 0, 8, .. "Secret"u8, .. Convert.FromHexString("FFC0000B080001000101011100FFDA0008010100003F00D2FFD9")];

    private static ByteArrayContent Picture(byte[] bytes, string type = "image/jpeg") => new(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };

    private static async Task<string> Upload(FileApp app, string bike, FileApp.Caller caller)
    {
        var uploaded = await app.Send(HttpMethod.Post, $"/bikes/{bike}/tour/pictures", caller, null, Picture(Jpeg));
        uploaded.Status.ShouldBe(HttpStatusCode.OK);
        var stored = JsonDocument.Parse(uploaded.Body).RootElement;
        stored.GetProperty("size").GetRawText().ShouldBe("""{"width":1,"height":1}""");   // the page keeps the picture's place free
        return stored.GetProperty("file").GetProperty("id").GetString()!;
    }

    private static Task<Answer> Describe(FileApp app, string bike, FileApp.Caller caller, string picture)
        => app.Send(HttpMethod.Put, $"/bikes/{bike}/tour", caller, null, new StringContent($$"""{"text":"along the river","pictures":["{{picture}}"]}""", Encoding.UTF8, "application/json"));

    [Fact]
    public async Task A_picture_Should_be_its_uploader_s_until_the_text_is_saved_and_then_the_readers()
    {
        await using var app = await FileApp.Start();
        var (bike, other) = (await app.Register(FileApp.Ann), await app.Register(FileApp.Ann));
        var picture = await Upload(app, bike, FileApp.Ann);
        var path = $"/bikes/{bike}/tour/pictures/{picture}";

        (await app.Get(path, FileApp.Ann)).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get(path, FileApp.Mia)).Status.ShouldBe(HttpStatusCode.NotFound);
        (await app.Send(HttpMethod.Post, $"/bikes/{bike}/tour/pictures", FileApp.Rob, null, Picture(Jpeg))).Status.ShouldBe(HttpStatusCode.Forbidden);
        var refused = await Describe(app, bike, FileApp.Mia, picture);
        refused.Status.ShouldBe(HttpStatusCode.Conflict);
        refused.Text.ShouldContain("File.NotUsable");

        (await Describe(app, bike, FileApp.Ann, picture)).Status.ShouldBe(HttpStatusCode.NoContent);
        (await app.Get(path, FileApp.Rob)).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get(path, FileApp.Bea)).Status.ShouldBe(HttpStatusCode.NotFound);
        (await app.Get(path, null)).Status.ShouldBe(HttpStatusCode.Unauthorized);

        // under another bike it is like one that was never there
        var wrong = await app.Get($"/bikes/{other}/tour/pictures/{picture}", FileApp.Ann);
        var none = await app.Get($"/bikes/{other}/tour/pictures/{Guid.CreateVersion7()}", FileApp.Ann);
        wrong.Status.ShouldBe(HttpStatusCode.NotFound);
        JsonDocument.Parse(wrong.Body).RootElement.GetProperty("code").GetString().ShouldBe("File.NotFound");
        JsonDocument.Parse(none.Body).RootElement.GetProperty("code").GetString().ShouldBe("File.NotFound");
        wrong.Response.Headers.CacheControl!.ToString().ShouldBe(none.Response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task The_answer_Should_be_private_and_sniffed_by_nobody()
    {
        await using var app = await FileApp.Start();
        var bike = await app.Register(FileApp.Ann);
        var path = $"/bikes/{bike}/tour/pictures/{await Upload(app, bike, FileApp.Ann)}";

        var got = await app.Get(path, FileApp.Ann);
        got.Body.AsSpan().IndexOf("Secret"u8).ShouldBe(-1);
        got.Response.Content.Headers.ContentType!.MediaType.ShouldBe("image/jpeg");
        got.Response.Content.Headers.ContentLength.ShouldBe(got.Body.Length);
        got.Response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        got.Response.Headers.CacheControl!.Private.ShouldBeTrue();
        got.Response.Headers.CacheControl.NoCache.ShouldBeTrue();
        got.Response.Headers.Vary.ShouldContain("Authorization");
        got.Response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        got.Response.Headers.GetValues("Content-Security-Policy").ShouldBe(["sandbox"]);

        var etag = got.Response.Headers.ETag!;
        etag.Tag.ShouldBe("\"" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(got.Body)) + "\"");
        var again = await app.Get(path, FileApp.Ann, h => h.IfNoneMatch.Add(etag));
        again.Status.ShouldBe(HttpStatusCode.NotModified);
        again.Response.Headers.CacheControl!.NoCache.ShouldBeTrue();
        (await app.Get(path, FileApp.Mia, h => h.IfNoneMatch.Add(etag))).Status.ShouldBe(HttpStatusCode.NotFound);   // knowing the hash is no right
    }

    [Fact]
    public async Task The_answer_Should_set_its_own_cache_headers_whatever_the_endpoint_called_before()
    {
        await using var app = await FileApp.Start();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Jpeg));
        var file = new FileRef(Id<IFile>.New(), FileTypes.Jpeg, Jpeg.Length, hash);

        (await Write(Option.Some(new ScopedFile(file, null, true, new MemoryStream(Jpeg))))).ShouldBe((200, "private, no-cache", "Authorization"));
        (await Write(Option.Some(new ScopedFile(file, null, true, new MemoryStream(Jpeg))), "\"" + hash + "\"")).ShouldBe((304, "private, no-cache", "Authorization"));
        (await Write(Option.None)).ShouldBe((404, "private, no-cache", "Authorization"));

        // no web.Load before it, which sets them too
        async Task<(int Status, string CacheControl, string Vary)> Write(Option<ScopedFile> answer, string? known = null)
        {
            var http = new DefaultHttpContext { RequestServices = app.App.Services };
            http.Request.Method = HttpMethods.Get;
            http.Request.Headers.IfNoneMatch = known;
            http.Response.Body = new MemoryStream();
            await ChangeEndpoints.Of(http).WriteScopedFile(http, answer);
            return (http.Response.StatusCode, http.Response.Headers.CacheControl.ToString(), http.Response.Headers.Vary.ToString());
        }
    }

    [Fact]
    public async Task A_host_whose_module_keeps_files_Should_not_start_without_AddScopedFiles()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        TourPictures.Keep(builder.Services);
        builder.Services.AddTarol(BikeJson.Default, codec => codec.Add<Bike>()).UseInMemoryStore();
        await using var app = builder.Build();
        (await Should.ThrowAsync<InvalidOperationException>(() => app.StartAsync(TestContext.Current.CancellationToken))).Message.ShouldContain("call AddScopedFiles()");
    }

    [Fact]
    public async Task What_is_no_allowed_picture_Should_be_refused()
    {
        await using var app = await FileApp.Start();
        var bike = await app.Register(FileApp.Ann);
        foreach (var (content, code) in ((byte[], string)[])[(Jpeg[..^3], "File.PictureBroken"), (Gif, "File.TypeNotAllowed"), ([], "File.Empty")])
        {
            var refused = await app.Send(HttpMethod.Post, $"/bikes/{bike}/tour/pictures", FileApp.Ann, null, Picture(content));
            refused.Status.ShouldBe(HttpStatusCode.BadRequest);
            refused.Text.ShouldContain(code);
        }

        app.Blobs.ScopedCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("TourPictures.cs", "// skill: upload and read")]
    [InlineData("ScopedRouteTests.cs", "// skill: the routes")]
    public void The_skill_s_example_Should_be_the_tested_one_verbatim(string file, string start)
    {
        var skill = File.ReadAllText(Path.Combine(SkillExampleTests.Root, "src/Changes/Tarol.Changes.AspNetCore/skills/tarol-file-endpoints/SKILL.md"));
        var code = File.ReadAllText(Path.Combine(SkillExampleTests.Root, "tests/Changes/Tarol.Changes.AspNetCore.Files.Tests", file));
        var from = code.IndexOf(start, StringComparison.Ordinal);
        var example = code[(code.IndexOf('\n', from) + 1)..code.IndexOf("        // end of the skill", StringComparison.Ordinal)];
        skill.ShouldContain(string.Join('\n', example.Split('\n').Select(static line => line.Length > 8 ? line[8..] : line)).Trim());
    }
}
