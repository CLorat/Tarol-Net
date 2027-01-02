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

    /// <summary>A request's body that says when somebody reads it: a scope's upload is read by the store only, which has its place by then.</summary>
    private sealed class Watched(Stream body, TaskCompletionSource read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            read.TrySetResult();
            return body.ReadAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task One_too_many_Should_be_503_with_Retry_After_for_a_change_and_for_a_scope()
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartWith(One, map: app => app.Use(next => http =>
        {
            if (http.Request.Headers.ContainsKey("X-Slow"))
                http.Request.Body = new Watched(http.Request.Body, read);
            return next(http);
        }));
        var id = await app.Register(Ann);
        var pictures = $"/bikes/{id}/tour/pictures";
        using var slow = new Slow(ScopedRouteTests.Jpeg);
        slow.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        var first = app.Send(HttpMethod.Post, pictures, Ann, static h => h.Add("X-Slow", "1"), slow);
        await read.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var change = await app.Put($"/bikes/{id}/photo", Ann, new Part("photo", Samples.Jpeg(), "image/jpeg"));
        var scoped = await app.Send(HttpMethod.Post, pictures, Ann, null, new ByteArrayContent(ScopedRouteTests.Jpeg) { Headers = { ContentType = new("image/jpeg") } });

        foreach (var answer in new[] { change, scoped })
        {
            answer.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, answer.Text);
            JsonElement.Parse(answer.Text).GetProperty("code").GetString().ShouldBe("File.Busy");
            answer.Response.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(5));
        }

        slow.Go();
        (await first.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Status.ShouldBe(HttpStatusCode.OK);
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
