using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Changes.AspNetCore.Tests;

namespace Tarol.Security.EntraId.Tests.Skill;

/// <summary>The example of skills/tarol-entra-id/SKILL.md, verbatim (code identical, comments included).</summary>
public sealed class SkillExampleTests
{
    [Fact]
    public async Task The_skill_example_wires_Entra_ID_and_maps_the_entries()
    {
        // ── verbatim ──
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<Tarol.Changes.AspNetCore.ICapabilityCheck, Tarol.Changes.AspNetCore.Tests.LinkCheck>();   // the shared endpoints include a capability link (TN-50)
        builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>())
            .UseInMemoryStore()                                    // .UseNpgsqlStore(connectionString) in production
            .AddSecurity(roles => roles.Role("seller").May<CreateAuction>().May<CloseAuction>())   // app roles of the API registration
            .AddEndpoints()
            .AddEntraId(entra =>
            {
                entra.TenantId = "72f988bf-86f1-41af-91ab-2d7cd011db47";   // the directory; or EntraIdOptions.Organizations + AllowedTenants
                entra.ClientId = "11111111-2222-4333-8444-555555555555";   // the API's app registration: the audience
            });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("auctions:write", p => p.RequireAuthenticatedUser());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapChanges();
        // ── end ──

        ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).ShouldNotBeEmpty();
        app.Services.GetRequiredService<Microsoft.AspNetCore.Authentication.IClaimsTransformation>().ShouldBeOfType<EntraIdClaimsTransformation>();
        await app.DisposeAsync();
    }
}
