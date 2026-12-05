using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Persistence.Tests;

/// <summary>A value object declared in the same assembly as the JSON context below.</summary>
public readonly partial record struct TeamOwner([Length(1, 100)] string Value);

/// <summary>An aggregate whose event reaches a value object through <c>Option&lt;T&gt;</c>, as Tarol Atlas' <c>OwnerChanged</c>.</summary>
public partial class Team : AggregateRoot<Team>
{
    public Option<TeamOwner> Owner { get; private set; }

    public static Team Form()
    {
        var team = new Team(Id<Team>.New());
        team.Raise(new OwnerChanged(Option.None));
        return team;
    }

    public Success ChangeOwner(Option<TeamOwner> owner) => Raise(new OwnerChanged(owner));

    public sealed record OwnerChanged(Option<TeamOwner> Owner) : Event;

    private void On(OwnerChanged e) => Owner = e.Owner;
}

// The hazard TVAL011 reports, measured: the default mode keeps System.Text.Json's serialization fast path.
#pragma warning disable TVAL011
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Team.OwnerChanged))]
[JsonSerializable(typeof(TeamOwner))]
public partial class TeamFastPathJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Team.OwnerChanged))]
public partial class TeamUnlistedFastPathJson : JsonSerializerContext;
#pragma warning restore TVAL011

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Team.OwnerChanged))]
public partial class TeamJson : JsonSerializerContext;

/// <summary>
/// Tarol-Atlas upstream request 02: <c>ValueObjectJson.Options(context)</c> fixes reading only. A context with the default
/// <c>GenerationMode</c> serializes through its own options on its fast path and writes <c>{"value":…}</c>, which the codec
/// cannot read back. A metadata-only context round-trips.
/// </summary>
public sealed class ValueObjectCodecTests
{
    private static readonly TeamOwner Shop = TeamOwner.Create("Team Shop").GetValueOrThrow();

    private static (EventType Type, byte[] Payload) Encode(EventCodec codec, DomainEvent e)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var type = codec.Encode<Team>(e, buffer);
        return (type, buffer.WrittenSpan.ToArray());
    }

    [Fact]
    public void A_default_mode_context_writes_the_object_shape_the_codec_cannot_read()
    {
        var codec = new EventCodec(ValueObjectJson.Options(TeamFastPathJson.Default)).Add<Team>();

        var (type, payload) = Encode(codec, new Team.OwnerChanged(Shop));

        Encoding.UTF8.GetString(payload).ShouldBe("""{"owner":{"value":"Team Shop"}}""");
        Should.Throw<JsonException>(() => codec.Decode(codec.StreamTypeOf<Team>(), type, payload));
    }

    [Fact]
    public void A_default_mode_context_without_the_value_object_entry_cannot_write_it()
    {
        // the fast path asks the context's own options, which know no value object; the advice in the message leads to the case above
        var codec = new EventCodec(ValueObjectJson.Options(TeamUnlistedFastPathJson.Default)).Add<Team>();

        Should.Throw<NotSupportedException>(() => Encode(codec, new Team.OwnerChanged(Shop)));
    }

    [Fact]
    public void A_metadata_only_context_round_trips_the_bare_value()
    {
        var codec = new EventCodec(ValueObjectJson.Options(TeamJson.Default)).Add<Team>();
        var changed = new Team.OwnerChanged(Shop);

        var (type, payload) = Encode(codec, changed);

        Encoding.UTF8.GetString(payload).ShouldBe("""{"owner":"Team Shop"}""");
        codec.Decode(codec.StreamTypeOf<Team>(), type, payload).ShouldBe(changed);
    }

    [Fact]
    public void A_metadata_only_context_round_trips_none_as_null()
    {
        var codec = new EventCodec(ValueObjectJson.Options(TeamJson.Default)).Add<Team>();
        var cleared = new Team.OwnerChanged(Option.None);

        var (type, payload) = Encode(codec, cleared);

        Encoding.UTF8.GetString(payload).ShouldBe("""{"owner":null}""");
        codec.Decode(codec.StreamTypeOf<Team>(), type, payload).ShouldBe(cleared);
    }
}
