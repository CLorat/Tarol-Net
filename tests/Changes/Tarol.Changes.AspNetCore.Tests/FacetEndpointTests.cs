using System.Net;
using System.Text.Json;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>
/// Facets over HTTP (queries.md §27): <c>?facets=</c> names the list's enum, boolean and id filters; the page adds the counts of
/// every row of the filters and the caller's scope, values written as the filter reads them; the document types them.
/// </summary>
public sealed class FacetEndpointTests : IAsyncLifetime
{
    private static readonly Caller Paula = new("paula", TenantA, "reader", "auctions:read");      // a parent: alice's and bob's auctions
    private static readonly Caller Carl = new("carl", TenantA, "seller");

    private TestApp _app = null!;
    private string _last = "";

    public async ValueTask InitializeAsync()
    {
        _app = await Start(endpoints: o => o.Queries.ReadAfterTimeout = TimeSpan.FromSeconds(10));
        foreach (var (caller, title, reserve) in new[]
                 {
                     (Alice, "Old Vase", 100), (Alice, "Old Chair Vase", 900), (Bob, "Blue Vase", 100), (Bob, "Old Chair Chair", 50), (Carl, "Red Chair", 700),
                 })
        {
            var created = await _app.Post("/auctions", Auction(title, reserve), caller);
            created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
            _last = created.Response.Headers.GetValues(Positions.PositionHeader).Single();
            if (title == "Blue Vase")
            {
                var id = JsonElement.Parse(created.Body).GetProperty("id").GetString();
                var closed = await _app.Send(HttpMethod.Post, $"/auctions/{id}/close", null, caller);
                closed.Status.ShouldBe(HttpStatusCode.NoContent, closed.Body);
                _last = closed.Response.Headers.GetValues(Positions.PositionHeader).Single();
            }
        }
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private Task<Answer> List(string path, Caller? caller = null) => _app.Get(path, caller ?? Rita, h => h.Add(Positions.ReadAfterHeader, _last));

    private static JsonElement Ok(Answer answer)
    {
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Body);
        return JsonElement.Parse(answer.Body);
    }

    // "Open=4, Closed=1": the values of one facet in the answer's order
    private static string Counts(JsonElement page, string facet)
        => string.Join(", ", page.GetProperty("facets").GetProperty(facet).EnumerateArray()
            .Select(v => $"{(v.GetProperty("value").ValueKind == JsonValueKind.Null ? "null" : v.GetProperty("value").ToString())}={v.GetProperty("count").GetInt64()}"));

    [Fact]
    public async Task A_list_counts_every_row_of_the_filters_per_value_of_its_facets()
    {
        var page = Ok(await List("/auctions/facets?facets=status,highReserve&facets=category,tags&limit=1"));

        page.GetProperty("items").GetArrayLength().ShouldBe(1);
        Counts(page, "status").ShouldBe("Open=4, Closed=1");                                // an enum by its name
        Counts(page, "highReserve").ShouldBe("False=3, True=2");                            // a boolean as true/false
        page.GetProperty("facets").GetProperty("highReserve")[0].GetProperty("value").ValueKind.ShouldBe(JsonValueKind.False);
        Counts(page, "category").ShouldBe($"{AuctionFacetRow.Antiques}=3, null=2");         // an id; null for the rows without one
        Counts(page, "tags").ShouldBe($"{AuctionFacetRow.Furniture}=3, {AuctionFacetRow.Glass}=3");   // per element, a row once (Chair Chair)
        page.GetProperty("facetsCapped").GetArrayLength().ShouldBe(0);
        page.GetProperty("facets").EnumerateObject().Select(p => p.Name).ShouldBe(["status", "highReserve", "category", "tags"]);
    }

    [Fact]
    public async Task The_filters_apply_to_the_counts_and_no_facet_asked_answers_none()
    {
        var open = Ok(await List($"/auctions/facets?status=Open&facets=tags&facets=category"));
        var plain = Ok(await List("/auctions/facets"));

        Counts(open, "tags").ShouldBe($"{AuctionFacetRow.Furniture}=3, {AuctionFacetRow.Glass}=2");       // Blue Vase is closed
        Counts(open, "category").ShouldBe($"{AuctionFacetRow.Antiques}=3, null=1");
        plain.TryGetProperty("facets", out _).ShouldBeFalse();
        plain.TryGetProperty("facetsCapped", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task A_scoped_list_counts_only_the_rows_the_caller_may_read()
    {
        var family = Ok(await List("/family/auctions?facets=status", Paula));
        var all = Ok(await List("/auctions?facets=status"));

        Counts(family, "status").ShouldBe("Open=3, Closed=1");                              // carl's auction is not paula's to count
        Counts(all, "status").ShouldBe("Open=4, Closed=1");
    }

    [Theory]
    [InlineData("facets=title")]                                                             // a filter, but a text: no facet
    [InlineData("facets=status,nope")]
    [InlineData("facets=sort")]
    public async Task A_name_that_is_no_facet_of_the_list_is_a_field_error(string query)
    {
        var list = await List("/auctions/facets?" + query);

        list.Status.ShouldBe(HttpStatusCode.BadRequest, list.Body);
        JsonElement.Parse(list.Body).GetProperty("errors").GetProperty("facets")[0].GetString().ShouldBe(ChangeEndpoints.UnknownKeyCode);
    }

    [Fact]
    public async Task A_list_without_facet_filters_refuses_the_key()
    {
        var list = await List("/auctions/by-day?facets=endsOn");

        list.Status.ShouldBe(HttpStatusCode.BadRequest, list.Body);
        JsonElement.Parse(list.Body).GetProperty("errors").GetProperty("facets")[0].GetString().ShouldBe(ChangeEndpoints.UnknownKeyCode);
    }

    [Fact]
    public async Task A_name_twice_or_in_another_case_counts_once()
    {
        var page = Ok(await List("/auctions/facets?facets=Status,status&facets=STATUS"));

        page.GetProperty("facets").EnumerateObject().Select(p => p.Name).ShouldBe(["status"]);
    }

    [Fact]
    public async Task The_tag_changes_when_a_count_changes_on_another_page()
    {
        var first = await List("/auctions/facets?facets=status&limit=1");
        var tag = first.Response.Headers.ETag!.ToString();
        var unchanged = await _app.Get("/auctions/facets?facets=status&limit=1", Rita, h => h.Add("If-None-Match", tag));
        unchanged.Status.ShouldBe(HttpStatusCode.NotModified);

        var created = await _app.Post("/auctions", Auction("Zz Last", 100), Carl);
        _last = created.Response.Headers.GetValues(Positions.PositionHeader).Single();
        var after = await _app.Get("/auctions/facets?facets=status&limit=1", Rita, h => { h.Add("If-None-Match", tag); h.Add(Positions.ReadAfterHeader, _last); });

        after.Status.ShouldBe(HttpStatusCode.OK, after.Body);                               // the first row is the same, a count is not
        Counts(Ok(after), "status").ShouldBe("Open=5, Closed=1");
    }

    [Fact]
    public async Task The_document_types_the_facets_parameter_and_the_counts()
    {
        var get = JsonElement.Parse(await _app.Client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))
            .GetProperty("paths").GetProperty("/auctions/facets").GetProperty("get");

        var parameter = get.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "facets");
        parameter.GetProperty("schema").GetProperty("type").GetString().ShouldBe("array");
        parameter.GetProperty("schema").GetProperty("items").GetProperty("enum").EnumerateArray().Select(e => e.GetString())
            .ShouldBe(["status", "highReserve", "category", "tags"]);
        var page = get.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        var facets = page.GetProperty("properties").GetProperty("facets").GetProperty("properties");
        var status = facets.GetProperty("status").GetProperty("items").GetProperty("properties");
        status.GetProperty("value").GetProperty("enum").EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Null ? null : e.GetString())
            .ShouldBe(["Open", "Closed", null]);
        status.GetProperty("count").GetProperty("format").GetString().ShouldBe("int64");
        facets.GetProperty("highReserve").GetProperty("items").GetProperty("properties").GetProperty("value").GetProperty("type").EnumerateArray()
            .Select(t => t.GetString()).ShouldBe(["null", "boolean"], ignoreOrder: true);
        facets.GetProperty("tags").GetProperty("items").GetProperty("properties").GetProperty("value").GetProperty("format").GetString().ShouldBe("uuid");
        page.GetProperty("properties").GetProperty("facetsCapped").GetProperty("items").GetProperty("enum").GetArrayLength().ShouldBe(4);
        var byDay = JsonElement.Parse(await _app.Client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))
            .GetProperty("paths").GetProperty("/auctions/by-day").GetProperty("get");
        byDay.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("properties").TryGetProperty("facets", out _).ShouldBeFalse();     // no facet filter, no facets
    }
}
