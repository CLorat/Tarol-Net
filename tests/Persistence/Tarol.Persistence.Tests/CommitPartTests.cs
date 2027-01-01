using Tarol.Kernel;
using Tarol.Options;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Tests;

/// <summary>What a package writes with a commit of the in-memory store.</summary>
public sealed class CommitPartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Part(Func<StoreCommit, Violation?> join) : IInMemoryCommitPart
    {
        public List<StoreCommit> Joined { get; } = [];

        public Violation? Join(StoreCommit commit)
        {
            Joined.Add(commit);
            return join(commit);
        }
    }

    [Fact]
    public async Task A_part_Should_see_a_commit_that_will_be_stored_and_no_other()
    {
        var part = new Part(static _ => null);
        var store = new InMemoryAggregateStore(TimeProvider.System, new InMemoryStoreOptions { Parts = [part] });
        var context = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), TimeProvider.System);
        var account = Account.Open("1");
        account.Deposit(5).IsSuccess.ShouldBeTrue();

        (await store.Append(account, 0, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        var commit = part.Joined.ShouldHaveSingleItem();
        commit.Stream.ShouldBe(new StreamRef(context.Tenant.GetValueOrThrow().Value, "account", account.Id.Value));
        commit.Aggregate.ShouldBe(typeof(Account));
        commit.Context.ShouldBeSameAs(context);
        commit.Events.Select(static e => e.Event).ShouldBe([new Account.Opened("1"), new Account.Deposited(5)]);

        (await store.Append(account, 0, context, Option.None, Ct)).IsSuccess.ShouldBeFalse();       // the version conflict is found first
        part.Joined.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_refusal_Should_store_nothing_and_ask_no_further_part()
    {
        var (refusing, last) = (new Part(static _ => Error.Conflict("Part.Refused")), new Part(static _ => null));
        var store = new InMemoryAggregateStore(TimeProvider.System, new InMemoryStoreOptions { Parts = [refusing, last] });
        var context = OperationContext.Start(Actor.User("ada"), Option.None, TimeProvider.System);

        (await store.Append(Account.Open("1"), 0, context, new IdempotencyKey(Option.None, "s", "k"), Ct)).TryGetValue(out Violation? refused).ShouldBeTrue();
        refused.ShouldBeOfType<Error>().Code.ShouldBe("Part.Refused");
        last.Joined.ShouldBeEmpty();
        store.Recorded.ShouldBeEmpty();
        (await store.Seen(new IdempotencyKey(Option.None, "s", "k"), Ct)).IsNone.ShouldBeTrue();
    }
}
