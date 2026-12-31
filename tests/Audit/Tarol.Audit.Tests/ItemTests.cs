using Tarol.Persistence;

namespace Tarol.Audit.Tests;

/// <summary><see cref="ItemContract"/> in memory.</summary>
public sealed class ItemTests : ItemContract
{
    protected override Task<(IAggregateStore Events, IEventFeed Feed, IAuditStore Log)> Stores(EventCodec codec, TimeProvider time)
    {
        var events = new InMemoryAggregateStore(time, new InMemoryStoreOptions { Codec = codec });
        return Task.FromResult<(IAggregateStore, IEventFeed, IAuditStore)>((events, events, new InMemoryAuditStore()));
    }
}
