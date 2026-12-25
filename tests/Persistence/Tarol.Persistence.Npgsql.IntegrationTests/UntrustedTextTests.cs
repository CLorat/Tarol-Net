using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.IntegrationTests;

/// <summary>
/// Text from users that looks like a sealed field, or holds U+0000, on PostgreSQL: refused before a commit; rows an older
/// version stored are readable, hold back no other tenant and hide no sealed data (security findings persistence-01, -02).
/// </summary>
[Trait("Category", "Integration")]
public sealed class UntrustedTextTests(Postgres postgres)
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EventCodec Codec() => new EventCodec(new JsonSerializerOptions(PrivacyJson.Default.Options)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(PrivacyJson.Default, Contract.ContractJson.Default),
    }).Add<Patron>().Add<Purchase>().Add<Contract.Member>().Upcast<Patron>(new SignedUpToRegistered());

    private OperationContext NewTenant() => OperationContext.Start(Actor.User("eve"), Id<ITenant>.New(_time), _time);

    private static Guid TenantOf(OperationContext context) => context.Tenant.TryGetValue(out Id<ITenant> t) ? t.Value : Guid.Empty;

    private async Task<(NpgsqlAggregateStore Store, NpgsqlKeyStore? Keys)> Create(bool sealing, IOutboxReactions? reactions = null)
    {
        var schema = postgres.NewSchema();
        var keys = sealing ? postgres.KeyStore(_time, schema) : null;
        var store = new NpgsqlAggregateStore(postgres.DataSource, Codec(), _time, new NpgsqlStoreOptions { Schema = schema, Keys = keys, Reactions = reactions });
        await store.EnsureSchema(Ct);
        return (store, keys);
    }

    private Patron NewPatron(string name = "Eve", string city = "Berlin") => Patron.Register(Id<Patron>.New(_time), name, "eve@example.org", "1 Main Street", city, "DE");

    private static async Task Commit<T>(NpgsqlAggregateStore store, T aggregate, OperationContext context, long expected = 0)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        (await store.Append(aggregate, expected, context, Option.None, Ct)).ToResult().ShouldBe(Result.Success());
        AggregateChanges.Committed(aggregate);
    }

    private static async Task<Patron> Load(NpgsqlAggregateStore store, Id<Patron> id, OperationContext context) => (await store.Load(id, context, Ct)).GetValueOrThrow();

    private static string Forged(Guid subject)
    {
        var raw = new byte[Envelope.HeadSize + 12];
        subject.TryWriteBytes(raw);
        raw[19] = 1;
        return "tdp1." + System.Buffers.Text.Base64Url.EncodeToString(raw);
    }

    /// <summary>What the version before the fix stored for a city of <paramref name="text"/>.</summary>
    private async Task Poison(NpgsqlAggregateStore store, Id<Patron> id, string text) => await postgres.Execute($"""
        UPDATE {store.Schema}.events SET payload = jsonb_set(payload, ARRAY['city'], to_jsonb('{text}'::text)) WHERE stream_id = '{id.Value}';
        UPDATE {store.Schema}.streams SET state = jsonb_set(state, ARRAY['city'], to_jsonb('{text}'::text)) WHERE id = '{id.Value}';
        """);

    /// <summary>The feed up to <paramref name="count"/> events (it holds events back while an older transaction of another test runs).</summary>
    private static async Task<List<DomainEvent>> Feed(NpgsqlAggregateStore store, int count)
    {
        var events = new List<DomainEvent>();
        for (var i = 0; i < 300 && events.Count < count; i++)
        {
            events.Clear();
            await foreach (var e in store.ReadAll(GlobalPosition.Start, 1000, Ct))
                events.Add(e.Event.Event.Event);
            if (events.Count < count)
                await Task.Delay(100, Ct);
        }

        return events;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Text_That_Cannot_Be_Told_Apart_Or_Stored_Is_Refused_With_Its_Field(bool sealing)
    {
        var (store, keys) = await Create(sealing);
        await using var _ = keys;
        var context = NewTenant();
        foreach (var (patron, field, code) in new[]
        {
            (NewPatron(city: "tdp1.x"), "city", "Text.Reserved"),
            (NewPatron(city: Forged(Guid.CreateVersion7())), "city", "Text.Reserved"),
            (NewPatron(city: "Ber\0lin"), "city", "Text.Nul"),
            (NewPatron(name: "Eve\0"), "name", "Text.Nul"),
        })
        {
            (await store.Append(patron, 0, context, Option.None, Ct)).TryGetValue(out Violation? violation).ShouldBeTrue("the commit went through");
            var refused = violation.ShouldBeOfType<Invalid>().Errors.ShouldHaveSingleItem();
            (refused.Field, refused.Code).ShouldBe((field, code));
            (await store.Load(patron.Id, context, Ct)).IsNone.ShouldBeTrue();
        }

        (await postgres.Scalar($"SELECT count(*) FROM {store.Schema}.subject_keys")).ShouldBe(0L); // refused before a key was made
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Lookup_Of_A_Key_With_A_Nul_Character_Finds_Nothing(bool sealing)
    {
        var lookups = new StoreLookups().Define<Patron>("city", static p => p.City);
        var store = sealing ? postgres.SealedStore(_time, lookups, Codec()) : postgres.Store(_time, lookups, Codec());

        (await store.Find<Patron>("city", "Ber\0lin", NewTenant(), Ct)).IsNone.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Stored_Look_Alike_Reads_As_Text_And_Holds_Back_Nobody(bool sealing)
    {
        var (store, keys) = await Create(sealing);
        await using var _ = keys;
        var (evil, good) = (NewTenant(), NewTenant());
        // malformed; well-formed for a subject nobody has a key for; and for the writer's own stream
        var texts = new Func<Id<Patron>, string>[] { static _ => "tdp1.x", static _ => Forged(Guid.Empty), static id => Forged(id.Value) };
        var expected = new List<string>();
        foreach (var text in texts)
        {
            var eve = NewPatron();
            await Commit(store, eve, evil);
            await Poison(store, eve.Id, text(eve.Id));
            expected.Add(text(eve.Id));

            var loaded = await Load(store, eve.Id, evil);
            (loaded.Name, loaded.City).ShouldBe(("Eve", text(eve.Id)));
            await postgres.Execute($"UPDATE {store.Schema}.streams SET schema = -1 WHERE id = '{eve.Id.Value}'"); // replay
            (await Load(store, eve.Id, evil)).City.ShouldBe(text(eve.Id));

            loaded = await Load(store, eve.Id, evil);
            loaded.ChangeEmail("new@example.org");
            await Commit(store, loaded, evil, 1);                                    // the stream can still change, its state holds the text
            loaded = await Load(store, eve.Id, evil);
            (loaded.Email, loaded.City).ShouldBe(("new@example.org", text(eve.Id)));
        }

        await Commit(store, NewPatron("Ada", "Paris"), good);

        var feed = (await Feed(store, 7)).OfType<Patron.Registered>().ToList();
        feed.Select(static e => e.City).ShouldBe([.. expected, "Paris"]);
        feed.Select(static e => e.Name).ShouldBe(["Eve", "Eve", "Eve", "Ada"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Stored_Look_Alike_In_An_Event_Without_Sealed_Fields_Reads_As_Text(bool sealing)
    {
        var (store, keys) = await Create(sealing, OutboxReactions.From(static e => e is Patron.Relocated ? Moved : ReadOnlySpan<string>.Empty));
        await using var _ = keys;
        var context = NewTenant();
        var eve = NewPatron();
        await Commit(store, eve, context);
        eve.Relocate("Hamburg");
        await Commit(store, eve, context, 1);
        foreach (var text in new[] { "tdp1.x", Forged(Guid.Empty), Forged(eve.Id.Value) })
        {
            await Poison(store, eve.Id, text);

            (await store.Outbox.Claim(10, TimeSpan.FromMinutes(1), Ct)).ShouldHaveSingleItem().Event.Event.Event.Event.ShouldBe(new Patron.Relocated(text));
            _time.Advance(TimeSpan.FromMinutes(2));
            (await Feed(store, 2)).OfType<Patron.Relocated>().Single().City.ShouldBe(text);
        }
    }

    private static readonly string[] Moved = ["Moved"];

    [Fact]
    public async Task An_Old_Event_Version_Opens_Its_Sealed_Fields_Beside_A_Look_Alike()
    {
        var (store, keys) = await Create(sealing: true);
        await using var _ = keys;
        var context = NewTenant();
        foreach (var text in new Func<Id<Patron>, string>[] { static _ => "tdp1.x", static _ => Forged(Guid.Empty), static id => Forged(id.Value) })
        {
            var eve = NewPatron();
            await Commit(store, eve, context);
            await Poison(store, eve.Id, text(eve.Id));
            await postgres.Execute($"""
                UPDATE {store.Schema}.events SET alias = 'patron.signed_up', payload = (payload - 'name') || jsonb_build_object('fullName', payload->'name')
                WHERE stream_id = '{eve.Id.Value}';
                UPDATE {store.Schema}.streams SET state = NULL WHERE id = '{eve.Id.Value}';
                """);

            var loaded = await Load(store, eve.Id, context);
            (loaded.Name, loaded.Email, loaded.City).ShouldBe(("Eve", "eve@example.org", text(eve.Id)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_Erased_Subject_Still_Reads_As_Null_Beside_A_Look_Alike(bool ownStream)
    {
        var (store, keys) = await Create(sealing: true);
        await using var _ = keys;
        var context = NewTenant();
        var eve = NewPatron();
        await Commit(store, eve, context);
        var text = ownStream ? Forged(eve.Id.Value) : "tdp1.x";
        await Poison(store, eve.Id, text);
        await keys!.EraseSubject(TenantOf(context), eve.Id.Value, Ct);

        var loaded = await Load(store, eve.Id, context);
        (loaded.Name, loaded.City).ShouldBe((null, text));
        ((Patron.Registered)(await Feed(store, 1)).Single()).ShouldBe(new Patron.Registered(null, null, null, text, "DE")); // what a projection folds again
        await postgres.Execute($"UPDATE {store.Schema}.streams SET schema = -1 WHERE id = '{eve.Id.Value}'"); // replay
        loaded = await Load(store, eve.Id, context);
        (loaded.Name, loaded.City).ShouldBe((null, text));
    }

    [Fact]
    public async Task A_Sealed_Nul_Character_Reads_As_The_Replacement_Character()
    {
        var (store, keys) = await Create(sealing: true);
        await using var _ = keys;
        var context = NewTenant();
        var eve = NewPatron();
        await Commit(store, eve, context);
        (await keys!.Keys(TenantOf(context), [eve.Id.Value], create: false, Ct)).TryGet(eve.Id.Value, out var key).ShouldBeTrue();
        var envelope = new byte[Envelope.MaxLength(64)];
        var name = Encoding.UTF8.GetString(envelope, 0, Envelope.Seal(key, "\"Eve\\u0000\""u8, envelope));
        await postgres.Execute($"""
            UPDATE {store.Schema}.events SET payload = jsonb_set(payload, ARRAY['name'], to_jsonb('{name}'::text));
            UPDATE {store.Schema}.streams SET state = jsonb_set(state, ARRAY['name'], to_jsonb('{name}'::text));
            """);

        ((Patron.Registered)(await Feed(store, 1)).Single()).Name.ShouldBe("Eve\uFFFD");
        var loaded = await Load(store, eve.Id, context);
        loaded.Name.ShouldBe("Eve\uFFFD");
        loaded.Relocate("Hamburg");
        await Commit(store, loaded, context, 1);                                      // the state is stored again, without the character
    }

    [Fact]
    public async Task Seal_History_Seals_The_Personal_Fields_Beside_A_Look_Alike()
    {
        var (plain, _) = await Create(sealing: false);
        var context = NewTenant();
        var eve = NewPatron();
        await Commit(plain, eve, context);
        await Poison(plain, eve.Id, "tdp1.x");
        await using var keys = postgres.KeyStore(_time, plain.Schema);
        var store = new NpgsqlAggregateStore(postgres.DataSource, Codec(), _time, new NpgsqlStoreOptions { Schema = plain.Schema, Keys = keys });

        (await store.SealHistory<Patron>(500, Ct)).ShouldBe((1L, 1L));

        ((string)(await postgres.Scalar($"SELECT payload::text || state::text FROM {plain.Schema}.events, {plain.Schema}.streams"))!).ShouldNotContain("eve@example.org");
        var loaded = await Load(store, eve.Id, context);
        (loaded.Email, loaded.City).ShouldBe(("eve@example.org", "tdp1.x"));
    }
}
