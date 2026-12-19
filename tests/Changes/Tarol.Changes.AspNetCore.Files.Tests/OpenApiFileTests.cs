using System.Text.Json;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>Step FI-B: what the OpenAPI document says about changes with files and file views.</summary>
public sealed class OpenApiFileTests
{
    private static async Task<JsonElement> Document()
    {
        await using var app = await FileApp.Start();
        var answer = await app.Send(HttpMethod.Get, "/openapi/v1.json", null, null, null);
        answer.Status.ShouldBe(System.Net.HttpStatusCode.OK);
        return JsonElement.Parse(answer.Text);
    }

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(static e => e.GetString()!)];

    [Fact]
    public async Task A_change_with_files_Should_take_multipart_with_an_input_part_and_binary_parts()
    {
        var document = await Document();
        var operation = document.GetProperty("paths").GetProperty("/bikes").GetProperty("post");
        var body = operation.GetProperty("requestBody").GetProperty("content");

        body.EnumerateObject().Select(static p => p.Name).ShouldBe(["multipart/form-data"]);
        var media = body.GetProperty("multipart/form-data");
        var schema = media.GetProperty("schema");
        schema.GetProperty("properties").GetProperty("input").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/RegisterBike");
        schema.GetProperty("properties").GetProperty("photo").GetProperty("format").GetString().ShouldBe("binary");
        Strings(schema.GetProperty("required")).ShouldBe(["photo"]);                        // the manual is optional
        media.GetProperty("encoding").GetProperty("photo").GetProperty("contentType").GetString().ShouldBe("image/jpeg, image/png");
        media.GetProperty("encoding").GetProperty("input").GetProperty("contentType").GetString().ShouldBe("application/json");

        var files = operation.GetProperty("x-tarol-files");
        files[0].GetProperty("name").GetString().ShouldBe("photo");
        files[0].GetProperty("maxBytes").GetInt64().ShouldBe(4096);
        Strings(files[0].GetProperty("types")).ShouldBe(["image/jpeg", "image/png"]);
        files[1].GetProperty("optional").GetBoolean().ShouldBeTrue();
        Strings(operation.GetProperty("x-tarol-errors")).ShouldContain("File.TooLarge");
        operation.GetProperty("responses").TryGetProperty("413", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task The_input_schema_Should_not_name_the_files()
    {
        var document = await Document();
        var input = document.GetProperty("components").GetProperty("schemas").GetProperty("RegisterBike");

        input.GetProperty("properties").EnumerateObject().Select(static p => p.Name).ShouldBe(["name"]);
        Strings(input.GetProperty("required")).ShouldBe(["name"]);
    }

    [Fact]
    public async Task A_change_with_only_a_file_Should_have_no_input_part()
    {
        var document = await Document();
        var schema = document.GetProperty("paths").GetProperty("/bikes/{bike}/photo").GetProperty("put")
            .GetProperty("requestBody").GetProperty("content").GetProperty("multipart/form-data").GetProperty("schema");

        schema.GetProperty("properties").EnumerateObject().Select(static p => p.Name).ShouldBe(["photo"]);
    }

    [Fact]
    public async Task A_file_view_Should_answer_binary_content_with_the_hash_as_etag()
    {
        var document = await Document();
        var operation = document.GetProperty("paths").GetProperty("/bikes/{bike}/photo").GetProperty("get");
        var ok = operation.GetProperty("responses").GetProperty("200");

        operation.GetProperty("x-tarol-kind").GetString().ShouldBe("file");
        ok.GetProperty("content").GetProperty("*/*").GetProperty("schema").GetProperty("format").GetString().ShouldBe("binary");
        ok.GetProperty("headers").GetProperty("ETag").GetProperty("description").GetString()!.ShouldContain("SHA-256");
        Strings(operation.GetProperty("x-tarol-errors")).ShouldBe(["Auth.Forbidden", "Bike.NotFound", "File.NotFound"]);
        operation.GetProperty("responses").TryGetProperty("304", out _).ShouldBeTrue();
        document.GetProperty("components").GetProperty("schemas").TryGetProperty("Stream", out _).ShouldBeFalse();
    }
}

/// <summary>Step FI-D: the signed link of a file view in the OpenAPI document.</summary>
public sealed class OpenApiFileLinkTests
{
    [Fact]
    public async Task A_file_view_Should_describe_the_link_parameter_and_answer_and_hide_the_link_route()
    {
        await using var app = await FileApp.Start();
        var answer = await app.Send(HttpMethod.Get, "/openapi/v1.json", null, null, null);
        var document = JsonElement.Parse(answer.Text);
        var operation = document.GetProperty("paths").GetProperty("/bikes/{bike}/photo").GetProperty("get");

        operation.GetProperty("parameters").EnumerateArray().ShouldContain(p => p.GetProperty("name").GetString() == "link" && p.GetProperty("in").GetString() == "query");
        var link = operation.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        link.GetProperty("properties").GetProperty("expiresAt").GetProperty("format").GetString().ShouldBe("date-time");
        operation.GetProperty("x-tarol-file-link").GetProperty("parameter").GetString().ShouldBe("link");
        document.GetProperty("paths").EnumerateObject().ShouldNotContain(p => p.Name.StartsWith("/tarol/files", StringComparison.Ordinal));
    }
}
