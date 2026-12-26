namespace Tarol.Persistence.Contract;

/// <summary>The <see cref="ISettingStore"/> contract, run against every store, with <see cref="TarolSettings"/> on top.</summary>
public abstract class SettingStoreContract
{
    private static readonly HashSet<string> Secrets = ["T:Mail:Password"];

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates an empty store.</summary>
    protected abstract Task<ISettingStore> Create();

    protected static Dictionary<string, string?> Of(params (string Key, string? Value)[] values) => values.ToDictionary(static v => v.Key, static v => v.Value);

    [Fact]
    public async Task A_value_is_kept_changed_and_removed_with_who_did_it()
    {
        var store = await Create();
        (await store.All(Ct)).ShouldBeEmpty();

        await store.Save(Of(("T:Mail:Host", "a.example"), ("T:Mail:Port", "25")), Secrets, "ida", Ct);
        await store.Save(Of(("T:Mail:Host", "b.example"), ("T:Mail:Port", "25")), Secrets, "ivo", Ct);

        var all = (await store.All(Ct)).ToDictionary(static s => s.Key);
        all["T:Mail:Host"].Value.ShouldBe("b.example");
        all["T:Mail:Host"].ChangedBy.ShouldBe("ivo");
        all["T:Mail:Port"].ChangedBy.ShouldBe("ida", "an unchanged value keeps who set it");

        await store.Save(Of(("T:Mail:Host", null), ("T:Mail:User", null)), Secrets, "ida", Ct);
        (await store.All(Ct)).ShouldHaveSingleItem().Key.ShouldBe("T:Mail:Port");
    }
}
