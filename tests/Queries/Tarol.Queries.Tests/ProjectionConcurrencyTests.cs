using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;

namespace Tarol.Queries.Tests;

/// <summary>
/// Atlas (96 projections, 97 of PostgreSQL's 100 connections): every host borrowed a pooled connection per batch, and one feed
/// NOTIFY woke them all at once. <see cref="ProjectionConcurrency"/> bounds the batches running at once.
/// </summary>
public sealed class ProjectionConcurrencyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A feed whose read holds a "connection" for a while and counts how many are held at once.</summary>
    private sealed class ConnectionFeed : IEventFeed
    {
        private int _open;
        private int _peak;

        private int _reads;

        public int Peak => Volatile.Read(ref _peak);

        public int Reads => Volatile.Read(ref _reads);

        public async IAsyncEnumerable<PositionedEvent> ReadAll(GlobalPosition after, int limit,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var open = Interlocked.Increment(ref _open);
            for (int peak; open > (peak = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, open, peak) != peak;)
            {
            }
            try
            {
                await Task.Delay(20, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _open);
                Interlocked.Increment(ref _reads);
            }
            yield break;
        }
    }

    /// <summary>Wakes every waiting host at once, like the feed NOTIFY.</summary>
    private sealed class Pulse : IFeedSignal
    {
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask Wait(TimeSpan max, CancellationToken cancellationToken)
            => await Task.WhenAny(Volatile.Read(ref _next).Task, Task.Delay(max, cancellationToken));

        public void Fire() => Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private sealed class Host(string name, IEventFeed feed, IFeedSignal signal)
        : ProjectionHost(name, 1, feed, new ProjectionOptions { Poll = TimeSpan.FromMinutes(1) }, null, null, signal, null, null)
    {
        private ProjectionCheckpoint _stored;

        public int Batches;

        protected override ValueTask Prepare(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        protected override ValueTask<ProjectionCheckpoint> LoadCheckpoint(CancellationToken cancellationToken) => ValueTask.FromResult(_stored);

        protected override ValueTask<(bool Written, int Rows)> Write(IReadOnlyList<PositionedEvent> events, GlobalPosition from, GlobalPosition through,
            ProjectionState state, CancellationToken cancellationToken)
        {
            _stored = new ProjectionCheckpoint(through, state);
            Interlocked.Increment(ref Batches);
            return ValueTask.FromResult((true, 0));
        }
    }

    /// <summary>An empty feed; <paramref name="during"/> runs inside a read, after the store has answered it.</summary>
    private sealed class BusyFeed(Action<int> during) : IEventFeed
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public async IAsyncEnumerable<PositionedEvent> ReadAll(GlobalPosition after, int limit,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            during(_reads + 1);
            Interlocked.Increment(ref _reads);
            yield break;
        }
    }

    [Fact]
    public async Task A_word_that_comes_while_the_host_reads_is_not_lost()
    {
        var pulse = new Pulse();
        var feed = new BusyFeed(read =>
        {
            if (read <= 3)
                pulse.Fire();                                                               // a commit this read does not see
        });
        using var host = new Host("busy", feed, pulse);                                     // its poll is a minute away

        await host.StartAsync(Ct);
        var started = TimeProvider.System.GetTimestamp();
        while (feed.Reads < 4 && TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
            await Task.Delay(10, Ct);
        await host.StopAsync(Ct);

        feed.Reads.ShouldBe(4);                                                             // one more per word, then it waits
    }

    private static async Task<int> Peak(ProjectionConcurrency? concurrency, int projections)
    {
        var feed = new ConnectionFeed();
        var pulse = new Pulse();
        var hosts = Enumerable.Range(0, projections).Select(i => new Host($"p{i}", feed, pulse) { Concurrency = concurrency }).ToList();
        foreach (var host in hosts)
            await host.StartAsync(Ct);
        (await new ProjectionHosts(hosts).WaitUntilCurrent(TimeSpan.FromSeconds(30), Ct)).ShouldBeTrue();     // the start: all at once
        for (var wake = 0; wake < 3; wake++)
        {
            var before = feed.Reads;
            pulse.Fire();                                                                   // a commit: every idle host wakes at once
            var started = TimeProvider.System.GetTimestamp();
            while (feed.Reads < before + projections && TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(30))
                await Task.Delay(10, Ct);
        }
        foreach (var host in hosts)
            await host.StopAsync(Ct);
        hosts.ShouldAllBe(static h => h.Batches == 1 && h.State == ProjectionState.Current);   // every projection got its turn
        return feed.Peak;
    }

    [Fact]
    public async Task Twenty_four_projections_woken_at_once_hold_at_most_the_limit()
    {
        var concurrency = new ProjectionConcurrency(4);

        var peak = await Peak(concurrency, 24);

        peak.ShouldBeLessThanOrEqualTo(4);
        peak.ShouldBeGreaterThan(1);                                                        // still parallel
        concurrency.Running.ShouldBe(0);
        concurrency.Waiting.ShouldBe(0);
    }

    [Fact]
    public async Task Without_a_limit_every_projection_holds_one_at_once()
        => (await Peak(null, 24)).ShouldBeGreaterThan(4);

    [Fact]
    public void AddProjections_limits_the_batches_to_eight_and_MaxConcurrentBatches_changes_it()
    {
        var json = new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = TestJson.Default };
        ProjectionConcurrency Registered(Action<ProjectionsBuilder> extra)
        {
            var services = new ServiceCollection();
            new TarolBuilder(services, json, new EventCodec(json).Add<Auction>().Add<Lot>()).UseInMemoryStore().UseInMemoryReadModels()
                .AddProjections(p => extra(p.Add<AuctionRow>()));
            var provider = services.BuildServiceProvider();
            var concurrency = provider.GetRequiredService<ProjectionConcurrency>();
            provider.GetRequiredService<ProjectionHost<AuctionRow>>().Concurrency.ShouldBeSameAs(concurrency);
            return concurrency;
        }

        Registered(static _ => { }).Max.ShouldBe(ProjectionConcurrency.DefaultMax);
        ProjectionConcurrency.DefaultMax.ShouldBe(8);
        Registered(static p => p.MaxConcurrentBatches(2).MaxConcurrentBatches(3)).Max.ShouldBe(3);
        Should.Throw<ArgumentOutOfRangeException>(() => new ProjectionConcurrency(0));
    }

    [Fact]
    public void A_host_created_directly_has_no_limit()
        => new ProjectionHost<AuctionRow>(new InMemoryAggregateStore(TimeProvider.System), new InMemoryReadModels().Store<AuctionRow>()).Concurrency.ShouldBeNull();

    [Fact]
    public async Task Slots_go_in_arrival_order_and_a_cancelled_waiter_gives_up_its_place()
    {
        var concurrency = new ProjectionConcurrency(1);
        var first = await concurrency.Enter(Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var second = concurrency.Enter(Ct).AsTask();
        var cancelled = concurrency.Enter(cancel.Token).AsTask();
        var third = concurrency.Enter(Ct).AsTask();
        concurrency.Waiting.ShouldBe(3);

        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(cancelled);
        concurrency.Waiting.ShouldBe(2);
        first.Dispose();
        var slot = await second;
        third.IsCompleted.ShouldBeFalse();
        concurrency.Running.ShouldBe(1);
        slot.Dispose();
        (await third).Dispose();

        concurrency.Running.ShouldBe(0);
        concurrency.Waiting.ShouldBe(0);
    }
}
