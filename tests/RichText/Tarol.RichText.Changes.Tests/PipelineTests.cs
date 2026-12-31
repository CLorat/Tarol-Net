using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Tarol.Changes;
using Tarol.Persistence;
using Tarol.Queries;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.RichText.Changes.Tests;

/// <summary>
/// A text as a member of a command, an event, a state and a row, through the pipeline and the store's JSON, in an application with the
/// usual settings and in one with settings that would break a text if it followed them.
/// </summary>
public sealed class PipelineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 8, 0, 0, TimeSpan.Zero);
    private static readonly TextRules Rules = new() { Headings = [1], Bold = true, Targets = ["machine"], Max = 200 };
    private static readonly FormattedText Text = FormattedText.Parse("""{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"weigh\u00a0it \ud83d\ude9a <now>"},{"text":"!","bold":true}]}]}""");

    public static TheoryData<string> Settings => ["Web", "Other"];

    private static JsonSerializerOptions Json(string settings) => settings == "Web" ? ProcedureJson.Default.Options : OtherJson.Default.Options;

    private static JsonTypeInfo<T> Info<T>(string settings) => Json(settings).GetTypeInfo<T>();

    private static async Task<(ChangeTest Test, Id<Procedure> Id)> Written(string settings)
    {
        var test = ChangeTest.At(Now, new ChangeTestOptions { StateOptions = Json(settings) });
        var started = await test.When(new StartProcedure("Goods inwards", Rules));
        var id = Id<Procedure>.From(started.Recorded[0].StreamId);
        (await test.When(new WriteText(id, Text, FormattedText.Empty.Mark()))).Events.ShouldBe([new Procedure.TextWritten(Text)]);
        return (test, id);
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task The_state_Should_be_what_its_events_say(string settings)
    {
        var (test, id) = await Written(settings);
        (await test.When(new RemarkProcedure(id, Text))).Result.IsSuccess.ShouldBeTrue();
        (await test.When(new PublishProcedure(id))).Result.IsSuccess.ShouldBeTrue();

        var state = test.StoredStateMatchesReplay(id, Json(settings));

        state.Text.ShouldBe(Text);
        state.Note.ShouldBe(Text);
        state.Published.ShouldBe(Text);
        state.Rules.ShouldBe(Rules);
        (await test.When(new RemarkProcedure(id, null))).Result.IsSuccess.ShouldBeTrue();
        test.StoredStateMatchesReplay(id, Json(settings)).Note.ShouldBeNull();
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task An_event_Should_hold_the_text_s_own_bytes(string settings)
    {
        var (test, id) = await Written(settings);
        var written = (Procedure.TextWritten)test.History(id)[^1].Event.Event;

        var json = JsonSerializer.Serialize(written, Info<Procedure.TextWritten>(settings));

        json.ShouldContain(Text.ToJson());
        JsonSerializer.Deserialize(json, Info<Procedure.TextWritten>(settings)).ShouldBe(written);
        // and as the store writes and reads it
        var codec = new EventCodec(new JsonSerializerOptions(Json(settings))).Add<Procedure>();
        var payload = new ArrayBufferWriter<byte>();
        var type = codec.Encode<Procedure>(written, payload);
        Encoding.UTF8.GetString(payload.WrittenSpan).ShouldContain(Text.ToJson());
        codec.Decode(codec.StreamTypeOf<Procedure>(), type, payload.WrittenSpan).ShouldBe(written);
        JsonSerializer.Serialize(new Procedure.Remarked(null), Info<Procedure.Remarked>(settings)).ShouldContain("null");
        // the rules keep their names, or the page couldn't read them
        JsonSerializer.Serialize(new Procedure.Restricted(Rules), Info<Procedure.Restricted>(settings)).Replace(" ", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal)
            .ShouldContain("""{"headings":[1],"lists":false,""");
    }

    [Theory, MemberData(nameof(Settings))]
    public void An_event_of_a_later_version_Should_be_read_and_written_as_it_was(string settings)
    {
        var name = settings == "Web" ? "text" : "TEXT";
        const string later = """{"v":1,"parts":[{"id":"aaaaa1","kind":"callout","tone":"stop","level":1},{"id":"aaaaa2","kind":"paragraph","runs":[{"text":"x","shade":3}],"align":"left"}],"language":"de"}""";

        var read = JsonSerializer.Deserialize($$"""{"{{name}}":{{later}}}""", Info<Procedure.TextWritten>(settings))!;

        FormattedText.Parse(read.Text.ToJson()).ShouldBe(read.Text);
        JsonSerializer.Serialize(read, Info<Procedure.TextWritten>(settings)).ShouldContain("\"shade\":3");
        read.Text.ToJson().Length.ShouldBe(later.Length);                               // nothing was lost, only sorted
    }

    [Fact]
    public async Task The_same_text_again_Should_write_no_event()
    {
        var (test, id) = await Written("Web");

        (await test.When(new WriteText(id, FormattedText.Parse(Text.ToJson().Replace("\"v\":1,", "", StringComparison.Ordinal).Replace("]}]}", "]}],\"v\":1.0}", StringComparison.Ordinal)), Text.Mark()))).Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refused_text_Should_say_where_and_write_nothing()
    {
        var (test, id) = await Written("Web");
        var heading = FormattedText.Parse("""{"v":1,"parts":[{"id":"aaaaa1","kind":"heading","level":2,"runs":[{"text":"x"}]}]}""");

        var refused = await test.When(new WriteText(id, heading, Text.Mark()));

        refused.Result.TryGetValue(out Violation? violation).ShouldBeTrue();
        violation.ShouldBe(new Invalid([new FieldError("text.aaaaa1", "Text.NotAllowed", "heading 2")]));
        refused.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_list_Should_have_the_text_in_its_row_and_its_words_in_a_column()
    {
        var (test, id) = await Written("Web");
        var rows = ProjectionTest<ProcedureRow>.Over(test.Store);
        await rows.CatchUp();

        var row = rows.Rows().ShouldHaveSingleItem();

        row.Text.ShouldBe(Text);
        row.Words.ShouldBe("weigh it \U0001f69a <now>!");
        JsonSerializer.Deserialize(JsonSerializer.Serialize(row, OtherJson.Default.ProcedureRow), OtherJson.Default.ProcedureRow).ShouldBe(row);
        row.Id.ShouldBe((Guid)id);
    }
}
