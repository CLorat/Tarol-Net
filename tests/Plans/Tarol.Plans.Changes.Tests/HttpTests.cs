using System.Text.Json;

namespace Tarol.Plans.Changes.Tests;

/// <summary>What a page sends and gets: drawings with their pictures, places on them, and the OpenAPI document its client is made from.</summary>
public sealed class HttpTests
{
    private const string Left = "0198a000-0000-7000-8000-000000000001", Right = "0198a000-0000-7000-8000-000000000002";

    private static string Sheet(string id, string name, string picture, string more = "") => $$$"""{"id":"{{{id}}}","name":"{{{name}}}","picture":{"id":"{{{picture}}}"{{{more}}}}}""";

    private static async Task<(int Status, JsonElement Body)> Draw(TrailerApp app, string model, params string[] sheets)
    {
        var (status, body) = await app.Json("PUT", $"/models/{model}/drawings", $$$"""{"drawings":{"sheets":[{{{string.Join(',', sheets)}}}]}}""");
        return (status, body.Length == 0 ? default : JsonElement.Parse(body));
    }

    private static Task<(int Status, string Body)> Put(TrailerApp app, string damage, string of, string sheet, int x = 100, int y = 100)
        => app.Json("PUT", $"/damages/{damage}/place", $$$"""{"place":{"of":"{{{of}}}","sheet":"{{{sheet}}}","x":{{{x}}},"y":{{{y}}}}}""", "driver");

    private static string Error(string body, string member) => JsonElement.Parse(body).GetProperty("errors").GetProperty(member)[0].GetString()!;

    /// <summary>A model with one drawing, and two trailers of it, each with a damage.</summary>
    private static async Task<(string Model, string Picture, string Trailer, string Damage, string Other, string OtherDamage)> Trailers(TrailerApp app)
    {
        var model = await app.Created("/models", """{"name":"Curtainsider"}""");
        var picture = await app.Upload(model, 400, 300);
        (await Draw(app, model, Sheet(Left, "Left side", picture))).Status.ShouldBe(204);
        var trailer = await app.Created("/trailers", $$"""{"model":"{{model}}"}""");
        var other = await app.Created("/trailers", $$"""{"model":"{{model}}"}""");
        return (model, picture, trailer, await app.Created("/damages", $$"""{"trailer":"{{trailer}}"}"""), other, await app.Created("/damages", $$"""{"trailer":"{{other}}"}"""));
    }

    [Fact]
    public async Task Drawings_Should_come_back_with_the_size_of_their_files_whatever_the_page_said()
    {
        await using var app = await TrailerApp.Start();
        var model = await app.Created("/models", """{"name":"Curtainsider"}""");
        var (picture, small) = (await app.Upload(model, 3200, 2400), await app.Upload(model, 1600, 1200, small: true));

        (await Draw(app, model, Sheet(Left, " Left side ", picture, $",\"width\":1,\"height\":9999,\"small\":\"{small}\""))).Status.ShouldBe(204);

        (await app.Get($"/models/{model}")).GetProperty("drawings").GetRawText()
            .ShouldBe("{\"sheets\":[" + Sheet(Left, "Left side", picture, $",\"width\":3200,\"height\":2400,\"small\":\"{small}\"") + "]}");
        (await app.Get($"/models/{model}/first-drawings")).GetProperty("changes").GetRawText()
            .ShouldBe($$"""[{"what":"added","sheet":"{{Left}}","name":"Left side","picture":"{{picture}}"}]""");
    }

    [Fact]
    public async Task Another_picture_Should_be_refused_at_its_sheet_when_places_would_move_and_be_fine_as_a_new_sheet()
    {
        await using var app = await TrailerApp.Start();
        var (model, picture, _, _, _, _) = await Trailers(app);
        var other = await app.Upload(model, 400, 200);

        var (status, problem) = await Draw(app, model, Sheet(Left, "Left side", other));

        status.ShouldBe(400);
        Error(problem.GetRawText(), $"drawings.{Left}").ShouldBe("Plan.Proportions");
        problem.GetProperty("errorDetails").GetProperty($"drawings.{Left}")[0].GetProperty("detail").GetString().ShouldBe("400x200/400x300");
        (await Draw(app, model, Sheet(Left, "Left side", picture), Sheet(Right, "Right side", other))).Status.ShouldBe(204);
        (await Draw(app, model, Sheet(Left, "Left side", await app.Upload(model, 800, 600)), Sheet(Right, "Right side", other))).Status.ShouldBe(204);
    }

    [Fact]
    public async Task A_picture_of_another_plan_Should_be_refused_like_one_that_is_not_there()
    {
        await using var app = await TrailerApp.Start();
        var (model, picture, _, _, _, _) = await Trailers(app);
        var second = await app.Created("/models", """{"name":"Box"}""");

        var (status, there) = await Draw(app, second, Sheet(Left, "Left side", picture));
        var (_, nowhere) = await Draw(app, second, Sheet(Left, "Left side", "0193a000-0000-7000-8000-0000000000ff"));

        status.ShouldBe(400);
        Error(there.GetRawText(), $"drawings.{Left}").ShouldBe("Plan.PictureUnknown");
        there.GetProperty("errors").GetRawText().ShouldBe(nowhere.GetProperty("errors").GetRawText());
        (await app.Get($"/models/{second}")).GetProperty("drawings").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_place_Should_be_on_the_trailer_of_its_damage_and_on_no_other_one_with_the_same_drawings()
    {
        await using var app = await TrailerApp.Start();
        var (_, _, trailer, damage, other, _) = await Trailers(app);

        (await Put(app, damage, trailer, Left)).Status.ShouldBe(204);
        var (status, body) = await Put(app, damage, other, Left);

        status.ShouldBe(400);
        Error(body, "place").ShouldBe("Place.NotHere");
        Error((await Put(app, damage, trailer, Right)).Body, "place").ShouldBe("Place.SheetGone");
        Error((await Put(app, damage, trailer, Left, 10_000, 7_501)).Body, "place").ShouldBe("Place.OffSheet");
        (await app.Get($"/damages/{damage}", "driver")).GetProperty("place").GetRawText().ShouldBe($$"""{"of":"{{trailer}}","sheet":"{{Left}}","x":100,"y":100}""");
        // what names no place takes nothing off: a page that spells the member otherwise must hear of it
        foreach (var nothing in new[] { "{}", "{\"place\":null}", $$$"""{"plaze":{"of":"{{{trailer}}}","sheet":"{{{Left}}}","x":1,"y":1}}""" })
        {
            (status, body) = await app.Json("PUT", $"/damages/{damage}/place", nothing, "driver");
            status.ShouldBe(400, nothing);
            Error(body, "place").ShouldBe("Required");
        }

        (await app.Get($"/damages/{damage}", "driver")).GetProperty("place").ValueKind.ShouldBe(JsonValueKind.Object);
        (await app.Send("DELETE", $"/damages/{damage}/place", role: "driver")).Status.ShouldBe(204);
        (await app.Get($"/damages/{damage}", "driver")).GetProperty("place").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Both_Should_be_saved_as_they_are_in_an_application_with_names_as_in_C_sharp()
    {
        await using var app = await TrailerApp.Start(json: PlainJson.Default);
        var model = await app.Created("/models", """{"Name":"Curtainsider"}""");
        var trailer = await app.Created("/trailers", $$"""{"Model":"{{model}}"}""");
        var damage = await app.Created("/damages", $$"""{"Trailer":"{{trailer}}"}""");
        var sheet = Sheet(Left, "Left side", await app.Upload(model, 400, 300));
        var place = $$"""{"of":"{{trailer}}","sheet":"{{Left}}","x":1,"y":2}""";

        var (status, body) = await app.Json("PUT", $"/models/{model}/drawings", $$$"""{"Drawings":{"sheets":[{{{sheet}}}]}}""");
        status.ShouldBe(204, body);
        (status, body) = await app.Json("PUT", $"/damages/{damage}/place", $$"""{"Place":{{place}}}""");
        status.ShouldBe(204, body);

        (await app.Get($"/damages/{damage}")).GetProperty("Place").GetRawText().ShouldBe(place);
        // half a place is refused at its member, by the one who knows the names in it
        (status, body) = await app.Json("PUT", $"/damages/{damage}/place", $$$"""{"Place":{"of":"{{{trailer}}}"}}""");
        status.ShouldBe(400);
        Error(body, "place").ShouldBe("Json");                                     // a problem has camelCase names where the application names none
    }

    [Fact]
    public async Task Who_reads_the_trailer_Should_see_its_drawings_without_a_right_on_the_model()
    {
        await using var app = await TrailerApp.Start();
        var (model, picture, trailer, _, _, _) = await Trailers(app);

        (await app.Send("GET", $"/models/{model}", role: "driver")).Status.ShouldBe(403);
        (await app.Send("GET", $"/trailers/{trailer}/drawings/{picture}", role: "driver")).Status.ShouldBe(200);
        (await app.Send("POST", $"/models/{model}/drawings/pictures", role: "driver")).Status.ShouldBe(403);
        // a picture of another kind of trailer isn't there
        var box = await app.Created("/models", """{"name":"Box"}""");
        (await app.Send("GET", $"/trailers/{trailer}/drawings/{await app.Upload(box, 400, 300)}")).Status.ShouldBe(404);
    }

    [Fact]
    public async Task An_old_drawing_Should_still_be_there_after_the_clean_up_and_one_nobody_saved_be_gone()
    {
        await using var app = await TrailerApp.Start();
        var (model, old, trailer, damage, _, _) = await Trailers(app);
        (await Put(app, damage, trailer, Left)).Status.ShouldBe(204);
        var draft = await app.Upload(model, 10, 10);
        (await Draw(app, model)).Status.ShouldBe(204);                         // a sheet something stands on goes
        app.Blobs.ScopedCount.ShouldBe(2);

        app.Time.Advance(TimeSpan.FromDays(8));
        for (var wait = 0; app.Blobs.ScopedCount > 1 && wait < 200; wait++)
            await Task.Delay(25, TestContext.Current.CancellationToken);

        app.Blobs.ScopedCount.ShouldBe(1);
        (await app.Send("GET", $"/trailers/{trailer}/drawings/{draft}")).Status.ShouldBe(404);
        (await app.Send("GET", $"/trailers/{trailer}/drawings/{old}", role: "driver")).Status.ShouldBe(200);
        // the sheet comes back from the history with its picture, and so does the place on it
        (await Draw(app, model, Sheet(Left, "Left side", old))).Status.ShouldBe(204);
        (await app.Get($"/models/{model}")).GetProperty("drawings").GetProperty("sheets")[0].GetProperty("picture").GetProperty("height").GetInt32().ShouldBe(300);
        (await app.Get($"/damages/{damage}")).GetProperty("place").GetProperty("sheet").GetString().ShouldBe(Left);
    }

    [Theory]
    [InlineData(true, false, "call AddScopedFiles()")]
    [InlineData(false, true, "KeepFiles")]
    public async Task A_host_with_half_of_the_registration_Should_not_start(bool keeps, bool files, string says)
        => (await Should.ThrowAsync<InvalidOperationException>(async () => await (await TrailerApp.Start(keeps, files)).DisposeAsync())).Message.ShouldContain(says);

    [Fact]
    public async Task What_a_later_page_sends_Should_be_refused_before_anything_is_loaded()
    {
        await using var app = await TrailerApp.Start();
        const string nobody = "0193a000-0000-7000-8000-0000000000ff";

        var (status, body) = await Draw(app, nobody, Sheet(Left, "Left side", nobody, ""","lies":{"x":0}"""));
        status.ShouldBe(400);
        Error(body.GetRawText(), "drawings").ShouldBe("Plan.UnknownMember");
        body.GetProperty("errorDetails").GetProperty("drawings")[0].GetProperty("detail").GetString().ShouldBe("sheets.picture.lies");
        (status, var answer) = await app.Json("PUT", $"/damages/{nobody}/place", $$$"""{"place":{"of":"{{{nobody}}}","sheet":"{{{Left}}}","x":1,"y":1,"direction":90}}""");
        status.ShouldBe(400);
        Error(answer, "place").ShouldBe("Place.UnknownMember");
        // what is no plan at all is a 400 at its member too
        (status, answer) = await app.Json("PUT", $"/models/{nobody}/drawings", """{"drawings":{"sheets":[{}]}}""");
        status.ShouldBe(400);
        JsonElement.Parse(answer).GetProperty("errors").TryGetProperty("drawings", out _).ShouldBeTrue(answer);
    }

    [Fact]
    public async Task The_document_Should_name_both_types_and_not_their_form()
    {
        await using var app = await TrailerApp.Start();
        var schemas = (await app.Get("/openapi/v1.json")).GetProperty("components").GetProperty("schemas");

        foreach (var type in new[] { "PlanSheets", "PlaceOnPlan" })
            Flat(schemas.GetProperty(type)).ShouldBe($$$"""{"type":"object","x-tarol-type":"{{{type}}}","x-tarol-import":{"name":"{{{type}}}","from":"@clorat/tarol-components/plans"}}""");
        schemas.GetProperty("DrawModel").GetProperty("properties").GetProperty("drawings").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/PlanSheets");
        Flat(schemas.GetProperty("DamageView").GetProperty("properties").GetProperty("place")).ShouldBe("""{"oneOf":[{"type":"null"},{"$ref":"#/components/schemas/PlaceOnPlan"}]}""");
        // nobody meets the parts of a plan in a client
        schemas.TryGetProperty("PlanSheet", out _).ShouldBeFalse();
        schemas.TryGetProperty("PlanPicture", out _).ShouldBeFalse();
        // the history is described, each member with a type of its own: a client can't be made from one without
        var change = schemas.GetProperty("PlanChange").GetProperty("properties");
        change.EnumerateObject().Select(static m => m.Name).ShouldBe(["what", "sheet", "name", "was", "picture", "pictureWas"]);
        change.EnumerateObject().ShouldAllBe(static m => m.Name == "what" || m.Value.GetRawText().Contains("\"string\"", StringComparison.Ordinal));
        static string Flat(JsonElement element) => element.GetRawText().Replace(" ", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
    }
}
