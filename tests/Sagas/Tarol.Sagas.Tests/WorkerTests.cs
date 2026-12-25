using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;

namespace Tarol.Sagas.Tests;

public sealed class WorkerTests
{
    private static readonly string[] Ghost = ["RenamedAway"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (InMemoryAggregateStore Store, ChangePipeline Pipeline, OperationContext Alice) Setup(TimeProvider time, IOutboxReactions? reactions = null)
    {
        var store = new InMemoryAggregateStore(time, new InMemoryStoreOptions { StateOptions = AppJson.Default.Options, Reactions = reactions ?? GeneratedReactions.Set });
        return (store, new ChangePipeline(store, time), OperationContext.Start(Actor.User("alice"), Option.None, time));
    }

    private static async Task<Auction> Won(InMemoryAggregateStore store, OperationContext alice, TimeProvider time)
    {
        var auction = Auction.Create("alice", 100, time.GetUtcNow());
        _ = auction.PlaceBid("bob", 120, time.GetUtcNow()).GetValueOrThrow();
        auction.Settle().IsSuccess.ShouldBeTrue();
        (await store.Append(auction, 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        return auction;
    }

    [Fact]
    public async Task Each_row_runs_in_a_consumer_activity_linked_to_the_committing_trace()
    {
        var stopped = new List<Activity>();
        using var source = new ActivitySource("Tarol.Sagas.Tests.Http");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name is ReactionWorker.ActivitySourceName or "Tarol.Sagas.Tests.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (stopped) stopped.Add(a); },
        };
        ActivitySource.AddActivityListener(listener);
        var (store, pipeline, alice) = Setup(TimeProvider.System);
        ActivityTraceId request;
        using (var http = source.StartActivity("POST /auctions/{id}/settle")!)
        {
            _ = await Won(store, alice, TimeProvider.System);
            request = http.TraceId;
        }

        _ = await new ReactionWorker(store.Outbox, GeneratedReactions.Set, pipeline, TimeProvider.System).Drain(Ct);

        Activity[] reactions;
        lock (stopped)
            // the listener is process-wide: other tests' reactions run in parallel, so keep the ones of this request
            reactions = [.. stopped.Where(a => a.Source.Name == ReactionWorker.ActivitySourceName && a.Links.Any(l => l.Context.TraceId == request))];
        reactions.Length.ShouldBe(2);
        var payout = reactions.Single(a => a.DisplayName == "reaction MarkPayoutDue");
        payout.Kind.ShouldBe(ActivityKind.Consumer);
        payout.ParentId.ShouldBeNull();
        payout.TraceId.ShouldNotBe(request);
        payout.Links.ShouldHaveSingleItem().Context.TraceId.ShouldBe(request);
        payout.GetTagItem("tarol.reaction").ShouldBe("MarkPayoutDue");
        payout.GetTagItem("tarol.stream.type").ShouldBe("auction");
        payout.GetTagItem("tarol.attempt").ShouldBe(1);
        payout.GetTagItem("tarol.verdict").ShouldBe("Done");
        payout.GetTagItem("messaging.message.id").ShouldBe(store.Recorded.Single(e => e.Event.Event is Bid.Won).EventId.ToString());
    }

    [Fact]
    public async Task A_worker_that_outlived_its_lease_reports_it_and_the_key_keeps_the_effect_single()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero));
        var (store, pipeline, alice) = Setup(clock);
        _ = await Won(store, alice, clock);
        var slow = (await store.Outbox.Claim(10, TimeSpan.FromSeconds(30), Ct)).Single(r => r.Reaction == "MarkPayoutDue");
        _ = (await GeneratedReactions.Set.Run(pipeline, slow.Reaction, slow.Event.Event, Ct)).GetValueOrThrow();   // ran, then stalled
        clock.Now += TimeSpan.FromSeconds(31);

        var again = await new ReactionWorker(store.Outbox, GeneratedReactions.Set, pipeline, clock).Drain(Ct);

        again.Single(a => a.Row.Reaction == "MarkPayoutDue").ShouldSatisfyAllConditions(
            a => a.Row.Attempts.ShouldBe(2), a => a.Verdict.ShouldBe(Verdict.Done), a => a.Kept.ShouldBeTrue());
        (await store.Outbox.Complete(slow, Ct)).ShouldBeFalse();
        store.Recorded.Count(e => e.Event.Event is Payout.Due).ShouldBe(1);
    }

    [Fact]
    public async Task A_batch_that_outlived_half_its_lease_hands_its_tail_back_unrun_and_uncounted()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero));
        var (store, pipeline, alice) = Setup(clock);
        _ = await Won(store, alice, clock);                                             // two rows, one batch
        var slow = new SlowOutbox(store.Outbox, clock, TimeSpan.FromSeconds(31));       // each reaction takes more than half the lease
        var worker = new ReactionWorker(slow, GeneratedReactions.Set, pipeline, clock, new ReactionOptions { Lease = TimeSpan.FromMinutes(1) });

        var first = await worker.RunOnce(Ct);

        first.ShouldHaveSingleItem().Verdict.ShouldBe(Verdict.Done);                     // the second was not started late
        var tail = (await store.Outbox.Claim(10, TimeSpan.FromMinutes(1), Ct)).ShouldHaveSingleItem();   // due again at once
        tail.Reaction.ShouldNotBe(first[0].Row.Reaction);
        tail.Attempts.ShouldBe(1);                                                      // the released claim was not counted
    }

    [Fact]
    public async Task A_row_of_a_reaction_that_no_longer_exists_is_retried_then_buried_with_the_reason()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero));
        var (store, pipeline, alice) = Setup(clock, OutboxReactions.From(e => e is Auction.Opened ? Ghost : ReadOnlySpan<string>.Empty));
        (await store.Append(Auction.Create("alice", 100, clock.Now), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var worker = new ReactionWorker(store.Outbox, GeneratedReactions.Set, pipeline, clock, new ReactionOptions { Policy = new DeliveryPolicy { MaxAttempts = 2 } });

        (await worker.RunOnce(Ct)).ShouldHaveSingleItem().Verdict.ShouldBe(Verdict.Retry);
        clock.Now += TimeSpan.FromSeconds(5);
        var buried = (await worker.RunOnce(Ct)).ShouldHaveSingleItem();

        buried.Verdict.ShouldBe(Verdict.Bury);
        buried.Reason.GetValueOrThrow().ShouldStartWith("InvalidOperationException: No reaction named 'RenamedAway'");
        (await store.Outbox.DeadLetters(10, Ct)).ShouldHaveSingleItem().Reaction.ShouldBe("RenamedAway");
    }

    // N-24: a store and a worker on two clocks; the business clock stands still, as in a paused training installation
    private static (InMemoryAggregateStore Store, ChangePipeline Pipeline, OperationContext Alice) TwoClocks(TimeProvider business, TimeProvider infrastructure,
        IOutboxReactions reactions)
    {
        var store = new InMemoryAggregateStore(business, new InMemoryStoreOptions
        {
            StateOptions = AppJson.Default.Options,
            Reactions = reactions,
            InfrastructureTime = infrastructure,
        });
        return (store, new ChangePipeline(store, business), OperationContext.Start(Actor.User("alice"), Option.None, business));
    }

    [Fact]
    public async Task A_retry_waits_on_the_infrastructure_clock_while_business_time_stands_still()
    {
        var business = new Clock(new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero));
        var infrastructure = new Clock(new DateTimeOffset(2026, 12, 6, 14, 0, 0, TimeSpan.Zero));
        var (store, pipeline, alice) = TwoClocks(business, infrastructure, OutboxReactions.From(e => e is Auction.Opened ? Ghost : ReadOnlySpan<string>.Empty));
        (await store.Append(Auction.Create("alice", 100, business.Now), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var worker = new ReactionWorker(store.Outbox, GeneratedReactions.Set, pipeline, business,
            new ReactionOptions { InfrastructureTime = infrastructure, Policy = new DeliveryPolicy { MaxAttempts = 3 } });

        (await worker.RunOnce(Ct)).ShouldHaveSingleItem().Verdict.ShouldBe(Verdict.Retry);
        (await worker.RunOnce(Ct)).ShouldBeEmpty();                                     // backing off
        (await store.Outbox.OldestDue(Ct)).IsNone.ShouldBeTrue();                       // a backoff is not a backlog
        (await store.Outbox.Due(Ct)).ShouldBe(1);                                       // but it has not run: not quiet yet
        infrastructure.Now += TimeSpan.FromSeconds(5);                                  // only the infrastructure moves

        (await worker.RunOnce(Ct)).ShouldHaveSingleItem().Row.Attempts.ShouldBe(2);
    }

    [Theory]
    [InlineData(true, 1)]      // lost the race for its stream: the winner committed, the first retry comes at once (N-25)
    [InlineData(false, 0)]     // a conflict of the domain waits the full first delay
    public async Task A_first_version_conflict_retries_after_a_short_delay(bool versionConflict, int doneAfter80Ms)
    {
        var business = new Clock(new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero));
        var infrastructure = new Clock(new DateTimeOffset(2026, 12, 6, 14, 0, 0, TimeSpan.Zero));
        var racing = new RacingRows(versionConflict ? StoreErrors.VersionConflict(3, 4) : Error.Conflict("Auction.NotSettled"));
        var (store, pipeline, alice) = TwoClocks(business, infrastructure, racing);
        (await store.Append(Auction.Create("alice", 100, business.Now), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var worker = new ReactionWorker(store.Outbox, racing, pipeline, business, new ReactionOptions { InfrastructureTime = infrastructure });

        (await worker.RunOnce(Ct)).ShouldHaveSingleItem().Verdict.ShouldBe(Verdict.Retry);
        (await worker.RunOnce(Ct)).ShouldBeEmpty();
        infrastructure.Now += TimeSpan.FromMilliseconds(80);                            // ConflictDelay 50 ms ± 50 %

        (await worker.RunOnce(Ct)).Count(a => a.Verdict == Verdict.Done).ShouldBe(doneAfter80Ms);
    }

    /// <summary>A reaction to every opened auction that fails once with the given conflict, then succeeds.</summary>
    private sealed class RacingRows(Error first) : IOutboxRowHandler
    {
        private static readonly string[] Rows = ["race"];
        private int _runs;

        public IReadOnlyList<string> Names => Rows;

        public ReadOnlySpan<string> ReactionsTo(DomainEvent domainEvent) => domainEvent is Auction.Opened ? Rows : ReadOnlySpan<string>.Empty;

        public DateTimeOffset? DueAt(DomainEvent domainEvent, string reaction) => null;

        public bool IsScheduled(string reaction) => false;

        public string ActivityName(string reaction) => "race";

        public ValueTask<Result<ChangeOutcome>> Run(ChangePipeline pipeline, string reaction, RecordedEvent recorded, CancellationToken cancellationToken)
            => ValueTask.FromResult<Result<ChangeOutcome>>(Interlocked.Increment(ref _runs) == 1 ? first : new ChangeOutcome(recorded.StreamId, recorded.Event.Version, 0));
    }

    [Fact]
    public async Task A_jump_of_business_time_leaves_a_running_lease_alone()
    {
        var business = new Clock(new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero));
        var infrastructure = new Clock(new DateTimeOffset(2026, 12, 6, 14, 0, 0, TimeSpan.Zero));
        var (store, _, alice) = TwoClocks(business, infrastructure, GeneratedReactions.Set);
        _ = await Won(store, alice, business);
        var running = await store.Outbox.Claim(10, TimeSpan.FromSeconds(30), Ct);
        running.ShouldNotBeEmpty();

        business.Now += TimeSpan.FromHours(2);                                          // the scenario jumps ahead

        (await store.Outbox.Claim(10, TimeSpan.FromSeconds(30), Ct)).ShouldBeEmpty();   // the leases still hold
        infrastructure.Now += TimeSpan.FromSeconds(31);
        (await store.Outbox.Claim(10, TimeSpan.FromSeconds(30), Ct)).Count.ShouldBe(running.Count);
    }

    [Fact]
    public async Task The_loop_runs_rows_as_they_come_and_stops_when_cancelled()
    {
        var (store, pipeline, alice) = Setup(TimeProvider.System);
        var worker = new ReactionWorker(store.Outbox, GeneratedReactions.Set, pipeline, TimeProvider.System,
            new ReactionOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var loop = worker.Run(stop.Token);

        _ = await Won(store, alice, TimeProvider.System);
        var clock = Stopwatch.StartNew();
        while (await store.Outbox.Pending(Ct) > 1 && clock.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(10, Ct);
        await stop.CancelAsync();
        await loop;

        store.Recorded.ShouldContain(e => e.Event.Event is Payout.Due);
        loop.IsCompletedSuccessfully.ShouldBeTrue();
    }

    /// <summary>The outbox with every <see cref="IOutbox.Complete"/> taking <paramref name="took"/> on the clock.</summary>
    private sealed class SlowOutbox(IOutbox inner, Clock clock, TimeSpan took) : IOutbox
    {
        public Task<IReadOnlyList<OutboxRow>> Claim(int max, TimeSpan lease, CancellationToken cancellationToken) => inner.Claim(max, lease, cancellationToken);

        public Task<bool> Complete(OutboxRow row, CancellationToken cancellationToken)
        {
            clock.Now += took;
            return inner.Complete(row, cancellationToken);
        }

        public Task<bool> Release(OutboxRow row, CancellationToken cancellationToken) => inner.Release(row, cancellationToken);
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

    private sealed class FailingOnce(IOutbox inner) : IOutbox
    {
        public int Claims { get; private set; }

        public Task<IReadOnlyList<OutboxRow>> Claim(int max, TimeSpan lease, CancellationToken cancellationToken)
            => ++Claims == 1 ? throw new InvalidOperationException("database down") : inner.Claim(max, lease, cancellationToken);

        public Task<bool> Complete(OutboxRow row, CancellationToken cancellationToken) => inner.Complete(row, cancellationToken);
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
    public async Task The_loop_survives_a_failing_store_and_claims_again()
    {
        var (store, pipeline, alice) = Setup(TimeProvider.System);
        _ = await Won(store, alice, TimeProvider.System);
        var outbox = new FailingOnce(store.Outbox);
        var worker = new ReactionWorker(outbox, GeneratedReactions.Set, pipeline, TimeProvider.System,
            new ReactionOptions { PollInterval = TimeSpan.FromMilliseconds(10) });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var loop = worker.Run(stop.Token);
        var clock = Stopwatch.StartNew();
        while (await store.Outbox.Pending(Ct) > 1 && clock.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(10, Ct);
        await stop.CancelAsync();
        await loop;

        outbox.Claims.ShouldBeGreaterThan(1);
        store.Recorded.ShouldContain(e => e.Event.Event is Payout.Due);
    }

    /// <summary>One slow reaction to every opened auction: counts its runs, how many ran at once, and the cancelled ones.</summary>
    private sealed class SlowRows(TimeSpan takes) : IOutboxRowHandler
    {
        private static readonly string[] Rows = ["slow"];
        private int _running;
        private int _runs;
        private int _most;
        private int _cancelled;

        public int Runs => Volatile.Read(ref _runs);
        public int MostAtOnce => Volatile.Read(ref _most);
        public int Cancelled => Volatile.Read(ref _cancelled);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Names => Rows;

        public ReadOnlySpan<string> ReactionsTo(DomainEvent domainEvent) => domainEvent is Auction.Opened ? Rows : ReadOnlySpan<string>.Empty;

        public DateTimeOffset? DueAt(DomainEvent domainEvent, string reaction) => null;

        public bool IsScheduled(string reaction) => false;

        public string ActivityName(string reaction) => "slow";

        public async ValueTask<Result<ChangeOutcome>> Run(ChangePipeline pipeline, string reaction, RecordedEvent recorded, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref _runs);
            var now = Interlocked.Increment(ref _running);
            for (int most; now > (most = Volatile.Read(ref _most));)
                _ = Interlocked.CompareExchange(ref _most, now, most);
            Started.TrySetResult();
            try
            {
                await Task.Delay(takes, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _ = Interlocked.Increment(ref _cancelled);
                throw;
            }
            finally
            {
                _ = Interlocked.Decrement(ref _running);
            }
            return new ChangeOutcome(recorded.StreamId, recorded.Event.Version, 0);
        }
    }

    /// <summary>The outbox with a heartbeat that does what the test says; <see langword="null"/> = no heartbeat at all (the interface's default).</summary>
    private sealed class Heartbeat(IOutbox inner, Func<OutboxRow, TimeSpan, CancellationToken, Task<bool>>? extend) : IOutbox
    {
        public int Beats;
        public int Verdicts;

        public Task<IReadOnlyList<OutboxRow>> Claim(int max, TimeSpan lease, CancellationToken cancellationToken) => inner.Claim(max, lease, cancellationToken);

        public Task<bool> Extend(OutboxRow row, TimeSpan lease, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref Beats);
            return extend is null ? Task.FromResult(true) : extend(row, lease, cancellationToken);
        }

        public Task<bool> Complete(OutboxRow row, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref Verdicts);
            return inner.Complete(row, cancellationToken);
        }

        public Task<bool> Retry(OutboxRow row, DateTimeOffset retryAt, string reason, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref Verdicts);
            return inner.Retry(row, retryAt, reason, cancellationToken);
        }

        public Task<bool> Bury(OutboxRow row, string reason, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref Verdicts);
            return inner.Bury(row, reason, cancellationToken);
        }

        public Task<bool> Release(OutboxRow row, CancellationToken cancellationToken) => inner.Release(row, cancellationToken);
        public Task<IReadOnlyList<DeadLetter>> DeadLetters(int max, CancellationToken cancellationToken) => inner.DeadLetters(max, cancellationToken);
        public Task<IReadOnlyList<DeadLetter>> DeadLetters(DeadLetterQuery query, CancellationToken cancellationToken) => inner.DeadLetters(query, cancellationToken);
        public Task<bool> Discard(long id, CancellationToken cancellationToken) => inner.Discard(id, cancellationToken);
        public Task<Option<DateTimeOffset>> OldestDue(CancellationToken cancellationToken) => inner.OldestDue(cancellationToken);
        public Task<bool> Redrive(long id, CancellationToken cancellationToken) => inner.Redrive(id, cancellationToken);
        public Task<long> Pending(CancellationToken cancellationToken) => inner.Pending(cancellationToken);
        public Task WaitForRows(TimeSpan timeout, CancellationToken cancellationToken) => inner.WaitForRows(timeout, cancellationToken);
    }

    private static readonly ReactionOptions ShortLease = new() { Lease = TimeSpan.FromMilliseconds(600), PollInterval = TimeSpan.FromMilliseconds(10) };

    /// <summary>A second worker loop polling the same outbox while <paramref name="first"/> runs its row.</summary>
    private static async Task<IReadOnlyList<ReactionAttempt>> Alongside(ReactionWorker second, Task<IReadOnlyList<ReactionAttempt>> first)
    {
        var attempts = new List<ReactionAttempt>();
        while (!first.IsCompleted)
        {
            attempts.AddRange(await second.RunOnce(Ct));
            await Task.Delay(10, Ct);
        }
        return attempts;
    }

    [Fact]
    public async Task A_reaction_longer_than_the_lease_keeps_its_row_and_runs_once()
    {
        // PROC-1: without the heartbeat the second worker claims the row after 600 ms and runs it alongside the first
        var rows = new SlowRows(TimeSpan.FromMilliseconds(1500));                       // two and a half leases long
        var (store, pipeline, alice) = Setup(TimeProvider.System, rows);
        (await store.Append(Auction.Create("alice", 100, TimeProvider.System.GetUtcNow()), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var first = new ReactionWorker(store.Outbox, rows, pipeline, TimeProvider.System, ShortLease).RunOnce(Ct);
        await rows.Started.Task.WaitAsync(Ct);

        var others = await Alongside(new ReactionWorker(store.Outbox, rows, pipeline, TimeProvider.System, ShortLease), first);

        (await first).ShouldHaveSingleItem().ShouldSatisfyAllConditions(a => a.Verdict.ShouldBe(Verdict.Done), a => a.Kept.ShouldBeTrue());
        others.ShouldBeEmpty();
        (rows.Runs, rows.MostAtOnce, rows.Cancelled).ShouldBe((1, 1, 0));
        (await store.Outbox.Pending(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Without_a_heartbeat_a_reaction_longer_than_the_lease_runs_twice_at_once()
    {
        // the check of the test above, failing on purpose: an outbox that cannot extend (IOutbox.Extend's default)
        var rows = new SlowRows(TimeSpan.FromMilliseconds(1500));
        var (store, pipeline, alice) = Setup(TimeProvider.System, rows);
        (await store.Append(Auction.Create("alice", 100, TimeProvider.System.GetUtcNow()), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var outbox = new Heartbeat(store.Outbox, extend: null);
        var first = new ReactionWorker(outbox, rows, pipeline, TimeProvider.System, ShortLease).RunOnce(Ct);
        await rows.Started.Task.WaitAsync(Ct);

        var others = await Alongside(new ReactionWorker(outbox, rows, pipeline, TimeProvider.System, ShortLease), first);

        others.ShouldNotBeEmpty();
        rows.MostAtOnce.ShouldBeGreaterThan(1);
        (await first).ShouldHaveSingleItem().Kept.ShouldBeFalse();                       // and only learns it afterwards
    }

    [Fact]
    public async Task A_lost_lease_cancels_the_run_and_records_no_verdict()
    {
        var rows = new SlowRows(TimeSpan.FromSeconds(30));
        var (store, pipeline, alice) = Setup(TimeProvider.System, rows);
        (await store.Append(Auction.Create("alice", 100, TimeProvider.System.GetUtcNow()), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var outbox = new Heartbeat(store.Outbox, (_, _, _) => Task.FromResult(false));  // another worker has the row

        var attempt = (await new ReactionWorker(outbox, rows, pipeline, TimeProvider.System, ShortLease).RunOnce(Ct)).ShouldHaveSingleItem();

        (attempt.Verdict, attempt.Kept).ShouldBe((Verdict.Retry, false));
        attempt.Reason.GetValueOrThrow().ShouldStartWith("Outbox.LeaseLost");
        (rows.Runs, rows.Cancelled).ShouldBe((1, 1));
        (outbox.Beats, outbox.Verdicts).ShouldBe((1, 0));                               // the row is the other worker's: hands off
    }

    [Fact]
    public async Task A_heartbeat_that_keeps_failing_cancels_the_run_before_the_lease_runs_out()
    {
        var rows = new SlowRows(TimeSpan.FromSeconds(30));
        var (store, pipeline, alice) = Setup(TimeProvider.System, rows);
        (await store.Append(Auction.Create("alice", 100, TimeProvider.System.GetUtcNow()), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var outbox = new Heartbeat(store.Outbox, (_, _, _) => throw new InvalidOperationException("database down"));
        var started = Stopwatch.StartNew();

        var attempt = (await new ReactionWorker(outbox, rows, pipeline, TimeProvider.System, ShortLease).RunOnce(Ct)).ShouldHaveSingleItem();

        attempt.Kept.ShouldBeFalse();
        rows.Cancelled.ShouldBe(1);
        outbox.Beats.ShouldBeInRange(1, 2);                                             // tries again while the lease still holds
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));                     // not the reaction's 30 s
        outbox.Verdicts.ShouldBe(0);
    }

    [Fact]
    public async Task A_heartbeat_that_does_not_answer_cancels_the_run_when_the_lease_runs_out()
    {
        // a store that hangs (a connection into nowhere) instead of failing: the beat must not wait for it past the lease
        var rows = new SlowRows(TimeSpan.FromSeconds(30));
        var (store, pipeline, alice) = Setup(TimeProvider.System, rows);
        (await store.Append(Auction.Create("alice", 100, TimeProvider.System.GetUtcNow()), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var outbox = new Heartbeat(store.Outbox, async (_, _, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), Ct);                             // ignores the call's token, as a hung socket does
            return true;
        });
        var started = Stopwatch.StartNew();

        var attempt = (await new ReactionWorker(outbox, rows, pipeline, TimeProvider.System, ShortLease).RunOnce(Ct)).ShouldHaveSingleItem();

        attempt.Kept.ShouldBeFalse();
        (rows.Cancelled, outbox.Beats, outbox.Verdicts).ShouldBe((1, 1, 0));
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));                     // at the lease's end (600 ms), not after 30 s
    }

    [Fact]
    public async Task Shutdown_during_a_slow_reaction_stops_it_and_leaves_the_row_to_its_lease()
    {
        var rows = new SlowRows(TimeSpan.FromSeconds(30));
        var (store, pipeline, alice) = Setup(TimeProvider.System, rows);
        (await store.Append(Auction.Create("alice", 100, TimeProvider.System.GetUtcNow()), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var outbox = new Heartbeat(store.Outbox, store.Outbox.Extend);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = new ReactionWorker(outbox, rows, pipeline, TimeProvider.System, ShortLease).RunOnce(stop.Token);
        await rows.Started.Task.WaitAsync(Ct);

        await stop.CancelAsync();

        _ = await Should.ThrowAsync<OperationCanceledException>(() => run);
        (rows.Cancelled, outbox.Verdicts).ShouldBe((1, 0));
        (await store.Outbox.Pending(Ct)).ShouldBe(1);
    }

    private sealed class RecordsVerdictTokens(IOutbox inner) : IOutbox
    {
        public List<bool> Cancellable { get; } = [];

        public Task<IReadOnlyList<OutboxRow>> Claim(int max, TimeSpan lease, CancellationToken cancellationToken) => inner.Claim(max, lease, cancellationToken);

        public Task<bool> Complete(OutboxRow row, CancellationToken cancellationToken)
        {
            Cancellable.Add(cancellationToken.CanBeCanceled);
            return inner.Complete(row, cancellationToken);
        }

        public Task<bool> Retry(OutboxRow row, DateTimeOffset retryAt, string reason, CancellationToken cancellationToken)
        {
            Cancellable.Add(cancellationToken.CanBeCanceled);
            return inner.Retry(row, retryAt, reason, cancellationToken);
        }

        public Task<bool> Bury(OutboxRow row, string reason, CancellationToken cancellationToken)
        {
            Cancellable.Add(cancellationToken.CanBeCanceled);
            return inner.Bury(row, reason, cancellationToken);
        }

        public Task<IReadOnlyList<DeadLetter>> DeadLetters(int max, CancellationToken cancellationToken) => inner.DeadLetters(max, cancellationToken);
        public Task<IReadOnlyList<DeadLetter>> DeadLetters(DeadLetterQuery query, CancellationToken cancellationToken) => inner.DeadLetters(query, cancellationToken);
        public Task<bool> Discard(long id, CancellationToken cancellationToken) => inner.Discard(id, cancellationToken);
        public Task<Option<DateTimeOffset>> OldestDue(CancellationToken cancellationToken) => inner.OldestDue(cancellationToken);
        public Task<bool> Redrive(long id, CancellationToken cancellationToken) => inner.Redrive(id, cancellationToken);
        public Task<long> Pending(CancellationToken cancellationToken) => inner.Pending(cancellationToken);
        public Task WaitForRows(TimeSpan timeout, CancellationToken cancellationToken) => inner.WaitForRows(timeout, cancellationToken);
    }

    [Fact]
    public async Task A_reaction_that_ran_has_its_verdict_recorded_even_if_shutdown_begins()
    {
        // shutdown cancels the loop's token; a reaction that already committed must still be completed, not redelivered
        var (store, pipeline, alice) = Setup(TimeProvider.System);
        _ = await Won(store, alice, TimeProvider.System);
        var outbox = new RecordsVerdictTokens(store.Outbox);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var attempts = await new ReactionWorker(outbox, GeneratedReactions.Set, pipeline, TimeProvider.System).RunOnce(stop.Token);

        attempts.Count.ShouldBe(2);
        outbox.Cancellable.ShouldBe([false, false]);                           // Complete got no cancellable token
        (await store.Outbox.Pending(Ct)).ShouldBe(1);                          // only the 3-day deadline
        (await store.Outbox.Due(Ct)).ShouldBe(0);                              // not due yet: quiet
    }

    [Fact]
    public async Task AddTarolReactions_hosts_the_workers_and_purges_keys()
    {
        var (store, pipeline, alice) = Setup(TimeProvider.System);
        var purged = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSingleton<IOutbox>(store.Outbox);
        services.AddSingleton(pipeline);
        services.AddTarolReactions(GeneratedReactions.Set, o =>
        {
            o.Workers = 2;
            o.PollInterval = TimeSpan.FromMilliseconds(20);
            o.PurgeKeys = (olderThan, batch, _) => { purged.TrySetResult(olderThan); return Task.FromResult(0); };
        });
        await using var provider = services.BuildServiceProvider();
        var host = provider.GetServices<IHostedService>().ShouldHaveSingleItem().ShouldBeOfType<ReactionHost>();

        await host.StartAsync(Ct);
        _ = await Won(store, alice, TimeProvider.System);
        var clock = Stopwatch.StartNew();
        while (await store.Outbox.Pending(Ct) > 1 && clock.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(10, Ct);
        // ExecuteAsync runs on the thread pool: wait for the purge's first round before stopping the host
        var olderThan = await purged.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await host.StopAsync(Ct);

        store.Recorded.ShouldContain(e => e.Event.Event is Payout.Due);
        olderThan.ShouldBeLessThan(TimeProvider.System.GetUtcNow().AddDays(-6));
        Should.Throw<InvalidOperationException>(() => services.AddTarolReactions(GeneratedReactions.Set));
    }

    /// <summary>An outbox (of one's own) that cannot keep the reason of a failure: a character its database refuses.</summary>
    private sealed class PickyOutbox(IOutbox inner) : IOutbox
    {
        public bool Down { get; set; }

        private string Check(string reason) => Down || reason.Contains('\0', StringComparison.Ordinal) ? throw new InvalidOperationException("22021: invalid byte sequence") : reason;

        public Task<IReadOnlyList<OutboxRow>> Claim(int max, TimeSpan lease, CancellationToken cancellationToken) => inner.Claim(max, lease, cancellationToken);
        public Task<bool> Complete(OutboxRow row, CancellationToken cancellationToken) => inner.Complete(row, cancellationToken);
        public Task<bool> Retry(OutboxRow row, DateTimeOffset retryAt, string reason, CancellationToken cancellationToken) => inner.Retry(row, retryAt, Check(reason), cancellationToken);
        public Task<bool> Bury(OutboxRow row, string reason, CancellationToken cancellationToken) => inner.Bury(row, Check(reason), cancellationToken);
        public Task<IReadOnlyList<DeadLetter>> DeadLetters(int max, CancellationToken cancellationToken) => inner.DeadLetters(max, cancellationToken);
        public Task<IReadOnlyList<DeadLetter>> DeadLetters(DeadLetterQuery query, CancellationToken cancellationToken) => inner.DeadLetters(query, cancellationToken);
        public Task<bool> Discard(long id, CancellationToken cancellationToken) => inner.Discard(id, cancellationToken);
        public Task<Option<DateTimeOffset>> OldestDue(CancellationToken cancellationToken) => inner.OldestDue(cancellationToken);
        public Task<bool> Redrive(long id, CancellationToken cancellationToken) => inner.Redrive(id, cancellationToken);
        public Task<long> Pending(CancellationToken cancellationToken) => inner.Pending(cancellationToken);
        public Task WaitForRows(TimeSpan timeout, CancellationToken cancellationToken) => inner.WaitForRows(timeout, cancellationToken);
    }

    /// <summary>A reaction to every opened auction that fails with the seller's name in the message, unless the seller is "good".</summary>
    private sealed class QuotingRows : IOutboxRowHandler
    {
        private static readonly string[] Rows = ["quote"];

        public IReadOnlyList<string> Names => Rows;

        public ReadOnlySpan<string> ReactionsTo(DomainEvent domainEvent) => domainEvent is Auction.Opened ? Rows : ReadOnlySpan<string>.Empty;

        public DateTimeOffset? DueAt(DomainEvent domainEvent, string reaction) => null;

        public bool IsScheduled(string reaction) => false;

        public string ActivityName(string reaction) => "quote";

        public ValueTask<Result<ChangeOutcome>> Run(ChangePipeline pipeline, string reaction, RecordedEvent recorded, CancellationToken cancellationToken)
            => ((Auction.Opened)recorded.Event.Event).Seller == "good"
                ? ValueTask.FromResult<Result<ChangeOutcome>>(new ChangeOutcome(recorded.StreamId, recorded.Event.Version, 0))
                : throw new FormatException("The input string 'a\0b' was not in a correct format.");
    }

    [Fact]
    public async Task A_reason_the_outbox_cannot_keep_neither_ends_the_batch_nor_keeps_the_row_from_its_dead_letter()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero));
        var rows = new QuotingRows();
        var (store, pipeline, alice) = Setup(clock, rows);
        foreach (var seller in (string[])["bad", "good", "good"])
            (await store.Append(Auction.Create(seller, 100, clock.Now), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var outbox = new PickyOutbox(store.Outbox);
        var worker = new ReactionWorker(outbox, rows, pipeline, clock, new ReactionOptions { Policy = new DeliveryPolicy { MaxAttempts = 2 } });

        (await worker.RunOnce(Ct)).Select(a => (a.Verdict, a.Kept)).ShouldBe([(Verdict.Retry, true), (Verdict.Done, true), (Verdict.Done, true)]);
        clock.Now += TimeSpan.FromSeconds(5);
        (await worker.RunOnce(Ct)).ShouldHaveSingleItem().Verdict.ShouldBe(Verdict.Bury);

        (await store.Outbox.DeadLetters(10, Ct)).ShouldHaveSingleItem().LastError.GetValueOrThrow()
            .ShouldBe("The reason could not be stored (InvalidOperationException); the worker's log has it");
    }

    [Fact]
    public async Task An_outbox_that_records_no_verdict_at_all_still_ends_the_batch()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero));
        var rows = new QuotingRows();
        var (store, pipeline, alice) = Setup(clock, rows);
        foreach (var seller in (string[])["bad", "good"])
            (await store.Append(Auction.Create(seller, 100, clock.Now), 0, alice, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var worker = new ReactionWorker(new PickyOutbox(store.Outbox) { Down = true }, rows, pipeline, clock);

        _ = await Should.ThrowAsync<InvalidOperationException>(() => worker.RunOnce(Ct));      // the loop waits: no side effect whose verdict is lost

        (await store.Outbox.Pending(Ct)).ShouldBe(2);
    }
}
