using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Tarol.Persistence;
using static Tarol.Queries.Tests.Fixtures;

namespace Tarol.Queries.Tests;

/// <summary>
/// A feed may know a commit and leave it out for a while (PostgreSQL: while an older transaction is open): when a projection is
/// current then, and how soon the running host has the row (queries.md §35).
/// </summary>
public sealed class HeldBackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The events of <paramref name="inner"/>, those after <see cref="Open"/> held back.</summary>
    private sealed class HeldFeed(IEventFeed inner) : IEventFeed
    {
        private int _heads;
        private int _reads;

        /// <summary>The last position shown; <see langword="null"/> = all.</summary>
        public GlobalPosition? Open { get; set; }

        /// <summary>Another answer than the newest event: its stream was deleted.</summary>
        public GlobalPosition? Newest { get; set; }

        public Action? BeforeHead { get; set; }

        public int Heads => Volatile.Read(ref _heads);

        public int Reads => Volatile.Read(ref _reads);

        public async IAsyncEnumerable<PositionedEvent> ReadAll(GlobalPosition after, int limit, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var open = Open;
            await foreach (var e in inner.ReadAll(after, limit, cancellationToken))
                if (!(e.Position > open))
                    yield return e;
            Interlocked.Increment(ref _reads);
        }

        public ValueTask<GlobalPosition> Head(CancellationToken cancellationToken)
        {
            BeforeHead?.Invoke();
            Interlocked.Increment(ref _heads);
            return Newest is { } newest ? ValueTask.FromResult(newest) : inner.Head(cancellationToken);
        }
    }

    /// <summary>A clock that stands still and whose delays end at once, and what they were.</summary>
    private sealed class HastyClock : TimeProvider
    {
        private long _now;

        public override long GetTimestamp() => Volatile.Read(ref _now);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _now, by.Ticks * TimestampFrequency / TimeSpan.TicksPerSecond);

        public ConcurrentQueue<TimeSpan> Delays { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime <= TimeSpan.Zero)
                return base.CreateTimer(callback, state, dueTime, period);
            Delays.Enqueue(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    /// <summary>A gate that can be lost once: the next question for it is refused, the one after is not.</summary>
    private sealed class LosableGate : IProjectionGate, IProjectionGateLease
    {
        private int _lost;

        public TimeSpan RetryEvery => TimeSpan.FromSeconds(3);

        public void Lose() => Volatile.Write(ref _lost, 2);

        public ValueTask<IProjectionGateLease?> TryEnter(string name, int version, CancellationToken cancellationToken)
            => ValueTask.FromResult(Interlocked.CompareExchange(ref _lost, 0, 1) == 1 ? null : (IProjectionGateLease?)this);

        public ValueTask<bool> Held(CancellationToken cancellationToken) => ValueTask.FromResult(Interlocked.CompareExchange(ref _lost, 1, 2) != 2);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A signal that ends a wait only when told to.</summary>
    private sealed class Words(bool notifies = true) : IFeedSignal
    {
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waits;

        public bool Notifies => notifies;

        public int Waits => Volatile.Read(ref _waits);

        public async ValueTask Wait(TimeSpan max, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _waits);
            await Volatile.Read(ref _next).Task.WaitAsync(cancellationToken);
        }

        public void Fire() => Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private static ProjectionTest<AuctionRow> Store(int auctions)
    {
        var store = ProjectionTest<AuctionRow>.Create();
        for (var i = 0; i < auctions; i++)
            Commit(store);
        return store;
    }

    private static void Commit(ProjectionTest<AuctionRow> store) => store.Given(Auction.Open("ada", "Lot", Now.AddDays(1), Now), A);

    private static Task<GlobalPosition> Newest(ProjectionTest<AuctionRow> store) => store.Store!.Head(Ct).AsTask();

    private static async Task Until(Func<bool> reached)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!reached() && TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
            await Task.Delay(5, Ct);
        reached().ShouldBeTrue();
    }

    [Fact]
    public async Task A_projection_is_building_until_it_has_what_the_feed_held_back()
    {
        var store = Store(2);
        var feed = new HeldFeed(store.Store!) { Open = await Newest(store) };
        Commit(store);
        var test = ProjectionTest<AuctionRow>.Over(feed);

        await test.CatchUp();
        (test.Host.Position, test.Host.State).ShouldBe((feed.Open.Value, ProjectionState.Building));
        await test.CatchUp();
        test.Host.State.ShouldBe(ProjectionState.Building);
        feed.Open = null;                                                                   // the transaction ends
        await test.CatchUp();

        test.Host.State.ShouldBe(ProjectionState.Current);
        (await test.ReadModels.Checkpoint(Ct)).State.ShouldBe(ProjectionState.Current);
        test.Rows(A).Count.ShouldBe(3);
    }

    [Fact]
    public async Task A_projection_becomes_current_while_newer_commits_are_always_held_back()
    {
        var store = Store(1);
        var feed = new HeldFeed(store.Store!) { Open = GlobalPosition.Start };
        var test = ProjectionTest<AuctionRow>.Over(feed);
        await test.CatchUp();
        test.Host.State.ShouldBe(ProjectionState.Building);

        feed.Open = await Newest(store);
        Commit(store);                                                                      // the writer never stops
        await test.CatchUp();
        test.Host.State.ShouldBe(ProjectionState.Current);
        var asked = feed.Heads;
        Commit(store);
        await test.CatchUp();

        test.Host.State.ShouldBe(ProjectionState.Current);                                  // it never goes back …
        feed.Heads.ShouldBe(asked);                                                         // … and does not ask any more
    }

    [Fact]
    public async Task Events_held_back_and_then_deleted_do_not_keep_a_projection_building()
    {
        var store = Store(1);
        var feed = new HeldFeed(store.Store!) { Open = await Newest(store) };
        Commit(store);
        var test = ProjectionTest<AuctionRow>.Over(feed);
        await test.CatchUp();
        test.Host.State.ShouldBe(ProjectionState.Building);

        feed.Newest = feed.Open;                                                            // the stream of the newest event is gone
        await test.CatchUp();

        test.Host.State.ShouldBe(ProjectionState.Current);
    }

    [Fact]
    public async Task A_commit_between_the_read_and_the_question_is_read_by_the_same_catch_up()
    {
        var store = Store(0);
        var feed = new HeldFeed(store.Store!);
        feed.BeforeHead = () =>
        {
            feed.BeforeHead = null;
            Commit(store);
        };
        var test = ProjectionTest<AuctionRow>.Over(feed);

        await test.CatchUp();

        test.Host.State.ShouldBe(ProjectionState.Current);
        test.Rows(A).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_row_with_copies_is_not_current_before_the_events_held_back_from_both()
    {
        var store = ProjectionTest<ComponentRow>.Create();
        var system = SoftwareSystem.Create("CRM");
        store.Given(system);
        var feed = new HeldFeed(store.Store!) { Open = await store.Store!.Head(Ct) };
        var test = ProjectionTest<ComponentRow>.Over(feed);
        await test.Referenced[0].CatchUp(Ct);                                               // the systems are current already
        store.Given(Component.Add("crm-api", system.Id.Value));
        await test.Host.CatchUp(Ct);
        test.Host.State.ShouldBe(ProjectionState.Building);

        feed.Open = null;
        await test.Host.CatchUp(Ct);                                                        // it may not read past the systems, which have not moved yet
        test.Host.State.ShouldBe(ProjectionState.Building);
        await test.CatchUp();

        test.Host.State.ShouldBe(ProjectionState.Current);
        test.Rows().Single().SystemName.ShouldBe("CRM");
    }

    [Fact]
    public async Task A_new_row_with_copies_is_not_current_while_the_row_it_copies_from_lags_and_events_are_held_back()
    {
        var store = ProjectionTest<ComponentRow>.Create();
        var system = SoftwareSystem.Create("CRM");
        store.Given(system);
        var feed = new HeldFeed(store.Store!);
        var test = ProjectionTest<ComponentRow>.Over(feed);
        await test.Referenced[0].CatchUp(Ct);                                               // the systems are current …
        store.Given(Component.Add("crm-api", system.Id.Value));                             // … and have not read this one yet
        feed.Open = await store.Store!.Head(Ct);
        store.Given(Component.Add("crm-ui", system.Id.Value));

        await test.Host.CatchUp(Ct);
        test.Host.State.ShouldBe(ProjectionState.Building);
        await test.CatchUp();
        (test.Rows().Count, test.Host.State).ShouldBe((1, ProjectionState.Building));
        feed.Open = null;
        await test.CatchUp();

        (test.Rows().Count, test.Host.State).ShouldBe((2, ProjectionState.Current));
    }

    [Fact]
    public async Task A_second_runner_that_still_builds_does_not_take_a_current_projection_back()
    {
        var store = Store(1);
        var one = await Newest(store);
        var feed = new HeldFeed(store.Store!) { Open = one };
        Commit(store);
        var two = await Newest(store);
        Commit(store);
        var test = ProjectionTest<AuctionRow>.Over(feed);
        using var other = new ProjectionHost<AuctionRow>(feed, test.ReadModels);
        await test.Host.RunOnce(Ct);
        await other.RunOnce(Ct);                                                            // both at the first event, both waiting for the third
        feed.Newest = one;                                                                  // the other one asked before the later commits
        await other.CatchUp(Ct);
        (other.State, test.Host.State).ShouldBe((ProjectionState.Current, ProjectionState.Building));
        (feed.Newest, feed.Open) = (null, two);

        await test.Host.RunOnce(Ct);                                                        // reads the second event, still "building"
        (await test.ReadModels.Checkpoint(Ct)).ShouldBe(new ProjectionCheckpoint(one, ProjectionState.Current));
        await test.Host.CatchUp(Ct);

        (test.Host.Conflicts, test.Host.State).ShouldBe((1, ProjectionState.Current));
        (await test.ReadModels.Checkpoint(Ct)).ShouldBe(new ProjectionCheckpoint(two, ProjectionState.Current));
        test.Rows(A).Count.ShouldBe(2);
    }

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public async Task A_running_host_looks_again_after_10_20_40_ms_up_to_the_poll_and_then_leaves_it_to_the_poll()
    {
        var store = Store(1);
        var feed = new HeldFeed(store.Store!);
        var clock = new HastyClock();
        var words = new Words();
        using var host = new ProjectionHost<AuctionRow>(feed, new InMemoryReadModelStore<AuctionRow>(), new ProjectionOptions { Poll = TimeSpan.FromMilliseconds(100) }, clock, signal: words);
        await host.StartAsync(Ct);
        await Until(() => host.State == ProjectionState.Current && words.Waits == 1 && feed.Reads == 2);
        clock.Delays.Clear();

        async Task Word(int reads)
        {
            var before = feed.Reads;
            words.Fire();
            await Until(() => feed.Reads >= before + reads);
            await Task.Delay(50, Ct);
            feed.Reads.ShouldBe(before + reads);                                            // and no more
        }

        feed.Open = await Newest(store);
        Commit(store);
        await Word(reads: 5);                                                               // the word's and one per delay
        clock.Delays.ShouldBe([Ms(10), Ms(20), Ms(40), Ms(80)]);
        var heads = feed.Heads;
        Commit(store);
        await Word(reads: 1);                                                               // the same transaction: the delays do not start again
        feed.Heads.ShouldBe(heads);
        feed.Open = await Newest(store);
        await Word(reads: 2);                                                               // both rows, and the end of the feed
        host.Position.ShouldBe(feed.Open.Value);
        clock.Delays.Clear();
        Commit(store);
        await Word(reads: 5);
        await host.StopAsync(Ct);

        clock.Delays.ShouldBe([Ms(10), Ms(20), Ms(40), Ms(80)]);                             // events were read: a new transaction starts anew
    }

    [Fact]
    public async Task A_host_that_gets_its_gate_back_looks_again_for_events_held_back()
    {
        var store = Store(1);
        var feed = new HeldFeed(store.Store!);
        var clock = new HastyClock();
        var words = new Words();
        var gate = new LosableGate();
        var poll = Ms(100);
        using var host = new ProjectionHost<AuctionRow>(feed, new InMemoryReadModelStore<AuctionRow>(), new ProjectionOptions { Poll = poll }, clock, signal: words, gate: gate);
        await host.StartAsync(Ct);
        await Until(() => host.State == ProjectionState.Current && words.Waits == 1 && feed.Reads == 2);
        feed.Open = await Newest(store);
        Commit(store);
        words.Fire();
        await Until(() => feed.Reads == 7);                                                 // the delays are used up
        await Task.Delay(50, Ct);

        clock.Delays.Clear();
        gate.Lose();
        clock.Advance(poll);
        words.Fire();                                                                       // that was the poll, not a word
        await Until(() => feed.Reads == 12);
        await Task.Delay(50, Ct);
        await host.StopAsync(Ct);

        clock.Delays.ShouldBe([gate.RetryEvery, Ms(10), Ms(20), Ms(40), Ms(80)]);
    }

    [Fact]
    public async Task A_signal_that_only_paces_the_reads_is_asked_after_each_empty_read()
    {
        var store = Store(1);
        var feed = new HeldFeed(store.Store!);
        var pace = new Words(notifies: false);
        using var host = new ProjectionHost<AuctionRow>(feed, new InMemoryReadModelStore<AuctionRow>(), signal: pace);

        await host.StartAsync(Ct);
        await Until(() => pace.Waits == 1);
        feed.Reads.ShouldBe(2);
        var heads = feed.Heads;
        feed.Open = await Newest(store);
        Commit(store);
        pace.Fire();
        await Until(() => pace.Waits == 2);
        await host.StopAsync(Ct);

        feed.Reads.ShouldBe(3);
        feed.Heads.ShouldBe(heads);                                                         // it reads again soon anyway
    }
}
