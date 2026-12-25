using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Tarol.Kernel;
using Tarol.StronglyTypedId;

namespace Tarol.Messaging.Nats.IntegrationTests;

/// <summary>NATS's own rows (docs/migration/messaging.md §3.2): subject permissions, the dedup id, duplicates as success.</summary>
[Trait("Category", "Integration")]
public sealed class NatsTransportTests(Nats nats)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Message Raw(string contract, int version = 1, Guid? id = null) => new()
    {
        Id = id ?? Guid.CreateVersion7(),
        Source = Message.SystemOf(contract),
        Type = contract,
        Version = version,
        Time = TimeProvider.System.GetUtcNow(),
        Correlation = Id<ICorrelation>.New(),
        Data = "{}"u8.ToArray(),
    };

    [Fact]
    public async Task A_user_publishes_only_under_its_own_prefix_and_a_forbidden_publish_is_a_logged_timeout()
    {
        var log = new ListLogger();
        await using var billing = nats.As("billing", log);

        var forbidden = await Should.ThrowAsync<TimeoutException>(() => billing.Publish(Raw("artflow.auction-settled"), Ct));
        forbidden.Message.ShouldContain("may this user publish on it?");
        await billing.Publish(Raw("billing.invoice-paid"), Ct);                                       // its own prefix

        log.Lines.ShouldContain(l => l.Contains("NATS refused user billing", StringComparison.Ordinal) && l.Contains("Permissions Violation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Least_privilege_users_publish_retry_and_acknowledge_on_a_topology_they_may_not_change()
    {
        await using var artflow = nats.As("artflow");
        await using var billing = nats.As("billing");
        await artflow.Prepare(["artflow.auction-settled"], [Nats.RecordPayment], Ct);                 // only checks
        await billing.Prepare(["billing.invoice-paid"], [Nats.IssueInvoice], Ct);
        var settled = Raw("artflow.auction-settled");
        await artflow.Publish(settled, Ct);

        var seen = await Consume(billing, Nats.IssueInvoice, i => i.Message?.Id == settled.Id,
            i => i.Attempt < 3 ? new Handled(Ack.Retry, TimeSpan.FromMilliseconds(50)) : new Handled(Ack.Ack));

        seen.Where(i => i.Message?.Id == settled.Id).Select(i => i.Attempt).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task A_hostile_system_with_the_least_privilege_user_changes_reads_and_forges_nothing_of_another()
    {
        await using (var billing = nats.As("billing"))
            await billing.Publish(Raw("billing.invoice-paid"), Ct);
        await using var admin = new NatsConnection(new NatsOpts { Url = nats.SecuredUrl, AuthOpts = new NatsAuthOpts { Username = "admin", Password = "admin" } });
        var js = new NatsJSContext(admin);
        async Task<string> Stream(string name)
        {
            var info = (await js.GetStreamAsync(name, cancellationToken: Ct)).Info;
            var consumers = new List<string>();
            await foreach (var consumer in js.ListConsumersAsync(name, Ct))
                consumers.Add($"{consumer.Info.Name} {string.Join(',', consumer.Info.Config.FilterSubjects ?? [consumer.Info.Config.FilterSubject ?? ""])}");
            return $"{name} {string.Join(',', info.Config.Subjects!)} {info.Config.Republish?.Dest} {info.Config.SubjectTransform?.Dest} first {info.State.FirstSeq} consumers {string.Join("; ", consumers.Order(StringComparer.Ordinal))}";
        }
        async Task<string> State() => await Stream("BILLING") + "; " + await Stream("EVIL");
        var before = await State();
        var refused = new ConcurrentQueue<string>();
        await using var evil = new NatsConnection(new NatsOpts { Url = nats.SecuredUrl, InboxPrefix = "_INBOX_evil", AuthOpts = new NatsAuthOpts { Username = "evil", Password = "evil" } });
        evil.ServerError += (_, args) =>
        {
            refused.Enqueue(args.Error);
            return ValueTask.CompletedTask;
        };
        async Task Refused(string subject, Func<Task> attack)
        {
            await attack();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!refused.Any(e => e.Contains($"\"{subject}\"", StringComparison.Ordinal)))
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(5))
                    throw new TimeoutException($"{subject} was not refused");
                await Task.Delay(10, Ct);
            }
        }
        var republish = """{"name":"EVIL","subjects":["evil.>"],"storage":"file","republish":{"src":"evil.>","dest":"billing.>"}}""";

        foreach (var (subject, body) in new[]
        {
            ("billing.invoice-paid", "{}"),
            ("$JS.API.STREAM.UPDATE.BILLING", """{"name":"BILLING","subjects":["billing.>","evil.t.>"]}"""),
            ("$JS.API.STREAM.UPDATE.EVIL", republish),                                              // its own stream could write under any subject
            ("$JS.API.STREAM.CREATE.EVIL2", "{}"),
            ("$JS.API.STREAM.PURGE.BILLING", ""),
            ("$JS.API.STREAM.DELETE.BILLING", ""),
            ("$JS.API.STREAM.MSG.GET.BILLING", """{"seq":1}"""),
            ("$JS.API.STREAM.MSG.DELETE.BILLING", """{"seq":1}"""),
            ("$JS.API.DIRECT.GET.BILLING", """{"seq":1}"""),
            ("$JS.API.CONSUMER.CREATE.EVIL.evil_Self", "{}"),                                        // pulling its own messages to any reply subject
            ("$JS.API.CONSUMER.CREATE.BILLING.evil_Listen", "{}"),
            ("$JS.API.CONSUMER.DELETE.BILLING.artflow_RecordPayment", ""),
            ("$JS.API.CONSUMER.MSG.NEXT.BILLING.artflow_RecordPayment", "1"),
            ("$JS.ACK.BILLING.artflow_RecordPayment.1.1.1.1.0", "+TERM"),
            ("_INBOX_artflow.x", "{}"),
        })
            await Refused(subject, () => evil.PublishAsync(subject, System.Text.Encoding.UTF8.GetBytes(body), replyTo: "_INBOX_evil.r", cancellationToken: Ct).AsTask());
        await Refused("$JS.API.STREAM.PURGE.BILLING", async () =>
        {
            refused.Clear();
            await evil.PublishAsync("evil.x", "{}"u8.ToArray(), replyTo: "$JS.API.STREAM.PURGE.BILLING", cancellationToken: Ct);
        });
        foreach (var subject in new[] { "billing.>", "_INBOX_artflow.>", "$JS.>" })
            await Refused(subject, async () => await evil.SubscribeCoreAsync<byte[]>(subject, cancellationToken: Ct));

        (await State()).ShouldBe(before);

        // what the server lets through: its own delivery to any reply subject. It is stored under the subject it was published on, which
        // no consumer of the other stream filters, so it is never delivered as artflow's
        var artflow = await js.GetStreamAsync("ARTFLOW", cancellationToken: Ct);
        var last = artflow.Info.State.LastSeq;
        await evil.PublishAsync("$JS.API.CONSUMER.MSG.NEXT.BILLING.evil_Listen", """{"batch":1,"expires":5000000000}"""u8.ToArray(), replyTo: "artflow.auction-settled", cancellationToken: Ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (artflow.Info.State.LastSeq == last)
        {
            await Task.Delay(20, limit.Token);
            await artflow.RefreshAsync(limit.Token);
        }
        (await artflow.GetAsync(new StreamMsgGetRequest { Seq = last + 1 }, Ct)).Message.Subject.ShouldBe("billing.invoice-paid");
    }

    [Fact]
    public async Task Without_EnsureTopology_a_missing_or_outdated_consumer_is_named()
    {
        await using var billing = nats.As("billing");

        // its user may not even ask for a consumer that is not its own
        (await Should.ThrowAsync<InvalidOperationException>(() => billing.Prepare([], [new Subscription("billing.New", ["artflow.auction-settled"])], Ct)))
            .Message.ShouldContain("billing_New");
        (await Should.ThrowAsync<InvalidOperationException>(() => billing.Prepare([], [Nats.IssueInvoice with { Topics = ["artflow.auction-settled", "artflow.auction-noted"] }], Ct)))
            .Message.ShouldContain("artflow.auction-noted");

        var prefix = "n" + Guid.NewGuid().ToString("N")[..8];
        await using var open = new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = prefix, EnsureTopology = false });
        (await Should.ThrowAsync<InvalidOperationException>(() => open.Prepare([], [new Subscription("a.New", ["shop.ordered"])], Ct))).Message.ShouldContain(prefix + "_a_New");
        Should.Throw<ArgumentException>(() => new NatsTransport(new NatsTransportOptions { Url = nats.Url, InboxPrefix = "_INBOX.>" }));
    }

    [Fact]
    public async Task A_consumer_creates_a_missing_stream_of_another_source_but_never_updates_it()
    {
        var prefix = "n" + Guid.NewGuid().ToString("N")[..8];
        var subscription = new Subscription("billing.Orders", ["shop.ordered"]);
        await using var connection = new NatsConnection(new NatsOpts { Url = nats.Url });
        var js = new NatsJSContext(connection);
        async Task<TimeSpan> MaxAge() => (await js.GetStreamAsync($"{prefix}_SHOP".ToUpperInvariant(), cancellationToken: Ct)).Info.Config.MaxAge;
        await using var consumer = new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = prefix });
        await using var owner = new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = prefix, MaxAge = TimeSpan.FromHours(1) });

        await consumer.Prepare([], [subscription], Ct);                                               // deployed before its publisher
        (await MaxAge()).ShouldBe(TimeSpan.FromDays(7));
        await owner.Prepare(["shop.ordered"], [], Ct);
        (await MaxAge()).ShouldBe(TimeSpan.FromHours(1));
        await consumer.Prepare(["billing.invoice-paid"], [subscription], Ct);

        (await MaxAge()).ShouldBe(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task The_administrators_step_from_the_systems_own_options_keeps_the_streams_settings()
    {
        var prefix = "n" + Guid.NewGuid().ToString("N")[..8];
        var options = new NatsTransportOptions { Url = nats.Url, Prefix = prefix, MaxAge = TimeSpan.Zero, DuplicateWindow = TimeSpan.FromMinutes(5) };
        await using (var before = new NatsTransport(options))                                          // the system declared its stream itself
            await before.Prepare(["shop.ordered"], [], Ct);

        options = options with { InboxPrefix = "_INBOX_shop", EnsureTopology = false };
        await using (var admin = new NatsTransport(options with { EnsureTopology = true, InboxPrefix = null }))       // as in the README
            await admin.Prepare(["shop.ordered"], [new Subscription("billing.Orders", ["shop.ordered"])], Ct);

        await using var connection = new NatsConnection(new NatsOpts { Url = nats.Url });
        var stream = (await new NatsJSContext(connection).GetStreamAsync($"{prefix}_SHOP".ToUpperInvariant(), cancellationToken: Ct)).Info.Config;
        stream.MaxAge.ShouldBe(TimeSpan.Zero);
        stream.DuplicateWindow.ShouldBe(TimeSpan.FromMinutes(5));
    }

    private static async Task<List<Incoming>> Consume(NatsTransport transport, Subscription subscription, Func<Incoming, bool> until, Func<Incoming, Handled> answer)
    {
        var seen = new List<Incoming>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        await transport.Consume(subscription, async (incoming, _) =>
        {
            seen.Add(incoming);
            if (!until(incoming))
                return new Handled(Ack.Ack);                                                         // another test's on the shared stream
            var handled = answer(incoming);
            if (handled.Ack == Ack.Ack)
                await stop.CancelAsync();
            return handled;
        }, stop.Token);
        return seen;
    }

    [Fact]
    public async Task One_event_in_two_contract_versions_is_two_messages_and_a_republish_is_a_counted_duplicate()
    {
        var prefix = "n" + Guid.NewGuid().ToString("N")[..8];
        await using var transport = new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = prefix });
        await transport.Prepare(["artflow.auction-settled"], [], Ct);
        var v1 = Raw("artflow.auction-settled");

        await transport.Publish(v1, Ct);
        await transport.Publish(v1 with { Version = 2 }, Ct);                                         // Nats-Msg-Id = (event, contract, version)
        await transport.Publish(v1, Ct);                                                              // the same again: a duplicate, no exception

        transport.Duplicates.ShouldBe(1);
        transport.StreamOf("artflow.auction-settled").ShouldBe(prefix.ToUpperInvariant() + "_ARTFLOW");
    }

    [Fact]
    public async Task A_subscription_reads_one_stream()
    {
        await using var transport = new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = "n" + Guid.NewGuid().ToString("N")[..8] });

        await Should.ThrowAsync<ArgumentException>(() => transport.Prepare([], [new Subscription("x.Both", ["artflow.a", "billing.b"])], Ct));
        Should.Throw<ArgumentException>(() => new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = "bad.prefix" }));
    }

    [Fact]
    public async Task A_stream_keeps_messages_for_the_bus_retention_by_default_and_as_configured()
    {
        // step 16C (DP-5): JetStream streams used to keep messages for ever
        var prefix = "n" + Guid.NewGuid().ToString("N")[..8];
        await using (var transport = new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = prefix }))
            await transport.Prepare(["shop.ordered"], [], Ct);
        await using (var transport = new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = prefix + "b", MaxAge = TimeSpan.FromHours(12) }))
            await transport.Prepare(["shop.ordered"], [], Ct);
        await using var connection = new NATS.Client.Core.NatsConnection(new NATS.Client.Core.NatsOpts { Url = nats.Url });
        var js = new NATS.Client.JetStream.NatsJSContext(connection);

        (await js.GetStreamAsync($"{prefix}_SHOP".ToUpperInvariant(), cancellationToken: Ct)).Info.Config.MaxAge.ShouldBe(TimeSpan.FromDays(7));
        (await js.GetStreamAsync($"{prefix}b_SHOP".ToUpperInvariant(), cancellationToken: Ct)).Info.Config.MaxAge.ShouldBe(TimeSpan.FromHours(12));
        Should.Throw<ArgumentOutOfRangeException>(() => new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = prefix, MaxAge = TimeSpan.FromSeconds(1) }));
    }

    private sealed class ListLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyList<string> Lines => [.. _lines];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _lines.Enqueue(formatter(state, exception));
    }
}
