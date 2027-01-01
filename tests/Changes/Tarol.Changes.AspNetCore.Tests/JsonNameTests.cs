using System.Net;
using System.Text.Json;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>A request's members are named as the application it came to names them, also when a process runs several: the names of the first were everybody's once.</summary>
public sealed class JsonNameTests
{
    private static readonly Caller Paula = new("paula", TenantA, "reader", "auctions:read");

    [Fact]
    public async Task Each_application_of_a_process_Should_have_its_own_names()
    {
        await using var camel = await Start();
        await using var upper = await Start(endpoints: o => o.Json = new JsonSerializerOptions(o.Json) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper, PropertyNameCaseInsensitive = false });

        for (var turn = 0; turn < 2; turn++)                                       // neither is the first each time
        {
            await Reads(camel, "title", "reserve", "endsAt", "highReserve", "count");
            await Reads(upper, "TITLE", "RESERVE", "ENDS_AT", "HIGH_RESERVE", "COUNT");
        }
    }

    private static async Task Reads(TestApp app, string title, string reserve, string endsAt, string highReserve, string count)
    {
        // a command's body
        var created = await app.Post("/auctions", $$"""{"{{title}}":"Irises","{{reserve}}":100,"{{endsAt}}":"{{TimeProvider.System.GetUtcNow().AddDays(7):O}}"}""", Alice);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);

        // an operation's query string
        var suggested = await app.Get($"/reserves?{count}=1", Alice);
        suggested.Status.ShouldBe(HttpStatusCode.OK, suggested.Body);

        // a list's filter, and the facet of that name
        (await app.Get($"/auctions/facets?{highReserve}=perhaps", Paula)).Status.ShouldBe(HttpStatusCode.BadRequest);
        var counted = await app.Get($"/auctions/facets?facets={highReserve}", Paula);
        counted.Status.ShouldBe(HttpStatusCode.OK, counted.Body);
    }
}
