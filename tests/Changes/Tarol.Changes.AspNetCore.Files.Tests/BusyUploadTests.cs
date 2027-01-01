using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Tarol.Files;
using static Tarol.Changes.AspNetCore.Files.Tests.FileApp;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>More uploads at once than the host takes: a clear answer, and the slow one goes on.</summary>
public sealed class BusyUploadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void One(UploadOptions uploads) => (uploads.MaxReceiving, uploads.MaxWaiting) = (1, 0);

    /// <summary>A file whose second half comes when the test says so.</summary>
    private sealed class Slow(byte[] bytes) : HttpContent
    {
        private readonly TaskCompletionSource _rest = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Go() => _rest.SetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length / 2), Ct);
            await stream.FlushAsync(Ct);
            await _rest.Task.WaitAsync(Ct);
            await stream.WriteAsync(bytes.AsMemory(bytes.Length / 2), Ct);
        }

        protected override bool TryComputeLength(out long length) => (length = 0) != 0;
    }

    [Fact]
    public async Task One_too_many_Should_be_503_with_Retry_After_for_a_change_and_for_a_scope()
    {
        await using var app = await StartWith(One);
        var id = await app.Register(Ann);
        using var slow = new Slow(Samples.Jpeg(4000));
        slow.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        using var form = new MultipartFormDataContent { { new StringContent("""{"name":"Slow"}""", new MediaTypeHeaderValue("application/json")), "input" }, { slow, "photo", "photo.jpg" } };
        var first = app.Send(HttpMethod.Post, "/bikes", Ann, null, form);

        Answer change;
        do                                                                      // until the first one's head is there
            change = await app.Put($"/bikes/{id}/photo", Ann, new Part("photo", Samples.Jpeg(), "image/jpeg"));
        while (change.Status == HttpStatusCode.NoContent);
        var scoped = await app.Send(HttpMethod.Post, $"/bikes/{id}/tour/pictures", Ann, null, new ByteArrayContent(Samples.Jpeg()) { Headers = { ContentType = new("image/jpeg") } });

        foreach (var answer in new[] { change, scoped })
        {
            answer.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, answer.Text);
            JsonElement.Parse(answer.Text).GetProperty("code").GetString().ShouldBe("File.Busy");
            answer.Response.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(5));
        }

        slow.Go();
        (await first).Status.ShouldBe(HttpStatusCode.Created);
        (await app.Put($"/bikes/{id}/photo", Ann, new Part("photo", Samples.Jpeg(), "image/jpeg"))).Status.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task The_document_Should_name_the_answer()
    {
        await using var app = await Start();

        var document = JsonElement.Parse((await app.Get("/openapi/v1.json", null)).Text);

        var create = document.GetProperty("paths").GetProperty("/bikes").GetProperty("post");
        create.GetProperty("responses").GetProperty("503").GetProperty("headers").TryGetProperty("Retry-After", out _).ShouldBeTrue();
        create.GetProperty("x-tarol-errors").EnumerateArray().Select(static c => c.GetString()).ShouldContain("File.Busy");
    }
}
