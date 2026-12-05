using System.Text.Json.Serialization;
using Tarol.Changes;
using Tarol.Messaging;
using Tarol.Messaging.SignalR;
using Tarol.Messaging.SignalR.PackageTests;                          // GeneratedUiTopics: the messaging generator reached this consumer

// The UI push from the packed package: registered with application events, the hub mapped, a client built (no server started),
// and the generated AddUiTopics (the messaging generator flows to a consumer of the SignalR package).
var builder = WebApplication.CreateSlimBuilder();
builder.Services.AddTarol(ConsumerJson.Default, _ => { })
    .UseInMemoryStore()
    .AddMessaging("consumer", m => m.UseInMemoryTransport().PushToUi(o => { o.Forward("consumer.noted"); o.Rules.Subscribe("consumer.*"); }));
builder.Services.AddUiEvents("consumer", ConsumerJson.Default, e => e.Keyed<Changed>("changed"));          // one hub with PushToUi
builder.Services.AddSingleton<ITopicKeyAuthorizer, Everyone>();
builder.Services.AddOpenApi(o => o.AddUiTopics());
var app = builder.Build();
app.MapMessageHub();
await using var client = MessagePushClient.Connect(new Uri("http://localhost:1/tarol/messages"));
var ok = app.Services.GetRequiredService<ITopicAuthorizer>() is TopicRules
    && SignalRJson.Default.PushedMessage is not null
    && app.Services.GetRequiredService<IUiEvents>() is not null
    && app.Services.GetRequiredService<UiPushTopics>().Topics.Any(static t => t is { Name: "consumer.changed", Keyed: true })
    && client.State == Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Disconnected;
Console.WriteLine(ok ? "ALL CHECKS PASSED" : "FAILED");
return ok ? 0 : 1;

[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(Changed))]
internal sealed partial class ConsumerJson : JsonSerializerContext;

internal sealed record Changed(string Id);

internal sealed class Everyone : ITopicKeyAuthorizer
{
    public ValueTask<bool> Authorize(System.Security.Claims.ClaimsPrincipal principal, TopicOperation operation, string topic, string key, CancellationToken cancellationToken)
        => ValueTask.FromResult(true);
}
