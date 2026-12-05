using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Contract;

/// <summary>
/// The claims of <c>[Unique]</c> keys (C-16), written once and run against every store: they are claimed in the commit, moved,
/// released, freed by a tenant's erasure and by the retention, rebuilt from the streams, and exactly one of many concurrent
/// creations wins. Each test works in a fresh tenant; tests that read across tenants get a store of their own.
/// </summary>
public abstract class UniqueClaimsContract
{
    private static readonly DateTimeOffset Start = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);
    private readonly Option<Id<ITenant>> _tenant;
    private readonly Guid _system;
    private IAggregateStore? _store;

    protected UniqueClaimsContract()
    {
        Time = new FakeTimeProvider(Start);
        _tenant = Id<ITenant>.New(Time);
        _system = Guid.CreateVersion7();
    }

    /// <summary>The fake clock of the store.</summary>
    protected FakeTimeProvider Time { get; }

    /// <summary>A store that may be shared with other tests (they use other tenants).</summary>
    protected abstract IAggregateStore CreateStore(TimeProvider time);

    /// <summary>A store no other test writes to (a rebuild and the retention read every tenant).</summary>
    protected abstract Task<IAggregateStore> CreateIsolatedStore(TimeProvider time);

    /// <summary>The codec of the contract models.</summary>
    protected static EventCodec CreateCodec() => new EventCodec(new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options))
        .Add<Member>().Add<Tally>().Add<Component>();

    private IAggregateStore Store => _store ??= CreateStore(Time);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private OperationContext Alice => OperationContext.Start(Actor.User("alice"), _tenant, Time);
    private OperationContext OtherTenant { get; } = OperationContext.Start(Actor.User("bob"), Id<ITenant>.New(), TimeProvider.System);
    private Guid TenantId => _tenant.GetValueOrThrow().Value;

    private Component New(string name, string? code = null, Guid? system = null)
        => Component.Add(Id<Component>.New(Time), system ?? _system, name, code);

    private async Task<Result<GlobalPosition>> Append(Component component, long expected = 0, OperationContext? context = null, IAggregateStore? store = null)
    {
        var result = await (store ?? Store).Append(component, expected, context ?? Alice, Option.None, Ct);
        if (result.IsSuccess)
            AggregateChanges.Committed(component);
        return result;
    }

    private async Task<Component> Committed(Component component, long expected = 0, OperationContext? context = null, IAggregateStore? store = null)
    {
        (await Append(component, expected, context, store)).ToResult().ShouldBe(Result.Success());
        return component;
    }

    private static Result Taken(string error, string detail) => Result.Failure(Error.Conflict(error, detail));

    [Fact]
    public async Task A_second_stream_with_a_taken_key_fails_its_commit_with_the_declared_conflict()
    {
        var first = await Committed(New("Billing"));

        var second = New("Billing");
        (await Append(second)).ToResult().ShouldBe(Taken("Component.NameTakenInSystem", $"System+Name: {_system} / Billing"));

        (await Store.Load(second.Id, Alice, Ct)).IsNone.ShouldBeTrue();
        (await Store.Load(first.Id, Alice, Ct)).IsSome.ShouldBeTrue();
    }

    [Fact]
    public async Task Each_key_is_unique_on_its_own()
    {
        await Committed(New("Billing"));
        await Committed(New("Billing", system: Guid.CreateVersion7()));                  // the same name in another system
        await Committed(New("Billing", system: _system), context: OtherTenant);          // in another tenant
        await Committed(New("Ledger", code: "BIL-1"));
        (await Append(New("Payments", code: "bil-1"))).ToResult()                          // ignoring case: one key
            .ShouldBe(Taken("Component.CodeTaken", "Code: BIL-1"));
    }

    [Fact]
    public async Task A_changed_key_moves_the_claim_and_frees_the_old_one()
    {
        var component = await Committed(New("Billing"));
        component.Rename("Invoicing");
        await Committed(component, expected: 1);

        await Committed(New("Billing"));
        (await Append(New("Invoicing"))).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task A_commit_that_keeps_its_key_keeps_its_claim()
    {
        var component = await Committed(New("Billing", code: "B-1"));
        component.Rename("Billing");
        await Committed(component, expected: 1);
        (await Append(New("Billing"))).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task A_release_state_frees_the_key()
    {
        var component = await Committed(New("Billing", code: "B-1"));
        component.Decommission();
        await Committed(component, expected: 1);

        await Committed(New("Billing"));                                                  // released in its system
        (await Append(New("Other", code: "B-1"))).IsSuccess.ShouldBeFalse();              // the code is not released
    }

    [Fact]
    public async Task Find_takes_the_keys_name_and_compares_as_declared()
    {
        var component = await Committed(New("Billing", code: "B-1"));

        (await Store.Find<Component>("Code", "b-1", Alice, Ct)).ShouldBe(component.Id);
        (await Store.Find<Component>("System+Name", UniqueKey.Compose(_system.ToString(), "Billing")!, Alice, Ct)).ShouldBe(component.Id);
        (await Store.Find<Component>("System+Name", UniqueKey.Compose(_system.ToString(), "billing")!, Alice, Ct)).IsNone.ShouldBeTrue();
        (await Store.Find<Component>("Code", "b-1", OtherTenant, Ct)).IsNone.ShouldBeTrue();
    }

    [Fact]
    public async Task Concurrent_creations_with_one_key_commit_exactly_one()
    {
        var store = Store;                                                                // one store, created before the race
        var components = Enumerable.Range(0, 16).Select(_ => New("Billing")).ToArray();

        var results = await Task.WhenAll(components.Select(c => Task.Run(async () => await store.Append(c, 0, Alice, Option.None, Ct), Ct)));

        results.Count(static r => r.IsSuccess).ShouldBe(1);
        results.Where(static r => !r.IsSuccess).Select(static r => r.ToResult())
            .ShouldAllBe(r => r == Taken("Component.NameTakenInSystem", $"System+Name: {_system} / Billing"));
        var winner = components[Array.FindIndex(results, static r => r.IsSuccess)];
        (await Store.Find<Component>("System+Name", UniqueKey.Compose(_system.ToString(), "Billing")!, Alice, Ct)).ShouldBe(winner.Id);
    }

    [Fact]
    public async Task Deleting_a_tenants_claims_frees_its_keys_only()
    {
        await Committed(New("Billing", code: "B-1"));
        var other = await Committed(New("Billing", code: "B-1", system: _system), context: OtherTenant);

        (await ((IUniqueClaims)Store).DeleteUniqueClaims(TenantId, Ct)).ShouldBe(2);

        await Committed(New("Billing", code: "B-1"));
        (await Store.Find<Component>("Code", "B-1", OtherTenant, Ct)).ShouldBe(other.Id);
    }

    [Fact]
    public async Task The_erasure_participant_deletes_the_tenants_claims()
    {
        await Committed(New("Billing"));
        (await Append(New("Billing"))).IsSuccess.ShouldBeFalse();

        await new UniqueClaimsEraser((IUniqueClaims)Store).ForgetTenant(TenantId, Ct);

        await Committed(New("Billing"));
    }

    [Fact]
    public async Task The_retention_frees_the_keys_of_the_streams_it_deletes()
    {
        var store = await CreateIsolatedStore(Time);
        await Committed(New("Billing"), store: store);
        (await Append(New("Billing"), store: store)).IsSuccess.ShouldBeFalse();
        Time.Advance(TimeSpan.FromDays(2));

        (await ((IDataProtectionStore)store).DeleteStreams(Component.StreamType, Time.GetUtcNow().AddDays(-1), 10, Ct)).Count.ShouldBe(1);

        await Committed(New("Billing"), store: store);
    }

    [Fact]
    public async Task A_rebuild_restores_the_claims_and_reports_a_planted_duplicate()
    {
        var store = await CreateIsolatedStore(Time);
        var claims = (IUniqueClaims)store;
        var first = await Committed(New("Billing", code: "B-1"), store: store);
        await claims.DeleteUniqueClaims(TenantId, Ct);                                    // plant: the claims are gone …
        var second = await Committed(New("Billing", code: "B-2"), store: store);          // … so a second stream takes the name
        var third = await Committed(New("Ledger"), store: store);
        third.Decommission();
        await Committed(third, expected: 1, store: store);                                // released: claims nothing
        await Committed(New("Billing", system: _system), context: OtherTenant, store: store);

        var rebuild = await claims.RebuildUniqueClaims<Component>(Ct);

        rebuild.StreamType.ShouldBe(Component.StreamType);
        rebuild.Streams.ShouldBe(4);
        rebuild.Claims.ShouldBe(4);                                                       // B-1, B-2, Billing here, Billing in the other tenant
        var duplicate = rebuild.Duplicates.ShouldHaveSingleItem();
        (duplicate.Tenant, duplicate.Name, duplicate.Key).ShouldBe((TenantId, "System+Name", UniqueKey.Compose(_system.ToString(), "Billing")!));
        duplicate.Holder.ShouldBe(second.Id.Value);                                       // the stream that held the claim keeps it
        duplicate.Others.ShouldBe([first.Id.Value]);

        (await store.Find<Component>("Code", "B-1", Alice, Ct)).ShouldBe(first.Id);      // restored
        (await store.Find<Component>("System+Name", UniqueKey.Compose(_system.ToString(), "Billing")!, Alice, Ct)).ShouldBe(second.Id);
        (await Append(New("Payments", code: "b-1"), store: store)).IsSuccess.ShouldBeFalse();
        (await Append(New("Ledger"), store: store)).IsSuccess.ShouldBeTrue();

        (await claims.RebuildUniqueClaims<Component>(Ct)).Duplicates.Count.ShouldBe(1);   // safe to rerun
    }

    [Fact]
    public async Task A_rebuild_without_claims_gives_a_key_to_the_lowest_stream_id()
    {
        var store = await CreateIsolatedStore(Time);
        var claims = (IUniqueClaims)store;
        var a = await Committed(New("Billing"), store: store);
        await claims.DeleteUniqueClaims(TenantId, Ct);
        var b = await Committed(New("Billing"), store: store);
        await claims.DeleteUniqueClaims(TenantId, Ct);

        var duplicate = (await claims.RebuildUniqueClaims<Component>(Ct)).Duplicates.ShouldHaveSingleItem();

        var (low, high) = a.Id.Value.CompareTo(b.Id.Value) < 0 ? (a, b) : (b, a);
        duplicate.Holder.ShouldBe(low.Id.Value);
        duplicate.Others.ShouldBe([high.Id.Value]);
    }
}
