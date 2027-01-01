using System.Net;
using System.Text;
using static Tarol.Changes.AspNetCore.Files.Tests.FileApp;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>An entry's own limit of its request (<c>[Endpoint(…, MaxBody = …)]</c>, N-60).</summary>
public sealed class MaxBodyTests
{
    private const int Own = 200_000;                                        // TellStory's and TellPage's
    private static readonly int Frame = Story(0).Length;

    private static string Story(int length) => "{\"story\":\"" + new string('x', length) + "\"}";

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task A_command_with_its_own_limit_Should_take_a_body_up_to_it_and_no_other_command()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);

        var most = await app.Send(HttpMethod.Put, $"/bikes/{id}/story", Ann, null, Json(Story(Own - Frame)));
        var above = await app.Send(HttpMethod.Put, $"/bikes/{id}/story", Ann, null, Json(Story(Own - Frame + 1)));
        var other = await app.Post("/bikes", Ann, Part.Json("{\"name\":\"" + new string('x', 70_000) + "\"}"), new Part("photo", Samples.Jpeg(), "image/jpeg"));

        most.Status.ShouldBe(HttpStatusCode.NoContent, most.Text);
        above.Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        other.Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);            // the application's 64 KiB
    }

    [Fact]
    public async Task The_limit_Should_hold_without_a_content_length()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);

        (await app.Send(HttpMethod.Put, $"/bikes/{id}/story", Ann, null, new Chunked(Story(Own - Frame)))).Status.ShouldBe(HttpStatusCode.NoContent);
        (await app.Send(HttpMethod.Put, $"/bikes/{id}/story", Ann, null, new Chunked(Story(Own - Frame + 1)))).Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task With_a_file_it_Should_be_the_limit_of_the_input_part()
    {
        await using var app = await Start();
        var id = await app.Register(Ann);

        var most = await app.Put($"/bikes/{id}/page", Ann, Part.Json(Story(Own - Frame)), new Part("photo", Samples.Jpeg(300_000), "image/jpeg"));
        var above = await app.Put($"/bikes/{id}/page", Ann, new Part("photo", Samples.Jpeg(seed: 2), "image/jpeg"), Part.Json(Story(Own - Frame + 1)));

        most.Status.ShouldBe(HttpStatusCode.NoContent, most.Text);
        above.Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        app.Blobs.Count.ShouldBe(2);                                        // the registration's and the page's, not the refused one's
    }

    [Fact]
    public async Task A_lower_limit_of_the_server_Should_be_raised_for_that_command_only()
    {
        await using var app = await StartOnKestrel(serverLimit: 32_000);
        var id = await app.Register(Ann);

        var story = await app.Send(HttpMethod.Put, $"/bikes/{id}/story", Ann, null, Json(Story(Own - Frame)));
        var chunked = await app.Send(HttpMethod.Put, $"/bikes/{id}/story", Ann, null, new Chunked(Story(Own - Frame)));
        var page = await app.Put($"/bikes/{id}/page", Ann, Part.Json(Story(Own - Frame)), new Part("photo", Samples.Jpeg(300_000), "image/jpeg"));
        var above = await app.Send(HttpMethod.Put, $"/bikes/{id}/story", Ann, null, new Chunked(Story(Own)));
        // asks before it sends the body: the server closes the connection of a request it refuses by its length
        var other = await app.Multipart(HttpMethod.Post, "/bikes", Ann, static headers => headers.ExpectContinue = true,
            Part.Json("{\"name\":\"" + new string('x', 40_000) + "\"}"), new Part("photo", Samples.Jpeg(), "image/jpeg"));

        story.Status.ShouldBe(HttpStatusCode.NoContent, story.Text);
        chunked.Status.ShouldBe(HttpStatusCode.NoContent, chunked.Text);
        page.Status.ShouldBe(HttpStatusCode.NoContent, page.Text);
        above.Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        other.Status.ShouldBe(HttpStatusCode.RequestEntityTooLarge);            // below the application's 64 KiB: the server's answer
    }

    /// <summary>A JSON body whose length the client does not say.</summary>
    private sealed class Chunked : StreamContent
    {
        public Chunked(string json) : base(new MemoryStream(Encoding.UTF8.GetBytes(json)), 1000)
            => Headers.ContentType = new("application/json");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
