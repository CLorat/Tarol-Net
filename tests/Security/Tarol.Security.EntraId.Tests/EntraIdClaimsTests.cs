using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Kernel;

namespace Tarol.Security.EntraId.Tests;

/// <summary>Entra ID's v2.0 access token shape (learn.microsoft.com, "Access token claims reference").</summary>
public sealed class EntraIdClaimsTests
{
    private const string Contoso = "aaaaaaaa-0000-4000-8000-000000000001";
    private const string Fabrikam = "bbbbbbbb-0000-4000-8000-000000000002";
    private const string Api = "11111111-2222-4333-8444-555555555555";
    private const string Sellers = "c0ffee00-0000-4000-8000-0000000000a1";

    private static ClaimsPrincipal Token(params (string Type, string Value)[] extra)
    {
        List<Claim> claims =
        [
            new("sub", "pairwise-alice"), new("oid", "o-alice"), new("tid", Contoso), new("aud", Api), new("scp", "access_as_user"),
            new("azp", "spa-client"), new("roles", "bidder"), new("roles", "reader"),
        ];
        claims.AddRange(extra.Select(e => new Claim(e.Type, e.Value)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "AuthenticationTypes.Federation", "sub", "role"));
    }

    private static Task<ClaimsPrincipal> Transform(ClaimsPrincipal principal)
    {
        var options = new EntraIdOptions { TenantId = Contoso, ClientId = Api };
        options.GroupRoles[Sellers] = "seller";
        return new EntraIdClaimsTransformation(options).TransformAsync(principal);
    }

    [Fact]
    public async Task App_roles_and_mapped_groups_become_roles_and_the_directory_the_tenant()
    {
        var user = await Transform(Token(("groups", Sellers), ("groups", "unmapped")));

        user.IsInRole("bidder").ShouldBeTrue();
        user.IsInRole("reader").ShouldBeTrue();
        user.IsInRole("seller").ShouldBeTrue();
        user.IsInRole("unmapped").ShouldBeFalse();
        user.FindAll("tenant").Select(static c => c.Value).ShouldBe([EntraIdTenants.Of(Contoso).ToString()]);
        EntraIdTenants.Of(Contoso).Value.ShouldBe(Guid.Parse(Contoso));                // the tid itself: a client reads the same
    }

    [Fact]
    public async Task A_tenant_claim_in_the_token_is_replaced_and_a_second_call_changes_nothing()
    {
        var user = await Transform(Token(("tenant", Guid.NewGuid().ToString())));
        user = await Transform(user);

        user.FindAll("tenant").Select(static c => c.Value).ShouldBe([Contoso]);
        user.FindAll("role").Count(static c => c.Value == "bidder").ShouldBe(1);
    }

    [Fact]
    public async Task An_anonymous_principal_is_left_alone()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity([new Claim("roles", "seller")]));
        (await Transform(anonymous)).IsInRole("seller").ShouldBeFalse();
    }

    [Fact]
    public void Users_are_their_object_id_not_the_pairwise_sub_and_app_only_tokens_are_services()
    {
        var actors = EntraIdTenants.Actors();
        actors(Token()).ShouldBe(Actor.User("o-alice"));                                // oid: the same in every app of the directory
        var app = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "sp"), new Claim("azp", "billing-app"), new Claim("tid", Contoso)], "jwt"));
        actors(app).ShouldBe(Actor.Service("billing-app"));                              // no scp: client credentials
        var v1App = new ClaimsPrincipal(new ClaimsIdentity([new Claim("idtyp", "app"), new Claim("scp", "x"), new Claim("appid", "legacy")], "jwt"));
        actors(v1App).ShouldBe(Actor.Service("legacy"));
    }

    private static JsonWebToken Jwt(string tid) => new(new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Claims = new Dictionary<string, object> { ["tid"] = tid },
    }));

    [Fact]
    public void The_issuer_must_be_the_v2_issuer_of_the_tokens_own_allowed_directory()
    {
        var multi = new EntraIdOptions { TenantId = EntraIdOptions.Organizations, ClientId = Api };
        multi.AllowedTenants.Add(Contoso);
        var check = EntraIdTenants.Issuers(multi);

        check($"https://login.microsoftonline.com/{Contoso}/v2.0", Jwt(Contoso), new()).ShouldBe($"https://login.microsoftonline.com/{Contoso}/v2.0");
        Should.Throw<SecurityTokenInvalidIssuerException>(() => check($"https://login.microsoftonline.com/{Fabrikam}/v2.0", Jwt(Fabrikam), new()));   // not allowed
        Should.Throw<SecurityTokenInvalidIssuerException>(() => check($"https://login.microsoftonline.com/{Fabrikam}/v2.0", Jwt(Contoso), new()));   // another directory's issuer
        Should.Throw<SecurityTokenInvalidIssuerException>(() => check($"https://sts.windows.net/{Contoso}/", Jwt(Contoso), new()));                 // v1.0
        Should.Throw<SecurityTokenInvalidIssuerException>(() => check("https://login.microsoftonline.com/{tenantid}/v2.0", Jwt("{tenantid}"), new()));

        var single = EntraIdTenants.Issuers(new EntraIdOptions { TenantId = Contoso, ClientId = Api, Instance = "https://login.microsoftonline.us" });
        single($"https://login.microsoftonline.us/{Contoso}/v2.0", Jwt(Contoso), new()).ShouldNotBeNull();
        Should.Throw<SecurityTokenInvalidIssuerException>(() => single($"https://login.microsoftonline.us/{Fabrikam}/v2.0", Jwt(Fabrikam), new()));
    }

    [Theory]
    [InlineData("", Api, "TenantId")]
    [InlineData("common", Api, "TenantId")]
    [InlineData(EntraIdOptions.Organizations, Api, "AllowedTenants")]
    [InlineData(Contoso, "", "ClientId")]
    public void Incomplete_options_are_refused_at_registration(string tenant, string client, string named)
    {
        var services = new ServiceCollection();
        var builder = services.AddTarol(Tarol.Changes.AspNetCore.Tests.AppJson.Default, _ => { }).UseInMemoryStore().AddEndpoints();
        Should.Throw<InvalidOperationException>(() => builder.AddEntraId(o => (o.TenantId, o.ClientId) = (tenant, client))).Message.ShouldContain(named);
    }

    [Fact]
    public void AddEntraId_needs_AddEndpoints_first()
    {
        var builder = new ServiceCollection().AddTarol(Tarol.Changes.AspNetCore.Tests.AppJson.Default, _ => { }).UseInMemoryStore();
        Should.Throw<InvalidOperationException>(() => builder.AddEntraId(o => (o.TenantId, o.ClientId) = (Contoso, Api))).Message.ShouldContain("AddEndpoints");
    }

    [Fact]
    public void JwtBearer_reads_the_v2_authority_the_audiences_and_keeps_the_claims()
    {
        var services = new ServiceCollection();
        services.AddTarol(Tarol.Changes.AspNetCore.Tests.AppJson.Default, _ => { }).UseInMemoryStore().AddEndpoints()
            .AddEntraId(o =>
            {
                (o.TenantId, o.ClientId) = (EntraIdOptions.Organizations, Api);
                o.AllowedTenants.Add(Contoso);
                o.Audiences.Add($"api://{Api}");
            });
        using var provider = services.BuildServiceProvider();
        var jwt = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);

        jwt.Authority.ShouldBe("https://login.microsoftonline.com/organizations/v2.0");
        jwt.MapInboundClaims.ShouldBeFalse();
        jwt.TokenValidationParameters.ValidAudiences.ShouldBe([Api, $"api://{Api}"]);
        jwt.TokenValidationParameters.IssuerValidator.ShouldNotBeNull();
        (jwt.TokenValidationParameters.NameClaimType, jwt.TokenValidationParameters.RoleClaimType).ShouldBe(("oid", "role"));
        provider.GetRequiredService<ChangeEndpointOptions>().Actor.ShouldNotBeNull();
        provider.GetRequiredService<ChangeEndpointOptions>().SubjectClaim.ShouldBe("oid");
        provider.GetService<IChangeAuthorization>().ShouldBeNull();                       // AddSecurity is the app's call
    }
}
