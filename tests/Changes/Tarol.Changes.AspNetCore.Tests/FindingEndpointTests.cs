using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Queries;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>MapTarolFindings: the edge of a list, Read&lt;T&gt; and the finding scope, and the OpenAPI document.</summary>
public sealed class FindingEndpointTests : IAsyncLifetime
{
    private static readonly Caller Bea = new("bea", TenantA, "bookkeeper");   // reads the house ledger only, no Read<Auction>

    private TestApp _app = null!;

    public async ValueTask InitializeAsync() => _app = await Start(findings: true, endpoints: o => o.Queries.ReadAfterTimeout = TimeSpan.FromSeconds(10));

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<(string Id, string Position)> Create(Caller caller, string title)
    {
        var created = await _app.Post("/auctions", Auction(title), caller);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
        return (JsonElement.Parse(created.Body).GetProperty("id").GetString()!, created.Response.Headers.GetValues(Positions.PositionHeader).Single());
    }

    private Task<Answer> Findings(string query, Caller caller, string? readAfter = null)
        => _app.Get("/findings" + query, caller, h =>
        {
            if (readAfter is not null)
                h.Add(Positions.ReadAfterHeader, readAfter);
        });

    private static string[] Items(Answer answer)
        => [.. JsonElement.Parse(answer.Body).GetProperty("items").EnumerateArray()
            .Select(i => $"{i.GetProperty("severity").GetString()} {i.GetProperty("code").GetString()} {i.GetProperty("aggregate").GetString()} {i.GetProperty("values").GetProperty("title").GetString()}")];

    [Fact]
    public async Task A_finding_appears_after_the_causing_change_and_goes_after_the_resolving_one()
    {
        var (id, position) = await Create(Alice, "Sunflowers");

        var listed = await Findings("", Alice, position);
        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Body);
        Items(listed).ShouldBe(["Warning auction-ending Auction Sunflowers"]);
        var item = JsonElement.Parse(listed.Body).GetProperty("items")[0];
        item.GetProperty("id").GetString().ShouldBe(id);
        listed.Response.Headers.CacheControl!.Private.ShouldBeTrue();
        var etag = listed.Response.Headers.ETag!.ToString();
        (await _app.Get("/findings", Alice, h => h.TryAddWithoutValidation("If-None-Match", etag))).Status.ShouldBe(HttpStatusCode.NotModified);

        var closed = await _app.Post($"/auctions/{id}/close", "{}", Alice);
        closed.Status.ShouldBe(HttpStatusCode.NoContent, closed.Body);
        var after = await Findings("?count=true", Alice, closed.Response.Headers.GetValues(Positions.PositionHeader).Single());
        Items(after).ShouldBeEmpty();
        JsonElement.Parse(after.Body).GetProperty("total").GetInt64().ShouldBe(0);
    }

    [Fact]
    public async Task Read_access_and_the_finding_scope_decide_whose_findings_a_caller_sees()
    {
        await Create(Alice, "Alice's");
        var (_, position) = await Create(Bob, "Bob's");

        Items(await Findings("", Alice, position)).Length.ShouldBe(2);                          // bidder: every auction
        var rita = new Caller("bob", TenantA, "reader", "auctions:read");                     // a reader: only their own
        Items(await Findings("", rita, position)).ShouldBe(["Warning auction-ending Auction Bob's"]);
        Items(await Findings("", Bea, position)).ShouldBeEmpty();                               // no Read<Auction>: no finding
        Items(await Findings("", Carol, position)).ShouldBeEmpty();                             // another tenant
        (await Findings("", Nobody)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Filters_are_checked_and_bad_values_are_field_errors()
    {
        var (id, position) = await Create(Alice, "Sunflowers");

        Items(await Findings($"?code=auction-ending&severity=Warning&aggregate=Auction&id={id}", Alice, position)).Length.ShouldBe(1);
        Items(await Findings("?severity=Info", Alice, position)).ShouldBeEmpty();
        Items(await Findings($"?id={Guid.CreateVersion7()}", Alice, position)).ShouldBeEmpty();
        var bad = await Findings("?code=nope&severity=Fatal&aggregate=Lot&limit=0&id=x", Alice);
        bad.Status.ShouldBe(HttpStatusCode.BadRequest, bad.Body);
        var fields = JsonElement.Parse(bad.Body).GetProperty("errors").EnumerateObject().Select(e => e.Name).Order().ToArray();
        fields.ShouldBe(["aggregate", "code", "id", "severity"]);
        (await Findings("?after=garbage", Alice)).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Mapping_needs_the_rules_and_not_the_read_stores()
    {
        // an app that only writes its OpenAPI document has no read stores: they are resolved per request, as a list's are
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(new FindingRegistry().Add(AuctionFindings.Rules));
        await using var app = builder.Build();
        app.MapTarolFindings().ShouldNotBeNull();
        Should.Throw<InvalidOperationException>(() => WebApplication.CreateSlimBuilder().Build().MapTarolFindings())
            .Message.ShouldContain("AddFindings");
    }

    [Fact]
    public async Task The_openapi_document_lists_findings_as_a_typed_list_with_their_codes()
    {
        var get = JsonElement.Parse(await _app.Client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))
            .GetProperty("paths").GetProperty("/findings").GetProperty("get");

        get.GetProperty("x-tarol-kind").GetString().ShouldBe("list");
        var parameters = get.GetProperty("parameters").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
        parameters["code"].GetProperty("schema").GetProperty("type").GetString().ShouldBe("array");
        parameters["code"].GetProperty("schema").GetProperty("items").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ShouldBe(["auction-ending"]);
        var row = get.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("properties").GetProperty("items").GetProperty("items");
        row.GetProperty("properties").GetProperty("code").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ShouldBe(["auction-ending"]);
        row.GetProperty("properties").GetProperty("severity").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ShouldBe(["Error", "Warning", "Info"]);
        row.GetProperty("properties").GetProperty("values").GetProperty("additionalProperties").GetProperty("type").GetString().ShouldBe("string");
        get.GetProperty("responses").TryGetProperty("503", out _).ShouldBeTrue();
    }
}
