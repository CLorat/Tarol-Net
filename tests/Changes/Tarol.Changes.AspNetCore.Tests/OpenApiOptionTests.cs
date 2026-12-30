using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Options;
using Tarol.Security;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>Everything an <c>Option&lt;T&gt;</c> reads without the application's context, each only inside an option.</summary>
public sealed record EveryOption(Option<string> Text, Option<bool> Flag, Option<int> Number, Option<long> Big, Option<decimal> Amount, Option<double> Ratio,
    Option<Guid> Id, Option<DateTime> Stamp, Option<DateTimeOffset> At, Option<DateOnly> Day, Option<TimeOnly> Time, Option<TimeSpan> Span);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EveryOption))]
internal sealed partial class EveryOptionJson : JsonSerializerContext;

/// <summary>Tarol Meridian: a value type that is only used inside <c>Option&lt;T&gt;</c> is not in the application's JSON context, and the
/// document answered 500 (reflection-based JSON is off, as in an AOT app).</summary>
public sealed class OpenApiOptionTests
{
    [Fact]
    public async Task A_value_type_used_only_inside_an_option_is_described()
    {
        EveryOptionJson.Default.GetTypeInfo(typeof(DateOnly)).ShouldBeNull();                    // the gap
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddTarol([EveryOptionJson.Default, AppJson.Default], codec => codec.Add<Auction>().Add<Payout>().Add<Memo>())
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
        builder.Services.AddOpenApi(o => o.AddTarolEndpoints());
        await using var app = builder.Build();
        app.MapOpenApi();
        app.MapGet("/options", static () => TypedResults.NoContent()).Produces<EveryOption>();
        await app.StartAsync(TestContext.Current.CancellationToken);

        var document = JsonElement.Parse(await app.GetTestClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken));

        var members = document.GetProperty("components").GetProperty("schemas").GetProperty("EveryOption").GetProperty("properties");
        members.EnumerateObject().Select(m => string.Join("|", m.Value.GetProperty("type").EnumerateArray().Select(t => t.GetString()).Order())
                + (m.Value.TryGetProperty("format", out var format) ? " " + format.GetString() : ""))
            .ShouldBe(["null|string", "boolean|null", "integer|null int32", "integer|null int64", "null|number double", "null|number double",
                "null|string uuid", "null|string date-time", "null|string date-time", "null|string date", "null|string time", "null|string"]);
    }
}
