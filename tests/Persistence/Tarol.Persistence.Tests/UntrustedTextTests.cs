using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Tests;

/// <summary>
/// Text from users that looks like a sealed field, or holds U+0000: refused before a commit, and harmless where an older
/// version stored it (security findings persistence-01 and persistence-02).
/// </summary>
public sealed class UntrustedTextTests
{
    private static readonly Address Home = new("1 Main St", "London");
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly OperationContext _context = OperationContext.Start(Actor.User("eve"), Id<ITenant>.New(), TimeProvider.System);

    private static EventCodec Codec() => new EventCodec(new JsonSerializerOptions(PersonalJson.Default.Options))
        .Add<Customer>().Add<Order>().Add<Account>().Add<Review>().Upcast<Customer>(new SignedUpToRegistered());

    private static InMemoryAggregateStore Store(bool sealing)
        => new(TimeProvider.System, new InMemoryStoreOptions { Codec = Codec(), Keys = sealing ? InMemoryKeyStore.Create() : null });

    /// <summary>A well-formed envelope that no key sealed: <paramref name="subject"/>, key version 1, zero bytes.</summary>
    private static string Forged(Guid subject)
    {
        var raw = new byte[Envelope.HeadSize + 12];
        subject.TryWriteBytes(raw);
        raw[19] = 1;
        return "tdp1." + System.Buffers.Text.Base64Url.EncodeToString(raw);
    }

    private static string Sealed(KeyRing keys, Guid subject, string json)
    {
        keys.TryGet(subject, out var key).ShouldBeTrue();
        var envelope = new byte[Envelope.MaxLength(Encoding.UTF8.GetByteCount(json))];
        return Encoding.UTF8.GetString(envelope, 0, Envelope.Seal(key, Encoding.UTF8.GetBytes(json), envelope));
    }

    private async Task<FieldError> Refused<T>(InMemoryAggregateStore store, T aggregate)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        var appended = await store.Append(aggregate, 0, _context, Option.None, _ct);
        appended.TryGetValue(out Violation? violation).ShouldBeTrue("the commit went through");
        (await store.Load(aggregate.Id, _context, _ct)).IsNone.ShouldBeTrue();
        store.Recorded.ShouldBeEmpty();
        return violation.ShouldBeOfType<Invalid>().Errors.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plain_Text_That_Looks_Like_An_Envelope_Is_Refused_With_Its_Field(bool sealing)
    {
        foreach (var text in new[] { "tdp1.x", Forged(Guid.CreateVersion7()) })
        {
            var refused = await Refused(Store(sealing), Customer.Register("Eve", "eve@example.com", Home, text));
            (refused.Field, refused.Code).ShouldBe(("country", "Text.Reserved"));
        }

        (await Refused(Store(sealing), Account.Open("tdp1.x"))).Field.ShouldBe("number"); // an aggregate without personal data
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Nul_Character_Is_Refused_With_Its_Field(bool sealing)
    {
        var personal = await Refused(Store(sealing), Customer.Register("Eve\0", "eve@example.com", Home, "GB"));
        (personal.Field, personal.Code).ShouldBe(("name", "Text.Nul"));
        (await Refused(Store(sealing), Customer.Register("Eve", "eve@example.com", Home, "G\0B"))).Field.ShouldBe("country");
        (await Refused(Store(sealing), Customer.Register("Eve", "eve@example.com", new Address("1\0", "London"), "GB"))).Field.ShouldBe("home.street");

        var customer = Customer.Register("Eve", "eve@example.com", Home, "GB");
        customer.Describe(1999, ["fine", "not\0fine"]);
        (await Refused(Store(sealing), customer)).Field.ShouldBe("nicknames[1]");
    }

    [Fact]
    public async Task A_Nul_Character_In_A_Stored_State_Is_Refused_Without_A_Codec()
    {
        var refused = await Refused(new InMemoryAggregateStore(TimeProvider.System, PersonalJson.Default.Options), Account.Open("A\0"));
        (refused.Field, refused.Code).ShouldBe(("number", "Text.Nul"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Text_That_Only_Resembles_Either_Is_Kept(bool sealing)
    {
        foreach (var text in new[] { "tdp1.", "TDP1.x", "see tdp1.x", "tdp2.x", @"\u0000", @"a\", "Köln \u0001 漢字" })
        {
            var store = Store(sealing);
            var customer = Customer.Register(text, "eve@example.com", Home, text);
            (await store.Append(customer, 0, _context, Option.None, _ct)).IsSuccess.ShouldBeTrue(text);
            var loaded = (await store.Load(customer.Id, _context, _ct)).GetValueOrThrow();
            (loaded.Name, loaded.Country).ShouldBe((text, text));
        }
    }

    [Fact]
    public async Task Stored_Text_That_Looks_Like_An_Envelope_Reads_As_Text()
    {
        var codec = Codec();
        var stream = Guid.CreateVersion7();
        var keys = await InMemoryKeyStore.Create().Keys(Tenant, [stream], create: true, _ct);
        var name = Sealed(keys, stream, "\"Eve\"");

        // malformed, and well-formed for the writer's own stream: neither was sealed, "country" is not personal
        foreach (var text in new[] { "tdp1.x", "tdp1.AAAA", Forged(stream) })
        {
            var payload = Encoding.UTF8.GetBytes($$"""{"name":"{{name}}","email":null,"home":null,"country":"{{text}}"}""");
            codec.Decode("customer", new EventType("customer.registered", 1), payload, keys).ShouldBe(new Customer.Registered("Eve", null, null, text));

            // an old event is opened before its upcaster, when the codec knows no shape for it
            var old = Encoding.UTF8.GetBytes($$"""{"fullName":"{{name}}","country":"{{text}}"}""");
            codec.Decode("customer", new EventType("customer.signed_up", 1), old, keys).ShouldBe(new Customer.Registered("Eve", null, null, text));

            // JSON without a known shape (the change log's values)
            var opened = new ArrayBufferWriter<byte>();
            EventCodec.OpenState(Encoding.UTF8.GetBytes($"\"{text}\""), keys, opened);
            Encoding.UTF8.GetString(opened.WrittenSpan).ShouldBe($"\"{text}\"");
        }

        codec.Decode("customer", new EventType("customer.moved", 1), """{"country":"tdp1.x"}"""u8).ShouldBe(new Customer.Moved("tdp1.x")); // no keys
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Text_That_Names_Its_Own_Stream_Stays_Text_Once_The_Subject_Is_Erased(bool withKeys)
    {
        // null here failed the erasure and every rebuild of a projection whose column is not nullable
        var codec = Codec();
        var stream = Guid.CreateVersion7();
        var name = Sealed(await InMemoryKeyStore.Create().Keys(Tenant, [stream], create: true, _ct), stream, "\"Eve\"");
        var erased = withKeys ? new KeyRing(Tenant) : null;                          // null: a store without a key store reads the row
        erased?.Add(SubjectKey.Erased(Tenant, stream));
        var text = Forged(stream);

        var payload = Encoding.UTF8.GetBytes($$"""{"name":"{{name}}","email":null,"home":null,"country":"{{text}}"}""");
        codec.Decode("customer", new EventType("customer.registered", 1), payload, erased, [stream]).ShouldBe(new Customer.Registered(null, null, null, text));

        var opened = new ArrayBufferWriter<byte>();
        codec.OpenState("customer", Encoding.UTF8.GetBytes($$"""{"name":"{{name}}","country":"{{text}}"}"""), erased, [stream], opened).ShouldBeTrue();
        Encoding.UTF8.GetString(opened.WrittenSpan).ShouldBe($$"""{"name":null,"country":"{{text}}"}""");
    }

    [Fact]
    public async Task A_Value_Sealed_Before_Its_Mark_Was_Removed_Still_Reads_After_The_Erasure()
    {
        var stream = Guid.CreateVersion7();
        var keys = await InMemoryKeyStore.Create().Keys(Tenant, [stream], create: true, _ct);
        var payload = Encoding.UTF8.GetBytes($$"""{"author":"{{Sealed(keys, stream, "\"Eve\"")}}","score":"{{Sealed(keys, stream, "5")}}"}""");
        var erased = new KeyRing(Tenant);
        erased.Add(SubjectKey.Erased(Tenant, stream));

        Codec().Decode("review", new EventType("review.written", 1), payload, keys, [stream]).ShouldBe(new Review.Written("Eve", 5));
        Codec().Decode("review", new EventType("review.written", 1), payload, erased, [stream]).ShouldBe(new Review.Written(null, null));
    }

    [Fact]
    public async Task A_Tampered_Personal_Field_Still_Throws()
    {
        var stream = Guid.CreateVersion7();
        var keys = await InMemoryKeyStore.Create().Keys(Tenant, [stream], create: true, _ct);
        var payload = Encoding.UTF8.GetBytes($$"""{"name":"{{Forged(stream)}}","email":null,"home":null,"country":"GB"}""");

        Should.Throw<CryptographicException>(() => Codec().Decode("customer", new EventType("customer.registered", 1), payload, keys));
    }

    [Fact]
    public async Task A_Nul_Character_Sealed_By_An_Older_Version_Reads_As_The_Replacement_Character()
    {
        var stream = Guid.CreateVersion7();
        var keys = await InMemoryKeyStore.Create().Keys(Tenant, [stream], create: true, _ct);
        var name = Sealed(keys, stream, """ "\u0000Eve\u0000" """.Trim());
        var email = Sealed(keys, stream, """ "a\\u0000\\\u0000" """.Trim());                // an escaped backslash before "u0000" is text
        var payload = Encoding.UTF8.GetBytes($$"""{"name":"{{name}}","email":"{{email}}","home":null,"country":"GB"}""");

        Codec().Decode("customer", new EventType("customer.registered", 1), payload, keys)
            .ShouldBe(new Customer.Registered("\uFFFDEve\uFFFD", "a\\u0000\\\uFFFD", null, "GB"));
    }
}
