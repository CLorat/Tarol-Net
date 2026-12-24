using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Security;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>Tarol Workbook WS-5: an application's own endpoint that declares problem details is in the document without the
/// application listing ASP.NET Core's problem types in its JSON context (reflection-based JSON is off, as in an AOT app).</summary>
public sealed class OpenApiProblemTests
{
    [Fact]
    public async Task An_own_endpoint_with_problem_details_needs_no_entry_in_the_apps_json_context()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Auction>().Add<Payout>().Add<Memo>())
            .UseInMemoryStore()
            .AddSecurity(_ => { })
            .AddEndpoints();
        // what an application with JsonSerializerIsReflectionEnabledByDefault = false has: source-generated contexts only
        builder.Services.ConfigureHttpJsonOptions(static o =>
        {
            var chain = o.SerializerOptions.TypeInfoResolverChain;
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                if (chain[i] is System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver)
                    chain.RemoveAt(i);
            }
        });
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestApp.HeaderScheme>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddOpenApi();
        await using var app = builder.Build();
        app.MapOpenApi();
        app.MapGet("/own", static () => TypedResults.NoContent())
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);
        await app.StartAsync(TestContext.Current.CancellationToken);

        var document = JsonElement.Parse(await app.GetTestClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken));

        var responses = document.GetProperty("paths").GetProperty("/own").GetProperty("get").GetProperty("responses");
        Schema(responses, "400").ShouldBe("#/components/schemas/ProblemDetails");
        Schema(responses, "422").ShouldBe("#/components/schemas/HttpValidationProblemDetails");
    }

    private static string? Schema(JsonElement responses, string status) => responses.GetProperty(status).GetProperty("content")
        .GetProperty("application/problem+json").GetProperty("schema").GetProperty("$ref").GetString();
}
