using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.SignalR;

/// <summary>
/// What the UI push forwards and how the hub reads the caller. One instance per application: <c>PushToUi</c> and
/// <see cref="UiEventsExtensions.AddUiEvents"/> configure the same one, so an application with both has one hub, one set of
/// rules and one <c>x-tarol-topics</c>.
/// </summary>
public sealed class UiPushOptions
{
    private readonly List<string> _topics = [];
    private readonly List<UiEvent> _events = [];
    private readonly Dictionary<string, UiEvent> _eventsByTopic = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, UiEvent> _eventsByType = [];
    private readonly Dictionary<string, UiEvent> _presenceByTracked = new(StringComparer.Ordinal);

    /// <summary>The contracts forwarded to UI clients (from this or a trusted system).</summary>
    public IReadOnlyList<string> Topics => _topics;

    /// <summary>The name of the forwarding consumer: its subscription is <c>&lt;application&gt;.&lt;name&gt;</c> (default <c>UiPush</c>).
    /// Every node of a scaled-out web tier needs every message: give each node its own name (e.g. with the machine name).</summary>
    public string Name { get; set; } = "UiPush";

    /// <summary>The hub's path (default <c>/tarol/messages</c>).</summary>
    public string HubPath { get; set; } = "/tarol/messages";

    /// <summary>
    /// Closes a hub connection when its authentication expires (default <see langword="true"/>; BC-15): a client whose token
    /// ran out, or a user who was revoked, stops receiving pushes at the token's expiry instead of at its next reconnect. The
    /// client reconnects with a fresh token. Applies to bearer schemes, whose ticket carries the token's expiry.
    /// </summary>
    public bool CloseOnAuthenticationExpiration { get; set; } = true;

    /// <summary>
    /// The claim of the caller's tenant (default <c>tenant</c>, as the HTTP entries). A caller without it is refused
    /// (<see cref="RequireTenant"/>). <see langword="null"/> ignores tenants altogether (a single-tenant application whose identity
    /// provider may send a <c>tenant</c> claim of its own meaning).
    /// </summary>
    public string? TenantClaim { get; set; } = "tenant";

    /// <summary>
    /// Whether a caller must have the <see cref="TenantClaim"/> (default <see langword="true"/>); without it, or with the empty id in it, every subscribe and
    /// publish is refused with <c>Auth.Tenant</c>. <see langword="false"/>: a caller without the claim is in no tenant (groups
    /// <c>-/&lt;topic&gt;</c>), for an application without tenants or with callers that have none on purpose. The HTTP entries have
    /// the same setting (<c>ChangeEndpointOptions.RequireTenant</c>).
    /// </summary>
    public bool RequireTenant { get; set; } = true;

    /// <summary>Maps the tenant claim's value to the tenant (e.g. an identity provider's organisation id); absent: it must parse as an <c>Id&lt;ITenant&gt;</c>.</summary>
    public Func<string, Option<Id<ITenant>>>? Tenant { get; set; }

    /// <summary>The claim stamped as the sender of a client's publish (default <c>sub</c>).</summary>
    public string SubjectClaim { get; set; } = "sub";

    /// <summary>Who may subscribe and publish (default: nobody; <see cref="Rules"/> or your own <see cref="ITopicAuthorizer"/> registered in DI).</summary>
    public TopicRules Rules { get; } = new();

    /// <summary>The application events the server publishes with <see cref="IUiEvents"/> (<see cref="UiEventsExtensions.AddUiEvents"/>).</summary>
    public IReadOnlyList<UiEvent> Events => _events;

    /// <summary>Where <see cref="UiPushTopics"/> reads the application's publications (PushToUi adds the outbox's).</summary>
    internal List<Func<IEnumerable<PublicationInfo>>> Publications { get; } = [];

    /// <summary>Whether PushToUi registered the forwarder of <see cref="Topics"/>.</summary>
    internal bool Forwarding { get; set; }

    internal UiEvent? EventOf(string topic) => _eventsByTopic.GetValueOrDefault(topic);

    internal UiEvent? EventOf(Type type) => _eventsByType.GetValueOrDefault(type);

    /// <summary>The presence topic of the keyed topic <paramref name="tracked"/>, if it has one.</summary>
    internal UiEvent? PresenceFor(string tracked) => _presenceByTracked.GetValueOrDefault(tracked);

    internal void Add(UiEvent uiEvent)
    {
        if (_eventsByTopic.ContainsKey(uiEvent.Topic))
            throw new InvalidOperationException($"The application event topic '{uiEvent.Topic}' is registered twice.");
        if (uiEvent.PresenceOf is { } tracked)
        {
            _events.Add(uiEvent);                                                        // UiPresence: the hub's record, not published with IUiEvents
            _eventsByTopic.Add(uiEvent.Topic, uiEvent);
            _presenceByTracked.Add(tracked, uiEvent);
            return;
        }
        if (_eventsByType.TryGetValue(uiEvent.Type, out var known))
            throw new InvalidOperationException($"'{uiEvent.Type.FullName}' is the event of '{known.Topic}' already; one record per topic, so IUiEvents.Publish knows the topic.");
        _events.Add(uiEvent);
        _eventsByTopic.Add(uiEvent.Topic, uiEvent);
        _eventsByType.Add(uiEvent.Type, uiEvent);
    }

    /// <summary>Forwards <paramref name="topics"/> to UI clients.</summary>
    /// <param name="topics">Contracts, e.g. <c>artflow.auction-settled</c>; no patterns: only a listed contract reaches the hub.</param>
    /// <returns>This.</returns>
    /// <exception cref="ArgumentException">A topic is not <c>&lt;system&gt;.&lt;name&gt;</c>, or it is a pattern (<c>artflow.*</c>).</exception>
    public UiPushOptions Forward(params string[] topics)
    {
        ArgumentNullException.ThrowIfNull(topics);
        foreach (var topic in topics)
        {
            if (Message.SystemOf(topic).Length == 0)
                throw new ArgumentException($"The topic '{topic}' is not <system>.<name>.", nameof(topics));
            if (topic.AsSpan().ContainsAny('*', '#', '>'))
                throw new ArgumentException($"'{topic}' is a pattern: list every contract to forward (only UiPushOptions.Rules take patterns).", nameof(topics));
            if (!_topics.Contains(topic, StringComparer.Ordinal))
                _topics.Add(topic);
        }
        return this;
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidOperationException($"UiPushOptions.Name '{Name}' is letters, digits, '-' and '_'.");
        if (!HubPath.StartsWith('/'))
            throw new InvalidOperationException("UiPushOptions.HubPath starts with '/'.");
        if (TenantClaim is not null && string.IsNullOrWhiteSpace(TenantClaim))
            throw new InvalidOperationException("UiPushOptions.TenantClaim is a claim type, or null for no tenants.");
        ArgumentException.ThrowIfNullOrWhiteSpace(SubjectClaim);
        foreach (var topic in _topics)
            if (_eventsByTopic.ContainsKey(topic))
                throw new InvalidOperationException($"'{topic}' is forwarded and an application event; a topic has one publisher.");
    }

    /// <summary>What can only be checked once everything is registered (MapMessageHub).</summary>
    internal void ValidateComplete(IServiceProvider services)
    {
        Validate();
        if (_topics.Count > 0 && !Forwarding)
            throw new InvalidOperationException($"UiPushOptions.Forward({string.Join(", ", _topics)}) needs a transport: AddMessaging(…, m => m.PushToUi(…)). Application events need no Forward.");
        if (_events.Any(static e => e.Keyed)
            && services.GetService<Microsoft.Extensions.DependencyInjection.IServiceProviderIsService>() is { } known && !known.IsService(typeof(ITopicKeyAuthorizer)))
        {
            throw new InvalidOperationException(
                $"The keyed topics {string.Join(", ", _events.Where(static e => e.Keyed).Select(static e => e.Topic))} need an ITopicKeyAuthorizer in DI "
                + "(e.g. services.AddScoped<ITopicKeyAuthorizer, SessionAccess>()): it decides who may receive which key. Without one every keyed subscribe is refused.");
        }
    }

    /// <summary>The options of <paramref name="services"/>, created with the hub's services on the first call (TN: one hub per application).</summary>
    internal static UiPushOptions Of(IServiceCollection services)
    {
        foreach (var descriptor in services)
            if (descriptor.ServiceType == typeof(UiPushOptions) && !descriptor.IsKeyedService && descriptor.ImplementationInstance is UiPushOptions known)
                return known;
        var options = new UiPushOptions();
        services.AddSingleton(options);
        services.TryAddSingleton<ITopicAuthorizer>(options.Rules);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<HubConnections>();
        services.TryAddSingleton<IUiEvents, UiEventPublisher>();
        // BC-25: the publications are read when resolved (WithOutboxRows may follow PushToUi)
        services.TryAddSingleton(static provider =>
        {
            var options = provider.GetRequiredService<UiPushOptions>();
            return new UiPushTopics(options, options.Publications.SelectMany(static source => source()),
                ReferenceEquals(provider.GetService<ITopicAuthorizer>(), options.Rules));
        });
        services.TryAddSingleton<Tarol.Changes.IContractTopics>(static provider => provider.GetRequiredService<UiPushTopics>());   // TN-24
        services.AddSignalR().AddJsonProtocol(static o => o.PayloadSerializerOptions.TypeInfoResolverChain.Insert(0, SignalRJson.Default));
        return options;
    }
}

/// <summary>
/// The consumer subscription of the UI push: every message of <see cref="UiPushOptions.Topics"/> goes to the SignalR group
/// <c>&lt;tenant&gt;/&lt;topic&gt;</c> of its envelope's tenant. Only messages that arrived on the topic of their type
/// (<see cref="Incoming.Topic"/>), of this application or of a trusted source, for a tenant that source may name (M-13), are
/// forwarded; the rest is dropped and logged. A UI client that is not connected misses the message: the push is a
/// notification, the store is the truth.
/// </summary>
public sealed partial class UiPushForwarder : BackgroundService
{
    private readonly IMessageTransport _transport;
    private readonly IHubContext<MessageHub> _hub;
    private readonly MessagingOptions _messaging;
    private readonly UiPushOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _log;

    /// <summary>Creates the forwarder.</summary>
    /// <param name="transport">The transport.</param>
    /// <param name="hub">The hub's context.</param>
    /// <param name="messaging">The application name and the trusted sources.</param>
    /// <param name="options">The forwarded topics.</param>
    /// <param name="time">The clock of the restart delay.</param>
    /// <param name="logger">Logs dropped messages and failures; <see langword="null"/> = none.</param>
    public UiPushForwarder(IMessageTransport transport, IHubContext<MessageHub> hub, MessagingOptions messaging, UiPushOptions options, TimeProvider time,
        ILogger<UiPushForwarder>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(messaging);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _transport = transport;
        _hub = hub;
        _messaging = messaging;
        _options = options;
        _time = time;
        _log = (ILogger?)logger ?? NullLogger.Instance;
        Subscription = new Subscription(messaging.Application + "." + options.Name, options.Topics) { Concurrency = 4, Lease = TimeSpan.FromSeconds(30) };
    }

    /// <summary>The forwarder's subscription.</summary>
    public Subscription Subscription { get; }

    /// <summary>Forwards one delivery; never throws but for cancellation (a failed send is retried twice, then dropped).</summary>
    /// <param name="incoming">The delivery.</param>
    /// <param name="cancellationToken">Stops the call.</param>
    /// <returns>Ack, or a retry after a failed send.</returns>
    public async ValueTask<Handled> Forward(Incoming incoming, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.Message is not { } message)
            return Drop(incoming.Topic, null, "no CloudEvents headers");
        // the type is the publisher's word, the topic is where the broker let it publish: they are the same, or somebody writes in
        // another system's name. Only forwarded contracts reach the hub, also when the transport knows no topic but the type
        if (!string.Equals(incoming.Topic, message.Type, StringComparison.Ordinal))
            return Drop(message.Type, message.Id, $"it arrived on {incoming.Topic}, not on the topic of its type");
        if (!_options.Topics.Contains(message.Type, StringComparer.Ordinal))
            return Drop(message.Type, message.Id, "the topic is not forwarded (UiPushOptions.Forward)");
        var source = Message.SystemOf(message.Type);
        if (source != message.Source || (incoming.AuthenticatedAs is { } who && who != source))
            return Drop(message.Type, message.Id, "the source does not match the contract's prefix");
        if (source != _messaging.Application && !(_messaging.Sources.TryGetValue(source, out var trust) && trust.Allows(message.Tenant)))
            return Drop(message.Type, message.Id, $"source {source} is not trusted for its tenant");
        JsonElement data;
        try
        {
            using var document = JsonDocument.Parse(message.Data);
            data = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Drop(message.Type, message.Id, "the data is not JSON");
        }
        try
        {
            await _hub.Clients.Group(MessageHub.Group(message.Tenant, message.Type))
                .SendAsync(MessageHub.MessageMethod, new PushedMessage(message.Type, message.Id, message.Version, message.Subject, message.Time, source, data,
                    message.StreamVersion, message.Position), cancellationToken)
                .ConfigureAwait(false);
            return new Handled(Ack.Ack);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (incoming.Attempt >= 3)
                return Drop(message.Type, message.Id, "sending failed: " + e.Message);
            SendFailed(_log, message.Type, message.Id, e);
            return new Handled(Ack.Retry, TimeSpan.FromSeconds(incoming.Attempt));
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _transport.Prepare([], [Subscription], stoppingToken).ConfigureAwait(false);
                await _transport.Consume(Subscription, Forward, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                TransportFailed(_log, e);
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private Handled Drop(string topic, Guid? id, string reason)
    {
        Dropped(_log, topic, id, reason);
        return new Handled(Ack.Ack);
    }

    [LoggerMessage(EventId = 11402, Level = LogLevel.Warning, Message = "The UI push dropped {Topic} {MessageId}: {Reason}")]
    private static partial void Dropped(ILogger logger, string topic, Guid? messageId, string reason);

    [LoggerMessage(EventId = 11403, Level = LogLevel.Warning, Message = "The UI push could not send {Topic} {MessageId}; it is tried again")]
    private static partial void SendFailed(ILogger logger, string topic, Guid messageId, Exception exception);

    [LoggerMessage(EventId = 11404, Level = LogLevel.Error, Message = "The UI push's transport failed; it consumes again after a delay")]
    private static partial void TransportFailed(ILogger logger, Exception exception);
}

/// <summary>The UI push on the <see cref="MessagingBuilder"/> and the hub on the endpoints.</summary>
public static class UiPushExtensions
{
    /// <summary>
    /// Pushes messages to UI clients over SignalR: SignalR with the source-generated hub JSON (<see cref="SignalRJson"/>), the
    /// <see cref="UiPushForwarder"/> for <see cref="UiPushOptions.Topics"/>, and the <see cref="ITopicAuthorizer"/> of
    /// <see cref="UiPushOptions.Rules"/> unless one is registered, and <see cref="UiPushTopics"/> (the topics for the OpenAPI
    /// document's <c>x-tarol-topics</c>, BC-25). Map the hub with <see cref="MapMessageHub"/>. The hub's options are shared with
    /// <see cref="UiEventsExtensions.AddUiEvents"/>: call both in any order, the rules and claims of both apply to one hub.
    /// </summary>
    /// <param name="messaging">The messaging builder (its transport and trust are used).</param>
    /// <param name="configure">Topics, rules, claims, the hub's path.</param>
    /// <returns>The builder.</returns>
    public static MessagingBuilder PushToUi(this MessagingBuilder messaging, Action<UiPushOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(messaging);
        ArgumentNullException.ThrowIfNull(configure);
        var services = messaging.Tarol.Services;
        var options = UiPushOptions.Of(services);
        if (options.Forwarding)
            throw new InvalidOperationException("PushToUi was called twice; configure everything in one call.");
        configure(options);
        options.Validate();
        var tarol = messaging.Tarol;                       // BC-25: the publications are read when resolved (WithOutboxRows may follow)
        options.Publications.Add(() => tarol.OutboxRows.OfType<PublicationSet>().SelectMany(static set => set.Publications));
        options.Forwarding = true;
        if (options.Topics.Count > 0)
            services.AddHostedService(static provider => new UiPushForwarder(provider.GetRequiredService<IMessageTransport>(), provider.GetRequiredService<IHubContext<MessageHub>>(),
                provider.GetRequiredService<MessagingOptions>(), provider.GetRequiredService<UiPushOptions>(), provider.GetRequiredService<TimeProvider>(),
                provider.GetService<ILogger<UiPushForwarder>>()));
        return messaging;
    }

    /// <summary>Maps the <see cref="MessageHub"/> at <see cref="UiPushOptions.HubPath"/> (after <see cref="PushToUi"/> or
    /// <see cref="UiEventsExtensions.AddUiEvents"/>).</summary>
    /// <param name="endpoints">The endpoints.</param>
    /// <returns>The hub's endpoint, for more conventions.</returns>
    /// <exception cref="InvalidOperationException">Neither was called; topics are forwarded without <see cref="PushToUi"/>; keyed
    /// topics have no <see cref="ITopicKeyAuthorizer"/>.</exception>
    public static HubEndpointConventionBuilder MapMessageHub(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = endpoints.ServiceProvider.GetService<UiPushOptions>()
            ?? throw new InvalidOperationException("Call services.AddUiEvents(…) or AddMessaging(…, m => m.PushToUi(…)) before MapMessageHub().");
        options.ValidateComplete(endpoints.ServiceProvider);
        return endpoints.MapHub<MessageHub>(options.HubPath, dispatcher => dispatcher.CloseOnAuthenticationExpiration = options.CloseOnAuthenticationExpiration);
    }
}
