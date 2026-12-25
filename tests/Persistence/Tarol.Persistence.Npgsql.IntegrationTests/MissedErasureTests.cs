using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.IntegrationTests;

/// <summary>
/// A process that never hears an erasure's <c>NOTIFY</c>, because its <c>LISTEN</c> connection died without a reset or a pooler
/// took it away: its cached keys have a bounded age, the listener notices, and a commit is refused by the tombstone itself.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MissedErasureTests(Postgres postgres)
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(NpgsqlAggregateStore Store, NpgsqlKeyStore Keys)> Sealed()
    {
        var schema = postgres.NewSchema();
        var keys = postgres.KeyStore(_time, schema);
        var store = new NpgsqlAggregateStore(postgres.DataSource, Codec(), _time, new NpgsqlStoreOptions { Schema = schema, Keys = keys });
        await store.EnsureSchema(Ct);
        await keys.StartListening(Ct);
        return (store, keys);
    }

    private static EventCodec Codec() => new EventCodec(new JsonSerializerOptions(PrivacyJson.Default.Options)).Add<Patron>().Add<Purchase>();

    // the erasure of another process whose NOTIFY never arrives
    private Task EraseSilently(string schema, Guid subject)
        => postgres.Execute($"UPDATE {schema}.subject_keys SET wrapped = NULL, erased_at = now() WHERE subject = '{subject}'");

    private static bool Opens(KeyRing ring, Guid subject) => ring.TryGet(subject, out var key) && !key.IsErased;

    [Fact]
    public async Task A_rebuilt_state_still_says_that_values_were_erased()
    {
        var (store, keys) = await Sealed();
        await using var _ = keys;
        var context = OperationContext.Start(Actor.User("alice"), Id<ITenant>.New(_time), _time);
        var tenant = context.Tenant.GetValueOrThrow().Value;
        var (ada, bob) = (Patron.Register(Id<Patron>.New(), "Ada", "a@x", "S1", "London", "GB"), Patron.Register(Id<Patron>.New(), "Bob", "b@x", "S2", "Paris", "FR"));
        foreach (var patron in new[] { ada, bob })
            (await store.Append(patron, 0, context, Option.None, Ct)).ToResult().ShouldBe(Result.Success());
        async Task<bool> Erased(Patron patron) => ErasedValues.In((await store.Load(patron.Id, context, Ct)).GetValueOrThrow());
        (await Erased(ada)).ShouldBeFalse();

        await keys.EraseSubject(tenant, ada.Id.Value, Ct);
        (await Erased(ada)).ShouldBeTrue();
        await postgres.Execute($"UPDATE {store.Schema}.streams SET schema = 7, state = NULL WHERE type = 'patron'");
        (await Erased(ada)).ShouldBeTrue();                                    // replayed from its events
        (await store.RebuildStates<Patron>(Ct)).ShouldBe(2);

        (await Erased(ada)).ShouldBeTrue();
        (await Erased(bob)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_Key_In_Constant_Use_Is_Read_Again_After_Its_Maximum_Age()
    {
        var (store, keys) = await Sealed();
        await using var _ = keys;
        var (tenant, subject) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        Opens(await keys.Keys(tenant, [subject], create: true, Ct), subject).ShouldBeTrue();
        await EraseSilently(store.Schema, subject);
        var missed = new List<KeyErasedEventArgs>();
        keys.Erased += (_, e) => missed.Add(e);

        for (var minute = 0; minute < 4; minute++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            Opens(await keys.Keys(tenant, [subject], create: false, Ct), subject).ShouldBeTrue();   // cached: no signal reached this process
        }
        _time.Advance(TimeSpan.FromMinutes(2));

        Opens(await keys.Keys(tenant, [subject], create: false, Ct), subject).ShouldBeFalse();
        missed.ShouldHaveSingleItem().Subject.ShouldBe(subject);                                    // the page caches hear it too
        var queries = keys.KeyQueries;
        _time.Advance(TimeSpan.FromMinutes(6));
        Opens(await keys.Keys(tenant, [subject], create: false, Ct), subject).ShouldBeFalse();
        keys.KeyQueries.ShouldBe(queries);                                                          // a tombstone does not age
    }

    [Fact]
    public async Task An_Erased_Tenant_Is_Noticed_After_The_Maximum_Age()
    {
        var (store, keys) = await Sealed();
        await using var _ = keys;
        var (tenant, subject) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await keys.Keys(tenant, [subject], create: true, Ct);
        await postgres.Execute($"UPDATE {store.Schema}.tenant_keys SET key_id = NULL, wrapped = NULL, erased_at = now() WHERE tenant = '{tenant}'");
        var missed = new List<KeyErasedEventArgs>();
        keys.Erased += (_, e) => missed.Add(e);

        _time.Advance(TimeSpan.FromMinutes(6));

        Opens(await keys.Keys(tenant, [subject], create: false, Ct), subject).ShouldBeFalse();
        var signal = missed.ShouldHaveSingleItem();
        (signal.Tenant, signal.Subject).ShouldBe((tenant, null));
        (await keys.BlindIndex(tenant, "email", "ada@example.org", create: false, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_Commit_With_The_Cached_Key_Of_An_Erased_Subject_Is_Refused()
    {
        var (store, keys) = await Sealed();
        await using var _ = keys;
        var context = OperationContext.Start(Actor.User("alice"), Id<ITenant>.New(_time), _time);
        var patron = Patron.Register(Id<Patron>.New(_time), "Ada Lovelace", "ada@example.org", "1 Main Street", "Berlin", "DE");
        (await store.Append(patron, 0, context, Option.None, Ct)).ToResult().ShouldBe(Result.Success());
        await EraseSilently(store.Schema, patron.Id.Value);

        var order = Purchase.Place(Id<Purchase>.New(_time), patron.Id.Value, "Ada Lovelace, 1 Main Street", 99.5m);
        (await store.Append(order, 0, context, Option.None, Ct)).TryGetValue(out Violation? refused).ShouldBeTrue();

        refused.ShouldBeOfType<Error>().Code.ShouldBe(DataProtectionErrors.SubjectErasedCode);
        (await postgres.Scalar($"SELECT count(*) FROM {store.Schema}.events WHERE stream_id = '{order.Id.Value}'")).ShouldBe(0L);
        keys.CachedKeys.ShouldBe(0);                                                                // and the stale key is gone
    }

    [Fact]
    public async Task A_Listener_Whose_Connection_Died_Silently_Reconnects_And_Reports_What_It_Missed()
    {
        var (store, keys) = await Sealed();
        await using var _ = keys;
        await using var proxy = new SilentProxy(new NpgsqlConnectionStringBuilder(postgres.ConnectionString));
        await using var source = new NpgsqlSlimDataSourceBuilder(proxy.ConnectionString).EnableArrays().Build();
        await using var other = new NpgsqlKeyStore(source, Postgres.Master, _time,
            new NpgsqlKeyStoreOptions { Schema = store.Schema, ListenerCheck = TimeSpan.FromSeconds(1) });
        await other.StartListening(Ct);
        var (tenant, subject) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await keys.Keys(tenant, [subject], create: true, Ct);
        Opens(await other.Keys(tenant, [subject], create: false, Ct), subject).ShouldBeTrue();
        var signal = new TaskCompletionSource<KeyErasedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        other.Erased += (_, e) => signal.TrySetResult(e);

        proxy.SilenceListeners();
        (await keys.EraseSubject(tenant, subject, Ct)).ShouldBeTrue();
        Opens(await other.Keys(tenant, [subject], create: false, Ct), subject).ShouldBeTrue();      // not heard yet

        // real time: the check, its command timeout and the reconnect; the fake clock only moves the reconnect's delay
        for (var i = 0; i < 600 && !signal.Task.IsCompleted; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(100, Ct);
        }

        (await signal.Task.WaitAsync(TimeSpan.FromSeconds(1), Ct)).Subject.ShouldBe(subject);
        Opens(await other.Keys(tenant, [subject], create: false, Ct), subject).ShouldBeFalse();
    }

    /// <summary>A TCP proxy that can stop forwarding on the connections that sent a <c>LISTEN</c>, without a FIN or a reset.</summary>
    private sealed class SilentProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly NpgsqlConnectionStringBuilder _target;
        private int _generation;

        public SilentProxy(NpgsqlConnectionStringBuilder target)
        {
            _target = target;
            _listener.Start();
            ConnectionString = new NpgsqlConnectionStringBuilder(target.ConnectionString)
            {
                Host = "127.0.0.1",
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
            }.ConnectionString;
            _ = Accept();
        }

        public string ConnectionString { get; }

        /// <summary>From now on the connections that listen are dead; new ones work.</summary>
        public void SilenceListeners() => Interlocked.Increment(ref _generation);

        private async Task Accept()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var server = new TcpClient();
                    await server.ConnectAsync(_target.Host!, _target.Port, _stop.Token);
                    var link = new Link(Volatile.Read(ref _generation));
                    _ = Pump(client, server, link);
                    _ = Pump(server, client, link);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // stopping
            }
        }

        private async Task Pump(TcpClient from, TcpClient to, Link link)
        {
            var buffer = new byte[65536];
            try
            {
                int read;
                while ((read = await from.GetStream().ReadAsync(buffer, _stop.Token)) > 0)
                {
                    if (Encoding.ASCII.GetString(buffer, 0, read).Contains("LISTEN ", StringComparison.Ordinal))
                        link.Listens = true;
                    if (link.Listens && link.Generation < Volatile.Read(ref _generation))
                        continue;
                    await to.GetStream().WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // closed
            }
            finally
            {
                from.Dispose();
                to.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            _stop.Dispose();
        }

        private sealed class Link(int generation)
        {
            public int Generation => generation;
            public volatile bool Listens;
        }
    }
}
