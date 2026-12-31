using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Audit;
using Tarol.Security;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>
/// Tarol-Atlas upstream 04, part 2: MapAudit is in the OpenAPI document as a list entry (its query parameters, its page of
/// <c>AuditRow</c>, its codes), in the shape tarol-codegen types: every schema has a type (a JsonNode is any JSON value).
/// </summary>
public sealed class OpenApiAuditTests
{
    [Fact]
    public async Task The_change_log_is_a_list_entry_with_a_typed_row()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>().Add<Payout>().Add<Memo>())
            .UseInMemoryStore().AddSecurity(_ => { }).AddEndpoints().AddAudit(a => a.Add<Auction>()).UseInMemoryAudit();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestApp.HeaderScheme>("test", null);
        builder.Services.AddAuthorizationBuilder().AddPolicy("audit:read", p => p.RequireRole("dpo"));
        builder.Services.AddOpenApi(o => o.AddTarolEndpoints());
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOpenApi();
        app.MapAudit("/history", "audit:read");
        await app.StartAsync(TestContext.Current.CancellationToken);

        var document = JsonElement.Parse(await app.GetTestClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken));
        var get = document.GetProperty("paths").GetProperty("/history").GetProperty("get");
        var schemas = document.GetProperty("components").GetProperty("schemas");

        get.GetProperty("operationId").GetString().ShouldBe("Tarol.Audit");
        get.GetProperty("x-tarol-kind").GetString().ShouldBe("list");
        get.GetProperty("x-tarol-errors").EnumerateArray().Select(c => c.GetString()).ShouldBe(["Auth.Forbidden", "Auth.Tenant"]);
        get.GetProperty("parameters").EnumerateArray().Select(p => (p.GetProperty("name").GetString(), p.GetProperty("in").GetString())).ShouldBe([
            ("target", "query"), ("actor", "query"), ("streamType", "query"), ("field", "query"), ("item", "query"), ("kind", "query"), ("from", "query"), ("to", "query"),
            ("after", "query"), ("limit", "query"), ("Tarol-Read-After", "header"),
        ]);
        // a repeated target lists several objects' rows: an array of UUIDs (form, exploded by default; Tarol-Net 05, Tarol-Atlas)
        var target = get.GetProperty("parameters")[0];
        target.GetProperty("schema").GetProperty("type").GetString().ShouldBe("array");
        target.GetProperty("schema").GetProperty("items").GetProperty("format").GetString().ShouldBe("uuid");
        // the server's bounds, so a client splits many targets by the published maximum (Tarol-Svelte BC-27)
        target.GetProperty("schema").GetProperty("maxItems").GetInt32().ShouldBe(AuditQuery.MaxTargets);
        var limit = get.GetProperty("parameters")[9];
        limit.GetProperty("name").GetString().ShouldBe("limit");
        limit.GetProperty("schema").GetProperty("minimum").GetInt32().ShouldBe(1);
        limit.GetProperty("schema").GetProperty("maximum").GetInt32().ShouldBe(AuditQuery.MaxLimit);
        // a repeated kind lists the changes without reads and refusals
        var kind = get.GetProperty("parameters")[5].GetProperty("schema");
        kind.GetProperty("type").GetString().ShouldBe("array");
        kind.GetProperty("items").GetProperty("enum").EnumerateArray().Select(v => v.GetString())
            .ShouldBe(["Created", "Changed", "Removed", "Read", "Denied"]);
        var page = get.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        page.GetProperty("properties").GetProperty("items").GetProperty("items").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/AuditRow");
        page.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ShouldBe(["items", "next"]);
        get.GetProperty("responses").EnumerateObject().Select(r => r.Name).ShouldBe(["200", "304", "503", "400", "401", "403", "404"], ignoreOrder: true);

        var row = schemas.GetProperty("AuditRow");
        row.GetProperty("required").EnumerateArray().Select(r => r.GetString())
            .ShouldBe(["id", "at", "kind", "actor", "streamType", "target", "stream", "before", "after"], ignoreOrder: true);
        row.GetProperty("properties").EnumerateObject().Select(p => p.Name).ShouldBe(
            ["id", "at", "kind", "actor", "streamType", "target", "stream", "before", "after", "event", "field", "item", "capturedAt", "device", "client", "view", "code"], ignoreOrder: true);
        row.GetProperty("properties").GetProperty("kind").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/AuditKind");
        schemas.GetProperty("AuditKind").GetProperty("enum").EnumerateArray().Select(v => v.GetString()).ShouldBe(["Created", "Changed", "Removed", "Read", "Denied"]);
        row.GetProperty("properties").GetProperty("before").GetProperty("oneOf")[1].GetProperty("$ref").GetString().ShouldBe("#/components/schemas/JsonNode");
        schemas.GetProperty("AuditActorView").GetProperty("required").EnumerateArray().Select(r => r.GetString()).ShouldBe(["kind", "id"], ignoreOrder: true);

        // a JsonNode is any JSON value; tarol-codegen refuses a schema without a type ({}), so every component needs one
        var any = schemas.GetProperty("JsonNode").GetProperty("anyOf");
        any.EnumerateArray().Select(s => s.GetProperty("type").GetString()).ShouldBe(["string", "number", "boolean", "object", "array"]);
        any[4].GetProperty("items").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/JsonNode");
        foreach (var schema in schemas.EnumerateObject())
            (schema.Value.TryGetProperty("type", out _) || schema.Value.TryGetProperty("anyOf", out _) || schema.Value.TryGetProperty("oneOf", out _))
                .ShouldBeTrue(schema.Name);
    }
}
