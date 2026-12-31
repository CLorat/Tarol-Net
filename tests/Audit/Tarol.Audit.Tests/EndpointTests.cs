using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tarol.Changes;
using Tarol.Changes.AspNetCore;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Queries;
using Tarol.Security;
using Tarol.StronglyTypedId;

namespace Tarol.Audit.Tests;

/// <summary>MapAudit (TN-64, AU-4): the caller's tenant's log over HTTP, filters, cursor, field errors, the policy.</summary>
public sealed class EndpointTests : IAsyncLifetime
{
    private static readonly Guid TenantA = Guid.Parse("0196f000-0000-7000-8000-0000000000aa");
    private static readonly Guid TenantB = Guid.Parse("0196f000-0000-7000-8000-0000000000bb");
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private sealed class Scheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["X-User"].ToString() is not { Length: > 0 } user)
                return Task.FromResult(AuthenticateResult.NoResult());
            List<Claim> claims = [new("sub", user), new("tenant", Request.Headers["X-Tenant"].ToString())];
            claims.AddRange(Request.Headers["X-Roles"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim("role", r)));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test", "sub", "role")), "test")));
        }
    }

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddTarol(AuditJson.Default, codec => codec.Add<Child>()).UseInMemoryStore().AddSecurity(_ => { })
            .AddEndpoints(o => o.Queries.ReadAfterTimeout = TimeSpan.FromMilliseconds(100)).AddAudit(a => a.Add<Child>()).UseInMemoryAudit();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, Scheme>("test", null);
        builder.Services.AddAuthorizationBuilder().AddPolicy("audit:read", p => p.RequireRole("dpo"));
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapAudit("/protokoll", "audit:read");
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _client = _app.GetTestClient();

        var store = _app.Services.GetRequiredService<IAggregateStore>();
        foreach (var (tenant, name) in new[] { (TenantA, "Mia"), (TenantA, "Leo"), (TenantB, "Ida") })
        {
            var context = OperationContext.Start(Actor.User("anna"), Id<ITenant>.From(tenant), TimeProvider.System) with { Client = "assistant" };
            (await store.Append(Child.Register(Id<Child>.New(), name, "Bären"), 0, context, Option.None, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        }
        await _app.Services.GetRequiredService<AuditHost>().CatchUp(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private async Task<(HttpStatusCode Status, string Body)> Get(string path, string roles = "dpo", Guid? tenant = null)
    {
        var (status, body, _) = await Send(_client, path, roles, tenant);
        return (status, body);
    }

    private static async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Send(HttpClient client, string path, string roles = "dpo",
        Guid? tenant = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-User", "dora");
        request.Headers.Add("X-Roles", roles);
        request.Headers.Add("X-Tenant", (tenant ?? TenantA).ToString());
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), response);
    }

    private static string Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : "";

    [Fact]
    public async Task The_log_lists_the_callers_tenant_newest_first_with_filters_and_a_cursor()
    {
        var all = await Get("/protokoll");
        var names = await Get("/protokoll?field=firstName&limit=1");
        var next = JsonElement.Parse(names.Body).GetProperty("next").GetString();
        var second = await Get($"/protokoll?field=firstName&limit=1&after={next}");
        var b = await Get("/protokoll", tenant: TenantB);

        all.Status.ShouldBe(HttpStatusCode.OK, all.Body);
        var items = JsonElement.Parse(all.Body).GetProperty("items");
        items.GetArrayLength().ShouldBe(4);
        items[0].GetProperty("kind").GetString().ShouldBe("Created");
        items[0].GetProperty("actor").GetProperty("id").GetString().ShouldBe("anna");
        items[0].GetProperty("client").GetString().ShouldBe("assistant");
        JsonElement.Parse(names.Body).GetProperty("items")[0].GetProperty("after").GetString().ShouldBe("Leo");   // JSON value, not text
        JsonElement.Parse(second.Body).GetProperty("items")[0].GetProperty("after").GetString().ShouldBe("Mia");
        JsonElement.Parse(second.Body).GetProperty("next").ValueKind.ShouldBe(JsonValueKind.Null);
        JsonElement.Parse(b.Body).GetProperty("items").GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task Bad_values_are_field_errors_and_the_policy_guards_the_log()
    {
        var bad = await Get("/protokoll?target=x&kind=Moved&from=yesterday&limit=many");
        var cursor = await Get("/protokoll?after=nope");
        var denied = await Get("/protokoll", roles: "caregiver");

        bad.Status.ShouldBe(HttpStatusCode.BadRequest);
        foreach (var field in new[] { "target", "kind", "from", "limit" })
            bad.Body.ShouldContain($"\"{field}\"");
        cursor.Status.ShouldBe(HttpStatusCode.BadRequest);
        denied.Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Every_row_is_the_declared_AuditRow()
    {
        var (status, body, response) = await Send(_client, "/protokoll");
        response.Dispose();
        var strict = new JsonSerializerOptions(AuditJsonContext.Default.Options)
        {
            TypeInfoResolver = AuditJsonContext.Default,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
        };

        status.ShouldBe(HttpStatusCode.OK, body);
        var items = JsonElement.Parse(body).GetProperty("items");
        var rows = items.EnumerateArray().Select(i => i.Deserialize(strict.GetTypeInfo<AuditRow>())!).ToList();
        rows.Count.ShouldBe(4);
        rows.ShouldAllBe(r => r.Kind == AuditKind.Created && r.Actor.Id == "anna" && r.Event == "child.registered" && r.Before == null);
        rows.Select(r => r.After!.ToJsonString()).ShouldContain("\"Leo\"");
    }

    [Fact]
    public async Task Like_a_list_it_answers_its_position_and_a_weak_etag_and_waits_for_read_after()
    {
        var (_, first, answered) = await Send(_client, "/protokoll");
        var position = Header(answered, "Tarol-Position");
        var etag = answered.Headers.ETag?.ToString() ?? "";
        answered.Headers.CacheControl?.ToString().ShouldBe("no-cache, private");
        answered.Dispose();
        var (same, _, notModified) = await Send(_client, "/protokoll", headers: ("If-None-Match", etag));
        notModified.Dispose();
        var (afterStatus, afterBody, after) = await Send(_client, "/protokoll", headers: ("Tarol-Read-After", position));
        var stale = Header(after, "Tarol-Stale");
        after.Dispose();
        var (_, _, ahead) = await Send(_client, "/protokoll", headers: ("Tarol-Read-After", "18446744073709551615.1"));
        var waited = Header(ahead, "Tarol-Stale");
        ahead.Dispose();
        var (bad, badBody, malformed) = await Send(_client, "/protokoll", headers: ("Tarol-Read-After", "soon"));
        malformed.Dispose();

        Changes.AspNetCore.Positions.TryParse(position, out _).ShouldBeTrue(position);
        etag.ShouldStartWith("W/\"");
        same.ShouldBe(HttpStatusCode.NotModified);
        afterStatus.ShouldBe(HttpStatusCode.OK);
        afterBody.ShouldBe(first);
        stale.ShouldBe("");                                                                     // passed: no wait, not stale
        waited.ShouldBe("true");                                                                // never passed: stale after the timeout
        bad.ShouldBe(HttpStatusCode.BadRequest);
        badBody.ShouldContain("Tarol-Read-After");
    }

    [Fact]
    public async Task While_the_log_is_being_built_it_answers_503_with_retry_after()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddTarol(AuditJson.Default, codec => codec.Add<Child>()).UseInMemoryStore().AddSecurity(_ => { }).AddEndpoints()
            .AddAudit(a => a.Add<Child>()).UseInMemoryAudit();
        builder.Services.AddSingleton<IProjectionGate, ClosedGate>();                           // another process runs the log, and has not caught up
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, Scheme>("test", null);
        builder.Services.AddAuthorizationBuilder().AddPolicy("audit:read", p => p.RequireRole("dpo"));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAudit("/protokoll", "audit:read");
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();

        var (status, body, response) = await Send(client, "/protokoll");

        status.ShouldBe(HttpStatusCode.ServiceUnavailable, body);
        body.ShouldContain(ChangeEndpoints.BuildingCode);
        response.Headers.RetryAfter.ShouldNotBeNull();
        response.Dispose();
    }

    private sealed class ClosedGate : IProjectionGate
    {
        public TimeSpan RetryEvery => TimeSpan.FromHours(1);

        public ValueTask<IProjectionGateLease?> TryEnter(string name, int version, CancellationToken cancellationToken) => ValueTask.FromResult<IProjectionGateLease?>(null);
    }

    [Fact]
    public async Task The_rows_of_one_item_are_asked_by_its_key()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddTarol(AuditJson.Default, codec => codec.Add<Form>()).UseInMemoryStore().AddSecurity(_ => { }).AddEndpoints()
            .AddAudit(a => a.Add<Form>()).UseInMemoryAudit();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, Scheme>("test", null);
        builder.Services.AddAuthorizationBuilder().AddPolicy("audit:read", p => p.RequireRole("dpo"));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAudit("/protokoll", "audit:read");
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();
        var form = Form.Open(Id<Form>.New(), "Extinguisher");
        form.Relabel("height", "Height").IsSuccess.ShouldBeTrue();
        form.Relabel("größe", "Size").IsSuccess.ShouldBeTrue();
        (await app.Services.GetRequiredService<IAggregateStore>().Append(form, 0, OperationContext.Start(Actor.User("anna"), Id<ITenant>.From(TenantA), TimeProvider.System), Option.None,
            TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
        await app.Services.GetRequiredService<AuditHost>().CatchUp(TestContext.Current.CancellationToken);

        var (_, all, first) = await Send(client, "/protokoll");
        first.Dispose();
        var (status, body, second) = await Send(client, "/protokoll?item=gr%C3%B6%C3%9Fe");
        second.Dispose();
        var (nul, nulBody, third) = await Send(client, "/protokoll?item=a%00");
        third.Dispose();

        JsonElement.Parse(all).GetProperty("items").EnumerateArray().Select(i => i.TryGetProperty("item", out var item) ? item.GetString() : null)
            .ShouldBe([null, "height", "größe"], ignoreOrder: true);
        status.ShouldBe(HttpStatusCode.OK, body);
        var row = JsonElement.Parse(body).GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        (row.GetProperty("item").GetString(), row.GetProperty("field").GetString(), row.GetProperty("after").GetString()).ShouldBe(("größe", "label", "Size"));
        nul.ShouldBe(HttpStatusCode.BadRequest);
        nulBody.ShouldContain("\"item\"");
    }

    [Fact]
    public async Task A_repeated_target_lists_several_objects_and_too_many_are_a_field_error()
    {
        var all = JsonElement.Parse((await Get("/protokoll")).Body).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("target").GetString()!).Distinct().ToList();

        var both = await Get($"/protokoll?target={all[0]}&target={all[1]}&limit=1");
        var many = await Get("/protokoll?" + string.Join("&", Enumerable.Range(0, AuditQuery.MaxTargets + 1).Select(_ => $"target={Guid.NewGuid()}")));
        var bad = await Get($"/protokoll?target={all[0]}&target=x");

        both.Status.ShouldBe(HttpStatusCode.OK, both.Body);
        var page = JsonElement.Parse(both.Body);
        var rows = page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("target").GetString()).ToList();
        for (var next = page.GetProperty("next").GetString(); next is not null;)
        {
            var more = JsonElement.Parse((await Get($"/protokoll?target={all[0]}&target={all[1]}&limit=1&after={next}")).Body);
            rows.AddRange(more.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("target").GetString()));
            next = more.GetProperty("next").GetString();
        }
        rows.Count.ShouldBe(4);                                                                 // two fields of each of the two children
        rows.Distinct().ShouldBe([all[0], all[1]], ignoreOrder: true);
        many.Status.ShouldBe(HttpStatusCode.BadRequest);
        many.Body.ShouldContain("\"target\"");
        bad.Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_repeated_kind_keeps_the_changes_in_view_behind_a_page_of_refusals()
    {
        var store = _app.Services.GetRequiredService<IAuditStore>();
        var child = Guid.Parse(JsonElement.Parse((await Get("/protokoll")).Body).GetProperty("items")[0].GetProperty("target").GetString()!);
        for (var i = 0; i < 60; i++)
            await store.Record(new AuditEntry(Guid.CreateVersion7(), TenantA, TimeProvider.System.GetUtcNow().AddMinutes(1), AuditKind.Denied, Actor.User("nobody"), "Child", child, null, null, null),
                TestContext.Current.CancellationToken);

        static IEnumerable<string?> Kinds(string body) => JsonElement.Parse(body).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("kind").GetString());
        var all = await Get($"/protokoll?target={child}");
        var changes = await Get($"/protokoll?target={child}&kind=Created&kind=Changed&kind=removed");
        var one = await Get($"/protokoll?target={child}&kind=Created");
        var bad = await Get("/protokoll?kind=Created&kind=Moved");
        var joined = await Get("/protokoll?kind=Created,Changed");

        Kinds(all.Body).ShouldAllBe(k => k == "Denied");                                        // the default page shows no change any more
        changes.Status.ShouldBe(HttpStatusCode.OK, changes.Body);
        Kinds(changes.Body).ShouldBe(["Created", "Created"]);
        Kinds(one.Body).ShouldBe(["Created", "Created"]);
        bad.Status.ShouldBe(HttpStatusCode.BadRequest);
        bad.Body.ShouldContain("\"kind\"");
        joined.Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("streamType")]
    [InlineData("field")]
    public async Task Text_with_U0000_is_a_field_error(string name)
    {
        // PostgreSQL refuses the character in a parameter (22021): it was a 500
        var (status, body) = await Get($"/protokoll?{name}=a%00b");

        status.ShouldBe(HttpStatusCode.BadRequest);
        body.ShouldContain($"\"{name}\"");
        body.ShouldContain("Format");
    }
}
