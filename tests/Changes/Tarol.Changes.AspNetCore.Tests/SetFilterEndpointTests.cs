using System.Net;
using System.Text.Json;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>
/// N-19 over HTTP: an array member of a list query is a set filter read from the repeated key: on an array column the row
/// shares a value with the set, on a scalar column it is one of them. The OpenAPI document describes it as an exploded array.
/// </summary>
public sealed class SetFilterEndpointTests : IAsyncLifetime
{
    private TestApp _app = null!;
    private string _last = "";

    public async ValueTask InitializeAsync()
    {
        _app = await Start(endpoints: o => o.Queries.ReadAfterTimeout = TimeSpan.FromSeconds(10));
        foreach (var title in new[] { "Old Vase", "Blue Vase", "Old Chair" })
        {
            var created = await _app.Post("/auctions", Auction(title), Alice);
            created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
            _last = created.Response.Headers.GetValues(Positions.PositionHeader).Single();
        }
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private Task<Answer> List(string query) => _app.Get("/auctions/by-words" + query, Alice, h => h.Add(Positions.ReadAfterHeader, _last));

    private static string[] Titles(Answer answer)
        => [.. JsonElement.Parse(answer.Body).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_repeated_key_lists_the_rows_whose_array_shares_a_value_with_the_set()
    {
        Titles(await List("?words=Vase")).ShouldBe(["Blue Vase", "Old Vase"]);
        Titles(await List("?words=Blue&words=Chair")).ShouldBe(["Blue Vase", "Old Chair"]);
        Titles(await List("?words=Old&words=Old")).ShouldBe(["Old Chair", "Old Vase"]);
        Titles(await List("?words=Table")).ShouldBeEmpty();
        Titles(await List("?words=vase")).ShouldBeEmpty();                     // values compare as stored: case-sensitive
        Titles(await List("")).Length.ShouldBe(3);                             // absent: no filter
        var row = JsonElement.Parse((await List("?words=Chair")).Body).GetProperty("items")[0];
        row.GetProperty("words").EnumerateArray().Select(w => w.GetString()).ShouldBe(["Old", "Chair"]);
    }

    [Fact]
    public async Task On_a_scalar_column_the_set_is_one_of_its_values_and_combines_with_the_other_filters()
    {
        Titles(await List("?status=Open")).Length.ShouldBe(3);
        Titles(await List("?status=Closed")).ShouldBeEmpty();
        Titles(await List("?status=closed&status=open&words=Vase")).ShouldBe(["Blue Vase", "Old Vase"]);
        Titles(await List("?words=Vase&seller=nobody")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("status=Open&status=Gone")]
    [InlineData("status=1")]
    public async Task A_value_that_does_not_parse_is_a_field_error(string query)
    {
        var list = await List("?" + query);

        list.Status.ShouldBe(HttpStatusCode.BadRequest, list.Body);
        JsonElement.Parse(list.Body).GetProperty("errors").GetProperty("status")[0].GetString().ShouldBe("Format");
    }

    [Fact]
    public async Task A_set_binds_the_cursor()
    {
        var first = await _app.Get("/auctions/by-words?words=Old&limit=1", Alice, h => h.Add(Positions.ReadAfterHeader, _last));
        var next = JsonElement.Parse(first.Body).GetProperty("next").GetString().ShouldNotBeNull();

        (await List($"?words=Old&limit=1&after={Uri.EscapeDataString(next)}")).Status.ShouldBe(HttpStatusCode.OK);
        (await List($"?words=Vase&limit=1&after={Uri.EscapeDataString(next)}")).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_document_describes_a_set_as_an_exploded_array()
    {
        var get = JsonElement.Parse(await _app.Client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))
            .GetProperty("paths").GetProperty("/auctions/by-words").GetProperty("get");
        var parameters = get.GetProperty("parameters").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);

        var words = parameters["words"];
        words.GetProperty("schema").GetProperty("type").GetString().ShouldBe("array");
        words.GetProperty("schema").GetProperty("items").GetProperty("type").GetString().ShouldBe("string");
        // style form and explode true are a query parameter's defaults: the key repeated, as the endpoint reads it
        (words.TryGetProperty("style", out var style) ? style.GetString() : "form").ShouldBe("form");
        (!words.TryGetProperty("explode", out var explode) || explode.GetBoolean()).ShouldBeTrue();
        words.GetProperty("description").GetString()!.ShouldContain("the row's words");
        parameters["status"].GetProperty("schema").GetProperty("items").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ShouldBe(["Open", "Closed"]);
        parameters["seller"].GetProperty("schema").GetProperty("type").GetString().ShouldBe("string");
        parameters["seller"].TryGetProperty("explode", out _).ShouldBeFalse();
    }
}
