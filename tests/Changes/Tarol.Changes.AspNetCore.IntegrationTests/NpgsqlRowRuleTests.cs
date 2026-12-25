using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence.Npgsql;
using Tarol.Queries.Npgsql;
using Tarol.Security;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.IntegrationTests;

/// <summary>A row by id on the PostgreSQL store and read models: the aggregate's row rules and the caller's scope judge it.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlRowRuleTests(Postgres postgres) : IAsyncLifetime
{
    private sealed class SecretRows : ViewHandler<Tests.AuctionRowById, Tests.Auction>
    {
        protected override Task HandleView(AuthorizationHandlerContext context, ChangeRequirement requirement, Tests.Auction aggregate)
        {
            if (aggregate.Title.StartsWith("Secret", StringComparison.Ordinal) && context.User.FindFirst("sub")?.Value != aggregate.Seller)
                Deny(context, "Auction.SecretRow");
            return Task.CompletedTask;
        }
    }

    // a row per entity is judged by its stream's aggregate (the stream_id column)
    private sealed class SecretBids : ViewHandler<Tests.BidRowById, Tests.Auction>
    {
        protected override Task HandleView(AuthorizationHandlerContext context, ChangeRequirement requirement, Tests.Auction aggregate)
        {
            if (aggregate.Title.StartsWith("Secret", StringComparison.Ordinal) && context.User.FindFirst("sub")?.Value == "ada")
                Deny(context, "Auction.SecretBid");
            return Task.CompletedTask;
        }
    }

    private Tests.TestApp _app = null!;

    public async ValueTask InitializeAsync()
        => _app = await Start(
            store: tarol => tarol.UseNpgsqlStore(postgres.ConnectionString, new NpgsqlStoreOptions { Schema = postgres.NewSchema() }).UseNpgsqlReadModels(),
            endpoints: static o => o.Queries.ReadAfterTimeout = TimeSpan.FromSeconds(20),
            services: static s => s.AddSingleton<IAuthorizationHandler, SecretRows>().AddSingleton<IAuthorizationHandler, SecretBids>());

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private Task<Tests.Answer> Row(string path, Caller caller, string after, string? etag = null)
        => _app.Get(path, caller, h =>
        {
            h.Add(Positions.ReadAfterHeader, after);
            if (etag is not null)
                h.TryAddWithoutValidation("If-None-Match", etag);
        });

    [Fact]
    public async Task The_rule_denies_the_row_and_its_304_and_the_scope_hides_an_entitys_row()
    {
        var created = await _app.Post("/auctions", Auction("Secret vase"), Alice);
        var id = JsonElement.Parse(created.Body).GetProperty("id").GetString();
        var bid = await _app.Post($"/auctions/{id}/bids", """{"amount":150}""", Bob);
        var position = bid.Response.Headers.GetValues(Positions.PositionHeader).Single();

        var own = await Row($"/auction-rows/{id}", Alice, position);
        var denied = await Row($"/auction-rows/{id}", Rita, position, own.ETag);

        own.Status.ShouldBe(HttpStatusCode.OK, own.Body);
        (await Row($"/auction-rows/{id}", Alice, position, own.ETag)).Status.ShouldBe(HttpStatusCode.NotModified);
        denied.Status.ShouldBe(HttpStatusCode.Forbidden, denied.Body);
        denied.Body.ShouldContain("Auction.SecretRow");

        var counts = await Row("/auctions/bid-counts", Alice, position);
        var bidId = JsonElement.Parse(counts.Body).GetProperty("items")[0].GetProperty("bidIds")[0].GetString();
        (await Row($"/bid-rows/{bidId}", Bob, position)).Status.ShouldBe(HttpStatusCode.OK);
        (await Row($"/bid-rows/{bidId}", Alice, position)).Status.ShouldBe(HttpStatusCode.NotFound);
        var deniedBid = await Row($"/bid-rows/{bidId}", Ada, position);
        deniedBid.Status.ShouldBe(HttpStatusCode.Forbidden, deniedBid.Body);
        deniedBid.Body.ShouldContain("Auction.SecretBid");
    }
}
