using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Security;

namespace Tarol.RichText.Changes.Tests;

/// <summary>The procedures over HTTP on a TestServer, everybody a writer of the tenant in <c>X-Tenant</c>.</summary>
internal sealed class ProcedureApp(WebApplication app) : IAsyncDisposable
{
    public const string TenantA = "0193a000-0000-7000-8000-00000000000a";
    public const string TenantB = "0193b000-0000-7000-8000-00000000000b";

    private readonly HttpClient _client = app.GetTestClient();

    public static async Task<ProcedureApp> Start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddTarol(ProcedureJson.Default, codec => codec.Add<Machine>().Add<Procedure>())
            .UseInMemoryStore()
            .AddSecurity(roles => roles.Role("writer").May<BuyMachine>().May<StartProcedure>().May<WriteText>().May<RemarkProcedure>().May<RestrictProcedure>().May<PublishProcedure>().May<Read<Procedure>>())
            .AddEndpoints();
        builder.Services.AddProblemDetails();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TenantScheme>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddOpenApi(o => o.AddTarolEndpoints());
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOpenApi();
        app.MapChanges();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new ProcedureApp(app);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await app.DisposeAsync();
    }

    public async Task<(int Status, string Body)> Send(string method, string path, string? json = null, string tenant = TenantA)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Tenant", tenant);
        using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    public async Task<string> Created(string path, string json, string tenant = TenantA)
    {
        var (status, body) = await Send("POST", path, json, tenant);
        status.ShouldBe(201, body);
        return JsonElement.Parse(body).GetProperty("id").GetString()!;
    }

    internal sealed class TenantScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            Claim[] claims = [new("sub", "ann"), new("tenant", Request.Headers["X-Tenant"].ToString()), new("role", "writer")];
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test", "sub", "role")), "test")));
        }
    }
}
