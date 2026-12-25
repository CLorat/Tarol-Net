using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Tarol.Kernel;
using Tarol.Messaging.Contract;
using Tarol.Sagas;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.RabbitMq.IntegrationTests;

/// <summary>
/// Retries with one broker user per system and the documented permissions: billing publishes, artflow consumes. The broker
/// refuses a copy that keeps billing's <c>user_id</c>, so the copy carries artflow's and names billing in a header.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RetryTests(RabbitMq rabbit)
{
    private const string PublisherHeader = "x-tarol-publisher";
    private const string AttemptHeader = "x-tarol-attempt";
    private const string Nobody = "user:(none)";
    private static readonly Handled Again = new(Ack.Retry, TimeSpan.FromSeconds(1));
    private static readonly Handled Done = new(Ack.Ack);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Message Raw(string contract) => new()
    {
        Id = Guid.CreateVersion7(),
        Source = Message.SystemOf(contract),
        Type = contract,
        Version = 1,
        Time = TimeProvider.System.GetUtcNow(),
        Correlation = Id<ICorrelation>.New(),
        Data = "{}"u8.ToArray(),
    };

    private static Message Paid(Guid auction) => Raw("billing.invoice-paid") with
    {
        Tenant = TransportContract.TenantA,
        Data = JsonSerializer.SerializeToUtf8Bytes(new InvoicePaidV1(Guid.NewGuid(), auction, 150m), ContractJson.Default.InvoicePaidV1),
    };

    private RabbitMqTransport As(string user, bool stamp = true, ILogger? log = null)
        => new(new RabbitMqTransportOptions { Uri = new Uri(rabbit.Uri(user, user)), StampUserId = stamp }, log);

    /// <summary>Artflow, once billing has declared the exchange its subscriptions bind to.</summary>
    private async Task<RabbitMqTransport> Artflow()
    {
        await using var billing = As("billing");
        await billing.Prepare(["billing.invoice-paid"], [], Ct);
        return As("artflow");
    }

    /// <summary>A contract of billing and a subscription of artflow of this test's own (the permissions fix the first part of the names).</summary>
    private static (string Contract, Subscription Subscription) Names()
    {
        var unique = Guid.NewGuid().ToString("N")[..10];
        return ("billing.t" + unique, new Subscription("artflow.T" + unique, ["billing.t" + unique]));
    }

    private static async Task<List<Incoming>> Consume(RabbitMqTransport transport, Subscription subscription, Func<Incoming, Task<Handled>> answer)
    {
        var seen = new List<Incoming>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        await transport.Consume(subscription, async (incoming, _) =>
        {
            seen.Add(incoming);
            var handled = await answer(incoming);
            if (handled.Ack == Ack.Ack)
                await stop.CancelAsync();
            return handled;
        }, stop.Token);
        return seen;
    }

    /// <summary>Publishes with a plain client as <paramref name="user"/> straight into a queue, which every consumer's user may do.</summary>
    private async Task Send(string user, string queue, string? userId, Message message, params (string Name, object Value)[] extra)
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit.Uri(user, user)) }.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), Ct);
        var headers = message.Headers().ToDictionary(h => h.Key, h => (object?)h.Value);
        foreach (var (name, value) in extra)
            headers[name] = value;
        var properties = new BasicProperties { Headers = headers };
        if (userId is not null)
            properties.UserId = userId;
        await channel.BasicPublishAsync("", queue, mandatory: true, properties, message.Data, Ct);
    }

    [Fact]
    public async Task Another_systems_message_is_retried_with_its_publisher_dead_lettered_at_MaxAttempts_and_blocks_nobody()
    {
        await using var billing = As("billing");
        await billing.Prepare(["billing.invoice-paid"], [], Ct);
        await using var transport = As("artflow");
        var policy = new DeliveryPolicy { MaxAttempts = 3, FirstDelay = TimeSpan.FromMilliseconds(100), MaxDelay = TimeSpan.FromMilliseconds(400) };
        await using var artflow = new ContractHarness(transport, GeneratedConsumers.Set, "artflow", policy);
        var subscription = artflow.Consumers.Subscriptions.Single(s => s.Name == "artflow.RecordPayment");       // concurrency 1
        await transport.Prepare([], [subscription], Ct);
        var settled = Auction.Open(Guid.NewGuid());
        settled.Settle().IsSuccess.ShouldBeTrue();
        artflow.Given(settled);
        var early = Paid(Guid.NewGuid());                                                       // no such auction: NotFound, retried
        var good = Paid(settled.Id.Value);
        await billing.Publish(early, Ct);
        await billing.Publish(good, Ct);

        var seen = new List<(Guid Id, int Attempt, string? Publisher, Ack Ack)>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        await transport.Consume(subscription, async (incoming, ct) =>
        {
            var handled = await artflow.Consumers.Handle("RecordPayment", incoming, ct);
            seen.Add((incoming.Message!.Id, incoming.Attempt, incoming.AuthenticatedAs, handled.Ack));
            if (seen.Count(s => s.Ack == Ack.Ack) == 2)
                await stop.CancelAsync();
            return handled;
        }, stop.Token);

        seen.ShouldBe([
            (early.Id, 1, "billing", Ack.Retry), (good.Id, 1, "billing", Ack.Ack), (early.Id, 2, "billing", Ack.Retry), (early.Id, 3, "billing", Ack.Ack),
        ]);
        artflow.Load<Auction>(settled.Id.Value)!.Paid.ShouldBe(150m);
        (await artflow.DeadLetters.List(100, Ct)).ShouldHaveSingleItem().Reason.ShouldStartWith("NotFound");
    }

    [Fact]
    public async Task A_consumer_that_stamps_no_user_id_retries_a_stamped_message_with_its_publisher()
    {
        var (contract, subscription) = Names();
        await using var billing = As("billing");
        await billing.Prepare([contract], [], Ct);
        await using var artflow = As("artflow", stamp: false);
        await artflow.Prepare([], [subscription], Ct);
        await billing.Publish(Raw(contract), Ct);

        var seen = await Consume(artflow, subscription, i => Task.FromResult(i.Attempt < 3 ? Again : Done));

        seen.Select(i => (i.Attempt, i.AuthenticatedAs)).ShouldBe([(1, "billing"), (2, "billing"), (3, "billing")]);
    }

    [Theory]
    [InlineData("billing")]                                                                     // what the broker checked
    [InlineData(null)]                                                                          // nothing: not authenticated
    public async Task A_producer_cannot_name_another_publisher_in_the_header(string? userId)
    {
        var (_, subscription) = Names();
        await using var artflow = await Artflow();
        await artflow.Prepare([], [subscription], Ct);
        await Send("billing", subscription.Name, userId, Raw("artflow.auction-settled"), (PublisherHeader, "artflow"));

        var seen = await Consume(artflow, subscription, i => Task.FromResult(i.Attempt < 3 ? Again : Done));

        seen.Select(i => (i.Attempt, i.AuthenticatedAs)).ShouldBe([(1, userId ?? Nobody), (2, userId ?? Nobody), (3, userId ?? Nobody)]);      // nor does a retry make it artflow's
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]                                                                         // who opts out of the stamp opts out of the check
    public async Task A_message_without_a_user_id_is_refused_unless_StampUserId_is_off(bool stamp)
    {
        await using var billing = As("billing");
        await billing.Prepare(["billing.invoice-paid"], [], Ct);
        await using var transport = As("artflow", stamp);
        await using var artflow = new ContractHarness(transport, GeneratedConsumers.Set, "artflow", new DeliveryPolicy { MaxAttempts = 3 });
        // a queue of this test's own, handled as the consumer RecordPayment
        var subscription = new Subscription("artflow.T" + Guid.NewGuid().ToString("N")[..10], ["billing.invoice-paid"]);
        await transport.Prepare([], [subscription], Ct);
        var settled = Auction.Open(Guid.NewGuid());
        settled.Settle().IsSuccess.ShouldBeTrue();
        artflow.Given(settled);
        // any user with the documented permissions may publish to any queue through the default exchange; the broker checks a user_id
        // only when there is one
        await Send("billing", subscription.Name, null, Paid(settled.Id.Value));

        await Consume(transport, subscription, incoming => artflow.Consumers.Handle("RecordPayment", incoming, Ct).AsTask());

        artflow.Load<Auction>(settled.Id.Value)!.Paid.ShouldBe(stamp ? 0m : 150m);
        var letters = await artflow.DeadLetters.List(10, Ct);
        if (!stamp)
            letters.ShouldBeEmpty();
        else
            letters.ShouldHaveSingleItem().Reason.ShouldBe("Messaging.SourceMismatch: contract billing.invoice-paid, ce-source billing, authenticated user:(none)");
    }

    [Fact]
    public async Task A_retry_copy_goes_to_no_queue_the_producer_named()
    {
        var (_, subscription) = Names();
        var (_, victim) = Names();
        await using var artflow = await Artflow();
        await artflow.Prepare([], [subscription, victim], Ct);
        await Send("billing", subscription.Name, "billing", Raw("billing.x"), ("CC", new List<object> { victim.Name }));

        await Consume(artflow, subscription, i => Task.FromResult(i.Attempt < 2 ? Again : Done));

        // the producer's own CC delivered one, as billing; the copy, which carries artflow's user_id, must not deliver another
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit.Uri("artflow", "artflow")) }.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Ct);
        (await channel.MessageCountAsync(victim.Name, Ct)).ShouldBe(1u);
    }

    [Theory]
    [InlineData("artflow")]                                                                     // artflow's own message
    [InlineData(null)]                                                                          // its publisher stamps none
    public async Task A_copy_an_earlier_version_left_in_a_retry_queue_keeps_its_attempt_and_publisher(string? userId)
    {
        var (_, subscription) = Names();
        await using var artflow = await Artflow();
        await artflow.Prepare([], [subscription], Ct);
        await Send("artflow", subscription.Name + ".retry.1s", userId, Raw("artflow.auction-settled"), (AttemptHeader, "4"));

        var seen = await Consume(artflow, subscription, i => Task.FromResult(i.Attempt < 5 ? Again : Done));

        seen.Select(i => (i.Attempt, i.AuthenticatedAs)).ShouldBe([(4, userId ?? Nobody), (5, userId ?? Nobody)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]                                                                         // a consumer that stopped stamping since
    public async Task A_copy_with_this_applications_user_id_names_its_publisher_whatever_StampUserId_says(bool stamp)
    {
        var (contract, subscription) = Names();
        await using (var before = await Artflow())
            await before.Prepare([], [subscription], Ct);
        await Send("artflow", subscription.Name + ".retry.1s", "artflow", Raw(contract), (AttemptHeader, "2"), (PublisherHeader, "billing"));
        await using var artflow = As("artflow", stamp);

        var seen = await Consume(artflow, subscription, i => Task.FromResult(i.Attempt < 3 ? Again : Done));

        seen.Select(i => (i.Attempt, i.AuthenticatedAs)).ShouldBe([(2, "billing"), (3, "billing")]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("x-acquired-count")]                                                            // a producer's or a bridge's: RabbitMQ 4.1 and earlier leave it as it is
    [InlineData("x-delivery-count")]
    public async Task A_refused_retry_copy_is_delayed_and_counted(string? forged)
    {
        var (contract, subscription) = Names();
        var log = new EventLog();
        await using (var before = await Artflow())
            await before.Prepare([], [subscription], Ct);
        await using var artflow = As("artflow", log: log);
        await artflow.Prepare([], [subscription], Ct);
        await Send("billing", subscription.Name, "billing", Raw(contract), forged is null ? [] : [(forged, 1L)]);

        await rabbit.ArtflowMayRetry(false);                                                    // closes artflow's connections; every copy is a 403 now
        try
        {
            var clock = Stopwatch.StartNew();
            var seen = await Consume(artflow, subscription, i => Task.FromResult(i.Attempt < 4 ? Again : Done));

            seen.Select(i => (i.Attempt, i.AuthenticatedAs)).ShouldBe([(1, "billing"), (2, "billing"), (3, "billing"), (4, "billing")]);
            clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(2.5));                       // held 1 s each, not a hot loop
            log.Events.Count(e => e == 11303).ShouldBe(3);
        }
        finally
        {
            await rabbit.ArtflowMayRetry(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_after_the_consumer_stopped_or_lost_its_connection_is_not_logged_as_refused(bool disconnected)
    {
        var (_, subscription) = Names();
        var log = new EventLog();
        await using (var before = await Artflow())
            await before.Prepare([], [subscription], Ct);
        await using var artflow = As("artflow", log: log);
        await Send("billing", subscription.Name, "billing", Raw("billing.x"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        var answered = new TaskCompletionSource();

        var consuming = artflow.Consume(subscription, async (_, _) =>
        {
            if (disconnected)
                await rabbit.Disconnect("artflow");
            else
                await stop.CancelAsync();
            await Task.Delay(500, Ct);                                                          // Consume has ended meanwhile
            answered.TrySetResult();
            return Again;
        }, stop.Token);

        if (disconnected)
            (await Should.ThrowAsync<InvalidOperationException>(() => consuming)).Message.ShouldContain("closed");
        else
            await consuming;
        await answered.Task;
        await Task.Delay(500, Ct);
        log.Events.ShouldNotContain(11303);                                                     // nothing was refused and nothing is held
    }

    [Fact]
    public async Task A_retry_channel_the_broker_closed_is_opened_again()
    {
        var (_, subscription) = Names();
        await using (var artflow = await Artflow())
            await artflow.Prepare([], [subscription], Ct);
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit.Uri("artflow", "artflow")) }.CreateConnectionAsync(Ct);
        await using var retry = new RabbitMqTransport.RetryChannel(connection);

        var refused = await Should.ThrowAsync<Exception>(() => retry.Publish(subscription.Name, new BasicProperties { UserId = "billing" }, []));
        refused.ToString().ShouldContain("PRECONDITION_FAILED");                                 // the broker closed the channel
        await retry.Publish(subscription.Name, new BasicProperties { UserId = "artflow" }, []);
    }

    private sealed class EventLog : ILogger
    {
        public ConcurrentQueue<int> Events { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Events.Enqueue(eventId.Id);
    }
}
