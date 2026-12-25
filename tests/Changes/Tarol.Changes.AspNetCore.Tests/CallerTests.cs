using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Security;
using Tarol.Validations;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>Who the caller is: a signed-in caller has a tenant and a subject of their own, or is refused.</summary>
public sealed class CallerTests
{
    private static readonly SymmetricSecurityKey Key = new(Encoding.UTF8.GetBytes("a test key of at least thirty-two bytes"));
    private static readonly JsonSerializerOptions Json = ValueObjectJson.Options(AppJson.Default);
    private static readonly Caller Tenantless = new("sam", null, "seller bidder reader");

    [Theory]
    [InlineData("/me")]
    [InlineData("/house")]
    [InlineData("/auctions")]
    [InlineData("/search?q=x")]
    [InlineData("/findings")]
    [InlineData("/users?id=a")]
    public async Task A_signed_in_caller_without_a_tenant_is_refused_by_every_read(string path)
    {
        await using var app = await Start(search: true, findings: true, users: _ => { });

        var refused = await app.Get(path, Tenantless);

        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Body);
        refused.Body.ShouldContain("Auth.Tenant");
    }

    [Fact]
    public async Task A_signed_in_caller_without_a_tenant_changes_nothing()
    {
        await using var app = await Start();

        var created = await app.Post("/auctions", Auction(), Tenantless);

        created.Status.ShouldBe(HttpStatusCode.Forbidden, created.Body);
        created.Body.ShouldContain("Auth.Tenant");
        app.Store.Recorded.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_application_without_tenants_says_so_and_its_callers_run_without_one()
    {
        await using var app = await Start(endpoints: o => o.RequireTenant = false);

        var id = await app.Created(Tenantless);

        app.Store.Recorded[^1].Context.Tenant.IsSome.ShouldBeFalse();
        (await app.Get($"/auctions/{id}", Tenantless)).Status.ShouldBe(HttpStatusCode.OK);
        JsonElement.Parse((await app.Get("/me", Tenantless)).Body).GetProperty("tenant").ValueKind.ShouldBe(JsonValueKind.Null);
        (await app.Get($"/auctions/{id}", Alice)).Status.ShouldBe(HttpStatusCode.NotFound);     // another tenant's caller
    }

    [Fact]
    public async Task The_empty_id_is_no_tenant()                                          // the stores keep the data without a tenant under it
    {
        var empty = new Caller("sam", Guid.Empty, "seller bidder reader");
        await using var app = await Start();
        await using var mapped = await Start(endpoints: o => o.Tenant = static _ => default(Tarol.StronglyTypedId.Id<ITenant>));
        await using var without = await Start(endpoints: o => o.RequireTenant = false);

        foreach (var refused in new[] { await app.Post("/auctions", Auction(), empty), await app.Get("/me", empty), await mapped.Get("/me", Alice) })
        {
            refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Body);
            refused.Body.ShouldContain("Auth.Tenant");
        }
        app.Store.Recorded.ShouldBeEmpty();
        await without.Created(empty);
        without.Store.Recorded[^1].Context.Tenant.IsSome.ShouldBeFalse();
    }

    // the application of the tarol-endpoints skill with real tokens; AddJwtBearer keeps ASP.NET Core's defaults
    private static async Task<WebApplication> Bearer(Action<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>? jwt = null, Action<ChangeEndpointOptions>? endpoints = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>()).UseInMemoryStore()
            .AddSecurity(roles => roles.Authenticated().May<CreateAuction>()).AddEndpoints(endpoints);
        builder.Services.AddSingleton<ICapabilityCheck, LinkCheck>();
        foreach (var policy in new[] { "auctions:read", "auctions:write", "auctions:bid" })
            builder.Services.AddAuthorizationBuilder().AddPolicy(policy, p => p.RequireAuthenticatedUser());
        builder.Services.AddAuthentication().AddJwtBearer(o =>
        {
            o.TokenValidationParameters = new TokenValidationParameters { IssuerSigningKey = Key, ValidIssuer = "https://idp.test", ValidAudience = "shop" };
            jwt?.Invoke(o);
        });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapPost("/auctions", async http =>                                             // the entry as the generator writes it, without the other entries' services
        {
            var web = ChangeEndpoints.Of(http);
            var (bytes, _) = await web.ReadJson(http);
            var (context, options, refused) = web.Edge(http, bytes);
            if (refused is not null)
                await web.Problem(http, refused);
            else
                await web.Write(http, await web.Pipeline.Run(JsonSerializer.Deserialize(bytes!, Json.GetTypeInfo<CreateAuction>())!, context, options, http.RequestAborted), created: true);
        });
        app.MapTarolMe();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static async Task<Answer> Send(WebApplication app, HttpMethod method, string path, string? body = null, string? key = null, params (string, object)[] claims)
    {
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims.Append(("tenant", TenantA.ToString())).ToDictionary(static c => c.Item1, static c => c.Item2),
            Issuer = "https://idp.test",
            Audience = "shop",
            Expires = TimeProvider.System.GetUtcNow().UtcDateTime.AddHours(1),
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
        });
        using var http = app.GetTestClient();
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (key is not null)
            request.Headers.Add(TarolHeaders.IdempotencyKey, key);
        var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return new Answer(response, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]                                                                    // JwtBearer's default: sub arrives as ClaimTypes.NameIdentifier
    [InlineData(false)]
    public async Task Two_users_of_a_plain_JwtBearer_are_two_actors(bool mapInboundClaims)
    {
        await using var app = await Bearer(o => o.MapInboundClaims = mapInboundClaims);
        var body = Auction();

        var alice = await Send(app, HttpMethod.Post, "/auctions", body, "order-1", ("sub", "alice"));
        var bob = await Send(app, HttpMethod.Post, "/auctions", body, "order-1", ("sub", "bob"));
        var me = JsonElement.Parse((await Send(app, HttpMethod.Get, "/me", null, null, ("sub", "alice"))).Body);

        alice.Status.ShouldBe(HttpStatusCode.Created, alice.Body);
        bob.Status.ShouldBe(HttpStatusCode.Created, bob.Body);                            // not a replay of alice's outcome
        app.Services.GetRequiredService<InMemoryAggregateStore>().Recorded.Select(e => e.Context.Actor).Distinct().ShouldBe([Actor.User("alice"), Actor.User("bob")]);
        me.GetProperty("subject").GetString().ShouldBe("alice");
    }

    [Fact]
    public async Task A_signed_in_caller_without_a_subject_or_a_client_is_refused_not_anonymous()
    {
        await using var app = await Bearer();

        var nobody = await Send(app, HttpMethod.Post, "/auctions", Auction(), null, ("email", "alice@shop.test"));
        var service = await Send(app, HttpMethod.Get, "/me", null, null, ("client_id", "billing"));

        nobody.Status.ShouldBe(HttpStatusCode.Forbidden, nobody.Body);
        nobody.Body.ShouldContain("Auth.Subject");
        app.Services.GetRequiredService<InMemoryAggregateStore>().Recorded.ShouldBeEmpty();
        JsonElement.Parse(service.Body).GetProperty("actor").GetProperty("kind").GetString().ShouldBe("Service");
    }

    [Theory]
    [InlineData(true)]                                                                    // email arrives as ClaimTypes.Email
    [InlineData(false)]
    public async Task A_user_without_the_applications_subject_claim_is_refused_not_the_service_of_the_client(bool mapInboundClaims)
    {
        await using var app = await Bearer(o => o.MapInboundClaims = mapInboundClaims, o => o.SubjectClaim = "email");

        var alice = await Send(app, HttpMethod.Get, "/me", null, null, ("sub", "1"), ("email", "alice@shop.test"), ("client_id", "web"));
        var unnamed = await Send(app, HttpMethod.Post, "/auctions", Auction(), null, ("sub", "2"), ("client_id", "web"));
        var service = await Send(app, HttpMethod.Get, "/me", null, null, ("sub", "billing"), ("client_id", "billing"));

        if (mapInboundClaims)
            alice.Body.ShouldContain("Auth.Subject");
        else
            JsonElement.Parse(alice.Body).GetProperty("actor").GetProperty("id").GetString().ShouldBe("alice@shop.test");
        unnamed.Status.ShouldBe(HttpStatusCode.Forbidden, unnamed.Body);
        unnamed.Body.ShouldContain("Auth.Subject");
        app.Services.GetRequiredService<InMemoryAggregateStore>().Recorded.ShouldBeEmpty();
        JsonElement.Parse(service.Body).GetProperty("actor").GetProperty("kind").GetString().ShouldBe("Service");
    }

    [Theory]                                                                              // the token says through which application, whoever the actor is
    [InlineData("client_id", "web", "web")]
    [InlineData("azp", "assistant", "assistant")]                                         // Entra ID v2.0
    [InlineData("appid", "legacy", "legacy")]                                             // Entra ID v1.0
    [InlineData("azp", "", null)]
    [InlineData("scope", "x", null)]
    public async Task The_application_the_token_names_is_recorded_with_the_change(string claim, string value, string? expected)
    {
        await using var app = await Bearer();

        var created = await Send(app, HttpMethod.Post, "/auctions", Auction(), null, ("sub", "alice"), (claim, value));

        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
        var context = app.Services.GetRequiredService<InMemoryAggregateStore>().Recorded[^1].Context;
        context.Client.ShouldBe(expected);
        context.Actor.ShouldBe(Actor.User("alice"));
    }

    [Fact]
    public async Task The_applications_own_client_rule_decides_and_no_header_does()
    {
        await using var app = await Start(endpoints: o => o.Client = user => user.FindFirst("sub")?.Value == "alice" ? "by-rule" : " ");

        await app.Created(Alice);
        (await app.Post("/auctions", Auction("Second"), Bob, h => { h.Add("client_id", "forged"); h.Add("azp", "forged"); })).Status.ShouldBe(HttpStatusCode.Created);

        app.Store.Recorded[0].Context.Client.ShouldBe("by-rule");
        app.Store.Recorded[^1].Context.Client.ShouldBeNull();                               // a blank answer is none
    }

    [Fact]
    public async Task The_applications_own_actor_rule_decides_for_a_caller_without_a_subject()
    {
        await using var app = await Start(endpoints: o => (o.SubjectClaim, o.Actor) = ("upn", _ => Actor.Anonymous));

        (await app.Get("/me", Alice)).Status.ShouldBe(HttpStatusCode.OK);
    }
}
