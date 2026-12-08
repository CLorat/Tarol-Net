using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Queries;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.SignalR;

/// <summary>
/// An application event: a record the server publishes to UI clients with <see cref="IUiEvents"/>, without an event store,
/// an outbox or a transport (docs/architecture/messaging.md §10.1).
/// </summary>
public sealed class UiEvent
{
    internal UiEvent(string topic, int version, bool keyed, Type type, Func<object, JsonElement> serialize, string? presenceOf = null)
    {
        PresenceOf = presenceOf;
        Topic = topic;
        Version = version;
        Keyed = keyed;
        Type = type;
        Serialize = serialize;
    }

    /// <summary>The topic, <c>&lt;application&gt;.&lt;name&gt;</c>, e.g. <c>atlas.session-changed</c>.</summary>
    public string Topic { get; }

    /// <summary>The event's version (a client reads it as <see cref="PushedMessage.Version"/>).</summary>
    public int Version { get; }

    /// <summary>Whether every message is about one key (a resource id): clients subscribe per key, the server publishes with a key.</summary>
    public bool Keyed { get; }

    /// <summary>The event record (<see cref="PushedMessage.Data"/>); <see cref="UiPresence"/> for a presence topic.</summary>
    public Type Type { get; }

    /// <summary>For a presence topic (<see cref="UiEventsBuilder.Presence"/>): the keyed topic whose subscribers it lists, e.g.
    /// <c>atlas.session-changed</c>; <see langword="null"/> for every other event.</summary>
    public string? PresenceOf { get; }

    /// <summary>Serializes the record with the application's source-generated JSON.</summary>
    internal Func<object, JsonElement> Serialize { get; }
}

/// <summary>Registers the application events of <see cref="UiEventsExtensions.AddUiEvents"/>.</summary>
public sealed class UiEventsBuilder
{
    private readonly JsonSerializerContext _json;
    private readonly IServiceCollection _services;

    internal UiEventsBuilder(string application, JsonSerializerContext json, UiPushOptions hub, IServiceCollection services)
    {
        Application = application;
        _json = json;
        Hub = hub;
        _services = services;
    }

    /// <summary>The application: the prefix of every topic and the <see cref="PushedMessage.Sender"/> of every message.</summary>
    public string Application { get; }

    /// <summary>The hub's path, claims and rules, shared with <c>PushToUi</c> (one hub per application).</summary>
    public UiPushOptions Hub { get; }

    /// <summary>Who may subscribe (<see cref="UiPushOptions.Rules"/>); keyed topics also ask the <see cref="ITopicKeyAuthorizer"/>.</summary>
    public TopicRules Rules => Hub.Rules;

    /// <summary>Registers <typeparamref name="T"/> as the event of topic <c>&lt;application&gt;.<paramref name="name"/></c>: every
    /// subscriber of the topic receives it.</summary>
    /// <typeparam name="T">The event record; the JSON context of <see cref="UiEventsExtensions.AddUiEvents"/> must have it.</typeparam>
    /// <param name="name">The name, e.g. <c>landscape-reloaded</c>: letters, digits, <c>-</c>, <c>_</c> and <c>.</c>.</param>
    /// <param name="version">The event's version (default 1).</param>
    /// <returns>This.</returns>
    /// <exception cref="ArgumentException">The name is not valid, or the version is below 1.</exception>
    /// <exception cref="InvalidOperationException">The JSON context lacks <typeparamref name="T"/>, or the topic or the record is registered already.</exception>
    public UiEventsBuilder Event<T>(string name, int version = 1)
        where T : notnull => Add<T>(name, version, keyed: false);

    /// <summary>Registers <typeparamref name="T"/> as the event of the keyed topic <c>&lt;application&gt;.<paramref name="name"/></c>:
    /// clients subscribe per key (a resource id such as an edit session), the server publishes with a key, and the
    /// <see cref="ITopicKeyAuthorizer"/> decides who may receive which key.</summary>
    /// <typeparam name="T">The event record; the JSON context of <see cref="UiEventsExtensions.AddUiEvents"/> must have it.</typeparam>
    /// <param name="name">The name, e.g. <c>session-changed</c>: letters, digits, <c>-</c>, <c>_</c> and <c>.</c>.</param>
    /// <param name="version">The event's version (default 1).</param>
    /// <returns>This.</returns>
    /// <exception cref="ArgumentException">The name is not valid, or the version is below 1.</exception>
    /// <exception cref="InvalidOperationException">The JSON context lacks <typeparamref name="T"/>, or the topic or the record is registered already.</exception>
    public UiEventsBuilder Keyed<T>(string name, int version = 1)
        where T : notnull => Add<T>(name, version, keyed: true);

    /// <summary>
    /// Registers the presence topic <c>&lt;application&gt;.<paramref name="name"/></c> of the keyed topic
    /// <c>&lt;application&gt;.<paramref name="of"/></c>: who is subscribed to which key. The hub publishes it, not the application:
    /// a <see cref="UiPresence"/> with every user subscribed to the key (once, however many connections it has) when a user's
    /// first connection subscribes and when its last one unsubscribes or disconnects, and the current one to a client right after
    /// it subscribes. The presence topic is keyed with the same keys and authorized as any keyed topic (the rules and the
    /// <see cref="ITopicKeyAuthorizer"/>), so a user sees who is there only where it may see the topic.
    /// </summary>
    /// <param name="name">The presence topic's name, e.g. <c>session-presence</c>.</param>
    /// <param name="of">The name of a keyed topic registered before, e.g. <c>session-changed</c>.</param>
    /// <returns>This.</returns>
    /// <exception cref="ArgumentException">The name is not valid.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="of"/> is not a keyed topic registered before, it has a presence
    /// topic already, or the topic is registered already.</exception>
    public UiEventsBuilder Presence(string name, string of)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(of);
        var topic = TopicOf(name);
        var tracked = Application + "." + of;
        if (Hub.EventOf(tracked) is not { Keyed: true, PresenceOf: null })
            throw new InvalidOperationException($"Presence(\"{name}\", of: \"{of}\"): register '{tracked}' with Keyed<T>(\"{of}\") first; presence lists the subscribers of a keyed topic.");
        if (Hub.PresenceFor(tracked) is { } known)
            throw new InvalidOperationException($"'{tracked}' has the presence topic '{known.Topic}' already.");
        Hub.Add(new UiEvent(topic, 1, keyed: true, typeof(UiPresence),
            static data => JsonSerializer.SerializeToElement((UiPresence)data, UiPresenceJson.Default.UiPresence), tracked));
        return this;
    }

    /// <summary>
    /// Registers the topic <c>&lt;application&gt;.<paramref name="name"/></c> (<see cref="Tarol.Messaging.SignalR.FindingsChanged"/>):
    /// the server publishes one to a tenant's subscribers when a projection that a registered finding reads
    /// (<see cref="FindingRule.Reads"/>, <c>AddFindings</c>) has written rows of the tenant in this process, at most once per
    /// <paramref name="every"/> per tenant (the first at once, the rest of a burst as one at the end of the interval). Its
    /// <see cref="PushedMessage.Position"/> is the last batch's position: a client re-reads <c>GET /findings</c> with
    /// <c>Tarol-Read-After</c>. No row data is sent, and the caller's access is checked by the re-read, not by the message.
    /// </summary>
    /// <remarks>
    /// A finding that changes with the clock alone (a range on <c>today</c> or <c>now</c>: a sensor silent for an hour) changes
    /// without a write, so no message tells it: keep re-reading on a timer too. Only the process that runs the projections
    /// publishes (no backplane): host the hub there, or keep the timer for clients of other nodes. Who may subscribe is the
    /// rules' decision (<see cref="Rules"/>), as for any topic.
    /// </remarks>
    /// <param name="name">The name (default <c>findings-changed</c>).</param>
    /// <param name="every">The shortest time between two messages to one tenant (default one second; the infrastructure's
    /// clock, <see cref="Tarol.Persistence.InfrastructureClock"/>).</param>
    /// <returns>This.</returns>
    /// <exception cref="ArgumentException">The name is not valid.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="every"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">The topic, or <see cref="Tarol.Messaging.SignalR.FindingsChanged"/>, is registered already.</exception>
    /// <example>
    /// <code>
    /// builder.Services.AddUiEvents("artflow", AppJson.Default, e =&gt;
    /// {
    ///     e.FindingsChanged();                                           // artflow.findings-changed
    ///     e.Rules.Subscribe("artflow.findings-changed");
    /// });
    /// </code>
    /// </example>
    public UiEventsBuilder FindingsChanged(string name = "findings-changed", TimeSpan? every = null)
    {
        var interval = every ?? TimeSpan.FromSeconds(1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero, nameof(every));
        var topic = TopicOf(name);
        var uiEvent = new UiEvent(topic, 1, keyed: false, typeof(FindingsChanged),
            static data => JsonSerializer.SerializeToElement((FindingsChanged)data, FindingsChangedJson.Default.FindingsChanged));
        Hub.Add(uiEvent);
        _services.AddSingleton(provider => new FindingsChangedPublisher(provider, uiEvent, interval));
        _services.AddSingleton<IProjectionObserver>(static provider => provider.GetRequiredService<FindingsChangedPublisher>());
        _services.ConfigureHttpJsonOptions(static o => o.SerializerOptions.TypeInfoResolverChain.Add(FindingsChangedJson.Default));   // x-tarol-topics' schema
        return this;
    }

    private string TopicOf(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) || name[0] == '.' || name[^1] == '.')
            throw new ArgumentException($"The event name '{name}' is letters, digits, '-', '_' and '.' (not first or last).", nameof(name));
        var topic = Application + "." + name;
        if (topic.Length > UiKeys.MaxLength)
            throw new ArgumentException($"The topic '{topic}' is longer than {UiKeys.MaxLength} characters.", nameof(name));
        return topic;
    }

    private UiEventsBuilder Add<T>(string name, int version, bool keyed)
        where T : notnull
    {
        var topic = TopicOf(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        if (_json.GetTypeInfo(typeof(T)) is not JsonTypeInfo<T> info)
            throw new InvalidOperationException($"The JSON context {_json.GetType().Name} has no metadata for {typeof(T).Name}: add [JsonSerializable(typeof({typeof(T).Name}))].");
        Hub.Add(new UiEvent(topic, version, keyed, typeof(T), data => JsonSerializer.SerializeToElement((T)data, info)));
        return this;
    }
}

/// <summary>
/// Publishes application events to UI clients (<see cref="UiEventsExtensions.AddUiEvents"/>): in-process, straight to the
/// hub's groups. A client that is not connected misses the message: it re-reads over HTTP after a reconnect.
/// </summary>
public interface IUiEvents
{
    /// <summary>
    /// Sends <paramref name="data"/> to the subscribers of its topic (and of <paramref name="key"/> for a keyed topic) in
    /// <paramref name="tenant"/>. Returns when SignalR has the message; the <see cref="PushedMessage"/> has a new UUIDv7 id, the
    /// event's version, the application as its sender, and the key.
    /// </summary>
    /// <typeparam name="T">A record registered with <see cref="UiEventsBuilder.Event{T}"/> or <see cref="UiEventsBuilder.Keyed{T}"/>.</typeparam>
    /// <param name="data">The event.</param>
    /// <param name="key">The key: required for a keyed topic, refused for any other.</param>
    /// <param name="tenant">The tenant whose subscribers receive it; none (the default) for a single-tenant application, whose
    /// callers have no tenant claim.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> is not registered.</exception>
    /// <exception cref="ArgumentException">A keyed topic without a key, a key for a topic that is not keyed, or a key that is not valid.</exception>
    Task Publish<T>(T data, string? key = null, Option<Id<ITenant>> tenant = default, CancellationToken cancellationToken = default)
        where T : notnull;
}

/// <summary>
/// Decides whether a caller may subscribe to one key of a keyed topic (after the topic itself was allowed by the
/// <see cref="ITopicAuthorizer"/>): "may this user see edit session X?". Register it in DI; a scoped one gets the hub call's
/// scope. Every registered one must allow; with none, every keyed subscribe is refused (fail closed) and <c>MapMessageHub</c>
/// throws.
/// </summary>
public interface ITopicKeyAuthorizer
{
    /// <summary>Whether <paramref name="principal"/> may <paramref name="operation"/> <paramref name="key"/> of <paramref name="topic"/>.</summary>
    /// <param name="principal">The authenticated caller.</param>
    /// <param name="operation">Subscribe (the only operation clients have on application events).</param>
    /// <param name="topic">The keyed topic.</param>
    /// <param name="key">The key, e.g. a session id; valid, but not checked to exist.</param>
    /// <param name="cancellationToken">The connection's token.</param>
    /// <returns><see langword="true"/> to allow.</returns>
    ValueTask<bool> Authorize(ClaimsPrincipal principal, TopicOperation operation, string topic, string key, CancellationToken cancellationToken);
}

/// <summary>Application events to UI clients without an event store (docs/architecture/messaging.md §10.1).</summary>
public static class UiEventsExtensions
{
    /// <summary>
    /// Adds the message hub and <see cref="IUiEvents"/> for the events <paramref name="configure"/> registers, on a plain service
    /// collection: no <c>AddTarol</c>, store, outbox or transport. With <c>AddMessaging(…, m => m.PushToUi(…))</c> in the same
    /// application both share one hub, one <see cref="UiPushOptions"/> (rules, claims, path) and one <c>x-tarol-topics</c>. Map the
    /// hub with <see cref="UiPushExtensions.MapMessageHub"/>; authentication and authorization are the application's (any scheme,
    /// e.g. JwtBearer).
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="application">The application, e.g. <c>atlas</c>: the topics' prefix and the messages' sender.</param>
    /// <param name="json">The application's source-generated JSON context; it must have every event record.</param>
    /// <param name="configure">The events, rules and hub options.</param>
    /// <returns>The services.</returns>
    /// <exception cref="ArgumentException">The application is not letters, digits, <c>-</c> and <c>_</c>.</exception>
    /// <example>
    /// <code>
    /// services.AddUiEvents("atlas", AtlasJson.Default, e =>
    /// {
    ///     e.Keyed&lt;SessionChanged&gt;("session-changed");
    ///     e.Rules.Subscribe("atlas.*", "viewer", "editor");
    /// });
    /// services.AddScoped&lt;ITopicKeyAuthorizer, SessionAccess&gt;();
    /// </code>
    /// </example>
    public static IServiceCollection AddUiEvents(this IServiceCollection services, string application, JsonSerializerContext json, Action<UiEventsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(application);
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(configure);
        if (application.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException($"The application '{application}' is letters, digits, '-' and '_' (the topics' prefix before the first '.').", nameof(application));
        var options = UiPushOptions.Of(services);
        var presence = options.Events.Any(static e => e.PresenceOf is not null);
        configure(new UiEventsBuilder(application, json, options, services));
        options.Validate();
        if (!presence && options.Events.Any(static e => e.PresenceOf is not null))       // x-tarol-topics' schema of UiPresence (the HTTP JSON is the OpenAPI document's)
            services.ConfigureHttpJsonOptions(static o => o.SerializerOptions.TypeInfoResolverChain.Add(UiPresenceJson.Default));
        return services;
    }
}

/// <summary>Who is subscribed to one key of a keyed topic: the data of a presence topic's message
/// (<see cref="UiEventsBuilder.Presence"/>), whose <see cref="PushedMessage.Key"/> is the key.</summary>
/// <param name="Users">Every user subscribed to the key, once each, sorted by <see cref="UiPresenceUser.Id"/> (ordinal).</param>
/// <remarks>Each message is the whole list, not a change: a client shows the last one. Its <see cref="PushedMessage.Revision"/>
/// grows with every change; the hub sends them in that order.</remarks>
public sealed record UiPresence(IReadOnlyList<UiPresenceUser> Users);

/// <summary>A user in a <see cref="UiPresence"/>.</summary>
/// <param name="Id">The user's id: the claim <see cref="UiPushOptions.SubjectClaim"/> (default <c>sub</c>), else the SignalR
/// user identifier (the <c>NameIdentifier</c> claim). A connection whose user has neither is not listed.</param>
/// <param name="Name">The user's name (<c>Identity.Name</c>, the authentication scheme's name claim) when the user joined;
/// <see langword="null"/> without one.</param>
public sealed record UiPresenceUser(string Id, string? Name);

/// <summary>The source-generated JSON of <see cref="UiPresence"/> alone, for the HTTP JSON options (the OpenAPI schema); the hub
/// and clients use <see cref="SignalRJson"/>.</summary>
[JsonSerializable(typeof(UiPresence))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
internal sealed partial class UiPresenceJson : JsonSerializerContext;

/// <summary>Where a user is present: one key of a presence topic in a tenant.</summary>
internal readonly record struct PresencePlace(Option<Id<ITenant>> Tenant, string Topic, string Key);

/// <summary>
/// Who is subscribed to which key of a topic with presence, per node (no backplane). One gate orders every change and its
/// message, so the hub sends the lists of a key in the order of their revisions, and a client's first list never overtakes a
/// later change.
/// </summary>
internal sealed class UiPresenceTracker : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<PresencePlace, SortedDictionary<string, Member>> _places = [];
    private readonly Dictionary<string, Dictionary<PresencePlace, string>> _connections = new(StringComparer.Ordinal);
    private long _revision;

    public void Dispose() => _gate.Dispose();

    /// <summary>Sends the list of a place with its revision.</summary>
    internal delegate Task Send(PresencePlace place, UiPresence presence, long revision);

    internal async Task Join(string connection, PresencePlace place, string user, string? name, Send send)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_connections.TryGetValue(connection, out var mine))
                _connections[connection] = mine = [];
            if (!mine.TryAdd(place, user))
                return;                                                                      // the same connection subscribed again
            if (!_places.TryGetValue(place, out var members))
                _places[place] = members = new(StringComparer.Ordinal);
            if (members.TryGetValue(user, out var member))
            {
                member.Connections++;                                                        // another tab of the same user
                return;
            }
            members[user] = new Member(name);
            await send(place, Of(members), ++_revision).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal Task Leave(string connection, PresencePlace place, Send send) => Leave(connection, mine => mine.ContainsKey(place) ? [place] : [], send);

    internal Task LeaveAll(string connection, Send send) => Leave(connection, static mine => [.. mine.Keys], send);

    internal async Task Current(PresencePlace place, Send send)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await send(place, _places.TryGetValue(place, out var members) ? Of(members) : new UiPresence([]), _revision).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task Leave(string connection, Func<Dictionary<PresencePlace, string>, PresencePlace[]> which, Send send)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_connections.TryGetValue(connection, out var mine))
                return;
            foreach (var place in which(mine))
            {
                mine.Remove(place, out var user);
                var members = _places[place];
                var member = members[user!];
                if (--member.Connections > 0)
                    continue;
                members.Remove(user!);
                if (members.Count == 0)
                    _places.Remove(place);
                await send(place, Of(members), ++_revision).ConfigureAwait(false);
            }
            if (mine.Count == 0)
                _connections.Remove(connection);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static UiPresence Of(SortedDictionary<string, Member> members) => new([.. members.Select(static m => new UiPresenceUser(m.Key, m.Value.Name))]);

    private sealed class Member(string? name)
    {
        public string? Name { get; } = name;

        public int Connections { get; set; } = 1;
    }
}

/// <summary>The keys of keyed topics: 1 to 200 characters, no control characters.</summary>
internal static class UiKeys
{
    public const int MaxLength = 200;

    public static bool Valid(string? key) => key is { Length: > 0 and <= MaxLength } && !key.Any(char.IsControl);
}

/// <summary>The <see cref="IUiEvents"/> of the hub's groups.</summary>
internal sealed class UiEventPublisher(IHubContext<MessageHub> hub, UiPushOptions options, TimeProvider time) : IUiEvents
{
    public Task Publish<T>(T data, string? key = null, Option<Id<ITenant>> tenant = default, CancellationToken cancellationToken = default)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data is UiPresence)
            throw new InvalidOperationException("The hub publishes presence (UiEventsBuilder.Presence) itself; an application does not.");
        var uiEvent = options.EventOf(typeof(T))
            ?? throw new InvalidOperationException($"{typeof(T).Name} is no application event: register it with AddUiEvents(…, e => e.Event<{typeof(T).Name}>(…)).");
        string group;
        if (uiEvent.Keyed)
        {
            if (!UiKeys.Valid(key))
                throw new ArgumentException($"{uiEvent.Topic} is keyed: publish with a key of 1 to {UiKeys.MaxLength} characters without control characters.", nameof(key));
            group = MessageHub.Group(tenant, uiEvent.Topic, key!);
        }
        else
        {
            if (key is not null)
                throw new ArgumentException($"{uiEvent.Topic} is not keyed: publish without a key, or register it with Keyed<{typeof(T).Name}>(…).", nameof(key));
            group = MessageHub.Group(tenant, uiEvent.Topic);
        }
        var now = time.GetUtcNow();
        var message = new PushedMessage(uiEvent.Topic, Guid.CreateVersion7(now), uiEvent.Version, Subject: null, now, Message.SystemOf(uiEvent.Topic),
            uiEvent.Serialize(data), Revision: null, Position: null, Key: key);
        return hub.Clients.Group(group).SendAsync(MessageHub.MessageMethod, message, cancellationToken);
    }
}
