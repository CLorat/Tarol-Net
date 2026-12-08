using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Queries;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.SignalR;

/// <summary>
/// The data of the findings-changed topic (<see cref="UiEventsBuilder.FindingsChanged"/>): the findings of the subscriber's
/// tenant may have changed; read them again (<c>GET /findings</c>, with <c>Tarol-Read-After</c> at the message's
/// <see cref="PushedMessage.Position"/>). Empty on purpose: which rows changed is the findings' answer, checked per caller.
/// </summary>
public sealed record FindingsChanged;

/// <summary>The source-generated JSON of <see cref="FindingsChanged"/> (the hub and the HTTP JSON options' schema).</summary>
[JsonSerializable(typeof(FindingsChanged))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
internal sealed partial class FindingsChangedJson : JsonSerializerContext;

/// <summary>
/// Publishes <see cref="FindingsChanged"/> per tenant when a projection a finding reads wrote rows (an
/// <see cref="IProjectionObserver"/>): the first change of a quiet tenant at once, the rest of a burst as one message at the
/// end of the interval, with the highest position seen. Sends run on tasks of their own, never on the projection's loop.
/// </summary>
internal sealed partial class FindingsChangedPublisher : IProjectionObserver, IDisposable
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new FindingsChanged(), FindingsChangedJson.Default.FindingsChanged);

    private readonly IServiceProvider _services;
    private readonly UiEvent _event;
    private readonly TimeSpan _every;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Slot> _tenants = [];
    private readonly CancellationTokenSource _stopping = new();
    private IHubContext<MessageHub>? _hub;
    private TimeProvider? _time;
    private ILogger? _log;
    private HashSet<string>? _watched;

    public FindingsChangedPublisher(IServiceProvider services, UiEvent uiEvent, TimeSpan every)
    {
        _services = services;
        _event = uiEvent;
        _every = every;
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    public void Written(ProjectionWritten written)
    {
        ArgumentNullException.ThrowIfNull(written);
        if (!Watched().Contains(written.Projection))
            return;
        var time = _time ??= InfrastructureClock.Of(_services);
        foreach (var tenant in written.Tenants)
        {
            long now;
            TimeSpan wait;
            GlobalPosition position;
            lock (_gate)
            {
                if (!_tenants.TryGetValue(tenant, out var slot))
                    _tenants[tenant] = slot = new Slot();
                if (slot.Position < written.Position)
                    slot.Position = written.Position;
                if (slot.Pending)
                    continue;                                                      // one message at the end of the interval says it
                now = time.GetTimestamp();
                var since = slot.Sent is { } sent ? time.GetElapsedTime(sent, now) : TimeSpan.MaxValue;
                wait = since >= _every ? TimeSpan.Zero : _every - since;
                if (wait == TimeSpan.Zero)
                    slot.Sent = now;
                else
                    slot.Pending = true;
                position = slot.Position;
            }
            _ = wait == TimeSpan.Zero ? Send(tenant, position) : Later(tenant, wait, time);
        }
    }

    private async Task Later(Guid tenant, TimeSpan wait, TimeProvider time)
    {
        try
        {
            await Task.Delay(wait, time, _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;                                                                // the application stops
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        GlobalPosition position;
        lock (_gate)
        {
            var slot = _tenants[tenant];
            slot.Pending = false;
            slot.Sent = time.GetTimestamp();
            position = slot.Position;
        }
        await Send(tenant, position).ConfigureAwait(false);
    }

    private async Task Send(Guid tenant, GlobalPosition position)
    {
        try
        {
            var hub = _hub ??= _services.GetRequiredService<IHubContext<MessageHub>>();
            var now = (_services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var message = new PushedMessage(_event.Topic, Guid.CreateVersion7(now), _event.Version, Subject: null, now, Message.SystemOf(_event.Topic), Empty,
                Revision: null, Position: Text(position));
            var group = MessageHub.Group(tenant == Guid.Empty ? Option.None : (Option<Id<ITenant>>)Id<ITenant>.From(tenant), _event.Topic);
            await hub.Clients.Group(group).SendAsync(MessageHub.MessageMethod, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            SendFailed(_log ??= _services.GetService<ILogger<FindingsChangedPublisher>>() ?? (ILogger)NullLogger.Instance, e, _event.Topic);   // the next change sends again
        }
    }

    // the text of Tarol-Position (Tarol.Changes.AspNetCore's Positions.Format), as Message.Of writes it
    private static string Text(GlobalPosition position)
        => position.Transaction.ToString(CultureInfo.InvariantCulture) + "." + position.Position.ToString(CultureInfo.InvariantCulture);

    private HashSet<string> Watched()
    {
        if (_watched is { } watched)
            return watched;
        var registry = _services.GetService<FindingRegistry>();
        return _watched = registry is null ? [] : [.. registry.Rules.SelectMany(static r => r.Reads)];
    }

    [LoggerMessage(EventId = 11040, Level = LogLevel.Warning, Message = "The UI event {Topic} could not be sent; the next change sends it again")]
    private static partial void SendFailed(ILogger logger, Exception exception, string topic);

    private sealed class Slot
    {
        public long? Sent { get; set; }

        public bool Pending { get; set; }

        public GlobalPosition Position { get; set; }
    }
}
