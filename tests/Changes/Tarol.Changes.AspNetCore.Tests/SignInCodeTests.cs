using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using static Tarol.Changes.AspNetCore.Tests.TestApp;

namespace Tarol.Changes.AspNetCore.Tests;

/// <summary>The factor "email": a one-time code confirms one change of one aggregate, for the person it was sent to.</summary>
public sealed partial class SignInCodeTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private sealed class Outbox : IMailSender
    {
        public List<Mail> Sent { get; } = [];

        public bool Fail { get; set; }

        public Task Send(Mail mail, CancellationToken cancellationToken)
        {
            if (Fail)
                throw new InvalidOperationException("no server for " + mail.To);
            Sent.Add(mail);
            return Task.CompletedTask;
        }

        public string Code => Digits().Match(Sent[^1].Text).Value;
    }

    [GeneratedRegex("[0-9]{6}")]
    private static partial Regex Digits();

    [GeneratedRegex("code_for=\"([^\"]+)\"")]
    private static partial Regex CodeFor();

    private readonly FakeTimeProvider _clock = new(Noon);
    private readonly Outbox _mail = new();

    private Task<TestApp> App(string[]? factors = null, Action<SignInCodeOptions>? codes = null)
        => Start(more: roles => roles.FreshSignIn<Tests.RenameAuction>(TimeSpan.FromMinutes(5), factors ?? ["hwk", "email"]),
            codes: codes ?? (_ => { }), services: s => s.AddSingleton<TimeProvider>(_clock).AddSingleton<IMailSender>(_mail));

    private static Action<System.Net.Http.Headers.HttpRequestHeaders> With(string? code = null, string email = "alice@example.com", string? more = null) => h =>
    {
        h.Add("X-Claims", "email=" + email + (more is null ? "" : ";" + more));
        h.Add("Accept-Language", "de-DE,de;q=0.9");
        if (code is not null)
            h.Add(TarolHeaders.SignInCode, code);
    };

    private static async Task<string> Created(TestApp app)
    {
        var created = await app.Post("/auctions", Auction(), Alice);
        created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
        return created.Response.Headers.Location!.ToString();
    }

    private static Task<Answer> Rename(TestApp app, string at, Action<System.Net.Http.Headers.HttpRequestHeaders> headers, Caller? caller = null)
        => app.Send(HttpMethod.Put, at + "/title", """{"new_title":"Irises"}""", caller ?? Alice, headers);

    private static string Challenge(Answer answer)
    {
        answer.Status.ShouldBe(HttpStatusCode.Unauthorized, answer.Body);
        return answer.Response.Headers.WwwAuthenticate.ToString();
    }

    private static async Task<string> Ask(TestApp app, string scope, Caller? caller = null)
    {
        var asked = await app.Post("/sign-in-codes", $$"""{"for":"{{scope}}"}""", caller ?? Alice, With());
        asked.Status.ShouldBe(HttpStatusCode.OK, asked.Body);
        var json = JsonElement.Parse(asked.Body);
        json.GetProperty("sentTo").GetString().ShouldBe("a…@example.com");
        json.GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(Noon.AddMinutes(5));
        return json.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task The_challenge_says_what_the_code_is_for_and_the_code_confirms_it()
    {
        await using var app = await App();
        var at = await Created(app);

        var challenge = Challenge(await Rename(app, at, With()));
        var scope = CodeFor().Match(challenge).Groups[1].Value;
        scope.ShouldBe("RenameAuction:" + at.Split('/')[^1]);
        var id = await Ask(app, scope);

        _mail.Sent.ShouldHaveSingleItem().To.ShouldBe("alice@example.com");
        _mail.Sent[0].Subject.ShouldBe("Ihr Bestätigungscode");
        (await Rename(app, at, With($"{id}.{_mail.Code}"))).Status.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_code_is_nobody_elses_and_for_nothing_else_and_expires()
    {
        await using var app = await App();
        var at = await Created(app);
        var another = await Created(app);
        var id = await Ask(app, "RenameAuction:" + at.Split('/')[^1]);
        var right = $"{id}.{_mail.Code}";
        var wrong = $"{id}.{(_mail.Code == "000000" ? "000001" : "000000")}";
        var otherSeller = Alice with { User = "alan" };

        Challenge(await Rename(app, another, With(right))).ShouldContain("Auth.CodeWrong");
        Challenge(await Rename(app, at, With(right), otherSeller)).ShouldContain("Auth.CodeWrong");
        Challenge(await Rename(app, at, With(wrong))).ShouldContain("Auth.CodeWrong");
        Challenge(await Rename(app, at, With("nonsense"))).ShouldContain("Auth.CodeWrong");
        _clock.Advance(TimeSpan.FromMinutes(5));
        Challenge(await Rename(app, at, With(right))).ShouldContain("Auth.CodeWrong");
    }

    [Fact]
    public async Task Five_wrong_tries_kill_a_code()
    {
        await using var app = await App();
        var at = await Created(app);
        var id = await Ask(app, "RenameAuction:" + at.Split('/')[^1]);
        var wrong = $"{id}.{(_mail.Code == "000000" ? "000001" : "000000")}";

        for (var i = 0; i < 5; i++)
            Challenge(await Rename(app, at, With(wrong)));

        Challenge(await Rename(app, at, With($"{id}.{_mail.Code}"))).ShouldContain("Auth.CodeWrong");
    }

    [Fact]
    public async Task A_token_that_says_email_or_carries_a_scope_is_no_code()
    {
        await using var app = await App(["email"]);
        var at = await Created(app);

        var challenge = Challenge(await Rename(app, at, With(more: "scope=RenameAuction:" + at.Split('/')[^1])));

        challenge.ShouldContain("Auth.SecondFactor");
        challenge.ShouldContain("code_only=\"true\"");
    }

    [Fact]
    public async Task A_change_that_does_not_name_email_offers_no_code_and_takes_none()
    {
        await using var app = await App(["hwk"]);
        var at = await Created(app);

        var refused = await Rename(app, at, With(more: "auth_time=" + Noon.ToUnixTimeSeconds()));
        Challenge(refused).ShouldNotContain("code_for");
        (await app.Post("/sign-in-codes", $$"""{"for":"RenameAuction:{{at.Split('/')[^1]}}"}""", Alice, With())).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await app.Post("/sign-in-codes", """{"for":"CloseAuction"}""", Alice, With())).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await app.Post("/sign-in-codes", """{"for":"\ud800"}""", Alice, With())).Status.ShouldBe(HttpStatusCode.BadRequest);   // half a surrogate pair
        (await app.Post("/sign-in-codes", "[]", Alice, With())).Status.ShouldBe(HttpStatusCode.BadRequest);
        _mail.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task Asking_is_refused_anonymously_without_an_address_too_often_and_when_the_mail_fails()
    {
        await using var app = await App(codes: o => o.MostPerHour = 2);
        const string body = """{"for":"RenameAuction"}""";

        (await app.Post("/sign-in-codes", body, Nobody)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        var none = await app.Post("/sign-in-codes", body, Alice);
        none.Status.ShouldBe(HttpStatusCode.Forbidden);
        none.Body.ShouldContain("Auth.NoEmail");
        (await app.Post("/sign-in-codes", body, Alice, With(more: "email_verified=false"))).Status.ShouldBe(HttpStatusCode.Forbidden);
        _mail.Fail = true;
        var failed = await app.Post("/sign-in-codes", body, Alice, With());
        failed.Status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        failed.Body.ShouldNotContain("alice@");
        _mail.Fail = false;
        (await app.Post("/sign-in-codes", body, Alice, With())).Status.ShouldBe(HttpStatusCode.OK);
        (await app.Post("/sign-in-codes", body, Alice, With())).Status.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task It_does_not_start_without_a_mail_sender()
        => (await Should.ThrowAsync<InvalidOperationException>(() => Start(codes: _ => { }))).Message.ShouldContain("AddSmtpMail");
}
