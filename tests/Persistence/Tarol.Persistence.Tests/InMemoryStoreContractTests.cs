using Tarol.Persistence.Contract;

namespace Tarol.Persistence.Tests;

/// <summary>The store contract on the in-memory store, events kept as objects.</summary>
public sealed class InMemoryStoreContractTests : StoreContract
{
    protected override IAggregateStore CreateStore(TimeProvider time, StoreLookups lookups)
        => new InMemoryAggregateStore(time, new InMemoryStoreOptions { StateOptions = CreateCodec().Options, Lookups = lookups });
}

/// <summary>The store contract on the in-memory store, every event through the codec (P-15).</summary>
public sealed class InMemoryStoreWithCodecContractTests : StoreContract
{
    protected override IAggregateStore CreateStore(TimeProvider time, StoreLookups lookups)
        => new InMemoryAggregateStore(time, new InMemoryStoreOptions { Codec = CreateCodec(), Lookups = lookups });
}

/// <summary>The store contract with a key store: <see cref="Member"/>'s badge names are sealed (step 16).</summary>
public sealed class InMemorySealedStoreContractTests : StoreContract
{
    protected override IAggregateStore CreateStore(TimeProvider time, StoreLookups lookups)
        => new InMemoryAggregateStore(time, new InMemoryStoreOptions { Codec = CreateCodec(), Lookups = lookups, Keys = InMemoryKeyStore.Create(time) });
}

/// <summary>The outbox contract on the in-memory store.</summary>
public sealed class InMemoryOutboxContractTests : OutboxContract
{
    protected override Task<(IAggregateStore Store, IOutbox Outbox)> Create(TimeProvider time, IOutboxReactions reactions)
    {
        var store = new InMemoryAggregateStore(time, new InMemoryStoreOptions { Codec = CreateCodec(), Reactions = reactions });
        return Task.FromResult<(IAggregateStore, IOutbox)>((store, store.Outbox));
    }

    private static EventCodec CreateCodec() => new EventCodec(new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options)).Add<Member>().Add<Tally>();
}

/// <summary>The job rows contract on the in-memory store (step 14A).</summary>
public sealed class InMemoryJobRowsContractTests : JobRowsContract
{
    protected override Task<IJobRows> Create(TimeProvider time, TimeProvider? infrastructure = null)
        => Task.FromResult(new InMemoryAggregateStore(time, new InMemoryStoreOptions { InfrastructureTime = infrastructure }).Jobs);
}

/// <summary>The unique-key claims on the in-memory store (C-16).</summary>
public sealed class InMemoryUniqueClaimsContractTests : UniqueClaimsContract
{
    protected override IAggregateStore CreateStore(TimeProvider time)
        => new InMemoryAggregateStore(time, new InMemoryStoreOptions { Codec = CreateCodec() });

    protected override Task<IAggregateStore> CreateIsolatedStore(TimeProvider time) => Task.FromResult(CreateStore(time));
}

/// <summary>The users directory in the process (S-15).</summary>
public sealed class InMemoryUserNamesContractTests : UserNamesContract
{
    protected override Task<IUserNames> Create() => Task.FromResult<IUserNames>(new InMemoryUserNames());
}

/// <summary>One-time codes in the process.</summary>
public sealed class InMemorySignInCodesContractTests : SignInCodesContract
{
    protected override Task<ISignInCodes> Create() => Task.FromResult<ISignInCodes>(new InMemorySignInCodes());
}

/// <summary>Settings in the process.</summary>
public sealed class InMemorySettingStoreContractTests : SettingStoreContract
{
    protected override Task<ISettingStore> Create() => Task.FromResult<ISettingStore>(new InMemorySettingStore(TimeProvider.System));
}

/// <summary>The seed contract on the in-memory store (DATA-4); a process has one store, so both instances are the same seed.</summary>
public sealed class InMemoryStoreSeedContractTests : StoreSeedContract
{
    protected override Task<(IAggregateStore Store, IStoreSeed Seed, IStoreSeed Other)> Create()
    {
        var store = new InMemoryAggregateStore(TimeProvider.System, new InMemoryStoreOptions { Codec = CreateCodec() });
        return Task.FromResult<(IAggregateStore, IStoreSeed, IStoreSeed)>((store, store.Seed, store.Seed));
    }
}
