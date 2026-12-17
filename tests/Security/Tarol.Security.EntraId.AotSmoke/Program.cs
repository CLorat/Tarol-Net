using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Kernel;
using Tarol.Security;
using Tarol.Security.EntraId;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    if (!ok)
        failures++;
}

const string Contoso = "aaaaaaaa-0000-4000-8000-000000000001";
const string Api = "11111111-2222-4333-8444-555555555555";
const string Sellers = "c0ffee00-0000-4000-8000-0000000000a1";
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddTarol(SmokeJson.Default, _ => { }).UseInMemoryStore().AddSecurity(_ => { }).AddEndpoints()
    .AddEntraId(o =>
    {
        (o.TenantId, o.ClientId) = (EntraIdOptions.Organizations, Api);
        o.AllowedTenants.Add(Contoso);
        o.GroupRoles[Sellers] = "seller";
    });
await using var app = builder.Build();

var jwt = app.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);
Check("JwtBearer against the v2.0 authority and the API", jwt.Authority == "https://login.microsoftonline.com/organizations/v2.0"
    && jwt.TokenValidationParameters.ValidAudiences.Contains(Api) && !jwt.MapInboundClaims);
var token = new JsonWebToken(new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor { Claims = new Dictionary<string, object> { ["tid"] = Contoso } }));
var issuer = $"https://login.microsoftonline.com/{Contoso}/v2.0";
Check("the issuer of an allowed directory passes natively", jwt.TokenValidationParameters.IssuerValidator!(issuer, token, jwt.TokenValidationParameters) == issuer);
var identity = new ClaimsIdentity(
[
    new Claim("sub", "sp"), new Claim("azp", "billing-app"), new Claim("tid", Contoso), new Claim("roles", "service"), new Claim("groups", Sellers),
], "AuthenticationTypes.Federation", "sub", "role");
var user = await app.Services.GetRequiredService<IClaimsTransformation>().TransformAsync(new ClaimsPrincipal(identity));
Check("app roles and mapped groups become roles natively", user.IsInRole("service") && user.IsInRole("seller"));
Check("the directory becomes the tenant", user.FindFirst("tenant")?.Value == EntraIdTenants.Of(Contoso).ToString());
Check("an app-only token makes a service actor", app.Services.GetRequiredService<ChangeEndpointOptions>().Actor!(user) == Actor.Service("billing-app"));
Check("the change authorization is registered", app.Services.GetService<IChangeAuthorization>() is ChangeAuthorization);

Console.WriteLine(failures == 0 ? "Tarol.Security.EntraId AOT smoke: all checks passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;

[System.Text.Json.Serialization.JsonSerializable(typeof(int))]
internal sealed partial class SmokeJson : System.Text.Json.Serialization.JsonSerializerContext;
