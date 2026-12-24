using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Security;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>The grant before the input (Workbook WS-26): a caller nothing could grant the entry to gets 403, never the binder's
/// or the rules' field errors.</summary>
public sealed class GrantFirstTests
{
    private const string Unbindable = """{"note":{"text":"x"}}""";                      // title and note.stars are missing
    private const string AgainstTheRules = """{"title":"ab","mood":"very gloomy"}""";   // binds, breaks the input's rules

    private static string? Code(Answer answer) => JsonElement.Parse(answer.Body).GetProperty("code").GetString();

    [Fact]
    public async Task An_operation_refuses_a_caller_without_the_grant_before_it_reads_the_body()
    {
        await using var app = await TestApp.Start();
        foreach (var body in new[] { Unbindable, AgainstTheRules, "not json" })
        {
            var refused = await app.Post("/appraisals", body, Rita);
            refused.Status.ShouldBe(HttpStatusCode.Forbidden, body);
            Code(refused).ShouldBe("Auth.Forbidden");
            refused.Body.ShouldNotContain("errors");
        }
        app.Access.Seen.Count.ShouldBe(3);
        app.Access.Seen.ShouldAllBe(static seen => seen.Intent == "AppraiseLot" && seen.Aggregate == "" && seen.Id == null && seen.Code == "Auth.Forbidden");
        // the granted caller still gets the field errors
        (await app.Post("/appraisals", Unbindable, Alice)).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await app.Post("/appraisals", AgainstTheRules, Alice)).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_change_refuses_a_caller_without_the_grant_before_it_reads_the_route_and_the_body()
    {
        await using var app = await TestApp.Start();
        var id = await app.Created(Alice);
        // PlaceBid: only a bidder's, no row rule; Rita is a reader
        var rita = Rita with { Scope = "auctions:bid" };
        (await app.Post($"/auctions/{id}/bids", "{}", rita)).Status.ShouldBe(HttpStatusCode.Forbidden);             // was 400 amount: Required
        (await app.Post($"/auctions/{id}/bids", """{"amount":-5}""", rita)).Status.ShouldBe(HttpStatusCode.Forbidden);   // was 400 by the rules
        (await app.Post("/auctions/not-an-id/bids", """{"amount":5}""", rita)).Status.ShouldBe(HttpStatusCode.Forbidden);   // was 400 auction: Format
        var missing = await app.Post($"/auctions/{Guid.CreateVersion7()}/bids", """{"amount":5}""", rita);
        missing.Status.ShouldBe(HttpStatusCode.Forbidden);                                                          // was 404: the same for every id
        Code(missing).ShouldBe("Auth.Forbidden");
        app.Access.Seen.Count.ShouldBe(4);
        app.Access.Seen.ShouldAllBe(static seen => seen.Intent == "PlaceBid" && seen.Aggregate == "" && seen.Id == null && seen.Code == "Auth.Forbidden");
        // the granted caller still gets the field errors
        (await app.Post($"/auctions/{id}/bids", "{}", Bob)).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await app.Post("/auctions/not-an-id/bids", """{"amount":5}""", Bob)).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_grant_judged_on_the_aggregate_lets_the_input_be_read_first()
    {
        await using var app = await TestApp.Start();
        var id = await app.Created(Alice);
        // RenameAuction: a curator's conditioned grant and an assistant's relation grant may hold, so their input is read
        (await app.Send(HttpMethod.Put, $"/auctions/{id}/title", "{}", new Caller("cora", TenantA, "curator"))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await app.Send(HttpMethod.Put, $"/auctions/{id}/title", "{}", new Caller("ann", TenantA, "assistant"))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await app.Send(HttpMethod.Put, $"/auctions/{id}/title", "{}", Rita)).Status.ShouldBe(HttpStatusCode.Forbidden);
        // CloseAuction has a row rule, which may grant anyone: read first, decided on the loaded auction as before
        (await app.Post("/auctions/not-an-id/close", null, Rita with { Scope = "auctions:write" })).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_authorization_that_cannot_tell_still_checks_an_operations_grant_before_its_rules()
    {
        // an application's own handler of the change requirement may grant anything: nothing is refused before the body is read
        await using var app = await TestApp.Start(store: static tarol =>
        {
            tarol.UseInMemoryStore();
            tarol.Services.AddSingleton<IAuthorizationHandler, SilentHandler>();
        });
        (await app.Post("/appraisals", Unbindable, Rita)).Status.ShouldBe(HttpStatusCode.BadRequest);                // the binder, as before
        var refused = await app.Post("/appraisals", AgainstTheRules, Rita);
        refused.Status.ShouldBe(HttpStatusCode.Forbidden);                                                           // was 400 by the rules
        Code(refused).ShouldBe("Auth.Forbidden");
        (await app.Post("/appraisals", AgainstTheRules, Alice)).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_anonymous_caller_is_still_refused_by_the_endpoint_policy()
    {
        await using var app = await TestApp.Start();
        (await app.Post("/appraisals", Unbindable, Nobody)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        app.Access.Seen.ShouldBeEmpty();
    }

    private sealed class SilentHandler : AuthorizationHandler<ChangeRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ChangeRequirement requirement) => Task.CompletedTask;
    }
}
