using System.Text.Json;

namespace Tarol.RichText.Changes.Tests;

/// <summary>What a page sends and gets: the save, its refusals at the right part, the comparison, and the OpenAPI document its client is made from.</summary>
public sealed class HttpTests
{
    private const string Rules = """{"headings":[1],"bold":true,"tables":true,"targets":["machine"]}""";
    private const string First = """{"v":1,"parts":[{"id":"aaaaa1","kind":"heading","level":1,"runs":[{"text":"Goods\u00a0inwards \ud83d\ude9a"}]}]}""";

    private static Task<string> Start(ProcedureApp app) => app.Created("/procedures", $$"""{"title":"Goods inwards","rules":{{Rules}}}""");

    private static async Task<JsonElement> View(ProcedureApp app, string id) => JsonElement.Parse((await app.Send("GET", $"/procedures/{id}")).Body);

    private static async Task<(int Status, JsonElement Body)> Save(ProcedureApp app, string id, string text, string? from = null)
    {
        from ??= (await View(app, id)).GetProperty("mark").GetString();
        var (status, body) = await app.Send("PUT", $"/procedures/{id}/text", $$"""{"text":{{text}},"from":"{{from}}"}""");
        return (status, body.Length == 0 ? default : JsonElement.Parse(body));
    }

    [Fact]
    public async Task A_text_Should_be_saved_and_come_back_in_its_normal_form()
    {
        await using var app = await ProcedureApp.Start();
        var id = await Start(app);

        (await Save(app, id, First)).Status.ShouldBeInRange(200, 204);

        var body = (await app.Send("GET", $"/procedures/{id}")).Body;
        body.ShouldContain(""""text":{"v":1,"parts":[{"id":"aaaaa1","kind":"heading","level":1,"runs":[{"text":"Goods"""" + "\u00a0" + "inwards \U0001f69a\"}]}]}");
        body.ShouldContain($"\"mark\":\"{FormattedText.Parse(First).Mark()}\"");
    }

    [Fact]
    public async Task Errors_Should_stand_at_their_part_and_a_page_that_allows_more_change_nothing()
    {
        await using var app = await ProcedureApp.Start();
        var id = await Start(app);

        var (status, problem) = await Save(app, id, """
            {"v":1,"parts":[{"id":"aaaaa1","kind":"heading","level":2,"runs":[{"text":"x"}]},
             {"id":"wep005","kind":"table","columns":[{"id":"ca0001"}],"rows":[{"id":"ra0001","cells":[{"lines":[{"kind":"paragraph","runs":[{"text":"a\u202eb"}]}]}]}]}]}
            """);

        status.ShouldBe(400);
        problem.GetProperty("errors").GetProperty("text.aaaaa1")[0].GetString().ShouldBe("Text.NotAllowed");
        problem.GetProperty("errorDetails").GetProperty("text.aaaaa1")[0].GetProperty("detail").GetString().ShouldBe("heading 2");
        problem.GetProperty("errors").GetProperty("text.wep005/ra0001/ca0001")[0].GetString().ShouldBe("Text.Character");
        (await View(app, id)).GetProperty("text").GetRawText().ShouldBe("""{"v":1,"parts":[]}""");
    }

    [Fact]
    public async Task Somebody_else_s_save_Should_be_a_conflict_and_a_note_beside_the_text_none()
    {
        await using var app = await ProcedureApp.Start();
        var id = await Start(app);
        var mark = (await View(app, id)).GetProperty("mark").GetString()!;

        (await app.Send("PUT", $"/procedures/{id}/note", """{"note":{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"a tick"}]}]}}""")).Status.ShouldBeInRange(200, 204);
        (await Save(app, id, First, mark)).Status.ShouldBeInRange(200, 204);
        (await Save(app, id, """{"v":1,"parts":[]}""", mark)).Status.ShouldBe(409);
        (await View(app, id)).GetProperty("text").GetRawText().ShouldBe(FormattedText.Parse(First).ToJson());
    }

    [Fact]
    public async Task Another_tenant_s_machine_Should_be_refused_like_one_that_is_not_there()
    {
        await using var app = await ProcedureApp.Start();
        var id = await Start(app);
        var own = await app.Created("/machines", """{"name":"Scale"}""");
        var foreign = await app.Created("/machines", """{"name":"Press"}""", ProcedureApp.TenantB);
        static string To(string machine) => $$"""{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[{"target":"machine","id":"{{machine}}"}]}]}""";

        var (status, there) = await Save(app, id, To(foreign));
        var (_, nowhere) = await Save(app, id, To("0193a000-0000-7000-8000-0000000000ff"));

        status.ShouldBe(400);
        there.GetProperty("errors").GetRawText().ShouldBe(nowhere.GetProperty("errors").GetRawText());
        there.GetRawText().ShouldNotContain("Press");
        (await Save(app, id, To(own))).Status.ShouldBeInRange(200, 204);
    }

    [Theory]
    [InlineData("""{"v":1}""")]
    [InlineData("\"x\"")]
    [InlineData("""{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"\ud83d"}]}]}""")]
    public async Task What_is_no_text_Should_be_a_400_at_its_member(string text)
    {
        await using var app = await ProcedureApp.Start();
        var id = await Start(app);

        var (status, problem) = await Save(app, id, text);

        status.ShouldBe(400, problem.GetRawText());
        problem.GetProperty("errors").TryGetProperty("text", out _).ShouldBeTrue(problem.GetRawText());
    }

    [Fact]
    public async Task A_text_that_is_missing_null_or_of_another_version_Should_be_refused_before_anything_is_loaded()
    {
        await using var app = await ProcedureApp.Start();
        var id = await Start(app);

        foreach (var (body, code) in new[] { ("""{"from":""}""", "Required"), ("""{"text":null,"from":""}""", "Required"), ("""{"text":{"v":2},"from":""}""", "Text.Version") })
        {
            var (status, answer) = await app.Send("PUT", $"/procedures/{id}/text", body);
            status.ShouldBe(400, answer);
            JsonElement.Parse(answer).GetProperty("errors").GetProperty("text")[0].GetString().ShouldBe(code);
        }
        // an optional text may be left out or null
        (await app.Send("PUT", $"/procedures/{id}/note", """{"note":null}""")).Status.ShouldBeInRange(200, 204);
        (await app.Send("PUT", $"/procedures/{id}/note", "{}")).Status.ShouldBeInRange(200, 204);
    }

    [Fact]
    public async Task Stricter_rules_Should_lose_nothing_and_be_something_to_do()
    {
        await using var app = await ProcedureApp.Start();
        var id = await Start(app);
        (await Save(app, id, First)).Status.ShouldBeInRange(200, 204);

        (await app.Send("PUT", $"/procedures/{id}/rules", """{"rules":{}}""")).Status.ShouldBeInRange(200, 204);

        (await View(app, id)).GetProperty("toDos").GetRawText().ShouldBe("""[{"path":"aaaaa1","code":"Text.NotAllowed","detail":"heading 1"}]""");
        (await Save(app, id, First.Replace("""}]}]}""", """}]},{"id":"aaaaa2","kind":"paragraph","runs":[{"text":"more"}]}]}""", StringComparison.Ordinal))).Status.ShouldBeInRange(200, 204);
    }

    [Fact]
    public async Task The_comparison_Should_be_what_the_page_draws()
    {
        await using var app = await ProcedureApp.Start();
        var id = await Start(app);
        (await Save(app, id, """{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"by the clerk"}]}]}""")).Status.ShouldBeInRange(200, 204);
        (await app.Send("POST", $"/procedures/{id}/publish")).Status.ShouldBeInRange(200, 204);
        (await Save(app, id, """{"v":1,"parts":[{"id":"aaaaa1","kind":"paragraph","runs":[{"text":"by the driver"}]}]}""")).Status.ShouldBeInRange(200, 204);

        var changes = JsonElement.Parse((await app.Send("GET", $"/procedures/{id}/changes")).Body).GetProperty("changes");

        changes.GetProperty("changed").GetInt32().ShouldBe(1);
        changes.GetProperty("parts")[0].GetProperty("words").GetRawText().ShouldBe("""[{"op":"same","run":{"text":"by the "}},{"op":"removed","run":{"text":"clerk"}},{"op":"added","run":{"text":"driver"}}]""");
    }

    [Fact]
    public async Task The_document_Should_name_the_text_s_types_and_not_their_form()
    {
        await using var app = await ProcedureApp.Start();
        var schemas = JsonElement.Parse((await app.Send("GET", "/openapi/v1.json")).Body).GetProperty("components").GetProperty("schemas");

        // the name of the .NET type, and what the client's package calls it
        foreach (var (type, import) in new[] { ("FormattedText", "FormattedText"), ("TextPart", "Part"), ("TextRun", "Run") })
            Flat(schemas.GetProperty(type)).ShouldBe($$$"""{"type":"object","x-tarol-type":"{{{type}}}","x-tarol-import":{"name":"{{{import}}}","from":"@clorat/tarol-richtext"}}""");

        schemas.GetProperty("WriteText").GetProperty("properties").GetProperty("text").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/FormattedText");
        // null or the text, with a default or without one
        const string optional = """{"oneOf":[{"type":"null"},{"$ref":"#/components/schemas/FormattedText"}]}""";
        Flat(schemas.GetProperty("ProcedureView").GetProperty("properties").GetProperty("note")).ShouldBe(optional);
        Flat(schemas.GetProperty("RemarkProcedure").GetProperty("properties").GetProperty("note")).ShouldBe(optional);
        Flat(schemas.GetProperty("TextPartChange").GetProperty("properties").GetProperty("before")).ShouldBe(optional.Replace("FormattedText", "TextPart", StringComparison.Ordinal));
        schemas.GetProperty("ProcedureView").GetProperty("properties").GetProperty("text").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/FormattedText");
        // a list of a type its converter writes says what is in it
        schemas.GetProperty("ProcedureChanges").GetProperty("properties").GetProperty("parts").GetProperty("items").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/TextPart");
        schemas.GetProperty("TextComparison").GetProperty("properties").TryGetProperty("changed", out _).ShouldBeTrue();
        schemas.GetProperty("TextRules").GetProperty("properties").GetProperty("headings").GetProperty("items").GetProperty("type").GetString().ShouldBe("integer");
        static string Flat(JsonElement element) => element.GetRawText().Replace(" ", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
    }
}
