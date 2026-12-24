using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tarol.Queries;
using Tarol.Security;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>A row by id is judged like a view: by the aggregate's row rules, or by a scope where there is none (SQL).</summary>
public sealed class RowRuleEndpointTests
{
    // a "Secret …" auction is for its seller only
    private static bool Hidden(AuthorizationHandlerContext context, Auction auction)
        => auction.Title.StartsWith("Secret", StringComparison.Ordinal) && context.User.FindFirst("sub")?.Value != auction.Seller;

    private sealed class SecretAuctions : ChangeHandler<Read<Auction>, Auction>
    {
        protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, Read<Auction> change, Auction aggregate)
        {
            if (Hidden(context, aggregate))
                Deny(context, "Auction.Secret");
            return Task.CompletedTask;
        }
    }

    private sealed class SecretFor<TView> : ViewHandler<TView, Auction>
    {
        protected override Task HandleView(AuthorizationHandlerContext context, ChangeRequirement requirement, Auction aggregate)
        {
            if (Hidden(context, aggregate))
                Deny(context, "Auction.SecretRow");
            return Task.CompletedTask;
        }
    }

    // the wrong aggregate: TView reads an auction, so this would never run
    private sealed class HouseRuleFor<TView> : ViewHandler<TView, House>
    {
        protected override Task HandleView(AuthorizationHandlerContext context, ChangeRequirement requirement, House aggregate)
        {
            Deny(context, "House.Closed");
            return Task.CompletedTask;
        }
    }

    private sealed class OwnAuctions : IListScope<AuctionRowById>
    {
        public ValueTask<ListScope> Scope(ChangeContext context, System.Security.Claims.ClaimsPrincipal principal, CancellationToken cancellationToken)
            => ValueTask.FromResult(ListScope.Where("seller", principal.FindFirst("sub")!.Value));
    }

    private static Task<TestApp> With<TRule>()
        where TRule : class, IAuthorizationHandler
        => Start(services: s => s.AddSingleton<IAuthorizationHandler, TRule>());

    private static async Task<(string Id, string Position)> Create(TestApp app, string title)
    {
        var created = await app.Post("/auctions", Auction(title), Alice);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
        return (JsonElement.Parse(created.Body).GetProperty("id").GetString()!, created.Response.Headers.GetValues(Positions.PositionHeader).Single());
    }

    private static Task<Answer> Row(TestApp app, string path, Caller caller, string after, string? etag = null)
        => app.Get(path, caller, h =>
        {
            h.Add(Positions.ReadAfterHeader, after);
            if (etag is not null)
                h.TryAddWithoutValidation("If-None-Match", etag);
        });

    private static string? Code(Answer answer) => JsonElement.Parse(answer.Body).GetProperty("code").GetString();

    [Fact]
    public async Task A_read_rule_that_denies_the_view_denies_the_row_and_its_304()
    {
        await using var app = await With<SecretAuctions>();
        var (id, position) = await Create(app, "Secret vase");

        var own = await Row(app, $"/auction-rows/{id}", Alice, position);
        var view = await app.Get($"/auctions/{id}", Rita);
        var row = await Row(app, $"/auction-rows/{id}", Rita, position);
        var cached = await Row(app, $"/auction-rows/{id}", Rita, position, "\"1\"");

        own.Status.ShouldBe(HttpStatusCode.OK, own.Body);
        own.ETag.ShouldBe("\"1\"");
        (await Row(app, $"/auction-rows/{id}", Alice, position, own.ETag)).Status.ShouldBe(HttpStatusCode.NotModified);
        (view.Status, Code(view)).ShouldBe((HttpStatusCode.Forbidden, "Auction.Secret"));
        row.Status.ShouldBe(HttpStatusCode.Forbidden, row.Body);
        Code(row).ShouldBe("Auction.Secret");
        row.ETag.ShouldBeNull();
        (cached.Status, Code(cached)).ShouldBe((HttpStatusCode.Forbidden, "Auction.Secret"));
    }

    [Fact]
    public async Task A_view_rule_for_the_row_query_denies_the_row_only()
    {
        await using var app = await With<SecretFor<AuctionRowById>>();
        var (secret, _) = await Create(app, "Secret vase");
        var (open, position) = await Create(app, "Open vase");

        var denied = await Row(app, $"/auction-rows/{secret}", Rita, position);

        denied.Status.ShouldBe(HttpStatusCode.Forbidden, denied.Body);
        Code(denied).ShouldBe("Auction.SecretRow");
        (await Row(app, $"/auction-rows/{open}", Rita, position)).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Get($"/auctions/{secret}", Rita)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_rule_narrows_the_role_map_and_does_not_replace_it()
    {
        await using var app = await Start();
        var (id, position) = await Create(app, "Vase");
        var seller = Alice with { Roles = "seller" };                                  // no Read<Auction>; ReadOwnAuction grants the view

        (await app.Get($"/auctions/{id}", seller)).Status.ShouldBe(HttpStatusCode.OK);
        var row = await Row(app, $"/auction-rows/{id}", seller, position);

        (row.Status, Code(row)).ShouldBe((HttpStatusCode.Forbidden, "Auth.Forbidden"));
    }

    [Fact]
    public async Task A_row_without_its_aggregate_and_another_tenants_row_are_404()
    {
        await using var app = await Start();
        var (id, position) = await Create(app, "Vase");
        var orphan = Guid.CreateVersion7();
        await app.App.Services.GetRequiredService<IReadModels>().Store<AuctionRow>().Replace(
            [new(new RowKey(TenantA, orphan), 1, new AuctionRow(orphan, "Orphan", "alice", default, AuctionStatus.Open, 0m, 0, default, default))],
            TestContext.Current.CancellationToken);

        var lost = await Row(app, $"/auction-rows/{orphan}", Rita, position);

        lost.Status.ShouldBe(HttpStatusCode.NotFound, lost.Body);
        Code(lost).ShouldBe("Auction.NotFound");
        (await Row(app, $"/auction-rows/{id}", Carol, position)).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_sensitive_row_is_reported_once_with_its_id_a_304_and_a_denial_too()
    {
        await using var app = await With<SecretAuctions>();
        var (id, position) = await Create(app, "Secret vase");

        (await Row(app, $"/auction-rows/{id}", Alice, position)).Status.ShouldBe(HttpStatusCode.OK);
        (await Row(app, $"/auction-rows/{id}", Alice, position, "\"1\"")).Status.ShouldBe(HttpStatusCode.NotModified);
        (await Row(app, $"/auction-rows/{id}", Rita, position)).Status.ShouldBe(HttpStatusCode.Forbidden);

        app.Access.Seen.Select(a => (a.Decision, a.View, a.Actor.Id, a.Code, a.Id)).ShouldBe([
            (AccessDecision.Allowed, "AuctionRowById", "alice", null, Guid.Parse(id)),
            (AccessDecision.Allowed, "AuctionRowById", "alice", null, Guid.Parse(id)),
            (AccessDecision.Denied, "AuctionRowById", "rita", "Auction.Secret", Guid.Parse(id)),
        ]);
    }

    private static async Task<(string Id, string Position)> Bid(TestApp app, string auction)
    {
        var placed = await app.Post($"/auctions/{auction}/bids", """{"amount":150}""", Bob);
        placed.Status.ShouldBe(HttpStatusCode.NoContent, placed.Body);
        var position = placed.Response.Headers.GetValues(Positions.PositionHeader).Single();
        var list = await Row(app, "/auctions/bid-counts", Alice, position);
        return (JsonElement.Parse(list.Body).GetProperty("items")[0].GetProperty("bidIds")[0].GetString()!, position);
    }

    [Fact]
    public async Task The_row_of_an_entity_is_judged_by_the_rules_of_its_aggregate()
    {
        await using var read = await With<SecretAuctions>();
        await using var row = await With<SecretFor<BidRowById>>();
        foreach (var (app, code) in new[] { (read, "Auction.Secret"), (row, "Auction.SecretRow") })
        {
            var (id, _) = await Create(app, "Secret vase");
            var (bid, position) = await Bid(app, id);

            var denied = await Row(app, $"/bid-rows/{bid}", Bob, position);                   // in his scope, but not the seller
            var cached = await Row(app, $"/bid-rows/{bid}", Bob, position, "\"1\"");

            (denied.Status, Code(denied)).ShouldBe((HttpStatusCode.Forbidden, code));
            (cached.Status, Code(cached)).ShouldBe((HttpStatusCode.Forbidden, code));
        }
    }

    [Fact]
    public async Task A_scope_hides_the_row_of_an_entity_and_its_304()
    {
        await using var app = await Start();
        var (id, _) = await Create(app, "Vase");
        var (bid, position) = await Bid(app, id);

        var own = await Row(app, $"/bid-rows/{bid}", Bob, position);
        var other = await Row(app, $"/bid-rows/{bid}", Alice, position);

        own.Status.ShouldBe(HttpStatusCode.OK, own.Body);
        (await Row(app, $"/bid-rows/{bid}", Ada, position)).Status.ShouldBe(HttpStatusCode.OK);       // ListScope.All
        other.Status.ShouldBe(HttpStatusCode.NotFound, other.Body);
        Code(other).ShouldBe("Auction.NotFound");
        (await Row(app, $"/bid-rows/{bid}", Alice, position, own.ETag)).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_registered_scope_applies_to_the_row_of_an_aggregate_too()
    {
        await using var app = await Start(services: static s => s.AddSingleton<IListScope<AuctionRowById>, OwnAuctions>());
        var (id, position) = await Create(app, "Vase");

        (await Row(app, $"/auction-rows/{id}", Alice, position)).Status.ShouldBe(HttpStatusCode.OK);
        (await Row(app, $"/auction-rows/{id}", Rita, position)).Status.ShouldBe(HttpStatusCode.NotFound);
        app.Access.Seen.Count.ShouldBe(1);                                              // what the scope hides was not read
    }

    [Fact]
    public async Task A_view_rule_on_a_list_or_on_an_sql_row_stops_the_start()
    {
        var list = await Should.ThrowAsync<InvalidOperationException>(async () => await (await With<SecretFor<AuctionSearch>>()).DisposeAsync());
        var sql = await Should.ThrowAsync<InvalidOperationException>(async () => await (await With<SecretFor<SellerTotal>>()).DisposeAsync());

        list.Message.ShouldContain("The list AuctionSearch");
        list.Message.ShouldContain("IListScope<AuctionSearch>");
        sql.Message.ShouldContain("The row query SellerTotal");
        sql.Message.ShouldContain("IListScope<SellerTotal>");
    }

    [Fact]
    public async Task A_view_rule_that_names_another_aggregate_stops_the_start()
    {
        await Stops<AuctionRowById>("The row query AuctionRowById reads Auction", "ViewHandler<AuctionRowById, Auction>");
        await Stops<BidRowById>("The row query BidRowById reads Auction", "ViewHandler<BidRowById, Auction>");
        await Stops<AuctionSummary>("The view AuctionSummary reads Auction", "ViewHandler<AuctionSummary, Auction>");
        await Stops<AuctionSearch>("The list AuctionSearch", "IListScope<AuctionSearch>");
        await Stops<SellerTotal>("The row query SellerTotal", "IListScope<SellerTotal>");

        static async Task Stops<TView>(string entry, string fix)
        {
            var failed = await Should.ThrowAsync<InvalidOperationException>(async () => await (await With<HouseRuleFor<TView>>()).DisposeAsync(), typeof(TView).Name);
            failed.Message.ShouldContain(entry);
            failed.Message.ShouldContain("HouseRuleFor<" + typeof(TView).Name + ">");
            failed.Message.ShouldContain("can never run");
            failed.Message.ShouldContain(fix);
        }
    }

    [Fact]
    public async Task A_read_rule_needs_a_scope_on_an_sql_row_or_the_start_stops()
    {
        var failed = await Should.ThrowAsync<InvalidOperationException>(async ()
            => await (await Start(services: static s => s.RemoveAll<IListScope<SellerTotal>>())).DisposeAsync());

        failed.Message.ShouldContain("The row query SellerTotal");
        failed.Message.ShouldContain("ReadOwnAuction");
        failed.Message.ShouldContain("IListScope<SellerTotal>");
    }

    [Fact]
    public async Task A_row_query_that_requires_a_scope_does_not_start_without_one()
    {
        var failed = await Should.ThrowAsync<InvalidOperationException>(async ()
            => await (await Start(services: static s => s.RemoveAll<IListScope<BidRowById>>())).DisposeAsync());

        failed.Message.ShouldContain("IListScope<BidRowById>");
    }

    [Fact]
    public async Task The_document_marks_the_scoped_row_and_lists_the_rules_codes()
    {
        await using var app = await Start();
        var paths = JsonElement.Parse(await app.Client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken)).GetProperty("paths");

        var bid = paths.GetProperty("/bid-rows/{bid}").GetProperty("get");
        bid.GetProperty("x-tarol-scoped").GetBoolean().ShouldBeTrue();
        bid.GetProperty("description").GetString()!.ShouldContain("404");
        var auction = paths.GetProperty("/auction-rows/{auction}").GetProperty("get");
        auction.TryGetProperty("x-tarol-scoped", out _).ShouldBeFalse();
        auction.GetProperty("x-tarol-errors").EnumerateArray().Select(e => e.GetString()).ShouldBe(
            ["Auction.NotFound", "Auction.Secret", "Auth.Forbidden", "Projection.Building"], ignoreOrder: true);
        bid.GetProperty("x-tarol-errors").EnumerateArray().Select(e => e.GetString()).ShouldContain("Auction.Secret");
        paths.GetProperty("/seller-totals/{id}").GetProperty("get").GetProperty("x-tarol-errors").EnumerateArray().Select(e => e.GetString()).ShouldNotContain("Auction.Secret");
    }
}
