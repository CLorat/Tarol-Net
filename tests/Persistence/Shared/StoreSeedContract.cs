using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Contract;

/// <summary>
/// The <see cref="IStoreSeed"/> contract (review finding DATA-4), written once and run against every store: a seed fills an
/// empty store once, one caller at a time, and one that stopped half-way is refused instead of taken for data in use.
/// </summary>
public abstract class StoreSeedContract
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates a store of its own, its seed, and the seed as a second instance of the application sees it.</summary>
    protected abstract Task<(IAggregateStore Store, IStoreSeed Seed, IStoreSeed Other)> Create();

    /// <summary>The codec of the contract's events.</summary>
    protected static EventCodec CreateCodec() => new EventCodec(new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options)).Add<Component>();

    private static async Task Append(IAggregateStore store, string name)
    {
        var context = OperationContext.Start(Actor.System("Seed"), Id<ITenant>.New(), TimeProvider.System);
        (await store.Append(Component.Add(Id<Component>.New(), Guid.CreateVersion7(), name), 0, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Fills_an_empty_store_once()
    {
        var (store, seed, other) = await Create();
        var runs = 0;

        (await seed.IsEmpty(Ct)).ShouldBeTrue();
        (await seed.Fill("Catalogue", async _ => { runs++; await Append(store, "Billing"); }, Ct)).ShouldBeTrue();
        (await seed.IsEmpty(Ct)).ShouldBeFalse();
        (await seed.Fill("Catalogue", _ => { runs++; return Task.CompletedTask; }, Ct)).ShouldBeFalse();
        (await other.Fill("Another", _ => { runs++; return Task.CompletedTask; }, Ct)).ShouldBeFalse();

        runs.ShouldBe(1);
    }

    [Fact]
    public async Task Never_fills_a_store_in_use_and_leaves_no_record_there()
    {
        var (store, seed, _) = await Create();
        await Append(store, "Billing");
        var runs = 0;

        (await seed.Fill("Catalogue", _ => { runs++; return Task.CompletedTask; }, Ct)).ShouldBeFalse();
        (await seed.Fill("Catalogue", _ => { runs++; return Task.CompletedTask; }, Ct)).ShouldBeFalse();   // not an unfinished seed either

        runs.ShouldBe(0);
    }

    [Fact]
    public async Task A_seed_that_stopped_half_way_is_refused_afterwards_and_not_taken_for_data_in_use()
    {
        var (store, seed, other) = await Create();

        var stopped = await Should.ThrowAsync<InvalidOperationException>(() => seed.Fill("Catalogue", async _ =>
        {
            await Append(store, "Billing");
            throw new InvalidOperationException("seed step 2 (AddComponent): refused");
        }, Ct));
        stopped.Message.ShouldBe("seed step 2 (AddComponent): refused");

        var runs = 0;
        foreach (var starter in new[] { seed, other })
        {
            var refused = await Should.ThrowAsync<SeedIncompleteException>(() => starter.Fill("Catalogue", _ => { runs++; return Task.CompletedTask; }, Ct));
            refused.Seed.ShouldBe("Catalogue");
            refused.Error.ShouldBe("seed step 2 (AddComponent): refused");
            refused.Message.ShouldStartWith("The seed 'Catalogue' started at ");
            refused.Message.ShouldContain("did not finish (seed step 2 (AddComponent): refused): the store holds a part of it.");
        }
        runs.ShouldBe(0);
    }

    [Fact]
    public async Task Why_a_seed_stopped_is_kept_also_when_the_reason_has_a_character_no_database_keeps()
    {
        var (store, seed, other) = await Create();

        _ = await Should.ThrowAsync<InvalidOperationException>(() => seed.Fill("Catalogue", async _ =>
        {
            await Append(store, "Billing");
            throw new InvalidOperationException("the name 'a\0b' is refused");
        }, Ct));

        (await Should.ThrowAsync<SeedIncompleteException>(() => other.Fill("Catalogue", _ => Task.CompletedTask, Ct))).Error.ShouldBe("the name 'a\uFFFDb' is refused");
    }

    [Fact]
    public async Task A_seed_that_failed_before_its_first_commit_left_no_part_and_runs_again()
    {
        // a missing or malformed seed file: once it is fixed the next start seeds, the still empty store is not refused
        var (store, seed, other) = await Create();

        var failed = await Should.ThrowAsync<FileNotFoundException>(() => seed.Fill("Catalogue", _ => throw new FileNotFoundException("no seed.json"), Ct));
        failed.Message.ShouldBe("no seed.json");
        (await seed.IsEmpty(Ct)).ShouldBeTrue();

        (await other.Fill("Catalogue", _ => Append(store, "Billing"), Ct)).ShouldBeTrue();
        (await seed.Fill("Catalogue", _ => Append(store, "Shipping"), Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task Of_two_instances_that_start_together_one_seeds_and_the_other_waits_and_skips()
    {
        var (store, seed, other) = await Create();
        var runs = 0;
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Fill(CancellationToken _)
        {
            Interlocked.Increment(ref runs);
            inside.SetResult();
            await release.Task;               // the second instance starts while the first is between its steps
            await Append(store, "Billing");
        }

        var first = seed.Fill("Catalogue", Fill, Ct);
        await inside.Task.WaitAsync(Ct);
        var second = other.Fill("Catalogue", Fill, Ct);
        await Task.Delay(300, Ct);
        second.IsCompleted.ShouldBeFalse();   // it waits: the store is still empty, and it must not seed too
        release.SetResult();

        (await first).ShouldBeTrue();
        (await second).ShouldBeFalse();
        runs.ShouldBe(1);
    }
}
