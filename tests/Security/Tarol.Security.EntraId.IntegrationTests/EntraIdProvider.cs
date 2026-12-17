using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

[assembly: AssemblyFixture(typeof(Tarol.Security.EntraId.IntegrationTests.EntraIdProvider))]

namespace Tarol.Security.EntraId.IntegrationTests;

/// <summary>
/// A stand-in for Microsoft Entra ID: navikt's mock-oauth2-server in a container, issuing tokens of Entra's v2.0 shape. The
/// multi-tenant authority <c>organizations/v2.0</c> signs every directory's tokens with one key, and each token names its own
/// directory's issuer (<c>&lt;host&gt;/&lt;tid&gt;/v2.0</c>) and <c>tid</c>, as Entra does; a single directory has an authority of
/// its own. Who gets what is fixed here: the <c>scope</c> of the token request picks the person.
/// </summary>
public sealed class EntraIdProvider : IAsyncLifetime
{
    public const string Image = "ghcr.io/navikt/mock-oauth2-server:2.1.10";
    public const string Contoso = "aaaaaaaa-0000-4000-8000-000000000001";
    public const string Fabrikam = "bbbbbbbb-0000-4000-8000-000000000002";
    public const string Api = "11111111-2222-4333-8444-555555555555";
    public const string Bidders = "c0ffee00-0000-4000-8000-0000000000b1";

    private readonly int _port = FreePort();
    private IContainer _container = null!;

    public string Instance => $"http://localhost:{_port}/";

    public string IssuerOf(string tenant) => $"{Instance}{tenant}/v2.0";

    public async ValueTask InitializeAsync()
    {
        _container = new ContainerBuilder(Image)
            .WithPortBinding(_port, 8080)
            .WithEnvironment("JSON_CONFIG", Config())
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080).ForPath("/organizations/v2.0/.well-known/openid-configuration")))
            .Build();
        await _container.StartAsync();
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    /// <summary>An access token of a person or app (see <see cref="Config"/>), from the multi-tenant authority or a directory's.</summary>
    public async Task<string> Token(string who, string authority = "organizations")
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync(new Uri($"{Instance}{authority}/v2.0/token"), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "test",
            ["client_secret"] = "test",
            ["scope"] = who,
        }));
        response.EnsureSuccessStatusCode();
        return JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("access_token").GetString()!;
    }

    private string Config()
    {
        JsonObject User(string tenant, string oid, string[] roles, string[] groups) => new()
        {
            ["iss"] = IssuerOf(tenant),
            ["tid"] = tenant,
            ["oid"] = oid,
            ["sub"] = "pairwise-" + oid,
            ["aud"] = Api,
            ["scp"] = "access_as_user",
            ["azp"] = "spa-client",
            ["ver"] = "2.0",
            ["roles"] = new JsonArray([.. roles.Select(r => JsonValue.Create(r))]),
            ["groups"] = new JsonArray([.. groups.Select(g => JsonValue.Create(g))]),
        };
        JsonObject Mapping(string scope, JsonObject claims) => new() { ["requestParam"] = "scope", ["match"] = scope, ["claims"] = claims };

        var app = new JsonObject
        {
            ["iss"] = IssuerOf(Contoso),
            ["tid"] = Contoso,
            ["oid"] = "sp-billing",
            ["sub"] = "sp-billing",
            ["aud"] = Api,
            ["azp"] = "billing-app",
            ["idtyp"] = "app",
            ["ver"] = "2.0",
            ["roles"] = new JsonArray("service"),
        };
        var wrongIssuer = User(Contoso, "o-mallory", ["seller"], []);
        wrongIssuer["iss"] = IssuerOf(Fabrikam);                                               // names Contoso, issued as Fabrikam
        var otherAudience = User(Contoso, "o-alice", ["seller"], []);
        otherAudience["aud"] = "another-api";
        var v1 = User(Contoso, "o-alice", ["seller"], []);
        v1["iss"] = $"https://sts.windows.net/{Contoso}/";
        v1["ver"] = "1.0";
        var organizations = new JsonArray(
            Mapping("alice", User(Contoso, "o-alice", ["seller"], [])),
            Mapping("bob", User(Contoso, "o-bob", [], [Bidders])),
            Mapping("nora", User(Contoso, "o-nora", [], ["some-other-group"])),
            Mapping("billing", app),
            Mapping("eve", User(Fabrikam, "o-eve", ["seller"], [])),
            Mapping("mallory", wrongIssuer),
            Mapping("other-audience", otherAudience),
            Mapping("v1", v1));
        var contoso = new JsonArray(Mapping("alice", User(Contoso, "o-alice", ["seller"], [])));
        return new JsonObject
        {
            ["interactiveLogin"] = false,
            ["tokenCallbacks"] = new JsonArray(
                new JsonObject { ["issuerId"] = "organizations/v2.0", ["tokenExpiry"] = 600, ["requestMappings"] = organizations },
                new JsonObject { ["issuerId"] = Contoso + "/v2.0", ["tokenExpiry"] = 600, ["requestMappings"] = contoso }),
        }.ToJsonString();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
