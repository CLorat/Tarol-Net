using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>A member a record doesn't have was left out without a word: a misspelt one answered 204 and stored nothing.</summary>
public sealed class UnknownMemberTests
{
    private static async Task<(TestApp App, string Path)> Start(UnknownMembers? members = null, Action<ChangeEndpointOptions>? more = null)
    {
        var app = await TestApp.Start(more: roles => roles.Role("seller").May<WriteCatalogue>(), endpoints: o =>
        {
            if (members is { } set)
                o.UnknownMembers = set;
            more?.Invoke(o);
        });
        return (app, $"/auctions/{await app.Created(Alice)}/catalogue");
    }

    private static Dictionary<string, string[]> Errors(Answer answer)
    {
        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Body);
        using var body = JsonDocument.Parse(answer.Body);
        return body.RootElement.GetProperty("errors").EnumerateObject().ToDictionary(static e => e.Name, static e => e.Value.EnumerateArray().Select(static c => c.GetString()!).ToArray());
    }

    [Theory]
    [InlineData("""{"entry":{"number":1,"artst":"Ada"}}""", "entry.artst")]
    [InlineData("""{"entry":{"number":1},"more":[{"number":1},{"number":2,"artst":"Ada"}]}""", "more[1].artst")]
    [InlineData("""{"entry":{"number":1},"others":[{"number":2,"artst":"Ada"}]}""", "others[0].artst")]
    [InlineData("""{"entry":{"number":1},"walls":{"North":{"number":2,"artst":"Ada"}}}""", "walls[North].artst")]
    [InlineData("""{"entry":{"number":1},"spot":{"x":1,"y":2,"z":3}}""", "spot.z")]
    [InlineData("""{"entry":{"number":1},"spots":[null,{"x":1,"y":2,"z":3}]}""", "spots[1].z")]
    [InlineData("""{"entry":{"number":1},"section":{"name":"a","sections":[{"name":"b","sections":[{"name":"c","sections":[{"name":"d","sections":[{"name":"e","nme":"f"}]}]}]}]}}""",
        "section.sections[0].sections[0].sections[0].sections[0].nme")]
    [InlineData("""{"entry":{"number":1},"section":{"name":"a","mark":{"name":"b","nme":"c"}}}""", "section.mark.nme")]
    [InlineData("""{"entry":{"number":1,"extra":{"number":1,"deep":[{"artst":1}]}}}""", "entry.extra")]
    [InlineData("""{"entry":{"number":1,"subtitle":"x"}}""", "entry.subtitle")]                   // its JSON name is another
    [InlineData("""{"entry":{"number":1,"secret":"x"}}""", "entry.secret")]                       // [JsonIgnore]: nobody gets it, and nobody reads it
    [InlineData("""{"entry":{"number":1},"notes":{"first":"x","entry":{"number":1,"artst":"Ada"}}}""", "notes.entry.artst")]
    public async Task A_member_a_record_doesn_t_have_Should_be_refused_at_its_path(string body, string path)
    {
        var (app, url) = await Start();
        await using var _ = app;
        var before = app.Store.Recorded.Count;

        var answer = await app.Send(HttpMethod.Put, url, body, Alice);

        var error = Errors(answer).ShouldHaveSingleItem();
        error.Key.ShouldBe(path);
        error.Value.ShouldBe(["Unknown"]);
        app.Store.Recorded.Count.ShouldBe(before);
    }

    [Theory]
    [InlineData("""{"entry":{"number":1,"artist":"Ada","sub_title":"x","hint":"y","label":"what a page got and sends back"}}""")]
    [InlineData("""{"entry":{"Number":1,"ARTIST":"Ada"}}""")]                                    // the web's options don't look at the case
    [InlineData("""{"entry":{"number":1,"artist":"Ada"},"more":null,"section":null,"spot":null,"walls":{"North":null}}""")]
    [InlineData("""{"entry":{"number":1,"artist":"Ada"},"tags":{"first":"x","anything":{"else":1}}}""")]
    [InlineData("""{"entry":{"number":1,"artist":"Ada"},"notes":{"first":"x","anything":{"else":1}}}""")]
    [InlineData("""{"entry":{"number":1,"artist":"Ada"},"frame":{"mm":20,"colour":"gold"}}""")]   // read by a converter of its own, which passes over the colour
    [InlineData("""{"entry":{"number":1,"artist":"Ada","stamp":{"printed":"gold"}}}""")]
    [InlineData("""{"entry":{"number":1,"artist":"Ada"},"media":{"$type":"picture","name":"x","width":3}}""")]
    public async Task What_a_record_has_or_takes_Should_pass(string body)
    {
        var (app, url) = await Start();
        await using var _ = app;

        var answer = await app.Send(HttpMethod.Put, url, body, Alice);

        answer.Status.ShouldBe(HttpStatusCode.NoContent, answer.Body);
        app.Store.Recorded[^1].Event.Event.ShouldBe(new Auction.Watched("Ada"));
    }

    [Fact]
    public async Task Every_error_Should_come_at_once_and_no_more_than_a_hundred()
    {
        var (app, url) = await Start();
        await using var _ = app;

        var some = Errors(await app.Send(HttpMethod.Put, url, """{"entry":{"nmber":1},"more":[{"number":"x"}],"spot":{"x":1,"y":2,"z":3}}""", Alice));
        some.Keys.Order().ShouldBe(["entry.nmber", "entry.number", "more", "spot.z"]);
        some["entry.number"].ShouldBe(["Required"]);

        var many = string.Join(',', Enumerable.Range(0, 500).Select(static i => $"\"m{i}\":{i}"));
        Errors(await app.Send(HttpMethod.Put, url, $$$"""{"entry":{"number":1,{{{many}}}}}""", Alice)).Count.ShouldBe(100);

        var name = new string('n', 5_000);                                      // the caller's text is not sent back whole
        Errors(await app.Send(HttpMethod.Put, url, $$$"""{"entry":{"number":1,"{{{name}}}":1}}""", Alice)).ShouldHaveSingleItem().Key.Length.ShouldBeLessThan(120);
    }

    [Fact]
    public async Task Beside_the_input_s_own_members_Should_be_left_out_unless_the_application_says_otherwise()
    {
        const string body = """{"auction":"0193a000-0000-7000-8000-00000000000a","entry":{"number":1,"artist":"Ada"},"extra":{"deep":[1]}}""";
        var (usual, url) = await Start();
        await using (usual)
            (await usual.Send(HttpMethod.Put, url, body, Alice)).Status.ShouldBe(HttpStatusCode.NoContent);

        var (strict, strictUrl) = await Start(UnknownMembers.Refused);
        await using (strict)
        {
            var error = Errors(await strict.Send(HttpMethod.Put, strictUrl, body, Alice)).ShouldHaveSingleItem();
            error.Key.ShouldBe("extra");                                        // the route's own member may stand in the body
            error.Value.ShouldBe(["Unknown"]);
        }
    }

    [Fact]
    public async Task An_application_Should_be_able_to_leave_them_out_everywhere_as_before()
    {
        var (app, url) = await Start(UnknownMembers.Ignored);
        await using var _ = app;

        (await app.Send(HttpMethod.Put, url, """{"entry":{"number":1,"artst":"Ada"}}""", Alice)).Status.ShouldBe(HttpStatusCode.NoContent);

        app.Store.Recorded[^1].Event.Event.ShouldBe(new Auction.Watched("no artist"));
    }

    /// <summary>With one, <c>$id</c> and <c>$ref</c> stand between the members, so nothing is refused there.</summary>
    [Fact]
    public async Task What_a_reference_handler_writes_Should_pass()
    {
        var (app, url) = await Start(more: static o => o.Json = new JsonSerializerOptions(o.Json) { ReferenceHandler = ReferenceHandler.Preserve });
        await using var _ = app;

        var answer = await app.Send(HttpMethod.Put, url, """{"entry":{"$id":"1","number":1,"artist":"Ada"}}""", Alice);

        answer.Status.ShouldBe(HttpStatusCode.NoContent, answer.Body);
        app.Store.Recorded[^1].Event.Event.ShouldBe(new Auction.Watched("Ada"));
    }

    [Fact]
    public async Task A_value_that_is_none_Should_stop_the_start()
        => (await Should.ThrowAsync<InvalidOperationException>(() => TestApp.Start(endpoints: static o => o.UnknownMembers = (UnknownMembers)9))).Message.ShouldContain("UnknownMembers");

    [Fact]
    public async Task Names_Should_be_those_of_the_application()
    {
        await using var app = await TestApp.Start(more: static roles => roles.Role("seller").May<WriteCatalogue>(), endpoints: static o => o.Json = new JsonSerializerOptions(o.Json) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper, PropertyNameCaseInsensitive = false });
        var created = await app.Send(HttpMethod.Post, "/auctions", """{"TITLE":"Sunflowers","RESERVE":1,"ENDS_AT":"2126-12-01T00:00:00Z"}""", Alice);
        var url = created.Response.Headers.Location!.ToString() + "/catalogue";

        (await app.Send(HttpMethod.Put, url, """{"ENTRY":{"NUMBER":1,"ARTIST":"Ada"}}""", Alice)).Status.ShouldBe(HttpStatusCode.NoContent);
        Errors(await app.Send(HttpMethod.Put, url, """{"ENTRY":{"NUMBER":1,"ARTST":"Ada"}}""", Alice)).ShouldHaveSingleItem().Key.ShouldBe("ENTRY.ARTST");
        Errors(await app.Send(HttpMethod.Put, url, """{"ENTRY":{"NUMBER":1,"artist":"Ada"}}""", Alice)).ShouldHaveSingleItem().Value.ShouldBe(["Unknown"]);
    }
}
