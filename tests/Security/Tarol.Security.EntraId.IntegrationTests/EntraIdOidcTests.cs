using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Changes.AspNetCore.Tests;
using Tarol.Kernel;
using Tarol.Persistence;

namespace Tarol.Security.EntraId.IntegrationTests;

/// <summary>The HTTP entries against Entra-shaped v2.0 tokens from an OIDC provider in a container: discovery + JWKS, app roles
/// and mapped groups into the role map, the directory as the tenant, app-only tokens as services, the multi-tenant issuer check
/// (allow-list, issuer of the token's own directory), a foreign audience, a v1.0 token and a tampered token.</summary>
[Trait("Category", "Integration")]
public sealed class EntraIdOidcTests(EntraIdProvider entra)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<WebApplication> App(Action<EntraIdOptions> configure)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ICapabilityCheck, LinkCheck>();             // the shared endpoints include a capability link (TN-50)
        builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>().Add<Payout>())
            .WithReactions(GeneratedReactions.Set)
            .UseInMemoryStore()
            .AddSecurity(roles =>
            {
                roles.Role("seller").May<CreateAuction>().May<CloseAuction>();
                roles.Role("bidder").May<PlaceBid>().May<Read<Auction>>();
                roles.Authenticated().May<WatchAuction>();
            })
            .AddEndpoints()
            .AddEntraId(o =>
            {
                (o.Instance, o.ClientId, o.RequireHttpsMetadata) = (entra.Instance, EntraIdProvider.Api, false);
                configure(o);
            });
        builder.Services.AddSingleton<IAuthorizationHandler, OwnerCloseRule>();
        builder.Services.AddAuthorizationBuilder()                                   // with an IdP the role map decides
            .AddPolicy("auctions:read", p => p.RequireAuthenticatedUser())
            .AddPolicy("auctions:write", p => p.RequireAuthenticatedUser())
            .AddPolicy("auctions:bid", p => p.RequireAuthenticatedUser());
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapChanges();
        await app.StartAsync(Ct);
        return app;
    }

    private static Task<WebApplication> MultiTenant(EntraIdProvider entra, EntraIdOidcTests tests) => tests.App(o =>
    {
        o.TenantId = EntraIdOptions.Organizations;
        o.AllowedTenants.Add(EntraIdProvider.Contoso);
        o.GroupRoles[EntraIdProvider.Bidders] = "bidder";
    });

    private static async Task<(HttpStatusCode Status, string Body)> Post(WebApplication app, string path, string? body, string token)
    {
        using var http = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static string Auction() => $$"""{"title":"Entra","reserve":100,"endsAt":"{{TimeProvider.System.GetUtcNow().AddDays(7):O}}"}""";

    [Fact]
    public async Task Entra_tokens_reach_the_role_map_the_tenant_and_the_actor()
    {
        await using var app = await MultiTenant(entra, this);
        var alice = await entra.Token("alice");
        var created = await Post(app, "/auctions", Auction(), alice);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
        var id = System.Text.Json.JsonElement.Parse(created.Body).GetProperty("id").GetString()!;
        var store = app.Services.GetRequiredService<InMemoryAggregateStore>();

        store.Recorded[^1].Context.Actor.ShouldBe(Actor.User("o-alice"));                // oid, not the pairwise sub
        store.Recorded[^1].Context.Tenant.ShouldBe(EntraIdTenants.Of(EntraIdProvider.Contoso));
        (await Post(app, $"/auctions/{id}/bids", """{"amount":150}""", await entra.Token("bob"))).Status.ShouldBe(HttpStatusCode.NoContent);   // role from a group
        var refused = await Post(app, $"/auctions/{id}/close", null, await entra.Token("bob"));
        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        refused.Body.ShouldContain("Auction.NotSeller");
        (await Post(app, "/auctions", Auction(), await entra.Token("nora"))).Status.ShouldBe(HttpStatusCode.Forbidden);   // no role, an unmapped group
        (await Post(app, $"/auctions/{id}/watch", """{"note":"billing"}""", await entra.Token("billing"))).Status.ShouldBe(HttpStatusCode.NoContent);
        store.Recorded[^1].Context.Actor.ShouldBe(Actor.Service("billing-app"));        // app-only token
        (await Post(app, $"/auctions/{id}/close", null, alice)).Status.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Another_directory_a_foreign_issuer_or_audience_a_v1_token_and_a_tampered_token_are_401()
    {
        await using var app = await MultiTenant(entra, this);

        (await Post(app, "/auctions", Auction(), await entra.Token("eve"))).Status.ShouldBe(HttpStatusCode.Unauthorized);       // Fabrikam: not allowed
        (await Post(app, "/auctions", Auction(), await entra.Token("mallory"))).Status.ShouldBe(HttpStatusCode.Unauthorized);   // iss of another directory
        (await Post(app, "/auctions", Auction(), await entra.Token("other-audience"))).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await Post(app, "/auctions", Auction(), await entra.Token("v1"))).Status.ShouldBe(HttpStatusCode.Unauthorized);
        var token = await entra.Token("alice");
        (await Post(app, "/auctions", Auction(), token[..^4] + "AAAA")).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await Post(app, "/auctions", Auction(), token)).Status.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_single_directory_accepts_its_own_tokens_only()
    {
        await using var app = await App(o => o.TenantId = EntraIdProvider.Contoso);

        (await Post(app, "/auctions", Auction(), await entra.Token("alice", EntraIdProvider.Contoso))).Status.ShouldBe(HttpStatusCode.Created);
        (await Post(app, "/auctions", Auction(), await entra.Token("eve"))).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }
}

/// <summary>The sample's close rule with Entra's user id: the seller is the caller's <c>oid</c> (the principal's name).</summary>
public sealed class OwnerCloseRule : ChangeHandler<CloseAuction, Auction>
{
    protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, CloseAuction change, Auction auction)
    {
        if (context.User.Identity?.Name != auction.Seller)
            Deny(context, "Auction.NotSeller");
        return Task.CompletedTask;
    }
}
