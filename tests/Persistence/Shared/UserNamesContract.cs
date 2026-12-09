using Tarol.Kernel;
using Tarol.Options;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Contract;

/// <summary>The <see cref="IUserNames"/> contract (S-15), written once and run against every store: each test gets a directory of its own.</summary>
public abstract class UserNamesContract
{
    private static readonly Option<Id<ITenant>> TenantA = (Id<ITenant>)Guid.Parse("0193a000-0000-7000-8000-00000000000a");
    private static readonly Option<Id<ITenant>> TenantB = (Id<ITenant>)Guid.Parse("0193b000-0000-7000-8000-00000000000b");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates a users directory of its own.</summary>
    protected abstract Task<IUserNames> Create();

    [Fact]
    public async Task Record_inserts_and_replaces_a_name_per_tenant()
    {
        var names = await Create();

        await names.Record(TenantA, "alice", "Alice", Ct);
        await names.Record(TenantA, "alice", "Alice Renamed", Ct);
        await names.Record(TenantB, "alice", "Another Alice", Ct);
        await names.Record(Option.None, "alice", "Tenantless Alice", Ct);

        (await names.Find(TenantA, ["alice", "nobody"], Ct)).ShouldBe([new UserName("alice", "Alice Renamed")]);
        (await names.Find(TenantB, ["alice"], Ct)).ShouldBe([new UserName("alice", "Another Alice")]);
        (await names.Find(Option.None, ["alice", "alice"], Ct)).ShouldBe([new UserName("alice", "Tenantless Alice")]);
        (await names.Find(TenantA, [], Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Find_answers_every_known_id_and_leaves_unknown_ones_out()
    {
        var names = await Create();
        foreach (var i in Enumerable.Range(0, 5))
            await names.Record(TenantA, "user-" + i, "User " + i, Ct);

        var found = await names.Find(TenantA, ["user-4", "user-0", "ghost", "user-2"], Ct);

        found.OrderBy(u => u.Id, StringComparer.Ordinal).ShouldBe([new("user-0", "User 0"), new("user-2", "User 2"), new("user-4", "User 4")]);
    }

    [Fact]
    public async Task Forget_removes_a_name_in_its_tenant_only()
    {
        var names = await Create();
        await names.Record(TenantA, "alice", "Alice", Ct);
        await names.Record(TenantB, "alice", "Alice B", Ct);

        (await names.Forget(TenantA, "alice", Ct)).ShouldBeTrue();
        (await names.Forget(TenantA, "alice", Ct)).ShouldBeFalse();

        (await names.Find(TenantA, ["alice"], Ct)).ShouldBeEmpty();
        (await names.Find(TenantB, ["alice"], Ct)).ShouldBe([new UserName("alice", "Alice B")]);
    }

    [Fact]
    public async Task Record_refuses_empty_and_too_long_values()
    {
        var names = await Create();

        await Should.ThrowAsync<ArgumentException>(async () => await names.Record(TenantA, "", "Alice", Ct));
        await Should.ThrowAsync<ArgumentException>(async () => await names.Record(TenantA, "alice", " ", Ct));
        await Should.ThrowAsync<ArgumentException>(async () => await names.Record(TenantA, new string('x', UserNames.MaxIdLength + 1), "Alice", Ct));
        await Should.ThrowAsync<ArgumentException>(async () => await names.Record(TenantA, "alice", new string('x', UserNames.MaxNameLength + 1), Ct));
        await names.Record(TenantA, new string('x', UserNames.MaxIdLength), new string('y', UserNames.MaxNameLength), Ct);
    }
}
