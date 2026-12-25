using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Persistence;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>When a stream is set aside, when the whole projection stops instead, and how a stream comes back (docs/migration/queries.md §31).</summary>
public sealed class QuarantineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SqlError(string? state) : DbException("the value 'secret' is refused")
    {
        public override string? SqlState { get; } = state;
    }

    private sealed class EventLog : ILogger
    {
        public List<int> Events { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Events.Add(eventId.Id);
    }

    /// <summary>A store that outlives its hosts: which versions of a stream were applied, in order, and the checkpoint.</summary>
    private sealed class Table
    {
        public ProjectionCheckpoint Checkpoint { get; set; }

        public Dictionary<Guid, List<long>> Rows { get; } = [];

        /// <summary>The error an event causes.</summary>
        public Func<PositionedEvent, Exception?> Refuses { get; set; } = static _ => null;
    }

    private sealed class TableHost(IEventFeed feed, Table table, int batch, int version, EventLog? log)
        : ProjectionHost("table", version, feed, new ProjectionOptions { Batch = batch }, null, log, null, null, null)
    {
        /// <summary>Runs before a write.</summary>
        public Action? OnWrite { get; set; }

        public static TableHost With(IEventFeed feed, Table table, IProjectionQuarantine? quarantine, int batch = 100, int version = 1, EventLog? log = null)
            => new(feed, table, batch, version, log) { Quarantine = quarantine };

        protected override ValueTask Prepare(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        protected override ValueTask<ProjectionCheckpoint> LoadCheckpoint(CancellationToken cancellationToken) => ValueTask.FromResult(table.Checkpoint);

        protected override ValueTask<(bool Written, int Rows)> Write(IReadOnlyList<PositionedEvent> events, GlobalPosition from, GlobalPosition to,
            ProjectionState state, CancellationToken cancellationToken)
        {
            OnWrite?.Invoke();
            foreach (var e in events)
                if (table.Refuses(e) is { } error)
                    throw error;
            if (table.Checkpoint.Position != from)
                return ValueTask.FromResult((false, 0));
            var rows = 0;
            foreach (var e in events)
            {
                if (!table.Rows.TryGetValue(e.Event.StreamId, out var versions))
                    table.Rows[e.Event.StreamId] = versions = [];
                if (versions.Contains(e.Event.Event.Version))
                    continue;                                                          // applied by a probe
                versions.Add(e.Event.Event.Version);
                rows++;
            }
            table.Checkpoint = new ProjectionCheckpoint(to, state);
            return ValueTask.FromResult((true, rows));
        }
    }

    private static InMemoryAggregateStore Store(int auctions, out List<Auction> seeded)
    {
        var test = ProjectionTest<AuctionRow>.Create();
        seeded = Seed(test, auctions, A);
        return test.Store!;
    }

    private static async Task<GlobalPosition> Head(InMemoryAggregateStore feed)
    {
        var last = GlobalPosition.Start;
        await foreach (var e in feed.ReadAll(GlobalPosition.Start, 1_000_000, Ct))
            last = e.Position;
        return last;
    }

    private static Func<PositionedEvent, Exception?> Poison(Func<Exception> error, params Guid[] streams) => e => streams.Contains(e.Event.StreamId) ? error() : null;

    private static List<long> Versions(Auction auction) => [.. Enumerable.Range(1, (int)auction.Version).Select(static v => (long)v)];

    [Theory]
    [InlineData("22021")]
    [InlineData("22001")]
    [InlineData("54000")]
    [InlineData("23502")]
    [InlineData("23514")]
    [InlineData("json")]
    [InlineData("crypto")]
    [InlineData("store")]
    public async Task A_data_error_sets_exactly_its_stream_aside_and_everyone_else_goes_on(string kind)
    {
        var store = Store(12, out var auctions);
        var bad = auctions[7];                                                         // four events
        Exception Error() => kind switch
        {
            "json" => new JsonException("'secret' is not a date"),
            "crypto" => new CryptographicException(),
            "store" => new ProjectionDataException("the engine refuses 'secret'"),
            _ => new SqlError(kind),
        };
        var table = new Table { Refuses = Poison(Error, bad.Id.Value) };
        var (quarantine, log) = (new InMemoryProjectionQuarantine(), new EventLog());
        var host = TableHost.With(store, table, quarantine, batch: 7, log: log);

        await host.CatchUp(Ct);

        host.Position.ShouldBe(await Head(store));
        host.State.ShouldBe(ProjectionState.Current);
        host.QuarantinedStreams.ShouldBe(1);
        foreach (var auction in auctions.Where(a => a != bad))
            table.Rows[auction.Id.Value].ShouldBe(Versions(auction));
        table.Rows.ShouldNotContainKey(bad.Id.Value);
        var entry = (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem();
        entry.Stream.ShouldBe(new StreamRef(TenantA.Value, Auction.StreamType, bad.Id.Value));
        entry.From.ShouldBeGreaterThan(GlobalPosition.Start);
        if (kind is not ("54000" or "23502" or "23514"))
            entry.Error.ShouldNotContain("secret");
        log.Events.ShouldContain(12005);
        (await quarantine.Count(Ct)).ShouldHaveSingleItem().Value.ShouldBe(1);
    }

    [Theory]
    [InlineData("08006")]
    [InlineData("40001")]
    [InlineData("40P01")]
    [InlineData("53300")]
    [InlineData("55P03")]
    [InlineData("57014")]
    [InlineData("57P01")]
    [InlineData("58030")]
    [InlineData("42703")]                                                              // a missing column: wrong code
    [InlineData("23505")]
    [InlineData(null)]                                                                 // the connection broke
    public async Task A_transient_or_a_code_error_never_sets_anything_aside(string? state)
    {
        var store = Store(6, out var auctions);
        var table = new Table { Refuses = Poison(() => new SqlError(state), auctions[3].Id.Value) };
        var quarantine = new InMemoryProjectionQuarantine();
        var host = TableHost.With(store, table, quarantine);

        for (var attempt = 0; attempt < 3; attempt++)
            await Should.ThrowAsync<SqlError>(() => host.CatchUp(Ct));
        (await quarantine.Load("table", 1, Ct)).ShouldBeEmpty();
        table.Refuses = static _ => null;
        await host.CatchUp(Ct);

        auctions.ShouldAllBe(a => table.Rows[a.Id.Value].Count == (int)a.Version);
    }

    [Fact]
    public void Timeouts_io_errors_and_a_missing_master_key_are_not_data_errors()
    {
        foreach (var error in new Exception[] { new MasterKeyException(), new TimeoutException(), new IOException(), new HttpRequestException(), new InvalidOperationException(), new OperationCanceledException() })
            ProjectionDataErrors.IsData(error).ShouldBeFalse(error.GetType().Name);
    }

    [Fact]
    public async Task A_new_process_waits_for_events_once_the_last_stream_is_released()
    {
        // one stream more than a batch tries, and that one is released by its own new event
        var test = ProjectionTest<AuctionRow>.Create();
        var auctions = Seed(test, 102, A);
        var bad = auctions.Take(101).Select(static a => a.Id.Value).ToHashSet();
        var table = new Table { Refuses = e => bad.Contains(e.Event.StreamId) ? new SqlError("54000") : null };
        var quarantine = new InMemoryProjectionQuarantine();
        var old = TableHost.With(test.Store!, table, quarantine, batch: 1000);
        await Should.ThrowAsync<SqlError>(() => old.CatchUp(Ct));                      // the first search finds no good one
        await old.CatchUp(Ct);
        var entries = await quarantine.Load("table", 1, Ct);
        entries.Count.ShouldBe(101);
        table.Refuses = static _ => null;
        var last = auctions.Single(a => a.Id.Value == entries[^1].Stream.Id);
        _ = last.Bid("dora", 5000m);
        Commit(test, last, A);
        var host = TableHost.With(test.Store!, table, quarantine, batch: 1000);

        var runs = 0;
        while (runs < 20 && await host.RunOnce(Ct) > 0)
            runs++;

        runs.ShouldBeLessThan(20);                                                     // 0 = nothing to do: the loop waits for the feed
        host.QuarantinedStreams.ShouldBe(0);
    }

    [Fact]
    public async Task An_error_that_hits_every_stream_stops_the_projection_and_sets_nothing_aside()
    {
        var store = Store(150, out _);
        var table = new Table { Refuses = static _ => new CryptographicException() };       // the master key is wrong
        var quarantine = new InMemoryProjectionQuarantine();
        var host = TableHost.With(store, table, quarantine, batch: 50);

        for (var attempt = 0; attempt < 12; attempt++)                                 // more attempts than the feed has pages
            await Should.ThrowAsync<CryptographicException>(() => host.RunOnce(Ct));

        host.Position.ShouldBe(GlobalPosition.Start);
        (await quarantine.Load("table", 1, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_error_that_starts_to_hit_every_stream_sets_at_most_a_streak_aside_and_then_stops()
    {
        var store = Store(90, out _);
        var table = new Table();
        var quarantine = new InMemoryProjectionQuarantine();
        var host = TableHost.With(store, table, quarantine, batch: 40);
        await host.RunOnce(Ct);
        table.Refuses = static _ => new CryptographicException();

        for (var attempt = 0; attempt < 12; attempt++)
            await Should.ThrowAsync<CryptographicException>(() => host.CatchUp(Ct));

        (await quarantine.Load("table", 1, Ct)).Count.ShouldBe(ProjectionHost.QuarantineStreak);
        host.State.ShouldBe(ProjectionState.Building);
    }

    [Fact]
    public async Task Many_broken_streams_do_not_stop_the_others()
    {
        // more than a streak and more than one search looks at, all before the first good one
        var store = Store(160, out var auctions);
        var bad = auctions.Take(150).Select(static a => a.Id.Value).ToHashSet();
        var table = new Table { Refuses = e => bad.Contains(e.Event.StreamId) ? new SqlError("54000") : null };
        var quarantine = new InMemoryProjectionQuarantine();
        var host = TableHost.With(store, table, quarantine, batch: 1000);

        await Should.ThrowAsync<SqlError>(() => host.CatchUp(Ct));                     // the first search finds no good one
        await host.CatchUp(Ct);

        host.Position.ShouldBe(await Head(store));
        (await quarantine.Load("table", 1, Ct)).Select(static q => q.Stream.Id).ShouldBe(bad, ignoreOrder: true);
        foreach (var auction in auctions.Skip(150))
            table.Rows[auction.Id.Value].Order().ShouldBe(Versions(auction));
    }

    [Fact]
    public async Task A_single_stream_alone_waits_for_the_proof_that_another_one_works()
    {
        var test = ProjectionTest<AuctionRow>.Create();
        var auctions = Seed(test, 1, A);
        var table = new Table { Refuses = Poison(static () => new SqlError("54000"), auctions[0].Id.Value) };
        var quarantine = new InMemoryProjectionQuarantine();
        var host = TableHost.With(test.Store!, table, quarantine);

        await Should.ThrowAsync<SqlError>(() => host.CatchUp(Ct));
        (await quarantine.Load("table", 1, Ct)).ShouldBeEmpty();
        var other = Seed(test, 1, B)[0];
        await host.CatchUp(Ct);

        table.Rows[other.Id.Value].ShouldBe(Versions(other));
        (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem().Stream.Id.ShouldBe(auctions[0].Id.Value);
    }

    [Fact]
    public async Task Later_events_of_a_quarantined_stream_wait_and_a_redrive_applies_all_in_order()
    {
        var test = ProjectionTest<AuctionRow>.Create();
        var auctions = Seed(test, 4, A);
        var bad = auctions[1];                                                         // opened, one bid
        var broken = true;
        var table = new Table { Refuses = e => broken && e.Event.StreamId == bad.Id.Value && e.Event.Event.Version == 2 ? new SqlError("22021") : null };
        var (quarantine, log) = (new InMemoryProjectionQuarantine(), new EventLog());
        var host = TableHost.With(test.Store!, table, quarantine, log: log);
        await host.CatchUp(Ct);
        bad.Bid("dora", 500m).IsSuccess.ShouldBeTrue();
        Commit(test, bad, A);
        var last = Seed(test, 1, B)[0];
        await host.CatchUp(Ct);

        host.Position.ShouldBe(await Head(test.Store!));
        table.Rows[last.Id.Value].ShouldBe(Versions(last));
        table.Rows[bad.Id.Value].ShouldBe([1]);                                        // never version 3 without version 2
        IDeadLetterSource letters = quarantine;
        var item = (await letters.List(new DeadLetterQuery { Tenant = A, Name = "table v1" }, Ct)).Items.ShouldHaveSingleItem();
        item.Kind.ShouldBe(DeadLetterKinds.Projections);
        item.Subject.ShouldStartWith($"{Auction.StreamType}/{bad.Id.Value}/");
        item.Attempts.ShouldBeGreaterThan(1);                                          // it was tried again when version 3 came

        (await letters.Redrive(item.Id, "ops", Ct)).ShouldBeTrue();
        (await letters.Redrive(item.Id, "ops", Ct)).ShouldBeFalse("it is requested already");
        await host.CatchUp(Ct);                                                        // still broken
        table.Rows[bad.Id.Value].ShouldBe([1]);
        log.Events.ShouldContain(12007);

        broken = false;
        (await letters.Redrive(item.Id, "ops", Ct)).ShouldBeTrue();
        await host.CatchUp(Ct);

        table.Rows[bad.Id.Value].ShouldBe([1, 2, 3]);
        host.QuarantinedStreams.ShouldBe(0);
        (await quarantine.Load("table", 1, Ct)).ShouldBeEmpty();
        log.Events.ShouldContain(12006);
    }

    [Fact]
    public async Task A_discarded_stream_is_not_reported_but_stays_aside()
    {
        var test = ProjectionTest<AuctionRow>.Create();
        var auctions = Seed(test, 4, A);
        var bad = auctions[1];
        var table = new Table { Refuses = Poison(static () => new SqlError("22021"), bad.Id.Value) };
        var quarantine = new InMemoryProjectionQuarantine();
        IDeadLetterSource letters = quarantine;
        await TableHost.With(test.Store!, table, quarantine).CatchUp(Ct);
        var id = (await letters.List(new DeadLetterQuery(), Ct)).Items.ShouldHaveSingleItem().Id;

        (await letters.Discard(id, "ops", Ct)).ShouldBeTrue();
        bad.Bid("dora", 500m).IsSuccess.ShouldBeTrue();
        Commit(test, bad, A);
        var host = TableHost.With(test.Store!, table, quarantine);                     // a restart
        await host.CatchUp(Ct);

        (await letters.List(new DeadLetterQuery(), Ct)).Items.ShouldBeEmpty();
        (await quarantine.Count(Ct)).ShouldBeEmpty();
        host.QuarantinedStreams.ShouldBe(1);
        table.Rows.ShouldNotContainKey(bad.Id.Value);
        table.Refuses = static _ => null;
        (await letters.Redrive(id, "ops", Ct)).ShouldBeTrue();
        await host.CatchUp(Ct);
        table.Rows[bad.Id.Value].ShouldBe(Versions(bad));
    }

    [Fact]
    public async Task A_crash_after_the_record_and_before_the_checkpoint_loses_nothing()
    {
        var store = Store(6, out var auctions);
        var bad = auctions[2];
        var table = new Table { Refuses = Poison(static () => new SqlError("54000"), bad.Id.Value) };
        var quarantine = new InMemoryProjectionQuarantine();
        var host = TableHost.With(store, table, quarantine);
        host.OnWrite = () =>
        {
            if (host.QuarantinedStreams > 0)
                throw new IOException("the process stops here");
        };
        await Should.ThrowAsync<IOException>(() => host.CatchUp(Ct));
        (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem();

        await TableHost.With(store, table, quarantine).CatchUp(Ct);

        foreach (var auction in auctions.Where(a => a != bad))
            table.Rows[auction.Id.Value].ShouldBe(Versions(auction));
        (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_runner_that_lost_its_place_sets_nothing_aside()
    {
        var store = Store(6, out var auctions);
        var bad = auctions[4];
        var old = new Table { Refuses = Poison(static () => new SqlError("54000"), bad.Id.Value) };
        var quarantine = new InMemoryProjectionQuarantine();
        var host = TableHost.With(store, old, quarantine);
        var head = await Head(store);
        old.Refuses = e =>
        {
            if (e.Event.StreamId != bad.Id.Value)
                return null;
            old.Checkpoint = new ProjectionCheckpoint(head, ProjectionState.Current);  // another runner, with fixed code, passed it meanwhile
            return new SqlError("54000");
        };

        await host.CatchUp(Ct);

        (await quarantine.Load("table", 1, Ct)).ShouldBeEmpty();
        host.Conflicts.ShouldBeGreaterThan(0);
        host.Position.ShouldBe(head);
    }

    [Fact]
    public async Task A_new_version_of_the_projection_starts_with_every_stream()
    {
        var store = Store(6, out var auctions);
        var quarantine = new InMemoryProjectionQuarantine();
        await TableHost.With(store, new Table { Refuses = Poison(static () => new SqlError("54000"), auctions[2].Id.Value) }, quarantine).CatchUp(Ct);
        var fixedTable = new Table();

        await TableHost.With(store, fixedTable, quarantine, version: 2).CatchUp(Ct);

        auctions.ShouldAllBe(a => fixedTable.Rows[a.Id.Value].Count == (int)a.Version);
        (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_search_for_a_stream_that_works_reads_again_when_another_runner_moved_the_checkpoint()
    {
        var store = Store(6, out var auctions);
        var table = new Table { Refuses = Poison(static () => new SqlError("54000"), auctions[0].Id.Value) };   // the first stream: only a probe tells that others work
        var quarantine = new InMemoryProjectionQuarantine();
        var (one, two) = (TableHost.With(store, table, quarantine), TableHost.With(store, table, quarantine));
        var writes = 0;
        one.OnWrite = () =>
        {
            if (++writes == 2)                                                         // the batch failed; before the next write the other runner does all of it
                two.CatchUp(Ct).GetAwaiter().GetResult();
        };

        await one.CatchUp(Ct);

        one.Position.ShouldBe(await Head(store));
        one.Conflicts.ShouldBeGreaterThan(0);
        (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem().Stream.Id.ShouldBe(auctions[0].Id.Value);
        foreach (var auction in auctions.Skip(1))
            table.Rows[auction.Id.Value].ShouldBe(Versions(auction));
    }

    [Fact]
    public async Task Without_a_quarantine_the_projection_waits_as_before()
    {
        var store = Store(6, out var auctions);
        var table = new Table { Refuses = Poison(static () => new SqlError("54000"), auctions[2].Id.Value) };
        var host = TableHost.With(store, table, null);

        await Should.ThrowAsync<SqlError>(() => host.CatchUp(Ct));

        host.Position.ShouldBe(GlobalPosition.Start);
    }

    [Fact]
    public async Task The_in_memory_read_models_register_one_quarantine_for_hosts_dead_letters_and_signals()
    {
        var services = new ServiceCollection();
        var json = new JsonSerializerOptions(TestJson.Default.Options);
        new TarolBuilder(services, json, new EventCodec(json).Add<Auction>())
            .UseInMemoryStore().UseInMemoryReadModels().UseInMemoryReadModels().AddProjections(static p => p.Add<AuctionRow>());
        await using var provider = services.BuildServiceProvider();

        var quarantine = provider.GetRequiredService<IProjectionQuarantine>();
        provider.GetRequiredService<ProjectionHost<AuctionRow>>().Quarantine.ShouldBeSameAs(quarantine);
        provider.GetServices<IDeadLetterSource>().Where(static s => s.Kind == DeadLetterKinds.Projections).ShouldHaveSingleItem().ShouldBeSameAs(quarantine);
        provider.GetServices<OperationsSignal>().Count(static s => s.Name == OperationsSignals.ProjectionsQuarantined).ShouldBe(1);
    }

    private static async Task<InMemoryAggregateStore> SetAside(int streams, Table table, InMemoryProjectionQuarantine quarantine, List<Auction> auctions)
    {
        var store = Store(streams + 1, out var seeded);
        auctions.AddRange(seeded);
        var good = seeded[^1].Id.Value;
        table.Refuses = e => e.Event.StreamId == good ? null : new JsonException();     // a runner that does not know what new code writes
        var host = TableHost.With(store, table, quarantine, batch: 1000);
        if (streams > ProjectionHost.ProbeStreams)
            await Should.ThrowAsync<JsonException>(() => host.CatchUp(Ct));             // the first search ends before the good one
        await host.CatchUp(Ct);
        return store;
    }

    [Fact]
    public async Task A_process_with_the_fix_applies_every_stream_an_older_one_set_aside_without_a_redrive()
    {
        var (table, quarantine, auctions) = (new Table(), new InMemoryProjectionQuarantine(), new List<Auction>());
        var streams = ProjectionHost.RetriesPerBatch + 20;                             // more than one batch tries
        var store = await SetAside(streams, table, quarantine, auctions);
        (await quarantine.Load("table", 1, Ct)).Count.ShouldBe(streams);
        table.Refuses = static _ => null;

        var host = TableHost.With(store, table, quarantine);
        await host.CatchUp(Ct);

        auctions.ShouldAllBe(a => table.Rows[a.Id.Value].Count == (int)a.Version);
        (await quarantine.Load("table", 1, Ct)).ShouldBeEmpty();
        host.QuarantinedStreams.ShouldBe(0);
    }

    [Fact]
    public async Task A_new_process_tries_a_stream_it_cannot_apply_once_and_leaves_the_record_as_it_was()
    {
        var (table, quarantine) = (new Table(), new InMemoryProjectionQuarantine());
        var store = await SetAside(1, table, quarantine, []);
        var before = (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem();
        var (refuses, tries) = (table.Refuses, 0);
        table.Refuses = e =>
        {
            var error = refuses(e);
            tries += error is null ? 0 : 1;
            return error;
        };

        var host = TableHost.With(store, table, quarantine);
        for (var i = 0; i < 5; i++)
            await host.CatchUp(Ct);

        tries.ShouldBe(1);
        (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem().ShouldBe(before);
    }

    [Fact]
    public async Task A_runner_behind_the_one_that_set_a_stream_aside_does_not_release_it()
    {
        // without a gate: the other runner recorded the stream and has not committed yet, or this one has read an older checkpoint
        var store = Store(6, out var auctions);
        var bad = auctions[2];
        var table = new Table { Refuses = Poison(static () => new SqlError("54000"), bad.Id.Value) };
        var quarantine = new InMemoryProjectionQuarantine();
        var one = TableHost.With(store, table, quarantine);
        var records = new List<int>();
        one.OnWrite = () =>
        {
            if (one.QuarantinedStreams == 0 || records.Count > 0)
                return;
            records.Add(0);
            var two = TableHost.With(store, table, quarantine);                        // starts between the record and the checkpoint
            two.OnWrite = () => records.Add(quarantine.Load("table", 1, Ct).AsTask().GetAwaiter().GetResult().Count);
            two.RunOnce(Ct).GetAwaiter().GetResult();
        };

        await one.CatchUp(Ct);

        records.Skip(1).ShouldAllBe(static count => count == 1);
        records.Count.ShouldBeGreaterThan(1);
        (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem().Stream.Id.ShouldBe(bad.Id.Value);
    }

    [Fact]
    public async Task The_search_for_proof_never_applies_a_released_stream_out_of_order()
    {
        var test = ProjectionTest<AuctionRow>.Create();
        var refused = new HashSet<Guid>();
        Auction New(string name, Tarol.Options.Option<Tarol.StronglyTypedId.Id<Tarol.Kernel.ITenant>> tenant)
        {
            var auction = Auction.Open(name, name, Now.AddDays(1), Now);
            Commit(test, auction, tenant);
            return auction;
        }
        var stream = New("released", A);
        void Bid(decimal amount)
        {
            stream.Bid("dora", amount).IsSuccess.ShouldBeTrue();
            Commit(test, stream, A);
        }
        var broken = true;
        var table = new Table
        {
            Refuses = e => refused.Contains(e.Event.StreamId) || (broken && e.Event.StreamId == stream.Id.Value && e.Event.Event.Version == 2) ? new SqlError("54000") : null,
        };
        var quarantine = new InMemoryProjectionQuarantine();
        _ = New("good", B);
        Bid(1m);
        await TableHost.With(test.Store!, table, quarantine, batch: 2).CatchUp(Ct);
        (await quarantine.Load("table", 1, Ct)).ShouldHaveSingleItem();
        refused.Add(New("refused 1", A).Id.Value);
        Bid(2m);
        refused.Add(New("refused 2", A).Id.Value);
        Bid(3m);
        _ = New("proof", B);
        var host = TableHost.With(test.Store!, table, quarantine, batch: 2);           // a restart
        await Should.ThrowAsync<SqlError>(() => host.CatchUp(Ct));                     // the first page of the search has no proof

        broken = false;
        IDeadLetterSource letters = quarantine;
        (await letters.Redrive((await letters.List(new DeadLetterQuery(), Ct)).Items.ShouldHaveSingleItem().Id, "ops", Ct)).ShouldBeTrue();
        for (var attempt = 0; attempt < 5 && host.Position != await Head(test.Store!); attempt++)
        {
            try
            {
                await host.CatchUp(Ct);
            }
            catch (SqlError)
            {
                // the search goes on with the next attempt
            }
        }

        host.Position.ShouldBe(await Head(test.Store!));
        table.Rows[stream.Id.Value].ShouldBe([1, 2, 3, 4]);
    }
}
