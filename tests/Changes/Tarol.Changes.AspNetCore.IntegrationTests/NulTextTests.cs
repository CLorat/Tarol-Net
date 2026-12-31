using System.Net;
using System.Text.Json;
using Npgsql;
using Tarol.Persistence.Npgsql;
using Tarol.Queries;
using Tarol.Queries.Npgsql;
using Tarol.Search.Npgsql;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.IntegrationTests;

/// <summary>A range over a text column: its request members have names of their own.</summary>
[Endpoint("GET /auctions/titles")]
public sealed record AuctionsByTitle([AtLeast(nameof(Tests.AuctionRow.Title))] string? From, [AtMost(nameof(Tests.AuctionRow.Title))] string? Until) : IQuery<Tests.AuctionRow>;

/// <summary>PostgreSQL has no U+0000 in a text and refuses the parameter (22021): a caller who sends it gets 400 on the member.</summary>
[Trait("Category", "Integration")]
public sealed class NulTextTests(Postgres postgres) : IAsyncLifetime
{
    private NpgsqlDataSource _db = null!;
    private Tests.TestApp _app = null!;

    public async ValueTask InitializeAsync()
    {
        var schema = postgres.NewSchema();
        _db = NpgsqlDataSource.Create(postgres.ConnectionString);
        _app = await Start(
            store: tarol => tarol.UseNpgsqlStore(postgres.ConnectionString, new NpgsqlStoreOptions { Schema = schema }).UseNpgsqlReadModels(),
            endpoints: static o => o.Queries.ReadAfterTimeout = TimeSpan.FromSeconds(20),
            search: true, searchIndex: new NpgsqlSearchIndex(_db, schema), users: static _ => { });
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _db.DisposeAsync();
    }

    [Theory]
    [InlineData("/auctions?seller=", "seller", "Format")]                        // equal
    [InlineData("/auctions/by-words?words=ok&words=", "words", "Format")]         // one of a set, over an array column
    [InlineData("/auctions/titles?from=", "from", "Format")]                      // a range, by its own name and not the column's
    [InlineData("/auctions/titles?from=a&until=", "until", "Format")]
    [InlineData("/auctions/search?q=", "q", "Format")]                            // a part of a text
    [InlineData("/search?q=", "q", "Search.Text")]
    [InlineData("/users?id=", "id", "Format")]
    public async Task Text_with_U0000_in_the_query_string_is_a_field_error(string path, string member, string code)
    {
        var created = await _app.Post("/auctions", Auction("a vase"), Alice);
        var position = created.Response.Headers.GetValues(Positions.PositionHeader).Single();

        var fine = await _app.Get(path + "a", Ada, h => h.Add(Positions.ReadAfterHeader, position));
        var refused = await _app.Get(path + "a%00", Ada);

        fine.Status.ShouldBe(HttpStatusCode.OK, fine.Body);
        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        var error = JsonElement.Parse(refused.Body).GetProperty("errors").EnumerateObject().ShouldHaveSingleItem();
        error.Name.ShouldBe(member);
        error.Value.EnumerateArray().ShouldHaveSingleItem().GetString().ShouldBe(code);
    }

    [Fact]
    public async Task A_delivery_id_with_U0000_is_a_broken_envelope()
    {
        // the id is the delivery's idempotency key, a text in the database
        const string Body = """{"id":"evt\u0000","type":"payment.succeeded","version":"2","data":{"paymentId":"p","reference":"0193a000-0000-7000-8000-00000000000c","amount":1,"currency":"EUR"}}""";

        (await _app.Post("/webhooks/payments", Body, Nobody, Sign(Body))).Status.ShouldBe(HttpStatusCode.BadRequest);
    }
}
