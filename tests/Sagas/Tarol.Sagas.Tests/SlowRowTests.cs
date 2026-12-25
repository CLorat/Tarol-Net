using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.Testing.Metrics;

namespace Tarol.Sagas.Tests;

/// <summary>A row that takes long (an effect whose service does not answer) holds up neither the rows claimed with it nor the host.</summary>
public sealed class SlowRowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Rows of an opened auction: <c>hangs</c> (until the test lets it go, or for <see cref="Takes"/>; one per bid too) and <c>quick</c>.
    /// </summary>
    private sealed class Rows : IOutboxRowHandler
    {
        private static readonly string[] Both = ["hangs", "quick"];
        private static readonly string[] Hangs = ["hangs"];
        private int _hanging;
        private int _most;

        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<Guid> Quick { get; } = new();
        public ConcurrentQueue<Guid> Answered { get; } = new();
        public ConcurrentQueue<long> Versions { get; } = new();
        public TimeSpan? Takes { get; init; }
        public int Hanging => Volatile.Read(ref _hanging);
        public int MostAtOnce => Volatile.Read(ref _most);

        public IReadOnlyList<string> Names => Both;
        public ReadOnlySpan<string> ReactionsTo(DomainEvent domainEvent) => domainEvent is Auction.Opened ? Both : domainEvent is Bid.Placed ? Hangs : ReadOnlySpan<string>.Empty;
        public DateTimeOffset? DueAt(DomainEvent domainEvent, string reaction) => null;
        public bool IsScheduled(string reaction) => false;
        public string ActivityName(string reaction) => reaction;

        public async ValueTask<Result<ChangeOutcome>> Run(ChangePipeline pipeline, string reaction, RecordedEvent recorded, CancellationToken cancellationToken)
        {
            if (reaction == "hangs")
            {
                var now = Interlocked.Increment(ref _hanging);
                for (int most; now > (most = Volatile.Read(ref _most));)
                    _ = Interlocked.CompareExchange(ref _most, now, most);
                try
                {
                    await (Takes is { } takes ? Task.Delay(takes, cancellationToken) : Answer.Task.WaitAsync(cancellationToken));
                }
                finally
                {
                    _ = Interlocked.Decrement(ref _hanging);
                }
                Answered.Enqueue(recorded.StreamId);
                Versions.Enqueue(recorded.Event.Version);
            }
            else
                Quick.Enqueue(recorded.StreamId);
            return new ChangeOutcome(recorded.StreamId, recorded.Event.Version, 0);
        }
    }

    private static (InMemoryAggregateStore Store, ChangePipeline Pipeline, OperationContext Alice) Setup(Rows rows)
    {
        var store = new InMemoryAggregateStore(TimeProvider.System, new InMemoryStoreOptions { StateOptions = AppJson.Default.Options, Reactions = rows });
        return (store, new ChangePipeline(store, TimeProvider.System), OperationContext.Start(Actor.User("alice"), Option.None, TimeProvider.System));
    }

    private static async Task Open(InMemoryAggregateStore store, OperationContext alice, int auctions)
    {
        for (var i = 0; i < auctions; i++)
            (await store.Append(Auction.Create("alice", 100, TimeProvider.System.GetUtcNow()), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
    }

    private static async Task<bool> Within(TimeSpan time, Func<bool> done)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < time; await Task.Delay(20, Ct))
            if (done())
                return true;
        return done();
    }

    private static async Task Running(IOutbox outbox, Rows rows, ChangePipeline pipeline, Func<Task> test, Action<ReactionOptions>? configure = null, IMeterFactory? meters = null)
    {
        var options = new ReactionOptions();
        configure?.Invoke(options);
        var host = new ReactionHost(outbox, rows, pipeline, TimeProvider.System, options, meters: meters);
        await host.StartAsync(Ct);
        try
        {
            await test();
        }
        finally
        {
            rows.Answer.TrySetResult();
            await host.StopAsync(Ct);
        }
    }

    [Theory]
    [InlineData(1)]                                                                     // one call hangs: what was claimed with it waited
    [InlineData(40)]                                                                    // more than there are workers: everything waited
    public async Task Calls_that_do_not_answer_hold_up_nothing_else(int calls)
    {
        var rows = new Rows();
        var (store, pipeline, alice) = Setup(rows);
        await Open(store, alice, calls);

        await Running(store.Outbox, rows, pipeline, async () =>
        {
            (await Within(TimeSpan.FromSeconds(8), () => rows.Quick.Count == calls)).ShouldBeTrue($"{rows.Quick.Count} of {calls} quick rows ran");
            await Open(store, alice, 1);                                                // and one that commits meanwhile
            (await Within(TimeSpan.FromSeconds(3), () => rows.Quick.Count == calls + 1)).ShouldBeTrue("a new row waits");
            rows.MostAtOnce.ShouldBeLessThanOrEqualTo(4);                               // as many as workers, no more: the service is not flooded

            rows.Answer.TrySetResult();                                                 // the service answers again: what waited is done
            (await Within(TimeSpan.FromSeconds(8), () => rows.Answered.Count == calls + 1)).ShouldBeTrue($"{rows.Answered.Count} of {calls + 1} calls were made");
            (await Within(TimeSpan.FromSeconds(3), () => store.Outbox.Pending(Ct).Result == 0)).ShouldBeTrue("a row is left");
        });

        rows.Answered.Distinct().Count().ShouldBe(calls + 1);                           // each once
    }

    [Fact]
    public async Task A_slow_call_that_works_runs_as_many_at_once_as_there_are_workers()
    {
        // before, four workers made four calls at once: setting them apart must not make a slow service slower
        var rows = new Rows { Takes = TimeSpan.FromMilliseconds(400) };
        var (store, pipeline, alice) = Setup(rows);
        await Open(store, alice, 24);
        using var meters = new Measurements();
        var clock = Stopwatch.StartNew();

        await Running(store.Outbox, rows, pipeline, async () => (await Within(TimeSpan.FromSeconds(20), () => rows.Answered.Count == 24)).ShouldBeTrue(),
            meters: meters);

        rows.MostAtOnce.ShouldBe(4);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(6));                        // 24 × 0.4 s / 4 = 2.4 s
        var beside = meters.Of("tarol.reactions.slow");
        beside.ShouldNotBeEmpty();
        beside.ShouldAllBe(m => m.Unit == "{row}" && (string)m.Tags["tarol.reaction"]! == "hangs" && m.Tags.Count == 1);
        beside.Sum(m => m.Value).ShouldBe(0);                                           // each that began has ended
    }

    [Fact]
    public async Task One_streams_rows_still_reach_a_slow_reaction_one_at_a_time_in_order()
    {
        var rows = new Rows { Takes = TimeSpan.FromMilliseconds(300) };
        var (store, pipeline, alice) = Setup(rows);
        var auction = Auction.Create("alice", 100, TimeProvider.System.GetUtcNow());
        for (var bid = 1; bid <= 4; bid++)
            _ = auction.PlaceBid("bob", 100 + bid, TimeProvider.System.GetUtcNow()).GetValueOrThrow();
        (await store.Append(auction, 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();

        await Running(store.Outbox, rows, pipeline, async () => (await Within(TimeSpan.FromSeconds(10), () => rows.Versions.Count == 5)).ShouldBeTrue());

        rows.Versions.ShouldBe([1, 2, 3, 4, 5]);
        rows.MostAtOnce.ShouldBe(1);
    }

    /// <summary>A store of one's own, from before <see cref="OutboxClaim"/>: it claims whatever is due.</summary>
    private sealed class OlderOutbox(IOutbox inner) : IOutbox
    {
        private int _claims;

        public int Claims => Volatile.Read(ref _claims);

        public Task<IReadOnlyList<OutboxRow>> Claim(int max, TimeSpan lease, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref _claims);
            return inner.Claim(max, lease, cancellationToken);
        }

        public Task<bool> Complete(OutboxRow row, CancellationToken cancellationToken) => inner.Complete(row, cancellationToken);
        public Task<bool> Release(OutboxRow row, CancellationToken cancellationToken) => inner.Release(row, cancellationToken);
        public Task<bool> Extend(OutboxRow row, TimeSpan lease, CancellationToken cancellationToken) => inner.Extend(row, lease, cancellationToken);
        public Task<bool> Retry(OutboxRow row, DateTimeOffset retryAt, string reason, CancellationToken cancellationToken) => inner.Retry(row, retryAt, reason, cancellationToken);
        public Task<bool> Bury(OutboxRow row, string reason, CancellationToken cancellationToken) => inner.Bury(row, reason, cancellationToken);
        public Task<IReadOnlyList<DeadLetter>> DeadLetters(int max, CancellationToken cancellationToken) => inner.DeadLetters(max, cancellationToken);
        public Task<IReadOnlyList<DeadLetter>> DeadLetters(DeadLetterQuery query, CancellationToken cancellationToken) => inner.DeadLetters(query, cancellationToken);
        public Task<bool> Discard(long id, CancellationToken cancellationToken) => inner.Discard(id, cancellationToken);
        public Task<Option<DateTimeOffset>> OldestDue(CancellationToken cancellationToken) => inner.OldestDue(cancellationToken);
        public Task<bool> Redrive(long id, CancellationToken cancellationToken) => inner.Redrive(id, cancellationToken);
        public Task<long> Pending(CancellationToken cancellationToken) => inner.Pending(cancellationToken);
        public Task WaitForRows(TimeSpan timeout, CancellationToken cancellationToken) => inner.WaitForRows(timeout, cancellationToken);
    }

    [Fact]
    public async Task A_store_that_cannot_leave_a_reaction_out_gets_its_rows_back_and_is_not_asked_without_a_pause()
    {
        var rows = new Rows();
        var (store, pipeline, alice) = Setup(rows);
        await Open(store, alice, 20);
        var outbox = new OlderOutbox(store.Outbox);

        await Running(outbox, rows, pipeline, async () =>
        {
            (await Within(TimeSpan.FromSeconds(8), () => rows.Quick.Count == 20)).ShouldBeTrue($"{rows.Quick.Count} of 20 quick rows ran");
            var before = outbox.Claims;
            await Task.Delay(1000, Ct);
            (outbox.Claims - before).ShouldBeLessThan(80);                              // four workers, one claim per 100 ms each: 40
            (await store.Outbox.DeadLetters(10, Ct)).ShouldBeEmpty();
        });
    }

    [Fact]
    public async Task Stopping_the_host_stops_the_slow_rows_and_leaves_them_to_their_lease()
    {
        var rows = new Rows();
        var (store, pipeline, alice) = Setup(rows);
        await Open(store, alice, 2);
        var host = new ReactionHost(store.Outbox, rows, pipeline, TimeProvider.System, new ReactionOptions());
        await host.StartAsync(Ct);
        (await Within(TimeSpan.FromSeconds(8), () => rows.Quick.Count == 2 && rows.Hanging == 2)).ShouldBeTrue();
        var clock = Stopwatch.StartNew();

        await host.StopAsync(Ct);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        rows.Hanging.ShouldBe(0);                                                       // none goes on after the host
        rows.Answered.ShouldBeEmpty();
        (await store.Outbox.Pending(Ct)).ShouldBe(2);                                   // no verdict: they come back
    }

    [Fact]
    public async Task Without_a_limit_a_worker_waits_for_its_row()
    {
        var rows = new Rows();
        var (store, pipeline, alice) = Setup(rows);
        await Open(store, alice, 1);

        await Running(store.Outbox, rows, pipeline, async () =>
        {
            (await Within(TimeSpan.FromSeconds(8), () => rows.Hanging == 1)).ShouldBeTrue();
            await Task.Delay(700, Ct);
            rows.Quick.ShouldBeEmpty();                                                 // claimed with it by the only worker
        }, o => (o.Workers, o.SlowAfter) = (1, Timeout.InfiniteTimeSpan));
    }

    [Fact]
    public void Slow_names_share_the_places_and_the_one_with_the_fewest_is_next()
    {
        var slow = new SlowRows(each: 2, all: 3);
        (slow.Start("a"), slow.Start("b"), slow.Start("c"), slow.Start("quick")).ShouldBe((true, true, true, true));
        slow.Apart().ShouldBeEmpty();
        (slow.StepBeside("a"), slow.StepBeside("b"), slow.StepBeside("c")).ShouldBe((true, true, true));
        slow.Apart().ShouldBe(["a", "b", "c"], ignoreOrder: true);
        (slow.Start("a"), slow.StartBeside("a", 9), slow.Slow().Length).ShouldBe((false, 0, 0));    // three run beside the workers: no more
        slow.StepBeside("quick").ShouldBeFalse();                                       // its worker has to stay with it
        slow.End("quick", beside: false, slow: true);

        slow.End("a", beside: true, slow: true);
        slow.Slow()[..2].ShouldBe(["a", "quick"], ignoreOrder: true);                   // none of theirs runs
        slow.StartBeside("quick", 9).ShouldBe(1);                                       // two each, but three together
        slow.End("quick", beside: true, slow: false);                                   // it answered quickly: like any other again
        slow.Apart().ShouldBe(["a", "b", "c"], ignoreOrder: true);

        slow.End("b", beside: true, slow: true);
        slow.StartBeside("a", 9).ShouldBe(2);
        slow.GiveBack("a", 1);                                                          // one row was found
        slow.End("a", beside: true, slow: true);
        slow.Apart().ShouldContain("a");                                                // still slow, though none of its rows runs
        slow.GiveBack("a", slow.StartBeside("a", 9));                                   // and there is none left
        slow.Apart().ShouldBe(["b", "c"], ignoreOrder: true);
    }

    [Fact]
    public void Rows_that_already_run_may_all_step_beside_and_no_new_one_starts()
    {
        var slow = new SlowRows(each: 4, all: 16);
        for (var worker = 0; worker < 4; worker++)
            slow.Start("a").ShouldBeTrue();
        slow.StepBeside("a").ShouldBeTrue();
        slow.StartBeside("a", 9).ShouldBe(0);                                           // the other three workers are with it still
        (slow.StepBeside("a"), slow.StepBeside("a"), slow.StepBeside("a")).ShouldBe((true, true, true));

        slow.End("a", beside: true, slow: false);                                       // one is quick while three still hang
        slow.Apart().ShouldBeEmpty();
        for (var worker = 0; worker < 4; worker++)
            slow.Start("a").ShouldBeTrue();                                             // so all workers may take one, and all hang
        for (var worker = 0; worker < 4; worker++)
            slow.StepBeside("a").ShouldBeTrue();
        (slow.Start("a"), slow.StartBeside("a", 9)).ShouldBe((false, 0));
    }

    [Fact]
    public async Task The_end_of_a_row_beside_the_workers_is_announced()
    {
        var slow = new SlowRows(1, 4);
        _ = slow.StartBeside("a", 1);
        var left = slow.Left;
        left.IsCompleted.ShouldBeFalse();
        slow.End("a", beside: true, slow: true);
        await left.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        slow.Left.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task With_no_place_left_a_worker_stays_with_its_row_and_hands_the_others_back()
    {
        // as when too many effects are slow at once: no place for one more
        var rows = new Rows();
        var (store, pipeline, alice) = Setup(rows);
        await Open(store, alice, 1);
        var slow = new SlowRows(each: 1, all: 0);
        var outbox = store.Outbox;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var options = new ReactionOptions { SlowAfter = TimeSpan.FromMilliseconds(50) };
        var first = new ReactionWorker(outbox, rows, pipeline, TimeProvider.System, options) { Slow = slow }.Run(stop.Token);
        (await Within(TimeSpan.FromSeconds(5), () => rows.Hanging == 1 && slow.Apart().Length == 1)).ShouldBeTrue();

        var second = new ReactionWorker(outbox, rows, pipeline, TimeProvider.System, options) { Slow = slow }.Run(stop.Token);

        (await Within(TimeSpan.FromSeconds(5), () => rows.Quick.Count == 1)).ShouldBeTrue("the row behind it waits for its worker");
        await stop.CancelAsync();
        await Task.WhenAll(first, second);
    }
}
