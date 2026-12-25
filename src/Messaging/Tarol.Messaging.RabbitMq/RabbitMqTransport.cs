using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Tarol.Messaging.RabbitMq;

/// <summary>How the RabbitMQ transport connects and names its exchanges and queues.</summary>
public sealed record RabbitMqTransportOptions
{
    /// <summary>The broker, e.g. <c>amqp://billing:secret@localhost:5672/</c> (the user is this system's); required.</summary>
    public required Uri Uri { get; init; }

    /// <summary>
    /// A namespace in front of every exchange and queue (e.g. <c>staging</c> → exchange <c>staging.artflow</c>), for
    /// environments that share a virtual host; <see langword="null"/> (default) = none. Permissions then name the prefixed names.
    /// </summary>
    public string? Prefix { get; init; }

    /// <summary>
    /// Stamp <c>user_id</c> = the connection's user on every publish (default <see langword="true"/>): the broker refuses a
    /// different one, so a consumer sees the publishing user as <see cref="Incoming.AuthenticatedAs"/>. Name each system's
    /// user like its contract prefix. The broker checks a <c>user_id</c> only when there is one, so a message without it arrives as
    /// <c>user:(none)</c>, which is never a source, and is refused. <see langword="false"/> = this application neither stamps nor
    /// requires it: only where every user of the broker is trusted.
    /// </summary>
    public bool StampUserId { get; init; } = true;

    /// <summary>The connection's name shown by the broker (default <c>tarol</c>).</summary>
    public string ClientName { get; init; } = "tarol";

    internal string User => Uri.UserInfo.Split(':', 2)[0] is { Length: > 0 } user ? Uri.UnescapeDataString(user) : "guest";

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Uri);
        if (Prefix is { } prefix && (prefix.Length == 0 || prefix.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))))
            throw new ArgumentException($"The prefix '{prefix}' is letters, digits, '-' and '_'.", nameof(Prefix));
    }
}

/// <summary>
/// The transport port over RabbitMQ (docs/architecture/messaging.md §6, T-3): one durable topic exchange per source system
/// (routing key = contract), one quorum queue per subscription, publisher confirms (a publish returns after the broker's
/// confirm), manual acknowledgement. A retry is an acknowledgement plus a copy into one of the queue's delay queues
/// (<c>&lt;queue&gt;.retry.1s</c>, <c>.5s</c>, <c>.30s</c>, <c>.2m</c>, <c>.10m</c>, <c>.1h</c>; the one nearest the backoff) whose
/// queue TTL dead-letters it back to the queue; the attempt travels in <c>x-tarol-attempt</c>. Every message in a delay queue has
/// the same TTL, so none waits behind a longer one (RabbitMQ expires only a queue's head).
/// </summary>
/// <remarks>
/// A publish is <c>mandatory</c>: a contract nobody subscribes is returned by the broker; it is logged and counts as
/// delivered (a publisher does not know its consumers). The broker validates <c>user_id</c>, so it is the authenticated
/// publisher. A duplicate is delivered again and replayed by the consumer's key.
/// <para>
/// A retry copy is this application's publish, so it carries this connection's <c>user_id</c> and names the publisher the broker
/// authenticated in <c>x-tarol-publisher</c>. The header counts only on a copy of this application's own user, which no other
/// system can publish. A copy the broker refuses is held for its backoff (1 s to 1 min) and then requeued, which counts as an attempt.
/// </para>
/// </remarks>
public sealed partial class RabbitMqTransport : IMessageTransport, IAsyncDisposable
{
    private const string AttemptHeader = "x-tarol-attempt";
    private const string PublisherHeader = "x-tarol-publisher";

    /// <summary>The publisher of a message without a <c>user_id</c>: not a contract prefix, so the source check refuses it.</summary>
    private const string Unauthenticated = "user:(none)";

    /// <summary>
    /// Headers a retry copy leaves behind: CC and BCC are more routing keys, so a producer could send a copy that carries this
    /// application's user_id into any queue; the counts are the broker's, per queue.
    /// </summary>
    private static readonly string[] NotCopied = ["CC", "BCC", "x-acquired-count", "x-delivery-count", PublisherHeader];

    private static readonly TimeSpan ShortestHold = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestHold = TimeSpan.FromMinutes(1);

    /// <summary>The delay queues of a subscription: name suffix and TTL. A backoff goes to the nearest one (on a log scale).</summary>
    internal static readonly (string Suffix, TimeSpan Delay)[] DelayTiers =
    [
        (".retry.1s", TimeSpan.FromSeconds(1)),
        (".retry.5s", TimeSpan.FromSeconds(5)),
        (".retry.30s", TimeSpan.FromSeconds(30)),
        (".retry.2m", TimeSpan.FromMinutes(2)),
        (".retry.10m", TimeSpan.FromMinutes(10)),
        (".retry.1h", TimeSpan.FromHours(1)),
    ];

    /// <summary>The delay queue suffix for <paramref name="delay"/>: the tier nearest it on a log scale (at least 1 s, at most 1 h).</summary>
    internal static string DelayQueueFor(TimeSpan delay)
    {
        var seconds = Math.Max(delay.TotalSeconds, DelayTiers[0].Delay.TotalSeconds);
        var best = DelayTiers[0];
        foreach (var tier in DelayTiers)
            if (Math.Abs(Math.Log(seconds / tier.Delay.TotalSeconds)) < Math.Abs(Math.Log(seconds / best.Delay.TotalSeconds)))
                best = tier;
        return best.Suffix;
    }

    private readonly RabbitMqTransportOptions _options;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _prefix;
    private IConnection? _connection;
    private IChannel? _publish;
    private long _unroutable;

    /// <summary>Creates the transport; it connects on first use.</summary>
    /// <param name="options">Broker, prefix, user id.</param>
    /// <param name="logger">Logs unroutable messages and broken channels; <see langword="null"/> = none.</param>
    public RabbitMqTransport(RabbitMqTransportOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _log = logger ?? NullLogger.Instance;
        _prefix = options.Prefix is { } p ? p + "." : "";
    }

    /// <summary>How many publishes the broker returned as unroutable (no queue bound; counted as delivered).</summary>
    public long Unroutable => Interlocked.Read(ref _unroutable);

    /// <summary>The exchange of a contract's source: <c>[prefix.]source</c>.</summary>
    /// <param name="contract">A contract such as <c>artflow.auction-settled</c>.</param>
    /// <returns>The exchange.</returns>
    public string ExchangeOf(string contract)
    {
        var source = Message.SystemOf(contract);
        return source.Length > 0 ? _prefix + source : throw new ArgumentException($"The contract '{contract}' has no system prefix.", nameof(contract));
    }

    /// <summary>The queue of a subscription: <c>[prefix.]&lt;subscription&gt;</c>.</summary>
    /// <param name="subscription">The subscription's name.</param>
    /// <returns>The queue.</returns>
    public string QueueOf(string subscription) => _prefix + subscription;

    /// <inheritdoc />
    /// <remarks>
    /// Declares the exchanges of the published contracts, the exchanges of the subscribed ones (passively when this user may
    /// not configure another system's exchange: it must exist then), and per subscription its quorum queue, its delay queues
    /// (and the <c>.retry</c> queue of earlier versions, so what is in it flows back) and the bindings.
    /// </remarks>
    public async Task Prepare(IReadOnlyList<string> topics, IReadOnlyList<Subscription> subscriptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(topics);
        ArgumentNullException.ThrowIfNull(subscriptions);
        var connection = await Connection(cancellationToken).ConfigureAwait(false);
        var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (channel.ConfigureAwait(false))
        {
            foreach (var exchange in topics.Select(ExchangeOf).Distinct(StringComparer.Ordinal))
                await channel.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        // another system's exchange: declare it if this user may configure it, else it must exist (its publisher declares it)
        foreach (var exchange in subscriptions.SelectMany(static s => s.Topics).Select(ExchangeOf).Except(topics.Select(ExchangeOf), StringComparer.Ordinal).Distinct(StringComparer.Ordinal))
            await DeclareForeign(connection, exchange, cancellationToken).ConfigureAwait(false);
        channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (channel.ConfigureAwait(false))
        {
            foreach (var subscription in subscriptions)
            {
                var queue = QueueOf(subscription.Name);
                await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                    arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: cancellationToken).ConfigureAwait(false);
                // the queue of earlier versions (per-message TTLs): still declared, so copies in it flow back; nothing new goes in
                await channel.QueueDeclareAsync(queue + ".retry", durable: true, exclusive: false, autoDelete: false,
                    arguments: RetryArguments(queue, ttl: null), cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var (suffix, delay) in DelayTiers)
                    await channel.QueueDeclareAsync(queue + suffix, durable: true, exclusive: false, autoDelete: false,
                        arguments: RetryArguments(queue, delay), cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var topic in subscription.Topics)
                    await channel.QueueBindAsync(queue, ExchangeOf(topic), topic, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static Dictionary<string, object?> RetryArguments(string queue, TimeSpan? ttl)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = queue,
            ["x-dead-letter-strategy"] = "at-least-once",
            ["x-overflow"] = "reject-publish",
        };
        if (ttl is { } delay)
            arguments["x-message-ttl"] = (long)delay.TotalMilliseconds;
        return arguments;
    }

    private static async Task DeclareForeign(IConnection connection, string exchange, CancellationToken cancellationToken)
    {
        try
        {
            var active = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (active.ConfigureAwait(false))
                await active.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationInterruptedException e) when (e.ShutdownReason?.ReplyCode == 403)
        {
            var passive = await connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (passive.ConfigureAwait(false))
                await passive.ExchangeDeclarePassiveAsync(exchange, cancellationToken).ConfigureAwait(false);   // 404 until its publisher declared it: the host retries
        }
    }

    /// <inheritdoc />
    /// <exception cref="OperationInterruptedException">The broker refused the publish (e.g. <c>ACCESS_REFUSED</c>: this user may not write the exchange).</exception>
    public async Task Publish(Message message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await Connection(cancellationToken).ConfigureAwait(false);
        var properties = new BasicProperties
        {
            MessageId = message.DedupId,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            UserId = _options.StampUserId ? _options.User : null,
            Headers = message.Headers().ToDictionary(static h => h.Key, static h => (object?)h.Value),
        };
        try
        {
            await _publish!.BasicPublishAsync(ExchangeOf(message.Type), message.Type, mandatory: true, properties, message.Data, cancellationToken).ConfigureAwait(false);
        }
        catch (PublishException e) when (e.IsReturn)
        {
            Interlocked.Increment(ref _unroutable);
            Unrouted(_log, message.Type, message.DedupId);                               // nobody subscribes: delivered to nobody
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Consumes the subscription's queue with <see cref="Subscription.Concurrency"/> handlers at once (prefetch = concurrency).
    /// A broken channel ends the call with an exception; the host consumes again after its delay.
    /// </remarks>
    public async Task Consume(Subscription subscription, MessageHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(handler);
        var connection = await Connection(cancellationToken).ConfigureAwait(false);
        var queue = QueueOf(subscription.Name);
        var channel = await connection.CreateChannelAsync(new CreateChannelOptions(false, false, consumerDispatchConcurrency: (ushort)subscription.Concurrency),
            cancellationToken).ConfigureAwait(false);
        await using (channel.ConfigureAwait(false))
        {
            var retry = new RetryChannel(connection);
            await using (retry.ConfigureAwait(false))
            {
                var broken = new TaskCompletionSource<ShutdownEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, args) =>
                {
                    broken.TrySetResult(args);
                    return Task.CompletedTask;
                };
                await channel.BasicQosAsync(0, (ushort)Math.Max(1, subscription.Concurrency), false, cancellationToken).ConfigureAwait(false);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += (_, delivery) => Handle(delivery, channel, retry, broken.Task, queue, handler, cancellationToken);
                await channel.BasicConsumeAsync(queue, autoAck: false, consumer, cancellationToken).ConfigureAwait(false);
                var stopped = Task.Delay(Timeout.Infinite, cancellationToken);
                if (await Task.WhenAny(stopped, broken.Task).ConfigureAwait(false) == broken.Task && !cancellationToken.IsCancellationRequested)
                    throw new InvalidOperationException($"The channel of {queue} closed: {broken.Task.Result.ReplyText}");
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_publish is not null)
            await _publish.DisposeAsync().ConfigureAwait(false);
        if (_connection is not null)
            await _connection.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task Handle(BasicDeliverEventArgs delivery, IChannel channel, RetryChannel retry, Task closed, string queue, MessageHandler handler,
        CancellationToken cancellationToken)
    {
        var data = delivery.Body.ToArray();                                                    // the body is valid inside this handler only
        var headers = delivery.BasicProperties.Headers;
        string? Header(string name) => headers is not null && headers.TryGetValue(name, out var value) ? value switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            string text => text,
            null => null,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        } : null;
        var message = Message.From(Header, data);
        var attempt = int.TryParse(Header(AttemptHeader), NumberStyles.None, CultureInfo.InvariantCulture, out var counted) ? counted : 1;
        // a redelivery: a consumer died, a connection broke or a copy was refused
        attempt = (int)Math.Min(int.MaxValue - 1L, attempt + (delivery.Redelivered ? Redeliveries(Header) : 0));

        // the publisher: the user the broker checked; on a copy of ours, the one we saw when we made it (our user_id
        // counts without StampUserId too: a copy from before the setting changed). Without StampUserId a copy has no user_id; there
        // the header can only bring the source check back, which a missing user_id skips there. With StampUserId a missing one is
        // refused: every consumer may write the default exchange, so any system can put a message without it into any queue
        var user = delivery.BasicProperties.UserId;
        var ours = user is null ? !_options.StampUserId : string.Equals(user, _options.User, StringComparison.Ordinal);
        var publisher = (ours ? Header(PublisherHeader) : null) ?? user;
        var authenticated = publisher ?? (_options.StampUserId ? Unauthenticated : null);
        var topic = delivery.RoutingKey;
        if (topic == queue && Header(MessageHeaders.Type) is { } type)
            topic = type;                                                                      // back from the retry queue
        Handled handled;
        try
        {
            handled = await handler(new Incoming(message, attempt, authenticated, data, topic), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;                                                                            // unacknowledged: delivered again
        }
        if (handled.Ack == Ack.Retry)
        {
            var copy = new BasicProperties(delivery.BasicProperties)
            {
                Expiration = null,                                                             // the delay queue's TTL decides
                Headers = new Dictionary<string, object?>(headers ?? new Dictionary<string, object?>()),
            };
            foreach (var name in NotCopied)
                copy.Headers.Remove(name);
            copy.Headers[AttemptHeader] = (attempt + 1).ToString(CultureInfo.InvariantCulture);
            if (publisher is not null)                                                         // else nobody was authenticated, and the copy says so too
            {
                copy.UserId = _options.StampUserId ? _options.User : null;                     // the broker refuses another user's id
                copy.Headers[PublisherHeader] = publisher;
            }
            try
            {
                await retry.Publish(queue + DelayQueueFor(handled.RetryAfter), copy, data).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // stopped or disconnected: nothing was refused, and the unacknowledged delivery comes again by itself
                if (!cancellationToken.IsCancellationRequested && !closed.IsCompleted && channel.IsOpen && retry.Connected)
                    await Requeue(delivery, channel, closed, queue, handled.RetryAfter, e, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        try
        {
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is AlreadyClosedException or OperationInterruptedException)
        {
            AckFailed(_log, queue, e);
        }
    }

    /// <summary>
    /// The copy was refused: hold the delivery for its backoff, then give it back. At once would be a hot loop, since a quorum
    /// queue delivers it again immediately; never would hold its prefetch slot until the broker's consumer timeout.
    /// </summary>
    private async Task Requeue(BasicDeliverEventArgs delivery, IChannel channel, Task closed, string queue, TimeSpan after, Exception refused,
        CancellationToken cancellationToken)
    {
        var hold = after < ShortestHold ? ShortestHold : after > LongestHold ? LongestHold : after;
        RetryRefused(_log, queue, hold, refused);
        await Task.WhenAny(Task.Delay(hold, cancellationToken), closed).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested || !channel.IsOpen)
            return;                                                                            // unacknowledged: delivered again
        try
        {
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception nack) when (nack is AlreadyClosedException or OperationInterruptedException)
        {
            // the channel closed meanwhile: the broker delivers it again
        }
    }

    /// <summary>
    /// How often the queue delivered this copy before: the larger of the broker's counts, at least 1. RabbitMQ counts every delivery
    /// in <c>x-acquired-count</c>; versions without it (4.1 and earlier) count in <c>x-delivery-count</c> and pass a producer's own
    /// <c>x-acquired-count</c> on. So neither hides the other: a producer can only raise the count of its own message.
    /// </summary>
    internal static long Redeliveries(Func<string, string?> header)
    {
        return Math.Clamp(Math.Max(Count("x-acquired-count"), Count("x-delivery-count")), 1, int.MaxValue);

        long Count(string name) => long.TryParse(header(name), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : 0;
    }

    /// <summary>The confirmed channel of a subscription's retry copies; the broker closes it with a refusal, the next copy opens a new one.</summary>
    internal sealed class RetryChannel(IConnection connection) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private IChannel? _channel;

        internal bool Connected => connection.IsOpen;

        internal async Task Publish(string queue, BasicProperties properties, byte[] data)
        {
            var channel = await Open().ConfigureAwait(false);
            await channel.BasicPublishAsync("", queue, mandatory: true, properties, data, CancellationToken.None).ConfigureAwait(false);
        }

        private async Task<IChannel> Open()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_channel is { IsOpen: true })
                    return _channel;
                if (_channel is not null)
                    await _channel.DisposeAsync().ConfigureAwait(false);
                _channel = null;
                return _channel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true)).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_channel is not null)
                await _channel.DisposeAsync().ConfigureAwait(false);
            _gate.Dispose();
        }
    }

    private async Task<IConnection> Connection(CancellationToken cancellationToken)
    {
        if (_connection is { IsOpen: true } open && _publish is { IsOpen: true })
            return open;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_connection is { IsOpen: true } again && _publish is { IsOpen: true })
                return again;
            if (_connection is not { IsOpen: true })
                _connection = await new ConnectionFactory { Uri = _options.Uri, ClientProvidedName = _options.ClientName }
                    .CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
            _publish = await _connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                cancellationToken).ConfigureAwait(false);
            return _connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    [LoggerMessage(EventId = 11301, Level = LogLevel.Information, Message = "{Contract} {DedupId} is unroutable: no queue is bound to it (published to nobody)")]
    private static partial void Unrouted(ILogger logger, string contract, string dedupId);

    [LoggerMessage(EventId = 11302, Level = LogLevel.Warning, Message = "Acknowledging a delivery of {Queue} failed; the broker delivers it again")]
    private static partial void AckFailed(ILogger logger, string queue, Exception exception);

    [LoggerMessage(EventId = 11303, Level = LogLevel.Error, Message = "The broker refused a retry copy of {Queue}; the message stays in the queue and is delivered again after {Hold} (check this user's write permission on amq.default and the queue's .retry queues)")]
    private static partial void RetryRefused(ILogger logger, string queue, TimeSpan hold, Exception exception);
}
