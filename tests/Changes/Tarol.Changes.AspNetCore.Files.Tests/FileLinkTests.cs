using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using static Tarol.Changes.AspNetCore.Files.Tests.FileApp;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>Step FI-D: signed links to the content of a file view, for img src and downloads without a token.</summary>
public sealed class FileLinkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    private static (string Url, DateTimeOffset ExpiresAt) Link(Answer answer)
    {
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Text);
        var json = JsonElement.Parse(answer.Text);
        return (json.GetProperty("url").GetString()!, json.GetProperty("expiresAt").GetDateTimeOffset());
    }

    private static string Code(Answer answer) => JsonElement.Parse(answer.Text).GetProperty("code").GetString()!;

    [Fact]
    public async Task A_link_Should_serve_the_content_without_a_principal_until_it_expires()
    {
        var time = new FakeTimeProvider(Now);
        await using var app = await Start(time: time);
        var photo = Samples.Jpeg(1200);
        var id = await app.Register(Ann, photo);

        var answer = await app.Get($"/bikes/{id}/photo?link", Rob);
        var (url, expires) = Link(answer);
        var got = await app.Get(url, caller: null);

        answer.Response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        expires.ShouldBe(Now.AddMinutes(5));
        url.ShouldStartWith($"/tarol/files/{TenantA:D}/");
        got.Status.ShouldBe(HttpStatusCode.OK, got.Text);
        got.Body.ShouldBe(photo);
        got.Response.Content.Headers.ContentType!.MediaType.ShouldBe("image/jpeg");
        got.Response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        got.Response.Headers.CacheControl!.MaxAge.ShouldBe(TimeSpan.FromMinutes(5));

        time.Advance(TimeSpan.FromMinutes(5));
        var late = await app.Get(url, caller: null);
        late.Status.ShouldBe(HttpStatusCode.Gone, late.Text);
        Code(late).ShouldBe(ChangeEndpoints.FileLinkExpiredCode);
    }

    [Fact]
    public async Task A_link_Should_need_the_views_authorization_to_be_created()
    {
        await using var app = await Start();
        var id = await app.Register(Ann, manual: Samples.Pdf());

        (await app.Get($"/bikes/{id}/manual?link", Ann)).Status.ShouldBe(HttpStatusCode.Forbidden);      // restricted
        (await app.Get($"/bikes/{id}/photo?link", caller: null)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await app.Get($"/bikes/{id}/photo?link", Bea)).Status.ShouldBe(HttpStatusCode.NotFound);         // another tenant
        Link(await app.Get($"/bikes/{id}/manual?link", Mia));
    }

    [Theory]
    [InlineData("sig", "AAAA")]
    [InlineData("h", "0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("exp", "99999999999")]
    [InlineData("t", "application%2Fpdf")]
    public async Task A_changed_link_Should_be_403(string parameter, string value)
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        var (url, _) = Link(await app.Get($"/bikes/{id}/photo?link", Ann));
        var changed = System.Text.RegularExpressions.Regex.Replace(url, $"([?&]{parameter}=)[^&]*", m => m.Groups[1].Value + value);
        changed.ShouldNotBe(url);

        var answer = await app.Get(changed, caller: null);

        answer.Status.ShouldBe(HttpStatusCode.Forbidden, answer.Text);
        Code(answer).ShouldBe(ChangeEndpoints.FileLinkInvalidCode);
    }

    [Fact]
    public async Task A_link_to_another_tenant_Should_be_403()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        var (url, _) = Link(await app.Get($"/bikes/{id}/photo?link", Ann));

        var answer = await app.Get(url.Replace(TenantA.ToString("D"), TenantB.ToString("D"), StringComparison.Ordinal), caller: null);

        answer.Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_link_signed_with_the_old_key_Should_still_work_during_a_rotation()
    {
        var time = new FakeTimeProvider(Now);
        string url;
        var photo = Samples.Jpeg(900);
        await using (var before = await Start(time: time, linkKeys: LinkKey))
        {
            var id = await before.Register(Ann, photo);
            (url, _) = Link(await before.Get($"/bikes/{id}/photo?link", Ann));
            // the same store is not shared between apps: verify the signature only, the content answers 404 in the new app
        }

        await using var rotated = await Start(time: time, linkKeys: ["a-new-key-of-at-least-thirty-two-bytes!!", LinkKey]);
        await using var replaced = await Start(time: time, linkKeys: "a-new-key-of-at-least-thirty-two-bytes!!");

        (await rotated.Get(url, caller: null)).Status.ShouldBe(HttpStatusCode.NotFound);        // signature accepted, no such file here
        (await replaced.Get(url, caller: null)).Status.ShouldBe(HttpStatusCode.Forbidden);      // the old key is gone
    }

    [Fact]
    public async Task A_link_of_a_deleted_file_Should_be_404()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        var (url, _) = Link(await app.Get($"/bikes/{id}/photo?link", Ann));
        var file = Guid.Parse(url.Split('?')[0].Split('/')[^1]);

        (await app.Blobs.Delete(TenantA, file, TestContext.Current.CancellationToken)).ShouldBeTrue();
        var answer = await app.Get(url, caller: null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Text);
        Code(answer).ShouldBe("File.NotFound");
    }

    [Fact]
    public async Task A_deleted_or_erased_file_Should_be_404_and_not_304()
    {
        await using var app = await Start();
        var (deleted, erased) = (await app.Register(Ann), await app.Register(Ann, Samples.Jpeg(seed: 2)));
        foreach (var (id, gone) in new[] { (deleted, false), (erased, true) })
        {
            var (url, _) = Link(await app.Get($"/bikes/{id}/photo?link", Ann));
            var etag = (await app.Get(url, caller: null)).Response.Headers.ETag!;
            if (gone)
                await app.Keys.EraseTenant(TenantA, TestContext.Current.CancellationToken);
            else
                (await app.Blobs.Delete(TenantA, Guid.Parse(url.Split('?')[0].Split('/')[^1]), TestContext.Current.CancellationToken)).ShouldBeTrue();

            (await app.Get(url, caller: null, h => h.IfNoneMatch.Add(etag))).Status.ShouldBe(HttpStatusCode.NotFound);
            (await app.Get($"/bikes/{id}/photo", Ann, h => h.IfNoneMatch.Add(etag))).Status.ShouldBe(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task A_link_Should_answer_304_for_its_hash()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);
        var (url, _) = Link(await app.Get($"/bikes/{id}/photo?link", Ann));
        var first = await app.Get(url, caller: null);

        var again = await app.Get(url, caller: null, h => h.IfNoneMatch.Add(first.Response.Headers.ETag!));

        again.Status.ShouldBe(HttpStatusCode.NotModified);
    }

    [Fact]
    public async Task Without_keys_asking_for_a_link_Should_fail_naming_the_configuration()
    {
        await using var app = await Start(linkKeys: "short");
        var id = await app.Register(Ann);

        var error = await Should.ThrowAsync<InvalidOperationException>(async () => await app.Get($"/bikes/{id}/photo?link", Ann));

        error.Message.ShouldContain("Tarol:Files:Links:Keys");
    }
}
