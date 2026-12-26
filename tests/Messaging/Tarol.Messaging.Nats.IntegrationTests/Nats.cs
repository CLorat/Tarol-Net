using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Tarol.Messaging.Contract;

[assembly: AssemblyFixture(typeof(Tarol.Messaging.Nats.IntegrationTests.Nats))]

namespace Tarol.Messaging.Nats.IntegrationTests;

/// <summary>
/// Two NATS servers with JetStream per test run: an open one for the transport contract (a prefix per test), and one with the
/// least-privilege users of the package's README: an administrator declares the topology, each system publishes its own subjects
/// and pulls and acknowledges its own durable consumers. <c>evil</c> is a peer system that also consumes one contract of billing.
/// </summary>
public sealed class Nats : IAsyncLifetime
{
    private const string SecuredConfig = """
        jetstream: { store_dir: /data }
        accounts: {
          APP: {
            jetstream: enabled
            users: [
              { user: admin, password: admin }
              { user: artflow, password: artflow, permissions: {
                  publish: { allow: ["artflow.>",
                    "$JS.API.CONSUMER.INFO.BILLING.artflow_RecordPayment", "$JS.API.CONSUMER.MSG.NEXT.BILLING.artflow_RecordPayment", "$JS.ACK.BILLING.artflow_RecordPayment.>"] }
                  subscribe: { allow: ["_INBOX_artflow.>"] } } }
              { user: billing, password: billing, permissions: {
                  publish: { allow: ["billing.>",
                    "$JS.API.CONSUMER.INFO.ARTFLOW.billing_IssueInvoice", "$JS.API.CONSUMER.MSG.NEXT.ARTFLOW.billing_IssueInvoice", "$JS.ACK.ARTFLOW.billing_IssueInvoice.>"] }
                  subscribe: { allow: ["_INBOX_billing.>"] } } }
              { user: evil, password: evil, permissions: {
                  publish: { allow: ["evil.>",
                    "$JS.API.CONSUMER.INFO.BILLING.evil_Listen", "$JS.API.CONSUMER.MSG.NEXT.BILLING.evil_Listen", "$JS.ACK.BILLING.evil_Listen.>"] }
                  subscribe: { allow: ["_INBOX_evil.>"] } } }
            ]
          }
        }
        """;

    private readonly IContainer _open = new ContainerBuilder("nats:2.11")
        .WithCommand("-js")
        .WithPortBinding(4222, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server is ready"))
        .Build();

    private readonly IContainer _secured = new ContainerBuilder(ContainerImages.Nats)              // 2.11 lets a reply subject reach the JetStream API
        .WithResourceMapping(Encoding.UTF8.GetBytes(SecuredConfig), FilePath.Of("/etc/nats/secured.conf"))
        .WithCommand("-c", "/etc/nats/secured.conf")
        .WithPortBinding(4222, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server is ready"))
        .Build();

    public string Url => $"nats://{_open.Hostname}:{_open.GetMappedPublicPort(4222)}";

    public string SecuredUrl => $"nats://{_secured.Hostname}:{_secured.GetMappedPublicPort(4222)}";

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_open.StartAsync(), _secured.StartAsync());
        // the deployment step: the topology of every system, declared by the administrator
        await using var admin = new NatsTransport(new NatsTransportOptions { Url = SecuredUrl, Username = "admin", Password = "admin" });
        await admin.Prepare(["artflow.auction-settled", "billing.invoice-paid", "evil.x"], [.. SkillExample, RecordPayment, Listen], CancellationToken.None);
    }

    /// <summary>
    /// What the skill example's administrator declares, IssueInvoice among it. It is here before the tests start, because that test runs
    /// beside the one that compares the consumers of the stream BILLING before and after the attacks.
    /// </summary>
    private static IEnumerable<Subscription> SkillExample => GeneratedConsumers.Set.Consumers.Select(static c => new Subscription("billing." + c.Name, c.Topics));

    public static Subscription IssueInvoice => new("billing.IssueInvoice", ["artflow.auction-settled"]);

    public static Subscription RecordPayment => new("artflow.RecordPayment", ["billing.invoice-paid"]);

    public static Subscription Listen => new("evil.Listen", ["billing.invoice-paid"]);

    /// <summary>A system with the least-privilege user of its name.</summary>
    public NatsTransport As(string user, Microsoft.Extensions.Logging.ILogger? log = null) => new(new NatsTransportOptions
    {
        Url = SecuredUrl,
        Username = user,
        Password = user,
        InboxPrefix = "_INBOX_" + user,
        EnsureTopology = false,
        PublishTimeout = TimeSpan.FromSeconds(2),
    }, log);

    public async ValueTask DisposeAsync()
    {
        await _open.DisposeAsync();
        await _secured.DisposeAsync();
    }
}

/// <summary>The transport contract on NATS JetStream, a prefix (streams, subjects, consumers) per test.</summary>
[Trait("Category", "Integration")]
public sealed class NatsContractTests(Nats nats) : TransportContract
{
    protected override ConsumerSet Consumers => GeneratedConsumers.Set;

    protected override bool DropsDuplicates => true;

    protected override Task<IMessageTransport> CreateTransport(string isolation)
        => Task.FromResult<IMessageTransport>(new NatsTransport(new NatsTransportOptions { Url = nats.Url, Prefix = isolation }));
}
