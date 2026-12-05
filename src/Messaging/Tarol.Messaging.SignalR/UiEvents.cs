using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.SignalR;

/// <summary>
/// An application event: a record the server publishes to UI clients with <see cref="IUiEvents"/>, without an event store,
/// an outbox or a transport (docs/architecture/messaging.md §10.1).
/// </summary>
public sealed class UiEvent
{
    internal UiEvent(string topic, int version, bool keyed, Type type, Func<object, JsonElement> serialize)
    {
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

    /// <summary>The event record (<see cref="PushedMessage.Data"/>).</summary>
    public Type Type { get; }

    /// <summary>Serializes the record with the application's source-generated JSON.</summary>
    internal Func<object, JsonElement> Serialize { get; }
}

/// <summary>Registers the application events of <see cref="UiEventsExtensions.AddUiEvents"/>.</summary>
public sealed class UiEventsBuilder
{
    private readonly JsonSerializerContext _json;

    internal UiEventsBuilder(string application, JsonSerializerContext json, UiPushOptions hub)
    {
        Application = application;
        _json = json;
        Hub = hub;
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

    private UiEventsBuilder Add<T>(string name, int version, bool keyed)
        where T : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        if (name.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) || name[0] == '.' || name[^1] == '.')
            throw new ArgumentException($"The event name '{name}' is letters, digits, '-', '_' and '.' (not first or last).", nameof(name));
        var topic = Application + "." + name;
        if (topic.Length > UiKeys.MaxLength)
            throw new ArgumentException($"The topic '{topic}' is longer than {UiKeys.MaxLength} characters.", nameof(name));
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
        configure(new UiEventsBuilder(application, json, options));
        options.Validate();
        return services;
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
