using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Changes;
using Tarol.Files;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Plans.Changes.Tests;

/// <summary>Both types in events and a state through the store's JSON, in an application with the usual settings and in one with settings that would break them if they followed them.</summary>
public sealed class PipelineTests
{
    private static readonly PlanSheets Drawings = PlanSheets.Parse("""{"sheets":[{"id":"0198a000-0000-7000-8000-000000000001","name":"Left side <1>","picture":{"id":"0198a000-0000-7000-8000-000000000011","width":4000,"height":1000,"small":"0198a000-0000-7000-8000-000000000012"}}]}""");
    private static readonly PlaceOnPlan Place = PlaceOnPlan.Parse("""{"of":"0198a000-0000-7000-8000-000000000021","sheet":"0198a000-0000-7000-8000-000000000001","x":10,"y":20}""");

    public static TheoryData<string> Settings => ["Web", "Other"];

    private static JsonSerializerOptions Json(string settings) => settings == "Web" ? TrailerJson.Default.Options : OtherJson.Default.Options;

    private static (EventCodec Codec, string Written, T Read) Stored<T>(string settings, T e, Func<string, string>? change = null)
        where T : DomainEvent
    {
        var codec = new EventCodec(new JsonSerializerOptions(Json(settings))).Add<TrailerModel>().Add<Damage>();
        var payload = new ArrayBufferWriter<byte>();
        var (type, stream) = e is TrailerModel.Drawn ? (codec.Encode<TrailerModel>(e, payload), codec.StreamTypeOf<TrailerModel>()) : (codec.Encode<Damage>(e, payload), codec.StreamTypeOf<Damage>());
        var written = Encoding.UTF8.GetString(payload.WrittenSpan);
        return (codec, written, (T)codec.Decode(stream, type, Encoding.UTF8.GetBytes(change?.Invoke(written) ?? written)));
    }

    [Theory, MemberData(nameof(Settings))]
    public void An_event_Should_hold_their_own_bytes(string settings)
    {
        var drawn = Stored(settings, new TrailerModel.Drawn(Drawings));
        drawn.Written.ShouldContain(Drawings.ToJson());
        drawn.Read.ShouldBe(new TrailerModel.Drawn(Drawings));
        var placed = Stored(settings, new Damage.Placed(Place));
        placed.Written.ShouldContain(Place.ToJson());
        placed.Read.ShouldBe(new Damage.Placed(Place));
        Stored(settings, new Damage.Placed(null)).Read.Place.ShouldBeNull();
    }

    [Theory, MemberData(nameof(Settings))]
    public void An_event_of_a_later_version_Should_be_read_without_what_is_new(string settings)
    {
        Stored(settings, new TrailerModel.Drawn(Drawings), static json => json.Replace("\"width\":4000", "\"lies\":{\"x\":0,\"y\":[1]},\"width\":4000", StringComparison.Ordinal)).Read.Drawings.ShouldBe(Drawings);
        Stored(settings, new Damage.Placed(Place), static json => json.Replace("\"x\":10", "\"area\":[{}],\"x\":10", StringComparison.Ordinal)).Read.Place.ShouldBe(Place);
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task The_state_Should_be_what_its_events_say_and_the_same_plan_no_event(string settings)
    {
        await using var services = new ServiceCollection().AddSingleton<IScopedFileStore>(new Uploaded()).BuildServiceProvider();
        var test = ChangeTest.At(new DateTimeOffset(2026, 12, 31, 8, 0, 0, TimeSpan.Zero), new ChangeTestOptions { StateOptions = Json(settings), Services = services });
        var id = Id<TrailerModel>.From((await test.When(new OfferModel("Curtainsider"))).Recorded[0].StreamId);

        (await test.When(new DrawModel(id, Drawings))).Events.ShouldBe([new TrailerModel.Drawn(Drawings)]);

        test.StoredStateMatchesReplay(id, Json(settings)).Drawings.ShouldBe(Drawings);
        // without a size, as the page may send it
        var unmeasured = PlanSheets.Parse(Drawings.ToJson().Replace("\"width\":4000,\"height\":1000,", "", StringComparison.Ordinal));
        unmeasured.ShouldNotBe(Drawings);
        (await test.When(new DrawModel(id, unmeasured))).Events.ShouldBeEmpty();
    }

    /// <summary>The store's answer for both pictures, without a store (HttpTests has one).</summary>
    private sealed class Uploaded : IScopedFileStore
    {
        public ValueTask<IReadOnlyList<StoredFile>> Usable(OperationContext context, string scope, IReadOnlyCollection<Id<IFile>> ids, CancellationToken cancellationToken)
            => new([.. ids.Select(static id => new StoredFile(new FileRef(id, FileTypes.Png, 1000, new string('0', 64)), id == Drawings.Sheets[0].Picture.Id ? new PictureSize(4000, 1000) : new PictureSize(1600, 400)))]);

        public ValueTask<Result<StoredFile>> Put(OperationContext context, string scope, Stream content, string? declaredType, FileRules rules, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<Option<ScopedFile>> Open(OperationContext context, string scope, Id<IFile> id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<bool> Delete(OperationContext context, string scope, Id<IFile> id, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
