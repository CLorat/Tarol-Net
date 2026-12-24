using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>Operations over HTTP (Tarol-Language N-47): binding, rules, grants, [Read] aggregates, answers, files, the document.</summary>
public sealed class OperationEndpointTests
{
    private static JsonElement Parse(Answer answer) => JsonElement.Parse(answer.Body);

    private static string? Code(Answer answer) => Parse(answer).GetProperty("code").GetString();

    [Fact]
    public async Task An_operation_answers_its_value_with_the_requests_services()
    {
        await using var app = await TestApp.Start();
        var answer = await app.Post("/appraisals", """{"title":"Sunflowers","note":{"text":"old","stars":3}}""", TestApp.Alice);
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Body);
        answer.Body.ShouldBe("""{"title":"Sunflowers","worth":1000,"by":"alice","secondOpinion":false}""");
        app.App.Services.GetRequiredService<Appraiser>().Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Its_input_is_bound_and_checked_like_a_changes()
    {
        await using var app = await TestApp.Start();
        var missing = await app.Post("/appraisals", """{"note":{"text":"x"}}""", TestApp.Alice);
        missing.Status.ShouldBe(HttpStatusCode.BadRequest);
        var errors = Parse(missing).GetProperty("errors");
        errors.GetProperty("title")[0].GetString().ShouldBe("Required");
        errors.GetProperty("note.stars")[0].GetString().ShouldBe("Required");
        var invalid = await app.Post("/appraisals", """{"title":"ab","mood":"very gloomy"}""", TestApp.Alice);
        invalid.Status.ShouldBe(HttpStatusCode.BadRequest);
        Parse(invalid).GetProperty("errors").EnumerateObject().Select(static p => p.Name).ShouldBe(["title", "mood"], ignoreOrder: true);
        (await app.Post("/appraisals", "title", TestApp.Alice, contentType: "text/plain")).Status.ShouldBe(HttpStatusCode.UnsupportedMediaType);
        app.App.Services.GetRequiredService<Appraiser>().Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Only_a_granted_role_runs_it()
    {
        await using var app = await TestApp.Start();
        (await app.Post("/appraisals", """{"title":"Sunflowers"}""", TestApp.Nobody)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        var refused = await app.Post("/appraisals", """{"title":"Sunflowers"}""", TestApp.Rita);
        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        Code(refused).ShouldBe("Auth.Forbidden");
        app.App.Services.GetRequiredService<Appraiser>().Calls.ShouldBe(0);
        var denied = app.Access.Seen.ShouldHaveSingleItem();
        (denied.Intent, denied.Aggregate, denied.Id, denied.Code).ShouldBe(("AppraiseLot", "", null, "Auth.Forbidden"));
    }

    [Fact]
    public async Task A_refusal_is_a_problem_with_its_code()
    {
        await using var app = await TestApp.Start();
        var forgery = await app.Post("/appraisals", """{"title":"Fake Sunflowers"}""", TestApp.Alice);
        (forgery.Status, Code(forgery)).ShouldBe((HttpStatusCode.UnprocessableEntity, "Appraisal.Forgery"));
        app.App.Services.GetRequiredService<Appraiser>().Down = true;
        var offline = await app.Post("/appraisals", """{"title":"Sunflowers"}""", TestApp.Alice);
        (offline.Status, Code(offline)).ShouldBe((HttpStatusCode.ServiceUnavailable, "Appraisal.Offline"));
        Parse(offline).GetProperty("detail").GetString().ShouldBe("the appraiser does not answer");
    }

    [Fact]
    public async Task A_code_it_does_not_declare_is_answered_and_logged()
    {
        await using var app = await TestApp.Start();
        var log = new Recorder();
        app.App.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
        app.App.Services.GetRequiredService<Appraiser>().Down = true;
        Code(await app.Post("/appraisals", """{"title":"Sunflowers"}""", TestApp.Alice)).ShouldBe("Appraisal.Offline");
        log.Events.ShouldNotContain(1006);                                       // Raises names it
        var undeclared = await app.Post("/appraisals", """{"title":"Sunflowers","note":{"text":"secret","stars":1}}""", TestApp.Alice);
        (undeclared.Status, Code(undeclared)).ShouldBe((HttpStatusCode.Conflict, "Appraisal.Undeclared"));
        log.Events.ShouldContain(1006);
    }

    [Fact]
    public async Task A_file_is_made_from_the_loaded_and_authorized_aggregate()
    {
        await using var app = await TestApp.Start();
        var id = await app.Created(TestApp.Alice);
        var report = await app.Get($"/auctions/{id}/report?trail=true", TestApp.Alice);
        report.Status.ShouldBe(HttpStatusCode.OK, report.Body);
        report.Body.ShouldBe("Sunflowers with its trail");
        var content = report.Response.Content.Headers;
        content.ContentType!.ToString().ShouldBe("text/plain");
        content.ContentDisposition!.DispositionType.ShouldBe("attachment");
        content.ContentDisposition.FileNameStar.ShouldBe("Sunflowers · report.txt");
        report.Response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        (await app.Get($"/auctions/{id}/report", TestApp.Alice)).Body.ShouldBe("Sunflowers");

        // the read grant's row rules, another tenant's, a missing one
        var other = await app.Get($"/auctions/{id}/report", TestApp.Carol);
        (other.Status, Code(other)).ShouldBe((HttpStatusCode.NotFound, "Auction.NotFound"));
        (await app.Get($"/auctions/{Guid.CreateVersion7()}/report", TestApp.Alice)).Status.ShouldBe(HttpStatusCode.NotFound);
        var unread = await app.Get($"/auctions/{id}/report", TestApp.Bob with { Roles = "seller" });
        unread.Status.ShouldBe(HttpStatusCode.Forbidden);                        // may run it, may not read this auction
    }

    [Fact]
    public async Task A_GET_answers_304_for_the_same_content()
    {
        await using var app = await TestApp.Start();
        var first = await app.Get("/reserves?count=1", TestApp.Alice);
        var etag = first.Response.Headers.ETag!.ToString();
        (await app.Get("/reserves?count=1", TestApp.Alice, h => h.Add("If-None-Match", etag))).Status.ShouldBe(HttpStatusCode.NotModified);
        (await app.Get("/reserves?count=2", TestApp.Alice, h => h.Add("If-None-Match", etag))).Status.ShouldBe(HttpStatusCode.OK);
        first.Response.Headers.CacheControl!.ToString().ShouldBe("no-cache, private");
    }

    [Fact]
    public async Task On_GET_the_members_come_from_the_query_string()
    {
        await using var app = await TestApp.Start();
        var all = await app.Get("/reserves?count=1&like=Irises&status=closed&day=2026-12-24&level=4", TestApp.Alice);
        all.Status.ShouldBe(HttpStatusCode.OK, all.Body);
        all.Body.ShouldBe("""[{"title":"Irises","worth":10,"by":"Closed 2026-12-24 4","secondOpinion":false}]""");
        var defaults = await app.Get("/reserves?count=1", TestApp.Alice);
        defaults.Body.ShouldBe("""[{"title":"-","worth":10,"by":"Open  1","secondOpinion":false}]""");
        var id = await app.Created(TestApp.Alice);
        (await app.Get($"/reserves?count=1&than={id}", TestApp.Alice)).Body.ShouldContain("Sunflowers");
        (await app.Get($"/reserves?count=1&than={Guid.CreateVersion7()}", TestApp.Alice)).Status.ShouldBe(HttpStatusCode.NotFound);

        var wrong = await app.Get("/reserves?status=2&day=24.12.2026&level=1&level=2", TestApp.Alice);
        wrong.Status.ShouldBe(HttpStatusCode.BadRequest);
        var errors = Parse(wrong).GetProperty("errors");
        errors.EnumerateObject().Select(static p => $"{p.Name}:{p.Value[0].GetString()}").ShouldBe(["count:Required", "status:Format", "day:Format", "level:Multiple"], ignoreOrder: true);
        var rules = await app.Get("/reserves?count=1&like=ab&level=12", TestApp.Alice);
        Parse(rules).GetProperty("errors").EnumerateObject().Select(static p => p.Name).ShouldBe(["like", "level"], ignoreOrder: true);
    }

    [Fact]
    public async Task Without_an_answer_it_is_204()
    {
        await using var app = await TestApp.Start();
        (await app.Post("/reminders", """{"text":"soon"}""", TestApp.Alice)).Status.ShouldBe(HttpStatusCode.NoContent);
        var spam = await app.Post("/reminders", """{"text":"spam"}""", TestApp.Alice);
        (spam.Status, Code(spam)).ShouldBe((HttpStatusCode.TooManyRequests, "Reminder.TooMany"));
    }

    [Fact]
    public async Task It_changes_an_aggregate_through_the_pipeline()
    {
        await using var app = await TestApp.Start();
        var id = await app.Created(TestApp.Alice);
        (await app.Post($"/auctions/{id}/close-by-operation", null, TestApp.Alice)).Status.ShouldBe(HttpStatusCode.NoContent);
        var again = await app.Post($"/auctions/{id}/close-by-operation", null, TestApp.Alice);
        (again.Status, Code(again)).ShouldBe((HttpStatusCode.Conflict, "AuctionStatus.NotAllowed"));       // the lifecycle ran
    }

    [Fact]
    public async Task The_document_describes_it()
    {
        await using var app = await TestApp.Start();
        var paths = Parse(await app.Get("/openapi/v1.json", TestApp.Nobody)).GetProperty("paths");

        var appraise = paths.GetProperty("/appraisals").GetProperty("post");
        appraise.GetProperty("operationId").GetString().ShouldBe("AppraiseLot");
        appraise.GetProperty("x-tarol-kind").GetString().ShouldBe("operation");
        appraise.GetProperty("x-tarol-errors").EnumerateArray().Select(static c => c.GetString())
            .ShouldBe(["Appraisal.Forgery", "Appraisal.Offline", "Auth.Forbidden"]);
        appraise.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/AppraiseLot");
        appraise.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()
            .ShouldBe("#/components/schemas/Appraisal");
        appraise.GetProperty("responses").TryGetProperty("503", out _).ShouldBeTrue();
        appraise.TryGetProperty("parameters", out _).ShouldBeFalse();            // no Idempotency-Key, no If-Match

        var report = paths.GetProperty("/auctions/{auction}/report").GetProperty("get");
        report.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("text/plain").GetProperty("schema").GetProperty("format").GetString().ShouldBe("binary");
        report.GetProperty("x-tarol-errors").EnumerateArray().Select(static c => c.GetString()).ShouldContain("Auction.NotFound");
        report.TryGetProperty("requestBody", out _).ShouldBeFalse();
        report.GetProperty("responses").TryGetProperty("415", out _).ShouldBeFalse();
        var trail = report.GetProperty("parameters").EnumerateArray().Single(static p => p.GetProperty("name").GetString() == "trail");
        trail.GetProperty("in").GetString().ShouldBe("query");
        trail.GetProperty("schema").GetProperty("type").GetString().ShouldBe("boolean");
        trail.TryGetProperty("required", out _).ShouldBeFalse();

        var suggest = paths.GetProperty("/reserves").GetProperty("get").GetProperty("parameters").EnumerateArray().ToDictionary(static p => p.GetProperty("name").GetString()!);
        suggest["count"].GetProperty("required").GetBoolean().ShouldBeTrue();
        suggest["than"].GetProperty("schema").GetProperty("x-tarol-id").GetString().ShouldBe("Auction");
        suggest["status"].GetProperty("schema").GetProperty("enum").GetArrayLength().ShouldBe(2);

        var remind = paths.GetProperty("/reminders").GetProperty("post").GetProperty("responses");
        remind.TryGetProperty("204", out _).ShouldBeTrue();
        remind.TryGetProperty("200", out _).ShouldBeFalse();
    }

    [Fact]
    public void A_missing_service_stops_the_host_and_an_optional_one_does_not()
    {
        var services = new ServiceCollection().AddSingleton<Appraiser>().BuildServiceProvider();
        ChangeEndpoints.RequireServices(services, "AppraiseLot", typeof(Appraiser), typeof(IServiceProvider), typeof(IEnumerable<string>));
        Should.Throw<InvalidOperationException>(() => ChangeEndpoints.RequireServices(services, "AppraiseLot", typeof(Appraiser), typeof(ISecondOpinion)))
            .Message.ShouldContain("ISecondOpinion");
    }

    private sealed class Recorder : ILoggerProvider, ILogger
    {
        public List<int> Events { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Events)
                Events.Add(eventId.Id);
        }
    }
}
