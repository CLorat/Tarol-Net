using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.IntegrationTests;

/// <summary>
/// A new version of an event whose upcast changes a value and no field (N-69): two versions of one application on one database,
/// <see cref="Before"/>, whose prices are in euros, and <see cref="After"/>, whose prices are in cents. Two aggregates of one
/// assembly cannot have one stream type (TPRM028), so <see cref="Deploy"/> hands the stored rows from one to the other.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class EventVersionTests(Postgres postgres)
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The old application: version 1 of both events.</summary>
    public static partial class Before
    {
        [StreamType("tariff-before")]
        [Unique(nameof(Price), Error = "Tariff.PriceTaken")]
        public partial class Tariff : AggregateRoot<Tariff>
        {
            public EntitySet<Extra> Extras { get; } = [];
            public int Price { get; private set; }

            public static Tariff Open(Id<Tariff> id, int price)
            {
                var tariff = new Tariff(id);
                tariff.Raise(new Priced(price));
                return tariff;
            }

            public Success Reprice(int price) => Raise(new Priced(price));

            public Extra Add(int price) => Raise(new Extra.Added(price));

            [EventType("tariff.priced", 1)]
            public sealed record Priced(int Price) : Event;

            private void On(Priced e) => Price = e.Price;
        }

        public partial class Extra : Entity<Tariff, Extra>
        {
            public int Price { get; private set; }

            [EventType("tariff.extra.added", 1)]
            public sealed record Added(int Price) : Created;

            private void On(Added e) => Price = e.Price;
        }
    }

    /// <summary>The new application: the same fields, but version 2 of both events holds cents.</summary>
    public static partial class After
    {
        [StreamType("tariff-after")]
        [Unique(nameof(Price), Error = "Tariff.PriceTaken")]
        public partial class Tariff : AggregateRoot<Tariff>
        {
            public EntitySet<Extra> Extras { get; } = [];
            public int Price { get; private set; }

            public static Tariff Open(Id<Tariff> id, int price)
            {
                var tariff = new Tariff(id);
                tariff.Raise(new Priced(price));
                return tariff;
            }

            public Success Reprice(int price) => Raise(new Priced(price));

            [EventType("tariff.priced", 2)]
            public sealed record Priced(int Price) : Event;

            private void On(Priced e) => Price = e.Price;
        }

        public partial class Extra : Entity<Tariff, Extra>
        {
            public int Price { get; private set; }

            [EventType("tariff.extra.added", 2)]
            public sealed record Added(int Price) : Created;

            private void On(Added e) => Price = e.Price;
        }
    }

    private sealed class ToCents(string alias) : IEventUpcaster
    {
        public EventType From => new(alias, 1);
        public EventType Into => new(alias, 2);
        public void Upcast(JsonObject payload) => payload["price"] = (int)payload["price"]! * 100;
    }

    private async Task<(NpgsqlAggregateStore Before, NpgsqlAggregateStore After)> Applications()
    {
        var options = new NpgsqlStoreOptions { Schema = postgres.NewSchema() };
        var before = new NpgsqlAggregateStore(postgres.DataSource, new EventCodec(new JsonSerializerOptions(VersionJson.Default.Options)).Add<Before.Tariff>(), _time, options);
        var after = new NpgsqlAggregateStore(postgres.DataSource, new EventCodec(new JsonSerializerOptions(VersionJson.Default.Options)).Add<After.Tariff>()
            .Upcast<After.Tariff>(new ToCents("tariff.priced")).Upcast<After.Tariff>(new ToCents("tariff.extra.added")), _time, options);
        await before.EnsureSchema(Ct);
        return (before, after);
    }

    /// <summary>From now on the application with <paramref name="store"/> runs on what is stored.</summary>
    private async Task Deploy<T>(NpgsqlAggregateStore store)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        foreach (var table in new[] { "streams", "events", "lookups" })
            await postgres.Execute($"UPDATE {store.Schema}.{table} SET type = '{T.StreamType}'");
    }

    private OperationContext NewTenant() => OperationContext.Start(Actor.User("alice"), Id<ITenant>.New(_time), _time);

    private static async Task Commit<T>(NpgsqlAggregateStore store, T aggregate, long expected, OperationContext context)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        (await store.Append(aggregate, expected, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        AggregateChanges.Committed(aggregate);
    }

    private static async Task<T> Load<T>(NpgsqlAggregateStore store, Guid id, OperationContext context)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => (await store.Load((Id<T>)id, context, Ct)).GetValueOrThrow();

    private async Task<int> SchemaOf(NpgsqlAggregateStore store, Guid id) => (int)(await postgres.Scalar($"SELECT schema FROM {store.Schema}.streams WHERE id = '{id}'"))!;

    [Fact]
    public async Task A_state_from_before_an_upcast_is_replayed_and_the_next_commit_rewrites_it()
    {
        var (before, after) = await Applications();
        var context = NewTenant();
        var old = Before.Tariff.Open(Id<Before.Tariff>.New(_time), 3);
        old.Add(2);
        await Commit(before, old, 0, context);
        await Deploy<After.Tariff>(after);

        var loaded = await Load<After.Tariff>(after, old.Id.Value, context);
        loaded.Price.ShouldBe(300);
        loaded.Extras.ShouldHaveSingleItem().Price.ShouldBe(200);
        (await after.Load([(Id<After.Tariff>)old.Id.Value], context, Ct)).ShouldHaveSingleItem().Price.ShouldBe(300);
        (await after.LoadAt((Id<After.Tariff>)old.Id.Value, 1, context, Ct)).GetValueOrThrow().Price.ShouldBe(300);
        (await after.LoadAt((Id<After.Tariff>)old.Id.Value, 2, context, Ct)).GetValueOrThrow().Extras.ShouldHaveSingleItem().Price.ShouldBe(200);

        loaded.Reprice(450);
        await Commit(after, loaded, 2, context);
        (await SchemaOf(after, old.Id.Value)).ShouldBe(After.Tariff.StateSchema);
        var again = await Load<After.Tariff>(after, old.Id.Value, context);
        (again.Price, again.Extras.Single().Price).ShouldBe((450, 200));
    }

    [Fact]
    public async Task RebuildStates_rewrites_the_states_from_before_an_upcast()
    {
        var (before, after) = await Applications();
        var context = NewTenant();
        var old = Before.Tariff.Open(Id<Before.Tariff>.New(_time), 3);
        await Commit(before, old, 0, context);
        await Deploy<After.Tariff>(after);
        await Commit(after, After.Tariff.Open(Id<After.Tariff>.New(_time), 700), 0, context);
        // the state of a person's export (IDataSubjects.Export) is the stored one
        async Task<int> Exported() => JsonElement.Parse((await after.StateOf(new StreamRef(context.Tenant.GetValueOrThrow().Value, After.Tariff.StreamType, old.Id.Value), old.Id.Value, Ct))!)
            .GetProperty("price").GetInt32();
        (await Exported()).ShouldBe(3);

        (await after.RebuildStates<After.Tariff>(Ct)).ShouldBe(1);
        (await postgres.Scalar($"SELECT state->>'price' FROM {after.Schema}.streams WHERE id = '{old.Id.Value}'")).ShouldBe("300");
        (await Exported()).ShouldBe(300);
        (await after.RebuildStates<After.Tariff>(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Two_versions_of_an_application_side_by_side_replay_each_others_states()
    {
        var (before, after) = await Applications();
        var context = NewTenant();
        var id = Id<Before.Tariff>.New(_time);
        await Commit(before, Before.Tariff.Open(id, 3), 0, context);

        for (var version = 1; version < 7; version += 2)
        {
            await Deploy<After.Tariff>(after);
            (await after.RebuildStates<After.Tariff>(Ct)).ShouldBe(1);                              // the state is the new application's
            await Deploy<Before.Tariff>(before);
            var old = await Load<Before.Tariff>(before, id.Value, context);
            old.Price.ShouldBe(2 + version);
            old.Reprice(3 + version);
            old.Reprice(4 + version);
            await Commit(before, old, version, context);                                            // and the old one's again
            (await SchemaOf(before, id.Value)).ShouldBe(Before.Tariff.StateSchema);
            await Deploy<After.Tariff>(after);
            (await Load<After.Tariff>(after, id.Value, context)).Price.ShouldBe((4 + version) * 100);
        }

        // what the old application cannot do is read an event of version 2, so it cannot replay a stream that holds one
        var current = await Load<After.Tariff>(after, id.Value, context);
        current.Reprice(1250);
        await Commit(after, current, 7, context);
        await Deploy<Before.Tariff>(before);
        (await Should.ThrowAsync<InvalidOperationException>(async () => _ = await Load<Before.Tariff>(before, id.Value, context))).Message.ShouldContain("'tariff.priced' v2");
    }

    [Fact]
    public async Task A_version_without_an_upcaster_refuses_to_load_what_was_stored_before()
    {
        var (before, _) = await Applications();
        var context = NewTenant();
        var old = Before.Tariff.Open(Id<Before.Tariff>.New(_time), 3);
        await Commit(before, old, 0, context);
        var forgotten = new NpgsqlAggregateStore(postgres.DataSource, new EventCodec(new JsonSerializerOptions(VersionJson.Default.Options)).Add<After.Tariff>(), _time,
            new NpgsqlStoreOptions { Schema = before.Schema });
        await Deploy<After.Tariff>(forgotten);

        (await Should.ThrowAsync<InvalidOperationException>(async () => _ = await Load<After.Tariff>(forgotten, old.Id.Value, context)))
            .Message.ShouldContain("'tariff.priced' v1 and no upcaster");
    }

    [Fact]
    public async Task The_claim_of_a_unique_key_keeps_the_old_value_until_it_is_rebuilt()
    {
        var (before, after) = await Applications();
        var context = NewTenant();
        await Commit(before, Before.Tariff.Open(Id<Before.Tariff>.New(_time), 3), 0, context);
        await Deploy<After.Tariff>(after);
        (await after.RebuildStates<After.Tariff>(Ct)).ShouldBe(1);
        async Task<object?> Claim() => await postgres.Scalar($"SELECT key FROM {after.Schema}.lookups WHERE starts_with(lookup, 'unique:')");

        (await Claim()).ShouldBe("3");
        (await after.RebuildUniqueClaims<After.Tariff>(Ct)).Claims.ShouldBe(1);
        (await Claim()).ShouldBe("300");
    }

    [Fact]
    public async Task Side_by_side_a_unique_key_is_claimed_by_the_version_that_committed_last()
    {
        var (before, after) = await Applications();
        var context = NewTenant();
        var id = Id<Before.Tariff>.New(_time);
        await Commit(before, Before.Tariff.Open(id, 3), 0, context);
        await Deploy<After.Tariff>(after);
        (await after.RebuildUniqueClaims<After.Tariff>(Ct)).Claims.ShouldBe(1);                    // 300

        await Deploy<Before.Tariff>(before);
        var old = await Load<Before.Tariff>(before, id.Value, context);
        old.Add(2);                                                                                // not the key, and it is claimed as 3 again
        await Commit(before, old, 1, context);

        await Deploy<After.Tariff>(after);
        await Commit(after, After.Tariff.Open(Id<After.Tariff>.New(_time), 300), 0, context);      // so 300 is free, though the first one has it
        (await Load<After.Tariff>(after, id.Value, context)).Price.ShouldBe(300);
        (await after.RebuildUniqueClaims<After.Tariff>(Ct)).Duplicates.ShouldHaveSingleItem();     // what to do once the old version is gone
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EventVersionTests.Before.Tariff.Priced), TypeInfoPropertyName = "PricedBefore")]
[JsonSerializable(typeof(EventVersionTests.Before.Extra.Added), TypeInfoPropertyName = "AddedBefore")]
[JsonSerializable(typeof(EventVersionTests.After.Tariff.Priced), TypeInfoPropertyName = "PricedAfter")]
[JsonSerializable(typeof(EventVersionTests.After.Extra.Added), TypeInfoPropertyName = "AddedAfter")]
internal sealed partial class VersionJson : JsonSerializerContext;
