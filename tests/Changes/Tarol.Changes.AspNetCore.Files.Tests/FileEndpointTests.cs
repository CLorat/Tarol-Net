using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using static Tarol.Changes.AspNetCore.Files.Tests.FileApp;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>Step FI-B: changes that take files (multipart/form-data) and file views.</summary>
public sealed class FileEndpointTests
{
    private static JsonElement Errors(Answer answer) => JsonElement.Parse(answer.Text).GetProperty("errors");

    private static string[] Codes(Answer answer, string field)
        => [.. Errors(answer).GetProperty(field).EnumerateArray().Select(static c => c.GetString()!)];

    [Fact]
    public async Task A_creation_with_a_photo_Should_store_it_and_serve_it()
    {
        await using var app = await Start();
        var photo = Samples.Jpeg(1500);

        var id = await app.Register(Ann, photo);
        var got = await app.Get($"/bikes/{id}/photo", Rob);

        got.Status.ShouldBe(HttpStatusCode.OK, got.Text);
        got.Body.ShouldBe(photo);
        got.Response.Content.Headers.ContentType!.MediaType.ShouldBe("image/jpeg");
        got.Response.Content.Headers.ContentLength.ShouldBe(1500);
        got.Response.Headers.ETag!.Tag.ShouldBe("\"" + Convert.ToHexStringLower(SHA256.HashData(photo)) + "\"");
        got.Response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        got.Response.Headers.GetValues("Content-Security-Policy").ShouldBe(["sandbox"]);
        got.Response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        got.Response.Headers.CacheControl!.Private.ShouldBeTrue();
        app.Blobs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_file_view_Should_answer_304_for_the_content_hash()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        var first = await app.Get($"/bikes/{id}/photo", Ann);

        var again = await app.Get($"/bikes/{id}/photo", Ann, h => h.IfNoneMatch.Add(first.Response.Headers.ETag!));

        again.Status.ShouldBe(HttpStatusCode.NotModified);
        again.Body.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_new_photo_Should_change_the_file_and_its_etag()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        var before = await app.Get($"/bikes/{id}/photo", Ann);
        var png = Samples.Png(800);

        var set = await app.Put($"/bikes/{id}/photo", Ann, new Part("photo", png, "image/png"));
        var after = await app.Get($"/bikes/{id}/photo", Ann);

        set.Status.ShouldBe(HttpStatusCode.NoContent, set.Text);
        after.Body.ShouldBe(png);
        after.Response.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
        after.Response.Headers.ETag!.Tag.ShouldNotBe(before.Response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task A_pdf_Should_be_served_as_an_attachment_to_a_granted_reader_only()
    {
        await using var app = await Start();
        var manual = Samples.Pdf(2000);
        var id = await app.Register(Ann, manual: manual);

        var mechanic = await app.Get($"/bikes/{id}/manual", Mia);
        var owner = await app.Get($"/bikes/{id}/manual", Ann);                 // Read<Bike>, but the manual is restricted

        mechanic.Status.ShouldBe(HttpStatusCode.OK, mechanic.Text);
        mechanic.Body.ShouldBe(manual);
        mechanic.Response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        owner.Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_missing_optional_file_Should_be_404_File_NotFound()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);

        var got = await app.Get($"/bikes/{id}/manual", Mia);

        got.Status.ShouldBe(HttpStatusCode.NotFound);
        JsonElement.Parse(got.Text).GetProperty("code").GetString().ShouldBe("File.NotFound");
    }

    [Fact]
    public async Task Another_tenant_Should_not_see_the_bike_or_its_photo()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);

        var got = await app.Get($"/bikes/{id}/photo", Bea);

        got.Status.ShouldBe(HttpStatusCode.NotFound);
        JsonElement.Parse(got.Text).GetProperty("code").GetString().ShouldBe("Bike.NotFound");
    }

    [Fact]
    public async Task An_erased_tenant_Should_serve_no_photo_and_store_no_new_one()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        await app.Keys.EraseTenant(TenantA, TestContext.Current.CancellationToken);

        var got = await app.Get($"/bikes/{id}/photo", Ann);
        var set = await app.Put($"/bikes/{id}/photo", Ann, new Part("photo", Samples.Jpeg(), "image/jpeg"));

        got.Status.ShouldBe(HttpStatusCode.NotFound);
        JsonElement.Parse(got.Text).GetProperty("code").GetString().ShouldBe("File.NotFound");
        set.Status.ShouldBe(HttpStatusCode.Conflict);
        JsonElement.Parse(set.Text).GetProperty("code").GetString().ShouldBe("File.TenantErased");
    }

    [Fact]
    public async Task A_too_large_photo_Should_be_400_at_the_member()
    {
        await using var app = await Start();

        var answer = await app.Post("/bikes", Ann, Part.Json("""{"name":"Bolt"}"""), new Part("photo", Samples.Jpeg(5000), "image/jpeg"));

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Text);
        Codes(answer, "photo").ShouldBe(["File.TooLarge"]);
        app.Blobs.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Every_refused_file_Should_be_reported_at_once_and_none_stored()
    {
        await using var app = await Start();

        var answer = await app.Post("/bikes", Ann, Part.Json("""{"name":"Bolt"}"""),
            new Part("photo", Samples.Pdf(), "application/pdf"),           // a type the photo doesn't accept
            new Part("manual", Samples.Pdf(), "image/jpeg"));              // a PDF declared as JPEG

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Text);
        Codes(answer, "photo").ShouldBe(["File.TypeNotAllowed"]);
        Codes(answer, "manual").ShouldBe(["File.TypeMismatch"]);
        app.Blobs.Count.ShouldBe(0);
    }

    [Fact]
    public async Task A_refused_file_after_a_stored_one_Should_delete_the_stored_one()
    {
        await using var app = await Start();

        var answer = await app.Post("/bikes", Ann, Part.Json("""{"name":"Bolt"}"""),
            new Part("photo", Samples.Jpeg(), "image/jpeg"), new Part("manual", [], "application/pdf"));

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Text);
        Codes(answer, "manual").ShouldBe(["File.Empty"]);
        app.Blobs.Count.ShouldBe(0);
    }

    [Fact]
    public async Task A_missing_required_file_and_member_Should_be_Required_together()
    {
        await using var app = await Start();

        var answer = await app.Post("/bikes", Ann, new Part("manual", Samples.Pdf(), "application/pdf"));

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Text);
        Codes(answer, "photo").ShouldBe(["Required"]);
        Codes(answer, "name").ShouldBe(["Required"]);
        app.Blobs.Count.ShouldBe(0);                                        // the manual was stored, then deleted
    }

    [Fact]
    public async Task An_unknown_or_repeated_part_Should_be_400()
    {
        await using var app = await Start();

        var answer = await app.Post("/bikes", Ann, Part.Json("""{"name":"Bolt"}"""),
            new Part("photo", Samples.Jpeg(), "image/jpeg"), new Part("photo", Samples.Jpeg(seed: 9), "image/jpeg"), new Part("avatar", [1, 2, 3]));

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Text);
        Codes(answer, "photo").ShouldBe(["Multiple"]);
        Codes(answer, "avatar").ShouldBe(["Unknown"]);
        app.Blobs.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Many_unknown_parts_Should_stop_the_reading_at_a_hundred_errors()
    {
        await using var app = await Start();
        var parts = Enumerable.Range(0, 300).Select(i => new Part($"p{i}", [1]));

        var answer = await app.Post("/bikes", Ann, [new Part("photo", Samples.Jpeg(), "image/jpeg"), .. parts, new Part("input", "{}"u8.ToArray(), "text/plain")]);

        answer.Status.ShouldBe(HttpStatusCode.BadRequest);                  // the last part, a 415, is not reached
        Errors(answer).EnumerateObject().Count().ShouldBe(100);
        app.Blobs.Count.ShouldBe(0);
    }

    [Fact]
    public async Task A_photo_sent_as_json_Should_not_become_a_file()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        var stored = JsonSerializer.Serialize(new { photo = new { id = Guid.CreateVersion7(), contentType = "image/jpeg", length = 1000, sha256 = new string('0', 64) } });

        var answer = await app.Put($"/bikes/{id}/photo", Ann, Part.Json(stored));

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Text);
        Codes(answer, "photo").ShouldBe(["Required"]);
    }

    [Fact]
    public async Task A_json_body_Should_be_415()
    {
        await using var app = await Start();

        var answer = await app.Send(HttpMethod.Post, "/bikes", Ann, null, new StringContent("""{"name":"Bolt"}""", System.Text.Encoding.UTF8, "application/json"));

        answer.Status.ShouldBe(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task An_input_part_larger_than_MaxBody_Should_be_413()
    {
        await using var app = await Start();

        var answer = await app.Post("/bikes", Ann, Part.Json("{\"name\":\"" + new string('x', 70_000) + "\"}"), new Part("photo", Samples.Jpeg(), "image/jpeg"));

        answer.Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        app.Blobs.Count.ShouldBe(0);
    }

    [Fact]
    public async Task A_failed_change_Should_delete_the_stored_photo()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        (await app.Send(HttpMethod.Post, $"/bikes/{id}/retire", Ann, null, null)).Status.ShouldBe(HttpStatusCode.NoContent);

        var set = await app.Put($"/bikes/{id}/photo", Ann, new Part("photo", Samples.Png(), "image/png"));

        set.Status.ShouldBe(HttpStatusCode.Conflict, set.Text);
        JsonElement.Parse(set.Text).GetProperty("code").GetString().ShouldBe("Bike.Retired");
        app.Blobs.Count.ShouldBe(1);                                        // the registration's photo only
    }

    [Fact]
    public async Task A_refused_creation_Should_delete_its_files()
    {
        await using var app = await Start();

        var answer = await app.Post("/bikes", Ann, Part.Json("""{"name":"refused"}"""), new Part("photo", Samples.Jpeg(), "image/jpeg"));

        answer.Status.ShouldBe(HttpStatusCode.Conflict, answer.Text);
        app.Blobs.Count.ShouldBe(0);
    }

    [Fact]
    public async Task An_unauthorized_change_Should_store_nothing_that_stays()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);

        var set = await app.Put($"/bikes/{id}/photo", Rob, new Part("photo", Samples.Png(), "image/png"));

        set.Status.ShouldBe(HttpStatusCode.Forbidden, set.Text);
        app.Blobs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_replayed_idempotency_key_Should_keep_the_first_files_only()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        var photo = Samples.Png(900);
        Action<System.Net.Http.Headers.HttpRequestHeaders> key = static h => h.Add("Idempotency-Key", "photo-1");

        var first = await app.Multipart(HttpMethod.Put, $"/bikes/{id}/photo", Ann, key, new Part("photo", photo, "image/png"));
        var again = await app.Multipart(HttpMethod.Put, $"/bikes/{id}/photo", Ann, key, new Part("photo", photo, "image/png"));
        var other = await app.Multipart(HttpMethod.Put, $"/bikes/{id}/photo", Ann, key, new Part("photo", Samples.Jpeg(seed: 7), "image/jpeg"));

        first.Status.ShouldBe(HttpStatusCode.NoContent, first.Text);
        again.Status.ShouldBe(HttpStatusCode.NoContent, again.Text);
        again.Response.Headers.GetValues("Idempotent-Replayed").ShouldBe(["true"]);
        other.Status.ShouldBe(HttpStatusCode.UnprocessableEntity, other.Text);  // the same key with another photo
        JsonElement.Parse(other.Text).GetProperty("code").GetString().ShouldBe("Idempotency.KeyReused");
        app.Blobs.Count.ShouldBe(2);                                        // the registration's and the first request's
    }

    [Fact]
    public async Task An_anonymous_caller_Should_be_401_and_store_nothing()
    {
        await using var app = await Start();

        var answer = await app.Multipart(HttpMethod.Post, "/bikes", null, null, Part.Json("""{"name":"Bolt"}"""), new Part("photo", Samples.Jpeg(), "image/jpeg"));

        answer.Status.ShouldBe(HttpStatusCode.Unauthorized);
        app.Blobs.Count.ShouldBe(0);
    }

    [Fact]
    public async Task MapChanges_without_AddFiles_Should_fail_at_startup()
    {
        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => Start(files: false));

        thrown.Message.ShouldContain("AddFiles()");
    }
}
